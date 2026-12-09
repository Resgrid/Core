using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;

namespace Resgrid.Tests.Shifts
{
	// In-memory SM6 repositories for the hiring assistant tests: the version-checked update and the reset claim decide under one lock as the SQL
	// WHERE clause does; the ledger links on append under the lock (the department's tail, then the row), as the repository's unique sequence
	// index serializes writers. Rows are copied in and out.

	internal sealed class FakeCallbackLists : FakeRows<CallbackList>, ICallbackListsRepository
	{
		public FakeCallbackLists() : base(l => l.CallbackListId, (l, id) => l.CallbackListId = id)
		{
		}

		public Task<CallbackList> GetByIdForDepartmentAsync(int departmentId, int callbackListId) =>
			First(l => l.DepartmentId == departmentId && l.CallbackListId == callbackListId);

		public async Task<List<CallbackList>> GetForDepartmentAsync(int departmentId, bool includeArchived) =>
			(await Where(l => l.DepartmentId == departmentId && (includeArchived || l.IsActive)))
			.OrderBy(l => l.Priority).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.CallbackListId).ToList();

		public async Task<bool> TryUpdateAsync(CallbackList list, int expectedVersion, CancellationToken cancellationToken = default)
		{
			var copy = Copy(list);
			var updated = await Conditional(list.CallbackListId, l => l.DepartmentId == list.DepartmentId && l.Version == expectedVersion, l =>
			{
				l.Version = expectedVersion + 1;
				l.Name = copy.Name;
				l.Style = copy.Style;
				l.SeedSource = copy.SeedSource;
				l.FillKinds = copy.FillKinds;
				l.Priority = copy.Priority;
				l.ShiftId = copy.ShiftId;
				l.IsActive = copy.IsActive;
				l.Policy = copy.Policy;
				l.NextResetOnUtc = copy.NextResetOnUtc;
				l.UpdatedOn = copy.UpdatedOn;
				l.UpdatedByUserId = copy.UpdatedByUserId;
			});
			if (updated)
				list.Version = expectedVersion + 1;
			return updated;
		}

		public async Task<List<CallbackList>> GetResetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
			(await Where(l => l.IsActive && l.NextResetOnUtc.HasValue && l.NextResetOnUtc.Value <= nowUtc)).OrderBy(l => l.DepartmentId)
			.ThenBy(l => l.CallbackListId).ToList();

		public Task<bool> TryClaimResetAsync(int departmentId, int callbackListId, DateTime? expectedNextUtc, DateTime? nextUtc, DateTime? resetOnUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(callbackListId, l => l.DepartmentId == departmentId && l.NextResetOnUtc == expectedNextUtc, l =>
			{
				l.NextResetOnUtc = nextUtc;
				l.Version++;
				if (resetOnUtc.HasValue)
					l.LastResetOn = resetOnUtc;
			});

		public Task SetLastResetAsync(int departmentId, int callbackListId, DateTime resetOnUtc, CancellationToken cancellationToken = default) =>
			Conditional(callbackListId, l => l.DepartmentId == departmentId && (!l.LastResetOn.HasValue || l.LastResetOn.Value < resetOnUtc),
				l => l.LastResetOn = resetOnUtc);

		public async Task<List<int>> GetDepartmentIdsWithActiveListsAsync(CancellationToken cancellationToken = default) =>
			(await Where(l => l.IsActive)).Select(l => l.DepartmentId).Distinct().ToList();
	}

	internal sealed class FakeCallbackListMembers : FakeRows<CallbackListMember>, ICallbackListMembersRepository
	{
		public FakeCallbackListMembers() : base(m => m.CallbackListMemberId, (m, id) => m.CallbackListMemberId = id)
		{
		}

		public Task<List<CallbackListMember>> GetForListAsync(int departmentId, int callbackListId) =>
			Where(m => m.DepartmentId == departmentId && m.CallbackListId == callbackListId);

		public Task<List<CallbackListMember>> GetForUserAsync(int departmentId, string userId) =>
			Where(m => m.DepartmentId == departmentId && string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase));

