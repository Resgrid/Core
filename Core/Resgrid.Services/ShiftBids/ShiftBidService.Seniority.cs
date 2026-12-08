using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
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
			foreach (var row in await _rows.ListAsync<WorkforceMemberSeniority>(departmentId, null, 0, 20000) ?? new List<WorkforceMemberSeniority>())
				if (!string.IsNullOrWhiteSpace(row.UserId))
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
			var serviceStarts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var p in await _rows.ListAsync<WorkforcePayMember>(departmentId, null, 0, 20000) ?? new List<WorkforcePayMember>())
					if (p != null && !string.IsNullOrWhiteSpace(p.UserId) && p.ServiceStartDate.HasValue)
						serviceStarts[p.UserId] = p.ServiceStartDate.Value.Date;
			}
			catch (Exception ex) { Framework.Logging.LogException(ex, "Shift bids: service starts could not be read."); }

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
			var before = (await _rows.ListAsync<WorkforceMemberSeniority>(ctx.DepartmentId, new { UserId = userId }, 0, 1) ?? new List<WorkforceMemberSeniority>()).FirstOrDefault();
			var beforeData = new { UserId = userId, before?.SeniorityDate, before?.ListNumber, member.RankId };

			// The member's rank lives on the membership row (SF-37): written first, outside the list's transaction.
			var rankId = input.RankId;
			if (member.RankId != rankId)
			{
				member.RankId = rankId;
				await _departments.SaveDepartmentMemberAsync(member);
			}

			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = (await _rows.ListAsync<WorkforceMemberSeniority>(ctx.DepartmentId, new { UserId = userId }, 0, 1) ?? new List<WorkforceMemberSeniority>()).FirstOrDefault();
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

			Rank rank;
			object before = null;
			if (input.RankId.HasValue && input.RankId.Value > 0)
			{
				rank = await _ranks.GetByIdAsync(input.RankId.Value);
				if (rank == null || rank.DepartmentId != ctx.DepartmentId) throw Fail(404, ShiftBidCodes.NotFound);
				before = new { rank.RankId, rank.Name, rank.Code, rank.SortWeight };
			}
			else
				rank = new Rank { DepartmentId = ctx.DepartmentId };
			rank.Name = name;
			rank.Code = code;
			rank.SortWeight = input.SortOrder;
			rank = await _ranks.SaveOrUpdateAsync(rank, CancellationToken.None, true);
			await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, "rank:" + rank.RankId,
				new { Before = before, After = new { rank.RankId, rank.Name, rank.Code, rank.SortWeight } });
			var members = (await _departments.GetAllMembersForDepartmentAsync(ctx.DepartmentId) ?? new List<DepartmentMember>()).Count(m => m.RankId == rank.RankId);
			return new SeniorityRankView { RankId = rank.RankId, Name = rank.Name, Code = rank.Code, SortOrder = rank.SortWeight, Members = members };
		}

		public async Task DeleteRankAsync(ShiftBidActor actor, int rankId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var rank = rankId > 0 ? await _ranks.GetByIdAsync(rankId) : null;
			if (rank == null || rank.DepartmentId != ctx.DepartmentId) throw Fail(404, ShiftBidCodes.NotFound);

			// Members holding the rank lose it first (the membership rows reference the rank).
			foreach (var member in (await _departments.GetAllMembersForDepartmentAsync(ctx.DepartmentId) ?? new List<DepartmentMember>()).Where(m => m.RankId == rankId))
			{
				member.RankId = null;
				await _departments.SaveDepartmentMemberAsync(member);
			}
			await _ranks.DeleteAsync(rank, CancellationToken.None);
			await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceSeniorityChanged, "rank:" + rankId,
				new { Before = new { rank.RankId, rank.Name, rank.Code, rank.SortWeight }, After = (object)null });
		}
	}
}
