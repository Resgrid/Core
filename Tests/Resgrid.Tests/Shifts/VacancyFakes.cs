using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// In-memory SM5 repositories for the vacancy service tests. Every conditional write (fill, transitions, wave claim, end, sent claim,
	/// unfilled stamp) is decided under one lock, exactly as the SQL WHERE clause decides it, so parallel callers see one winner. Rows are
	/// copied in and out, so the service never changes the store by mutating what it read.
	/// </summary>
	internal class FakeRows<T> : IRepository<T> where T : class, IEntity
	{
		private static readonly MethodInfo Clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);

		protected readonly object Gate = new object();
		protected readonly List<T> Rows = new List<T>();
		private readonly Func<T, int> _id;
		private readonly Action<T, int> _setId;
		private int _next;

		public FakeRows(Func<T, int> id, Action<T, int> setId)
		{
			_id = id;
			_setId = setId;
		}

		/// <summary>Throws instead of inserting when it returns an exception (unique index stand-ins).</summary>
		public Func<T, Exception> InsertFault { get; set; }

		/// <summary>Throws instead of a query read (First / Where) when it returns an exception (a failing read).</summary>
		public Func<Exception> ReadFault { get; set; }

		public static T Copy(T row) => row == null ? null : (T)Clone.Invoke(row, null);

		public List<T> All
		{
			get
			{
				lock (Gate)
					return Rows.Select(Copy).ToList();
			}
		}

		public T Get(int id)
		{
			lock (Gate)
				return Copy(Rows.FirstOrDefault(r => _id(r) == id));
		}

		/// <summary>Changes the stored row directly (a test arranging state).</summary>
		public void Change(int id, Action<T> change)
		{
			lock (Gate)
				change(Rows.First(r => _id(r) == id));
		}

		protected Task<List<T>> Where(Func<T, bool> predicate)
		{
			var fault = ReadFault?.Invoke();
			if (fault != null)
				throw fault;
			lock (Gate)
				return Task.FromResult(Rows.Where(predicate).Select(Copy).ToList());
		}

		protected Task<T> First(Func<T, bool> predicate)
		{
			var fault = ReadFault?.Invoke();
			if (fault != null)
				throw fault;
			lock (Gate)
				return Task.FromResult(Copy(Rows.FirstOrDefault(predicate)));
		}

		protected Task<bool> Conditional(int id, Func<T, bool> when, Action<T> apply)
		{
			lock (Gate)
			{
				var row = Rows.FirstOrDefault(r => _id(r) == id);
				if (row == null || !when(row))
					return Task.FromResult(false);
				apply(row);
				return Task.FromResult(true);
			}
		}

		public Task<IEnumerable<T>> GetAllAsync() => Task.FromResult<IEnumerable<T>>(All);

		public Task<T> GetByIdAsync(object id) => Task.FromResult(Get(Convert.ToInt32(id)));

		public Task<IEnumerable<T>> GetAllByDepartmentIdAsync(int departmentId) => throw new NotSupportedException("The generic department query is a trap.");

		public virtual Task<T> InsertAsync(T entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			lock (Gate)
			{
				var fault = InsertFault?.Invoke(entity);
				if (fault != null)
					throw fault;
				_setId(entity, ++_next);
				Rows.Add(Copy(entity));
				return Task.FromResult(entity);
			}
		}

		public virtual Task<T> UpdateAsync(T entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			lock (Gate)
			{
				var index = Rows.FindIndex(r => _id(r) == _id(entity));
				if (index < 0)
					throw new InvalidOperationException("No such row.");
				Rows[index] = Copy(entity);
				return Task.FromResult(entity);
			}
		}

		public virtual Task<bool> DeleteAsync(T entity, CancellationToken cancellationToken)
		{
			lock (Gate)
				return Task.FromResult(Rows.RemoveAll(r => _id(r) == _id(entity)) > 0);
		}

		public Task<T> SaveOrUpdateAsync(T entity, CancellationToken cancellationToken, bool firstLevelOnly = false) =>
			_id(entity) > 0 ? UpdateAsync(entity, cancellationToken, firstLevelOnly) : InsertAsync(entity, cancellationToken, firstLevelOnly);

		public Task<IEnumerable<T>> GetAllByUserIdAsync(string userId) => throw new NotSupportedException();

		public Task<bool> DeleteMultipleAsync(T entity, string parentKeyName, object parentKeyId, List<object> ids, CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}

	internal sealed class FakeVacancies : FakeRows<StaffingVacancy>, IStaffingVacanciesRepository
	{
		public FakeVacancies() : base(v => v.StaffingVacancyId, (v, id) => v.StaffingVacancyId = id)
		{
			// UX_StaffingVacancies_Dept_Dedupe (filtered on a key).
			InsertFault = v => v.DedupeKey != null && Rows.Any(r => r.DepartmentId == v.DepartmentId && r.DedupeKey == v.DedupeKey)
				? new InvalidOperationException("Cannot insert duplicate key row in object 'StaffingVacancies' with unique index 'UX_StaffingVacancies_Dept_Dedupe'.")
				: null;
		}

		/// <summary>Runs inside TryFillAsync before the conditional (a barrier makes two accepts arrive together).</summary>
		public Action BeforeFill { get; set; }

		public Task<StaffingVacancy> GetByIdForDepartmentAsync(int departmentId, int staffingVacancyId) =>
			First(v => v.DepartmentId == departmentId && v.StaffingVacancyId == staffingVacancyId);

		public Task<List<StaffingVacancy>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc, bool openOnly) =>
			Where(v => v.DepartmentId == departmentId && v.StartsOnUtc < toUtc && v.EndsOnUtc > fromUtc && (!openOnly || v.IsOpen));

		public Task<List<StaffingVacancy>> GetForShiftDaysAsync(int departmentId, IEnumerable<int> shiftDayIds)
		{
			var ids = new HashSet<int>(shiftDayIds ?? Enumerable.Empty<int>());
			return Where(v => v.DepartmentId == departmentId && v.ShiftDayId.HasValue && ids.Contains(v.ShiftDayId.Value));
		}

		public Task<StaffingVacancy> GetByDedupeKeyAsync(int departmentId, string dedupeKey) =>
			First(v => v.DepartmentId == departmentId && v.DedupeKey == dedupeKey);

		public Task<List<StaffingVacancy>> GetOpenStartingBeforeAsync(DateTime beforeUtc, CancellationToken cancellationToken = default) =>
			Where(v => v.IsOpen && v.StartsOnUtc < beforeUtc);

		public Task<bool> TryFillAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			BeforeFill?.Invoke();
			return Conditional(staffingVacancyId, v => v.DepartmentId == departmentId && v.IsOpen, v =>
			{
				v.Status = (int)VacancyStatuses.Filled;
				v.FilledByUserId = userId;
				v.FilledVia = filledVia;
				v.FilledOn = filledOnUtc;
				v.UpdatedOn = filledOnUtc;
				v.UpdatedByUserId = actorUserId;
			});
		}

		public Task<bool> TryTransitionAsync(int departmentId, int staffingVacancyId, int fromStatus, int toStatus, int? vacancyCampaignId, int? reasonCode,
			string actorUserId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			Conditional(staffingVacancyId, v => v.DepartmentId == departmentId && v.Status == fromStatus, v =>
			{
				v.Status = toStatus;
				if (vacancyCampaignId.HasValue)
					v.VacancyCampaignId = vacancyCampaignId;
				if (reasonCode.HasValue)
					v.ReasonCode = reasonCode;
				v.UpdatedOn = nowUtc;
				v.UpdatedByUserId = actorUserId;
			});

		public Task<List<StaffingVacancy>> GetBySourceAsync(int departmentId, int source, string sourceId) =>
			Where(v => v.DepartmentId == departmentId && v.Source == source && v.SourceId == sourceId);

		public Task<List<StaffingVacancy>> GetOpenBySourceAsync(int departmentId, int source) =>
			Where(v => v.DepartmentId == departmentId && v.Source == source && v.IsOpen);

		public Task<bool> TryMarkUnfilledNotifiedAsync(int departmentId, int staffingVacancyId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			Conditional(staffingVacancyId, v => v.DepartmentId == departmentId && !v.UnfilledNotifiedOn.HasValue, v => v.UnfilledNotifiedOn = nowUtc);

		// ---- PR #602 review (B1) ----

		/// <summary>The campaign and offer stores TryFillForCampaignAsync reads in its EXISTS clauses (null: those clauses are not checked).</summary>
		public FakeCampaigns Campaigns { get; set; }

		public FakeOffers Offers { get; set; }

		public Task<bool> TryFillForCampaignAsync(int departmentId, int staffingVacancyId, int vacancyCampaignId, int vacancyOfferId, string userId, int filledVia,
			DateTime filledOnUtc, string actorUserId, CancellationToken cancellationToken = default)
		{
			BeforeFill?.Invoke();
			return Conditional(staffingVacancyId, v =>
			{
				if (v.DepartmentId != departmentId || v.Status != (int)VacancyStatuses.Offering || v.VacancyCampaignId != vacancyCampaignId)
					return false;
				var campaign = Campaigns?.Get(vacancyCampaignId);
				if (Campaigns != null && (campaign == null || campaign.DepartmentId != departmentId || campaign.StaffingVacancyId != staffingVacancyId || !campaign.IsRunning))
					return false;
				var offer = Offers?.Get(vacancyOfferId);
				return Offers == null || (offer != null && offer.DepartmentId == departmentId && offer.VacancyCampaignId == vacancyCampaignId &&
				                          offer.Status == (int)VacancyOfferStatuses.Bid);
			}, v => Fill(v, userId, filledVia, filledOnUtc, actorUserId));
		}

		public Task<bool> TryFillHoldoverAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			BeforeFill?.Invoke();
			return Conditional(staffingVacancyId, v => v.DepartmentId == departmentId && v.Status == (int)VacancyStatuses.Expired && v.EndsOnUtc > filledOnUtc,
				v => Fill(v, userId, filledVia, filledOnUtc, actorUserId));
		}

		private static void Fill(StaffingVacancy v, string userId, int filledVia, DateTime filledOnUtc, string actorUserId)
		{
			v.Status = (int)VacancyStatuses.Filled;
			v.FilledByUserId = userId;
			v.FilledVia = filledVia;
			v.FilledOn = filledOnUtc;
			v.UpdatedOn = filledOnUtc;
			v.UpdatedByUserId = actorUserId;
		}
	}

	internal sealed class FakeCampaigns : FakeRows<VacancyCampaign>, IVacancyCampaignsRepository
	{
		public FakeCampaigns() : base(c => c.VacancyCampaignId, (c, id) => c.VacancyCampaignId = id)
		{
		}

		/// <summary>Throws from GetByIdForDepartmentAsync when it returns an exception (a read that fails).</summary>
		public Func<int, Exception> ReadFault { get; set; }

		public Task<VacancyCampaign> GetByIdForDepartmentAsync(int departmentId, int vacancyCampaignId)
		{
			var fault = ReadFault?.Invoke(vacancyCampaignId);
			if (fault != null)
				throw fault;
			return First(c => c.DepartmentId == departmentId && c.VacancyCampaignId == vacancyCampaignId);
		}

		public Task<List<VacancyCampaign>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			Where(c => c.DepartmentId == departmentId && c.StaffingVacancyId == staffingVacancyId);

		public Task<List<VacancyCampaign>> GetForBatchAsync(int departmentId, string batchKey) =>
			Where(c => c.DepartmentId == departmentId && batchKey != null && c.BatchKey == batchKey);

		public Task<List<VacancyCampaign>> GetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
			Where(c => c.IsRunning && c.NextWaveOnUtc.HasValue && c.NextWaveOnUtc.Value <= nowUtc);

		public Task<List<VacancyCampaign>> GetRunningAsync(CancellationToken cancellationToken = default) => Where(c => c.IsRunning);

		public Task<bool> TryEndAsync(int departmentId, int vacancyCampaignId, int toStatus, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyCampaignId, c => c.DepartmentId == departmentId && c.IsRunning, c =>
			{
				c.Status = toStatus;
				c.EndedOn = nowUtc;
				c.EndedByUserId = actorUserId;
				c.ReasonCode = reasonCode;
				c.NextWaveOnUtc = null;
			});

		public Task<bool> TryClaimWaveAsync(int departmentId, int vacancyCampaignId, int fromWave, int toWave, DateTime? nextWaveOnUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyCampaignId, c => c.DepartmentId == departmentId && c.IsRunning && c.CurrentWave == fromWave, c =>
			{
				c.CurrentWave = toWave;
				c.NextWaveOnUtc = nextWaveOnUtc;
			});

		public Task AddCountsAsync(int departmentId, int vacancyCampaignId, int pushes, int sms, int voice, int emails, CancellationToken cancellationToken = default) =>
			Conditional(vacancyCampaignId, c => c.DepartmentId == departmentId, c =>
			{
				c.PushesSent += pushes;
				c.SmsSent += sms;
				c.VoiceCalls += voice;
				c.EmailsSent += emails;
			});

		public Task<(int Sms, int Voice)> GetUsageSinceAsync(int departmentId, DateTime sinceUtc)
		{
			lock (Gate)
			{
				var rows = Rows.Where(c => c.DepartmentId == departmentId && c.StartedOn >= sinceUtc).ToList();
				return Task.FromResult((rows.Sum(c => c.SmsSent), rows.Sum(c => c.VoiceCalls)));
			}
		}

		// ---- PR #602 review (B1) ----

		public Task<bool> TryActivateAsync(int departmentId, int vacancyCampaignId, int? callbackListSnapshotId, DateTime nextWaveOnUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyCampaignId, c => c.DepartmentId == departmentId && c.Status == (int)VacancyCampaignStatuses.Starting, c =>
			{
				c.Status = (int)VacancyCampaignStatuses.Running;
				c.CallbackListSnapshotId = callbackListSnapshotId;
				c.NextWaveOnUtc = nextWaveOnUtc;
			});

		public Task<bool> TryAbandonStartAsync(int departmentId, int vacancyCampaignId, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyCampaignId, c => c.DepartmentId == departmentId && c.Status == (int)VacancyCampaignStatuses.Starting, c =>
			{
				c.Status = (int)VacancyCampaignStatuses.Stopped;
				c.EndedOn = nowUtc;
				c.EndedByUserId = actorUserId;
				c.ReasonCode = reasonCode;
				c.NextWaveOnUtc = null;
			});

		public Task<List<VacancyCampaign>> GetStartingBeforeAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) =>
			Where(c => c.Status == (int)VacancyCampaignStatuses.Starting && c.StartedOn < startedBeforeUtc);
	}

	internal sealed class FakeOffers : FakeRows<VacancyOffer>, IVacancyOffersRepository
	{
		public FakeOffers() : base(o => o.VacancyOfferId, (o, id) => o.VacancyOfferId = id)
		{
		}

		public Task<List<VacancyOffer>> GetForCampaignAsync(int departmentId, int vacancyCampaignId) =>
			Where(o => o.DepartmentId == departmentId && o.VacancyCampaignId == vacancyCampaignId);

		public Task<List<VacancyOffer>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			Where(o => o.DepartmentId == departmentId && o.StaffingVacancyId == staffingVacancyId);

		public Task<VacancyOffer> GetByTokenAsync(string token) => First(o => o.Token == token);

		public Task<List<VacancyOffer>> GetOpenForUserAsync(int departmentId, string userId, DateTime nowUtc) =>
			Where(o => o.DepartmentId == departmentId && string.Equals(o.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
			           o.Status == (int)VacancyOfferStatuses.Sent && (!o.ExpiresOn.HasValue || o.ExpiresOn.Value > nowUtc));

		public Task<List<VacancyOffer>> GetBidsForUserAsync(int departmentId, string userId) =>
			Where(o => o.DepartmentId == departmentId && string.Equals(o.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
			           o.Status == (int)VacancyOfferStatuses.Bid);

		public Task<List<VacancyOffer>> GetSentExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
			Where(o => o.Status == (int)VacancyOfferStatuses.Sent && o.ExpiresOn.HasValue && o.ExpiresOn.Value <= nowUtc);

		public Task<bool> TryMarkSentAsync(int departmentId, int vacancyOfferId, int channelsSent, DateTime sentOnUtc, DateTime expiresOnUtc,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyOfferId, o => o.DepartmentId == departmentId && o.Status == (int)VacancyOfferStatuses.Queued, o =>
			{
				o.Status = (int)VacancyOfferStatuses.Sent;
				o.ChannelsSent = channelsSent;
				o.SentOn = sentOnUtc;
				o.ExpiresOn = expiresOnUtc;
			});

		public Task<bool> TryTransitionAsync(int departmentId, int vacancyOfferId, int fromStatus, int toStatus, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default) =>
			Conditional(vacancyOfferId, o => o.DepartmentId == departmentId && o.Status == fromStatus, o =>
			{
				o.Status = toStatus;
				if (toStatus == (int)VacancyOfferStatuses.Accepted || toStatus == (int)VacancyOfferStatuses.Declined || toStatus == (int)VacancyOfferStatuses.TooLate)
				{
					// As the repository: an awarded or refused bid keeps the time and channel the member bid with.
					var fromBid = fromStatus == (int)VacancyOfferStatuses.Bid;
					o.RespondedOn = fromBid && o.RespondedOn.HasValue ? o.RespondedOn : nowUtc;
					o.ResponseChannel = fromBid && o.ResponseChannel.HasValue ? o.ResponseChannel : responseChannel;
				}
			});

		public Task<int> WithdrawOpenAsync(int departmentId, int vacancyCampaignId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			lock (Gate)
			{
				var open = Rows.Where(o => o.DepartmentId == departmentId && o.VacancyCampaignId == vacancyCampaignId &&
				                           (o.Status == (int)VacancyOfferStatuses.Queued || o.Status == (int)VacancyOfferStatuses.Sent)).ToList();
				foreach (var offer in open)
					offer.Status = (int)VacancyOfferStatuses.Withdrawn;
				return Task.FromResult(open.Count);
			}
		}

		public Task<bool> SetChannelsSentAsync(int departmentId, int vacancyOfferId, int channelsSent, CancellationToken cancellationToken = default) =>
			Conditional(vacancyOfferId, o => o.DepartmentId == departmentId, o => o.ChannelsSent = channelsSent);

		public Task<List<VacancyOffer>> GetSentSinceAsync(int departmentId, DateTime sinceUtc) =>
			Where(o => o.DepartmentId == departmentId && o.SentOn.HasValue && o.SentOn.Value >= sinceUtc);

		// ---- PR #602 review (B1) ----

		/// <summary>
		/// The campaign store GetForBatchUserAsync joins to (the batch key lives on the campaign) and TryBidAsync checks (running, bidding open);
		/// unset, TryBidAsync checks only the offer's own status and expiry.
		/// </summary>
		public FakeCampaigns Campaigns { get; set; }

		public Task<List<VacancyOffer>> GetForBatchUserAsync(int departmentId, string batchKey, string userId, CancellationToken cancellationToken = default)
		{
			if (Campaigns == null)
				throw new InvalidOperationException("Link FakeOffers.Campaigns before reading a batch.");
			if (string.IsNullOrWhiteSpace(batchKey) || string.IsNullOrWhiteSpace(userId))
				return Task.FromResult(new List<VacancyOffer>());
			var campaigns = new HashSet<int>(Campaigns.All.Where(c => c.DepartmentId == departmentId && c.BatchKey == batchKey).Select(c => c.VacancyCampaignId));
			lock (Gate)
				return Task.FromResult(Rows.Where(o => o.DepartmentId == departmentId && campaigns.Contains(o.VacancyCampaignId) &&
				                                       string.Equals(o.UserId, userId, StringComparison.OrdinalIgnoreCase))
					.OrderBy(o => o.VacancyOfferId).Select(Copy).ToList());
		}

		public Task<bool> TryClaimBatchRefusalAsync(int departmentId, int vacancyOfferId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			Conditional(vacancyOfferId, o => o.DepartmentId == departmentId && !o.RefusalChargedOn.HasValue, o => o.RefusalChargedOn = nowUtc);
		// ---- PR #602 review (fork BC2) ----

		/// <summary>Batch seat claims by offer id (the repository keeps them in a column with a unique index; the entity has no property).</summary>
		public Dictionary<int, string> Claims { get; } = new Dictionary<int, string>();

		public int TryBidCalls { get; private set; }

		/// <summary>Runs inside TryBidAsync before the conditional (something that happens while a bid is in flight).</summary>
		public Action BeforeBid { get; set; }

		public Task<bool> TryBidAsync(int departmentId, int vacancyOfferId, int vacancyCampaignId, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default)
		{
			TryBidCalls++;
			BeforeBid?.Invoke();
			var campaign = Campaigns?.Get(vacancyCampaignId);
			if (Campaigns != null && (campaign == null || campaign.DepartmentId != departmentId || campaign.Status != (int)VacancyCampaignStatuses.Running ||
			                          (campaign.PostingClosesOnUtc.HasValue && campaign.PostingClosesOnUtc.Value <= nowUtc)))
				return Task.FromResult(false);
			return Conditional(vacancyOfferId, o => o.DepartmentId == departmentId && o.VacancyCampaignId == vacancyCampaignId &&
			                                        o.Status == (int)VacancyOfferStatuses.Sent && (!o.ExpiresOn.HasValue || o.ExpiresOn.Value > nowUtc), o =>
			{
				o.Status = (int)VacancyOfferStatuses.Bid;
				o.RespondedOn = nowUtc;
				o.ResponseChannel = responseChannel;
			});
		}

		public Task<bool> TryClaimBatchSeatAsync(int departmentId, int vacancyOfferId, string claimKey, CancellationToken cancellationToken = default)
		{
			lock (Gate)
			{
				var offer = Rows.FirstOrDefault(o => o.VacancyOfferId == vacancyOfferId && o.DepartmentId == departmentId);
				if (offer == null || string.IsNullOrWhiteSpace(claimKey))
					return Task.FromResult(false);
				if (Claims.TryGetValue(vacancyOfferId, out var own))
					return Task.FromResult(own == claimKey);
				if (Claims.Any(c => c.Value == claimKey && Rows.Any(o => o.VacancyOfferId == c.Key && o.DepartmentId == departmentId)))
					return Task.FromResult(false);
				Claims[vacancyOfferId] = claimKey;
				return Task.FromResult(true);
			}
		}

		public Task<bool> ReleaseBatchSeatAsync(int departmentId, int vacancyOfferId, CancellationToken cancellationToken = default)
		{
			lock (Gate)
				return Task.FromResult(Rows.Any(o => o.VacancyOfferId == vacancyOfferId && o.DepartmentId == departmentId) && Claims.Remove(vacancyOfferId));
		}
	}

	/// <summary>The offer log: linked on append under the lock (the department's tail, then the row), as the repository does.</summary>
	internal sealed class FakeOfferLog : IVacancyOfferEventsRepository
	{
		private readonly object _gate = new object();
		private int _next;

		public List<VacancyOfferEvent> Rows { get; } = new List<VacancyOfferEvent>();

		public List<VacancyOfferEvent> Snapshot()
		{
			lock (_gate)
				return Rows.Select(FakeRows<VacancyOfferEvent>.Copy).ToList();
		}

		public Task<VacancyOfferEvent> AppendAsync(VacancyOfferEvent row, CancellationToken cancellationToken = default)
		{
			lock (_gate)
			{
				var tail = Rows.Where(r => r.DepartmentId == row.DepartmentId).OrderByDescending(r => r.Sequence).FirstOrDefault();
				VacancyOfferChain.Link(row, tail);
				row.VacancyOfferEventId = ++_next;
				Rows.Add(FakeRows<VacancyOfferEvent>.Copy(row));
				return Task.FromResult(row);
			}
		}

		public Task<List<VacancyOfferEvent>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default)
		{
			lock (_gate)
				return Task.FromResult(Rows.Where(r => r.DepartmentId == departmentId && r.Sequence > afterSequence).OrderBy(r => r.Sequence).Take(take)
					.Select(FakeRows<VacancyOfferEvent>.Copy).ToList());
		}

		public Task<List<VacancyOfferEvent>> GetForVacancyAsync(int departmentId, int staffingVacancyId)
		{
			lock (_gate)
				return Task.FromResult(Rows.Where(r => r.DepartmentId == departmentId && r.StaffingVacancyId == staffingVacancyId).OrderBy(r => r.Sequence)
					.Select(FakeRows<VacancyOfferEvent>.Copy).ToList());
		}

		public Task<VacancyOfferEvent> GetTailAsync(int departmentId)
		{
			lock (_gate)
				return Task.FromResult(FakeRows<VacancyOfferEvent>.Copy(Rows.Where(r => r.DepartmentId == departmentId).OrderByDescending(r => r.Sequence).FirstOrDefault()));
		}

		public Task<VacancyOfferEvent> GetAtSequenceAsync(int departmentId, long sequence)
		{
			lock (_gate)
				return Task.FromResult(FakeRows<VacancyOfferEvent>.Copy(Rows.FirstOrDefault(r => r.DepartmentId == departmentId && r.Sequence == sequence)));
		}

		public Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default)
		{
			lock (_gate)
				return Task.FromResult(Rows.Select(r => r.DepartmentId).Distinct().ToList());
		}
	}

	internal sealed class FakeCheckpoints : IVacancyOfferChainCheckpointsRepository
	{
		public Dictionary<int, VacancyOfferChainCheckpoint> Rows { get; } = new Dictionary<int, VacancyOfferChainCheckpoint>();

		public Task<VacancyOfferChainCheckpoint> GetAsync(int departmentId) =>
			Task.FromResult(Rows.TryGetValue(departmentId, out var row) ? FakeRows<VacancyOfferChainCheckpoint>.Copy(row) : null);

		public Task UpsertAsync(VacancyOfferChainCheckpoint checkpoint, CancellationToken cancellationToken = default)
		{
			Rows[checkpoint.DepartmentId] = FakeRows<VacancyOfferChainCheckpoint>.Copy(checkpoint);
			return Task.CompletedTask;
		}
	}
}