		public Task<CallbackListMember> GetForListAndUserAsync(int departmentId, int callbackListId, string userId) =>
			First(m => m.DepartmentId == departmentId && m.CallbackListId == callbackListId && string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase));
	}

	internal sealed class FakeCallbackLedger : ICallbackListChargesRepository
	{
		private readonly object _gate = new object();
		private readonly List<CallbackListCharge> _rows = new List<CallbackListCharge>();
		private int _next;

		/// <summary>Throws instead of appending when it returns an exception.</summary>
		public Func<CallbackListCharge, Exception> AppendFault { get; set; }

		public List<CallbackListCharge> All
		{
			get
			{
				lock (_gate)
					return _rows.OrderBy(r => r.DepartmentId).ThenBy(r => r.Sequence).Select(FakeRows<CallbackListCharge>.Copy).ToList();
			}
		}

		/// <summary>Changes a stored row directly (tampering).</summary>
		public void Change(int id, Action<CallbackListCharge> change)
		{
			lock (_gate)
				change(_rows.Single(r => r.CallbackListChargeId == id));
		}

		private Task<List<CallbackListCharge>> Where(Func<CallbackListCharge, bool> predicate)
		{
			lock (_gate)
				return Task.FromResult(_rows.Where(predicate).OrderBy(r => r.Sequence).Select(FakeRows<CallbackListCharge>.Copy).ToList());
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		public Task<CallbackListCharge> AppendAsync(CallbackListCharge row, CancellationToken cancellationToken = default) => Append(row, null);

		/// <summary>Runs just before a conditional append decides (a write racing it lands here).</summary>
		public Action<CallbackListCharge> BeforeConditionalAppend { get; set; }

		public Task<CallbackListCharge> AppendAfterAsync(CallbackListCharge row, long expectedListTailSequence, CancellationToken cancellationToken = default)
		{
			BeforeConditionalAppend?.Invoke(row);
			return Append(row, expectedListTailSequence);
		}

		public async Task<List<CallbackListCharge>> GetCorrectionsForAsync(int departmentId, IReadOnlyCollection<int> callbackListChargeIds,
			CancellationToken cancellationToken = default)
		{
			var ids = new HashSet<int>(callbackListChargeIds ?? Array.Empty<int>());
			return await Where(r => r.DepartmentId == departmentId && r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue &&
			                        ids.Contains(r.CorrectsChargeId.Value));
		}

		private Task<CallbackListCharge> Append(CallbackListCharge row, long? expectedListTail)
		{
			if (row == null)
				throw new ArgumentNullException(nameof(row));
			if (row.DepartmentId <= 0 || row.CallbackListId <= 0)
				throw new ArgumentException("A ledger row needs a department and a list.");
			lock (_gate)
			{
				var fault = AppendFault?.Invoke(row);
				if (fault != null)
					throw fault;
				if (expectedListTail.HasValue &&
				    _rows.Where(r => r.DepartmentId == row.DepartmentId && r.CallbackListId == row.CallbackListId).Select(r => r.Sequence).DefaultIfEmpty(0L).Max() !=
				    expectedListTail.Value)
					return Task.FromResult<CallbackListCharge>(null);
				if (row.OccurredUtc == default)
					row.OccurredUtc = DateTime.UtcNow;
				var tail = _rows.Where(r => r.DepartmentId == row.DepartmentId).OrderByDescending(r => r.Sequence).FirstOrDefault();
				CallbackChargeChain.Link(row, tail);
				row.CallbackListChargeId = ++_next;
				_rows.Add(FakeRows<CallbackListCharge>.Copy(row));
				return Task.FromResult(row);
			}
		}

		public Task<List<CallbackListCharge>> GetForListAsync(int departmentId, int callbackListId, CancellationToken cancellationToken = default) =>
			Where(r => r.DepartmentId == departmentId && r.CallbackListId == callbackListId);

		public async Task<List<CallbackListCharge>> GetPageForListAsync(int departmentId, int callbackListId, string userId, int skip, int take) =>
			(await Where(r => r.DepartmentId == departmentId && r.CallbackListId == callbackListId && (string.IsNullOrWhiteSpace(userId) || Same(r.UserId, userId))))
			.OrderByDescending(r => r.Sequence).Skip(Math.Max(0, skip)).Take(Math.Max(1, take)).ToList();

		public async Task<List<CallbackListCharge>> GetForUserAsync(int departmentId, string userId, int take) =>
			(await Where(r => r.DepartmentId == departmentId && Same(r.UserId, userId))).OrderByDescending(r => r.Sequence).Take(Math.Max(1, take)).ToList();

		public Task<List<CallbackListCharge>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			Where(r => r.DepartmentId == departmentId && r.StaffingVacancyId == staffingVacancyId);

		public Task<List<CallbackListCharge>> GetForCampaignAsync(int departmentId, int vacancyCampaignId) =>
			Where(r => r.DepartmentId == departmentId && r.VacancyCampaignId == vacancyCampaignId);

		public Task<List<CallbackListCharge>> GetOccurredBetweenAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default) =>
			Where(r => r.DepartmentId == departmentId && r.OccurredUtc >= fromUtc && r.OccurredUtc < toUtc);

		public async Task<CallbackListCharge> GetByIdForDepartmentAsync(int departmentId, int callbackListChargeId) =>
			(await Where(r => r.DepartmentId == departmentId && r.CallbackListChargeId == callbackListChargeId)).FirstOrDefault();

		public async Task<List<CallbackListCharge>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default) =>
			(await Where(r => r.DepartmentId == departmentId && r.Sequence > afterSequence)).Take(take).ToList();

		public async Task<CallbackListCharge> GetTailAsync(int departmentId) => (await Where(r => r.DepartmentId == departmentId)).LastOrDefault();

		public async Task<CallbackListCharge> GetAtSequenceAsync(int departmentId, long sequence) =>
			(await Where(r => r.DepartmentId == departmentId && r.Sequence == sequence)).FirstOrDefault();

		public async Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default) =>
			(await Where(_ => true)).Select(r => r.DepartmentId).Distinct().OrderBy(d => d).ToList();
	}

	internal sealed class FakeCallbackCheckpoints : ICallbackChargeChainCheckpointsRepository
	{
		public Dictionary<int, CallbackChargeChainCheckpoint> Rows { get; } = new Dictionary<int, CallbackChargeChainCheckpoint>();

		/// <summary>A read fault for a department (null: none).</summary>
		public Func<int, Exception> GetFault { get; set; }

		public Task<CallbackChargeChainCheckpoint> GetAsync(int departmentId)
		{
			var fault = GetFault?.Invoke(departmentId);
			if (fault != null)
				throw fault;
			return Task.FromResult(Rows.TryGetValue(departmentId, out var row) ? FakeRows<CallbackChargeChainCheckpoint>.Copy(row) : null);
		}

		public Task UpsertAsync(CallbackChargeChainCheckpoint checkpoint, CancellationToken cancellationToken = default)
		{
			Rows[checkpoint.DepartmentId] = FakeRows<CallbackChargeChainCheckpoint>.Copy(checkpoint);
			return Task.CompletedTask;
		}

		/// <summary>Runs just before a conditional write decides (another verify committing first lands here).</summary>
		public Action<CallbackChargeChainCheckpoint> BeforeConditionalWrite { get; set; }

		public Task<bool> TryUpsertAsync(CallbackChargeChainCheckpoint checkpoint, CallbackChargeChainCheckpoint expected, CancellationToken cancellationToken = default)
		{
			BeforeConditionalWrite?.Invoke(checkpoint);
			lock (Rows)
			{
				Rows.TryGetValue(checkpoint.DepartmentId, out var stored);
				var same = expected == null ? stored == null
					: stored != null && stored.Sequence == expected.Sequence && stored.Hash == expected.Hash && stored.IsBroken == expected.IsBroken;
				if (!same)
					return Task.FromResult(false);
				Rows[checkpoint.DepartmentId] = FakeRows<CallbackChargeChainCheckpoint>.Copy(checkpoint);
				return Task.FromResult(true);
			}
		}

		public Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default)
		{
			lock (Rows)
				return Task.FromResult(Rows.Keys.OrderBy(d => d).ToList());
		}
	}

	internal sealed class FakeCallbackSnapshots : ICallbackListSnapshotsRepository
	{
		private readonly object _gate = new object();
		private readonly List<CallbackListSnapshot> _rows = new List<CallbackListSnapshot>();
		private int _next;

		public List<CallbackListSnapshot> All
		{
			get
			{
				lock (_gate)
					return _rows.Select(FakeRows<CallbackListSnapshot>.Copy).ToList();
			}
		}

		public void Change(int id, Action<CallbackListSnapshot> change)
		{
			lock (_gate)
				change(_rows.Single(r => r.CallbackListSnapshotId == id));
		}

		private Task<List<CallbackListSnapshot>> Where(Func<CallbackListSnapshot, bool> predicate)
		{
			lock (_gate)
				return Task.FromResult(_rows.Where(predicate).OrderBy(r => r.CallbackListSnapshotId).Select(FakeRows<CallbackListSnapshot>.Copy).ToList());
		}

		public Task<CallbackListSnapshot> AddAsync(CallbackListSnapshot snapshot, CancellationToken cancellationToken = default)
		{
			lock (_gate)
			{
				snapshot.CallbackListSnapshotId = ++_next;
				_rows.Add(FakeRows<CallbackListSnapshot>.Copy(snapshot));
				return Task.FromResult(snapshot);
			}
		}

		public async Task<CallbackListSnapshot> GetByIdForDepartmentAsync(int departmentId, int callbackListSnapshotId) =>
			(await Where(s => s.DepartmentId == departmentId && s.CallbackListSnapshotId == callbackListSnapshotId)).FirstOrDefault();

		public Task<List<CallbackListSnapshot>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			Where(s => s.DepartmentId == departmentId && s.StaffingVacancyId == staffingVacancyId);

		public async Task<List<CallbackListSnapshot>> GetForListAsync(int departmentId, int callbackListId, int take) =>
			(await Where(s => s.DepartmentId == departmentId && s.CallbackListId == callbackListId)).OrderByDescending(s => s.CallbackListSnapshotId)
			.Take(Math.Max(1, take)).ToList();
	}
}
