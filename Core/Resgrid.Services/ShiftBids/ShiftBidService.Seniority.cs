using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.ShiftBids;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>The seniority list (D11, SF-37): entered dates and list numbers, the department's tie-breaks and its ranks (rank order).</summary>
	public sealed partial class ShiftBidService
	{
		public const int MaxRankNameLength = 50;
		public const int MaxRankCodeLength = 10;
		public const int MaxListNumber = 100000;

		/// <summary>The rows one seniority read asks the Workforce Pro store for: the store refuses a page over 5,000.</summary>
		private const int SeniorityReadPage = 5000;

		/// <summary>The most pages one seniority read follows before it fails rather than loop on a store that never runs out.</summary>
		private const int SeniorityReadMaxPages = 1000;

		/// <summary>
		/// Every <typeparamref name="T"/> row of the department, read in successive pages the store accepts (its CreatedOn, Id order), so a
		/// department past one page is read whole instead of refused or cut short. A page that fails fails the read: the order is never built
		/// from part of the rows.
		/// </summary>
		private async Task<List<T>> SeniorityRowsAsync<T>(int departmentId) where T : WorkforceRow
		{
			var rows = new List<T>();
			for (var page = 0; page < SeniorityReadMaxPages; page++)
			{
				var read = await _rows.ListAsync<T>(departmentId, null, page * SeniorityReadPage, SeniorityReadPage) ?? new List<T>();
				rows.AddRange(read);
				if (read.Count < SeniorityReadPage)
					return rows;
			}
			throw new InvalidOperationException("The seniority read passed its page bound.");
		}

		/// <summary>After a membership write commits: the member's cached row and the department's member lists (the save cleared them before
		/// the commit, when a concurrent read could still cache the old row).</summary>
		private async Task InvalidateMembershipCachesAsync(int departmentId, IEnumerable<string> userIds)
		{
			foreach (var userId in userIds.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				_departments.InvalidateDepartmentMemberInCache(userId, departmentId);
			await _departments.InvalidateAllDepartmentsCache(departmentId);
		}

		/// <summary>Everything the seniority order is computed from, read once.</summary>
		private sealed class SeniorityData
		{
			public List<SeniorityKey> Keys { get; } = new List<SeniorityKey>();
			public IReadOnlyList<SeniorityTieBreaks> TieBreaks { get; set; }
			public WorkforceSeniorityPolicy Policy { get; set; }
			public bool DefaultFromEmployment { get; set; } = true;
			public bool BusinessOps { get; set; }
			public Dictionary<int, Rank> Ranks { get; set; } = new Dictionary<int, Rank>();
			public Dictionary<string, WorkforceMemberSeniority> Rows { get; set; } = new Dictionary<string, WorkforceMemberSeniority>(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, DepartmentMember> Members { get; set; } = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
		}

		public async Task<IReadOnlyList<SeniorityStanding>> GetSeniorityOrderAsync(int departmentId, IReadOnlyCollection<string> userIds, bool rankFirst = false,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0)
				return new List<SeniorityStanding>();
			var data = await LoadSeniorityAsync(departmentId, userIds);
			return Standings(data, SeniorityOrdering.Order(data.Keys, rankFirst, data.TieBreaks));
		}

		private static List<SeniorityStanding> Standings(SeniorityData data, IReadOnlyList<SeniorityKey> ordered)
		{
			var list = new List<SeniorityStanding>();
			var position = 0;
			foreach (var key in ordered)
			{
				list.Add(new SeniorityStanding
				{
					UserId = key.UserId, Position = ++position, SeniorityDate = key.SeniorityDate, DateSource = key.DateSource, RankId = key.RankId,
					RankName = key.RankId.HasValue && data.Ranks.TryGetValue(key.RankId.Value, out var rank) ? rank.Name : null, RankOrder = key.RankOrder,
					ListNumber = key.ListNumber, EmploymentStart = key.EmploymentStart
				});
			}
			return list;
		}

		/// <summary>
		/// The seniority keys of the department's active members (or of <paramref name="userIds"/>: ids that are not active members get a key with
		/// nothing but the id, so they sort after everyone with a date).
		/// </summary>
		private async Task<SeniorityData> LoadSeniorityAsync(int departmentId, IReadOnlyCollection<string> userIds = null)
		{
			var data = new SeniorityData();
			HashSet<string> wanted = userIds == null ? null : new HashSet<string>(userIds.Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);

			foreach (var m in await _departments.GetAllMembersForDepartmentAsync(departmentId) ?? new List<DepartmentMember>())
				if (m != null && !string.IsNullOrWhiteSpace(m.UserId) && DepartmentMemberStateHelper.IsActiveMember(m, departmentId) && !data.Members.ContainsKey(m.UserId))
					data.Members[m.UserId] = m;
			data.Names = await NamesAsync(departmentId);
			foreach (var r in await _ranks.GetAllByDepartmentIdAsync(departmentId) ?? Enumerable.Empty<Rank>())
				if (r != null && r.DepartmentId == departmentId)
					data.Ranks[r.RankId] = r;
			foreach (var row in await SeniorityRowsAsync<WorkforceMemberSeniority>(departmentId))
				if (row != null && !string.IsNullOrWhiteSpace(row.UserId))
					data.Rows[row.UserId] = row;
			data.Policy = (await _rows.ListAsync<WorkforceSeniorityPolicy>(departmentId, null, 0, 1) ?? new List<WorkforceSeniorityPolicy>()).FirstOrDefault();
			data.DefaultFromEmployment = data.Policy?.DefaultFromEmployment ?? true;
			data.TieBreaks = SeniorityOrdering.ParseTieBreaks(data.Policy?.TieBreaks);

			// D11: the Business Ops employment start when its workforce records are in use, then the Workforce Pro service start (SM7).
			var employmentStarts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
			try { data.BusinessOps = await _businessOps.Value.CanUseWorkforceAsync(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex, "Shift bids: Business Ops access could not be read; employment starts are not used."); }
			if (data.BusinessOps)
			{
				try
				{
					var workers = (await _workers.GetForDepartmentAsync(departmentId) ?? Enumerable.Empty<Resgrid.Model.Workforce.WorkforceWorker>())
						.Where(w => w != null && !string.IsNullOrWhiteSpace(w.UserId)).GroupBy(w => w.WorkforceWorkerId).ToDictionary(g => g.Key, g => g.First().UserId);
					foreach (var e in await _employment.GetForDepartmentAsync(departmentId) ?? Enumerable.Empty<Resgrid.Model.Workforce.WorkforceEmployment>())
					{
						if (e == null || e.WorkforceWorkerId == null || !workers.TryGetValue(e.WorkforceWorkerId, out var userId)) continue;
						if (!employmentStarts.TryGetValue(userId, out var start) || e.StartOn.Date < start) employmentStarts[userId] = e.StartOn.Date;
					}
				}
				catch (Exception ex) { Framework.Logging.LogException(ex, "Shift bids: Business Ops employment starts could not be read."); }
			}
			// Every pay member's stored service start, read in pages. A read that fails fails the order: placing bidders (or seeding a callback
			// list) as if those members had no service start would record the wrong order for good.
			var serviceStarts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
			foreach (var p in await SeniorityRowsAsync<WorkforcePayMember>(departmentId))
				if (p != null && !string.IsNullOrWhiteSpace(p.UserId) && p.ServiceStartDate.HasValue)
					serviceStarts[p.UserId] = p.ServiceStartDate.Value.Date;

			IEnumerable<string> ids = wanted ?? (IEnumerable<string>)data.Members.Keys;
			foreach (var userId in ids.Distinct(StringComparer.OrdinalIgnoreCase))
			{
				if (!data.Members.TryGetValue(userId, out var member))
				{
					data.Keys.Add(new SeniorityKey { UserId = userId });
					continue;
				}
				data.Rows.TryGetValue(userId, out var row);
				DateTime? employment = employmentStarts.TryGetValue(userId, out var es) ? es : (DateTime?)null;
				DateTime? service = serviceStarts.TryGetValue(userId, out var ss) ? ss : (DateTime?)null;
				var (date, source) = SeniorityOrdering.Effective(row?.SeniorityDate, data.DefaultFromEmployment, employment, service);
				var rankId = member.RankId.HasValue && data.Ranks.ContainsKey(member.RankId.Value) ? member.RankId : null;
				var name = NameOf(data.Names, userId) ?? string.Empty;
				var space = name.LastIndexOf(' ');
				data.Keys.Add(new SeniorityKey
				{
					UserId = userId, SeniorityDate = date, DateSource = source, RankId = rankId, RankOrder = rankId.HasValue ? data.Ranks[rankId.Value].SortWeight : (int?)null,
					ListNumber = row?.ListNumber, EmploymentStart = employment ?? service,
					FirstName = space > 0 ? name.Substring(0, space) : name, LastName = space > 0 ? name.Substring(space + 1) : null
				});
			}
			return data;
		}

		public async Task<SeniorityListView> GetSeniorityListAsync(ShiftBidActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManageRead(ctx);
			var data = await LoadSeniorityAsync(ctx.DepartmentId);
			var view = new SeniorityListView
			{
				Access = AccessView(ctx), DefaultFromEmployment = data.DefaultFromEmployment, TieBreaks = data.TieBreaks.ToList(), BusinessOpsEmployment = data.BusinessOps
			};
			foreach (var rank in data.Ranks.Values.OrderBy(r => r.SortWeight).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
				view.Ranks.Add(new SeniorityRankView
				{
					RankId = rank.RankId, Name = rank.Name, Code = rank.Code, SortOrder = rank.SortWeight,
					Members = data.Members.Values.Count(m => m.RankId == rank.RankId)
				});
			foreach (var standing in Standings(data, SeniorityOrdering.Order(data.Keys, false, data.TieBreaks)))
			{
				data.Rows.TryGetValue(standing.UserId, out var row);
				view.Members.Add(new SeniorityMemberView
				{
					Standing = standing, Name = NameOf(data.Names, standing.UserId) ?? standing.UserId, EnteredDate = row?.SeniorityDate, Revision = row?.Revision ?? 0
				});
			}
			return view;
		}

		public async Task<SeniorityMemberView> SaveSeniorityAsync(ShiftBidActor actor, SeniorityEditInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			if (input == null || string.IsNullOrWhiteSpace(input.UserId)) throw Fail(400, ShiftBidCodes.InvalidInput);
			if (input.ListNumber.HasValue && (input.ListNumber.Value < 1 || input.ListNumber.Value > MaxListNumber)) throw Fail(400, ShiftBidCodes.InvalidInput);
			if (input.SeniorityDate.HasValue && (input.SeniorityDate.Value.Year < 1900 || input.SeniorityDate.Value.Date > LocalToday(ctx.Department, Now).AddYears(1)))
				throw Fail(400, ShiftBidCodes.InvalidInput);
			var member = await _departments.GetDepartmentMemberAsync(input.UserId, ctx.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, ctx.DepartmentId)) throw Fail(404, ShiftBidCodes.NotFound);
			if (input.RankId.HasValue)
			{
				var rank = await _ranks.GetByIdAsync(input.RankId.Value);
				if (rank == null || rank.DepartmentId != ctx.DepartmentId) throw Fail(400, ShiftBidCodes.InvalidInput);
			}

			var userId = member.UserId;
			var now = Now;
			var rankId = input.RankId;

			await WriteAsync(ctx.DepartmentId, async after =>
			{
				// The audit's before state comes from the rows this command updates, read under the department lock: two edits racing each
				// other audit X → Y and Y → Z, never X → Z twice.
				var current = await _departments.GetDepartmentMemberAsync(userId, ctx.DepartmentId, true);
				if (!DepartmentMemberStateHelper.IsActiveMember(current, ctx.DepartmentId)) throw Fail(404, ShiftBidCodes.NotFound);
				var row = (await _rows.ListAsync<WorkforceMemberSeniority>(ctx.DepartmentId, new { UserId = userId }, 0, 1) ?? new List<WorkforceMemberSeniority>()).FirstOrDefault();
				var beforeData = new { UserId = userId, row?.SeniorityDate, row?.ListNumber, current.RankId };

				// The member's rank lives on the membership row (SF-37): saved in this transaction, so a seniority write or audit that fails leaves
				// the rank as it was. The member caches are cleared again once the transaction commits.
				if (current.RankId != rankId)
				{
					current.RankId = rankId;
					await _departments.SaveDepartmentMemberAsync(current);
					after.Add(() => InvalidateMembershipCachesAsync(ctx.DepartmentId, new[] { userId }));
				}

				var date = input.SeniorityDate?.Date;
				if (row == null)
				{
					if (date.HasValue || input.ListNumber.HasValue)
						await _rows.InsertAsync(new WorkforceMemberSeniority
						{
							Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, UserId = userId, SeniorityDate = date,
							ListNumber = input.ListNumber, UpdatedOn = now, UpdatedBy = ctx.UserId
						});
				}
				else if (row.SeniorityDate != date || row.ListNumber != input.ListNumber)
				{
					row.SeniorityDate = date;
					row.ListNumber = input.ListNumber;
					row.UpdatedOn = now;
					row.UpdatedBy = ctx.UserId;
					await UpdateAsync(row);
				}
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, userId,
					new { Before = beforeData, After = new { UserId = userId, SeniorityDate = date, input.ListNumber, RankId = rankId } });
				return true;
			});

			var data = await LoadSeniorityAsync(ctx.DepartmentId);
			var standing = Standings(data, SeniorityOrdering.Order(data.Keys, false, data.TieBreaks)).FirstOrDefault(s => Same(s.UserId, userId));
			data.Rows.TryGetValue(userId, out var saved);
			return new SeniorityMemberView { Standing = standing, Name = NameOf(data.Names, userId) ?? userId, EnteredDate = saved?.SeniorityDate, Revision = saved?.Revision ?? 0 };
		}

		public async Task SaveSeniorityPolicyAsync(ShiftBidActor actor, SeniorityPolicyInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			if (input == null) throw Fail(400, ShiftBidCodes.InvalidInput);
			var tieBreaks = SeniorityOrdering.FormatTieBreaks((input.TieBreaks ?? new List<SeniorityTieBreaks>()).Where(t => Enum.IsDefined(typeof(SeniorityTieBreaks), t)));
			if (string.IsNullOrEmpty(tieBreaks)) tieBreaks = SeniorityOrdering.DefaultTieBreaks;
			var now = Now;
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = (await _rows.ListAsync<WorkforceSeniorityPolicy>(ctx.DepartmentId, null, 0, 1) ?? new List<WorkforceSeniorityPolicy>()).FirstOrDefault();
				var before = row == null ? null : new { row.DefaultFromEmployment, row.TieBreaks };
				if (row == null)
				{
					await _rows.InsertAsync(new WorkforceSeniorityPolicy
					{
						Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, DefaultFromEmployment = input.DefaultFromEmployment,
						TieBreaks = tieBreaks, UpdatedOn = now, UpdatedBy = ctx.UserId
					});
				}
				else
				{
					row.DefaultFromEmployment = input.DefaultFromEmployment;
					row.TieBreaks = tieBreaks;
					row.UpdatedOn = now;
					row.UpdatedBy = ctx.UserId;
					await UpdateAsync(row);
				}
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, "policy",
					new { Before = before, After = new { input.DefaultFromEmployment, TieBreaks = tieBreaks } });
				return true;
			});
		}

		public async Task<SeniorityRankView> SaveRankAsync(ShiftBidActor actor, RankInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var name = input?.Name?.Trim();
			var code = string.IsNullOrWhiteSpace(input?.Code) ? null : input.Code.Trim();
			if (string.IsNullOrEmpty(name) || name.Length > MaxRankNameLength || (code != null && code.Length > MaxRankCodeLength) || input.SortOrder < 0 || input.SortOrder > 10000)
				throw Fail(400, ShiftBidCodes.InvalidInput);

			// The rank and its audit commit together: an audit that fails leaves no new rank for a retry to create a second time.
			var rank = await WriteAsync(ctx.DepartmentId, async after =>
			{
				Rank saved;
				object before = null;
				if (input.RankId.HasValue && input.RankId.Value > 0)
				{
					saved = await _ranks.GetByIdAsync(input.RankId.Value);
					if (saved == null || saved.DepartmentId != ctx.DepartmentId) throw Fail(404, ShiftBidCodes.NotFound);
					before = new { saved.RankId, saved.Name, saved.Code, saved.SortWeight };
				}
				else
					saved = new Rank { DepartmentId = ctx.DepartmentId };
				saved.Name = name;
				saved.Code = code;
				saved.SortWeight = input.SortOrder;
				saved = await _ranks.SaveOrUpdateAsync(saved, CancellationToken.None, true);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, "rank:" + saved.RankId,
					new { Before = before, After = new { saved.RankId, saved.Name, saved.Code, saved.SortWeight } });
				return saved;
			});
			var members = (await _departments.GetAllMembersForDepartmentAsync(ctx.DepartmentId) ?? new List<DepartmentMember>()).Count(m => m.RankId == rank.RankId);
			return new SeniorityRankView { RankId = rank.RankId, Name = rank.Name, Code = rank.Code, SortOrder = rank.SortWeight, Members = members };
		}

		public async Task DeleteRankAsync(ShiftBidActor actor, int rankId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var rank = rankId > 0 ? await _ranks.GetByIdAsync(rankId) : null;
			if (rank == null || rank.DepartmentId != ctx.DepartmentId) throw Fail(404, ShiftBidCodes.NotFound);

			await WriteAsync(ctx.DepartmentId, async after =>
			{
				// Every membership row holding the rank loses it first (the rows reference the rank): deleted members and members past the plan's
				// personnel limit too, read uncached. The member updates, the rank delete and the audit commit together or not at all, and the
				// member caches are cleared again once they have.
				var holders = (await _departments.GetAllMembersForDepartmentIncludingDeletedAsync(ctx.DepartmentId) ?? new List<DepartmentMember>())
					.Where(m => m != null && m.DepartmentId == ctx.DepartmentId && m.RankId == rankId).ToList();
				foreach (var member in holders)
				{
					member.RankId = null;
					await _departments.SaveDepartmentMemberAsync(member);
				}
				if (!await _ranks.DeleteAsync(rank, CancellationToken.None)) throw Fail(404, ShiftBidCodes.NotFound);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, "rank:" + rankId,
					new { Before = new { rank.RankId, rank.Name, rank.Code, rank.SortWeight }, After = (object)null });
				if (holders.Count > 0)
					after.Add(() => InvalidateMembershipCachesAsync(ctx.DepartmentId, holders.Select(m => m.UserId)));
				return true;
			});
		}
	}
}
