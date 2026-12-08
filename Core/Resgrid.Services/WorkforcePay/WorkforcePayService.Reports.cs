using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM7 labor reports (shifts plan SM7 "Reports: EU/UK averaging; overtime and labor reports"): labor hours by member and pay
	/// period, and the average weekly working time over a reference period (EU WTD / UK WTR, the math of check 106 in
	/// <see cref="WorkingTimeAverageCalculator"/>). Both read hours only: a card's sealed Content (money) is never revealed or returned. Readers
	/// hold Manage pay setup (every member) or Approve timecards (the members in their approval scope, their group when locked to it), as the
	/// read gate allows (read-only after a lapse). "Resgrid calculates; your department confirms."
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		/// <summary>Card ids per time entry read: SQL Server expands an IN list into one parameter per id (2,100 at most).</summary>
		private const int LaborReportIdChunk = 500;

		private sealed class LaborReportScope
		{
			public Dictionary<string, (int Id, string Name)> GroupByUser { get; init; }
			public List<WorkforceLaborReportGroup> Groups { get; init; }
			public Func<string, bool> Includes { get; init; }
			public string GroupName(string userId) => userId != null && GroupByUser.TryGetValue(userId, out var group) ? group.Name : null;
		}

		/// <summary>The members a labor report reader sees: every member for pay setup managers and approvers not locked to a group, the
		/// approver's own group otherwise (nobody when they have none); <paramref name="groupId"/> narrows it to one group. 403 PermissionRequired
		/// without Manage pay setup or Approve timecards.</summary>
		private async Task<LaborReportScope> LaborReportScopeAsync(Ctx ctx, int? groupId)
		{
			if (!ctx.HoldsManagePay && !ctx.HoldsApprove) throw Fail(403, "PermissionRequired");
			var wide = ctx.HoldsManagePay || !ctx.ApproveLockedToGroup;
			var all = ((await _groups.GetAllGroupsForDepartmentAsync(ctx.DepartmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == ctx.DepartmentId).ToList();
			var byUser = new Dictionary<string, (int Id, string Name)>(StringComparer.OrdinalIgnoreCase);
			foreach (var group in all)
				foreach (var member in group.Members ?? new List<DepartmentGroupMember>())
					if (member != null && !string.IsNullOrWhiteSpace(member.UserId) && !byUser.ContainsKey(member.UserId)) byUser[member.UserId] = (group.DepartmentGroupId, group.Name);
			var groups = all.Where(g => wide || ctx.GroupId == g.DepartmentGroupId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new WorkforceLaborReportGroup { GroupId = g.DepartmentGroupId, Name = g.Name }).ToList();

			bool Includes(string userId)
			{
				if (string.IsNullOrWhiteSpace(userId)) return false;
				var found = byUser.TryGetValue(userId, out var group);
				if (!wide && !(ctx.GroupId.HasValue && found && group.Id == ctx.GroupId.Value)) return false;
				return !groupId.HasValue || found && group.Id == groupId.Value;
			}

			return new LaborReportScope { GroupByUser = byUser, Groups = groups, Includes = Includes };
		}

		public async Task<WorkforceLaborHoursReport> GetLaborHoursReportAsync(WorkforcePayActor actor, DateTime from, DateTime to, int? groupId = null)
		{
			var ctx = await ReadGateAsync(actor);
			var scope = await LaborReportScopeAsync(ctx, groupId);
			from = from.Date; to = to.Date;
			if (to < from || (to - from).TotalDays > WorkforceLaborHoursReport.MaxRangeDays) throw Fail(400, "InvalidRange");

			// Every card of the department is read (page by page) before the range and scope filters, as the labor cost report does.
			var cards = (await ListEveryPageAsync<WorkforceTimecard>(ctx.DepartmentId, null, true))
				.Where(c => c.PeriodStart.Date <= to && c.PeriodEnd.Date >= from && scope.Includes(c.UserId)).ToList();
			var names = await NamesAsync(ctx.DepartmentId);
			var report = new WorkforceLaborHoursReport { From = from, To = to, GroupId = groupId, Groups = scope.Groups, TimecardCount = cards.Count };
			foreach (var card in cards)
			{
				card.Content = null; // hours only: the sealed money never leaves the store
				var row = new WorkforceLaborHoursRow
				{
					UserId = card.UserId, Name = NameOf(names, card.UserId), GroupName = scope.GroupName(card.UserId), TimecardId = card.Id,
					PeriodStart = card.PeriodStart.Date, PeriodEnd = card.PeriodEnd.Date, State = card.State, TotalHours = card.TotalHours,
					RegularHours = card.RegularHours, OvertimeHours = card.OvertimeHours, DoubleTimeHours = card.DoubleTimeHours, LeaveHours = card.LeaveHours,
					OtherHours = card.OtherHours, CompEarnedHours = card.CompEarnedHours
				};
				report.Rows.Add(row);
				var totals = report.Totals;
				totals.TotalHours += row.TotalHours; totals.RegularHours += row.RegularHours; totals.OvertimeHours += row.OvertimeHours;
				totals.DoubleTimeHours += row.DoubleTimeHours; totals.LeaveHours += row.LeaveHours; totals.OtherHours += row.OtherHours;
				totals.CompEarnedHours += row.CompEarnedHours;
			}
			report.Rows = report.Rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.UserId, StringComparer.OrdinalIgnoreCase)
				.ThenBy(r => r.PeriodStart).ToList();
			report.MemberCount = cards.Select(c => c.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			return report;
		}

		public async Task<WorkforceWorkingTimeAverageReport> GetWorkingTimeAverageReportAsync(WorkforcePayActor actor, DateTime endDate, int? weeks = null,
			decimal? weeklyLimit = null, int? groupId = null)
		{
			var ctx = await ReadGateAsync(actor);
			var scope = await LaborReportScopeAsync(ctx, groupId);
			var end = endDate.Date;
			if (end.Year < 1900 || end.Year > 2200) throw Fail(400, "InvalidRange");

			// The department's default rule set in force on the end date supplies the reference period and limit when its rolling-average check
			// (106) is on; a value the reader typed wins.
			var setup = await SetupAsync(ctx.DepartmentId);
			var ruleSet = RuleSetFor(setup, null, Array.Empty<int>(), end);
			var check = ruleSet == null ? null : PayRuleJson.Parse(ruleSet.RulesJson).FirstOrDefault(r => r != null && r.Enabled
				&& r.Kind == (int)PayRuleKinds.RollingAverageWeeklyHours && r.Weeks.HasValue && r.Hours.HasValue && WorkingTimeAverageCalculator.IsValid(r.Weeks.Value, r.Hours.Value));
			var resolvedWeeks = weeks ?? check?.Weeks ?? WorkingTimeAverageCalculator.DefaultWeeks;
			var resolvedLimit = weeklyLimit ?? check?.Hours ?? WorkingTimeAverageCalculator.DefaultWeeklyLimit;
			if (!WorkingTimeAverageCalculator.IsValid(resolvedWeeks, resolvedLimit)) throw Fail(400, "InvalidInput");
			var start = WorkingTimeAverageCalculator.StartOf(end, resolvedWeeks);

			var cards = (await ListEveryPageAsync<WorkforceTimecard>(ctx.DepartmentId, null, true))
				.Where(c => c.PeriodStart.Date <= end && c.PeriodEnd.Date >= start && scope.Includes(c.UserId)).ToList();
			var byId = new Dictionary<string, WorkforceTimecard>(StringComparer.OrdinalIgnoreCase);
			foreach (var card in cards)
			{
				card.Content = null; // hours only
				byId[card.Id] = card;
			}
			var entries = new List<WorkforceTimeEntry>();
			foreach (var ids in byId.Keys.Chunk(LaborReportIdChunk))
				entries.AddRange(await ListEveryPageAsync<WorkforceTimeEntry>(ctx.DepartmentId, new { TimecardId = ids }));

			var codes = setup.CodesById;
			var lines = entries.Where(e => e.TimecardId != null && byId.ContainsKey(e.TimecardId))
				.GroupBy(e => byId[e.TimecardId].UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.Select(e => new WorkingTimeLine { Date = e.WorkDate, Hours = e.Hours, Kind = WorkingTimeAverageCalculator.Classify(e, codes) }).ToList(),
					StringComparer.OrdinalIgnoreCase);
			var names = await NamesAsync(ctx.DepartmentId);

			var report = new WorkforceWorkingTimeAverageReport
			{
				StartDate = start, EndDate = end, Weeks = resolvedWeeks, WeeklyLimit = resolvedLimit, GroupId = groupId, Groups = scope.Groups, TimecardCount = cards.Count,
				FromRuleSet = check != null && check.Weeks == resolvedWeeks && check.Hours == resolvedLimit, RuleSetName = check != null ? ruleSet.Name : null
			};
			foreach (var member in cards.GroupBy(c => c.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var result = WorkingTimeAverageCalculator.Calculate(lines.TryGetValue(member.Key, out var mine) ? mine : new List<WorkingTimeLine>(),
					member.Select(c => (c.PeriodStart, c.PeriodEnd)), end, resolvedWeeks, resolvedLimit);
				report.Rows.Add(new WorkforceWorkingTimeAverageRow
				{
					UserId = member.Key, Name = NameOf(names, member.Key), GroupName = scope.GroupName(member.Key), WorkedHours = result.WorkedHours,
					LeaveHours = result.LeaveHours, AverageWeeklyHours = result.AverageWeeklyHours, HighestWeekHours = result.HighestWeekHours,
					DaysCovered = result.DaysCovered, OverLimit = result.OverLimit
				});
			}
			report.Rows = report.Rows.OrderByDescending(r => r.AverageWeeklyHours).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			report.OverLimitCount = report.Rows.Count(r => r.OverLimit);
			return report;
		}
	}
}
