using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM2 roster changes in bulk (VS9 / VS10): one-time and permanent (effective-dated) changes, copy day / week, templates. Each
	/// request is planned into <see cref="RosterChangeItem"/>s (scope, member, group, day and idempotency checks; qualification and leave
	/// warnings), labor-gated in one <see cref="ILaborRulesService.GateAsync"/> over every addition, and on apply written through
	/// <see cref="IShiftsService"/>: day-level changes one by one (each publishes, notices and realtime as a single edit does; re-running finds
	/// them done), standing changes in one transaction per shift (<see cref="IShiftsService.ChangeStandingRosterAsync"/>).
	/// </summary>
	public partial class ShiftRosterChangesService : IShiftRosterChangesService
	{
		public const int DateLimit = 62;
		public const int OperationLimit = 500;
		public const int CopyDayLimit = 14;

		/// <summary>A permanent change is labor-checked over the shift's days in the next four weeks from the day (the rules' own window).</summary>
		public const int StandingHorizonDays = 28;

		/// <summary>Most labor rule checks one request runs (the rest go ahead unchecked and are logged).</summary>
		public const int LaborInputLimit = 500;

		private const string SourceBulk = "bulk";
		private const string SourceCopy = "copy";
		private const string SourceTemplate = "template";

		private readonly IShiftsService _shiftsService;
		private readonly IRosterService _rosterService;
		private readonly IShiftTemplatesRepository _templatesRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly ILaborRulesService _laborRulesService;
		private readonly IShiftPositionsService _shiftPositionsService;
		private readonly IEventAggregator _eventAggregator;

		public ShiftRosterChangesService(IShiftsService shiftsService, IRosterService rosterService, IShiftTemplatesRepository templatesRepository,
			IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService, IPersonnelRolesService personnelRolesService,
			ILaborRulesService laborRulesService, IShiftPositionsService shiftPositionsService, IEventAggregator eventAggregator)
		{
			_shiftsService = shiftsService;
			_rosterService = rosterService;
			_templatesRepository = templatesRepository;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_laborRulesService = laborRulesService;
			_shiftPositionsService = shiftPositionsService;
			_eventAggregator = eventAggregator;
		}

		public int MaxDates => DateLimit;

		public int MaxOperations => OperationLimit;

		public int MaxCopyDays => CopyDayLimit;

		#region Bulk

		public Task<RosterChangeOutcome> PreviewBulkAsync(RosterChangeActor actor, RosterChangeRequest request, CancellationToken cancellationToken = default) =>
			BulkAsync(actor, request, false, cancellationToken);

		public Task<RosterChangeOutcome> ApplyBulkAsync(RosterChangeActor actor, RosterChangeRequest request, CancellationToken cancellationToken = default) =>
			BulkAsync(actor, request, true, cancellationToken);

		private async Task<RosterChangeOutcome> BulkAsync(RosterChangeActor actor, RosterChangeRequest request, bool apply, CancellationToken cancellationToken)
		{
			if (request == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var changes = Clean(request.Changes);
			if (changes == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var dates = Dates(request.Dates);
			var shape = CheckShape(request.Scope, dates, changes.Count);
			if (shape != null)
				return RosterChangeOutcome.Fail(shape);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var shift = await ShiftAsync(ctx, request.ShiftId);
			if (shift == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (!ctx.Actor.Scope.CanSuperviseShift(shift))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var plan = new Plan(shift, request.Scope);
			if (request.Scope == RosterChangeScopes.FromThisDayOn)
			{
				var error = PlanStanding(ctx, plan, dates[0], changes);
				if (error != null)
					return RosterChangeOutcome.Fail(error);
			}
			else
			{
				var schedules = await SchedulesAsync(ctx, shift.ShiftId, dates.First(), dates.Last(), cancellationToken);
				foreach (var date in dates)
				{
					var schedule = DayOf(schedules, date);
					foreach (var change in changes)
						plan.Items.Add(PlanDay(ctx, shift, date, schedule, change));
				}
			}

			return await FinishAsync(ctx, plan, apply, request.LaborRuleReason, request.Note, SourceBulk, RosterApplyModes.Merge, cancellationToken);
		}

		#endregion Bulk

		#region Copy

		public Task<RosterChangeOutcome> PreviewCopyAsync(RosterChangeActor actor, RosterCopyRequest request, CancellationToken cancellationToken = default) =>
			CopyAsync(actor, request, false, cancellationToken);

		public Task<RosterChangeOutcome> ApplyCopyAsync(RosterChangeActor actor, RosterCopyRequest request, CancellationToken cancellationToken = default) =>
			CopyAsync(actor, request, true, cancellationToken);

		private async Task<RosterChangeOutcome> CopyAsync(RosterChangeActor actor, RosterCopyRequest request, bool apply, CancellationToken cancellationToken)
		{
			if (request == null || request.Days < 1 || !Enum.IsDefined(typeof(RosterApplyModes), request.Mode))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			if (request.Days > CopyDayLimit)
				return RosterChangeOutcome.Fail(RosterChangeReasons.TooMany);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var source = await ShiftAsync(ctx, request.SourceShiftId);
			var target = request.TargetShiftId > 0 && request.TargetShiftId != request.SourceShiftId ? await ShiftAsync(ctx, request.TargetShiftId) : source;
			if (source == null || target == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (!ctx.Actor.Scope.CanSuperviseShift(target))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var groupId = NormalizeGroupId(request.GroupId);
			if (groupId.HasValue && !OnShift(target, groupId))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidGroup);

			var sourceStart = request.SourceStart.Date;
			var targetStart = request.TargetStart.Date;
			if (source.ShiftId == target.ShiftId && sourceStart == targetStart)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var sourceDays = await SchedulesAsync(ctx, source.ShiftId, sourceStart, sourceStart.AddDays(request.Days - 1), cancellationToken);
			var targetDays = await SchedulesAsync(ctx, target.ShiftId, targetStart, targetStart.AddDays(request.Days - 1), cancellationToken);

			var plan = new Plan(target, RosterChangeScopes.DayOnly);
			for (var offset = 0; offset < request.Days; offset++)
			{
				var from = DayOf(sourceDays, sourceStart.AddDays(offset));
				if (from == null)
					continue;

				var date = targetStart.AddDays(offset);
				var to = DayOf(targetDays, date);
				var wanted = Seated(from.Roster).Where(x => !groupId.HasValue || x.GroupId == groupId).ToList();

				foreach (var seat in wanted)
					plan.Items.Add(PlanDay(ctx, target, date, to, RosterChange.Add(seat.UserId, seat.GroupId)));

				if (request.Mode == RosterApplyModes.Replace && to != null)
				{
					foreach (var seat in Seated(to.Roster).Where(x => (!groupId.HasValue || x.GroupId == groupId) && !wanted.Any(w => w.Same(x))))
						plan.Items.Add(PlanDay(ctx, target, date, to, RosterChange.Remove(seat.UserId, seat.GroupId)));
				}
			}

			if (plan.Items.Count > OperationLimit)
				return RosterChangeOutcome.Fail(RosterChangeReasons.TooMany);

			return await FinishAsync(ctx, plan, apply, request.LaborRuleReason, request.Note, SourceCopy, request.Mode, cancellationToken);
		}

		#endregion Copy

		#region Planning

		/// <summary>The changes of one request, as planned and (on apply) as written, for one shift.</summary>
		private sealed class Plan
		{
			public Plan(Shift shift, RosterChangeScopes scope)
			{
				Shift = shift;
				Scope = scope;
			}

			public Shift Shift { get; }

			public RosterChangeScopes Scope { get; }

			public DateTime? StandingDay { get; set; }

			public List<RosterChangeItem> Items { get; } = new List<RosterChangeItem>();
		}

		private sealed class Context
		{
			public RosterChangeActor Actor { get; set; }

			public Department Department { get; set; }

			public DateTime LocalToday { get; set; }

			public Dictionary<string, DepartmentMember> Members { get; set; }

			public Dictionary<string, HashSet<int>> Roles { get; set; }

			public RosterQualificationModes Qualification { get; set; }

			public bool IsCurrent(string userId) => !String.IsNullOrWhiteSpace(userId) && Members.ContainsKey(userId);
		}

		private sealed class Seat
		{
			public string UserId { get; set; }

			public int? GroupId { get; set; }

			public bool Same(Seat other) => other != null && SameUser(UserId, other.UserId) && GroupId == other.GroupId;
		}

		private async Task<Context> ContextAsync(RosterChangeActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || String.IsNullOrWhiteSpace(actor.UserId))
				return null;

			var department = await _departmentsService.GetDepartmentByIdAsync(actor.DepartmentId, false);
			if (department == null)
				return null;

			var members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in await _departmentsService.GetAllMembersForDepartmentUnlimitedAsync(actor.DepartmentId) ?? new List<DepartmentMember>())
			{
				if (DepartmentMemberStateHelper.IsCurrentMember(member, actor.DepartmentId) && !members.ContainsKey(member.UserId))
					members[member.UserId] = member;
			}

			var roles = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
			var policy = (await _rosterService.GetPolicyAsync(actor.DepartmentId) ?? new ShiftRosterPolicy()).Qualification;
			if (policy != RosterQualificationModes.Off)
			{
				foreach (var pair in await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(actor.DepartmentId) ??
				                     new Dictionary<string, List<PersonnelRole>>())
				{
					if (String.IsNullOrWhiteSpace(pair.Key))
						continue;

					if (!roles.TryGetValue(pair.Key, out var set))
						roles[pair.Key] = set = new HashSet<int>();

					foreach (var role in pair.Value ?? new List<PersonnelRole>())
						if (role != null)
							set.Add(role.PersonnelRoleId);
				}
			}

			actor.Scope = actor.Scope ?? ShiftManagementScope.None();

			return new Context
			{
				Actor = actor,
				Department = department,
				LocalToday = StandingRoster.LocalToday(department),
				Members = members,
				Roles = roles,
				Qualification = policy
			};
		}

		private async Task<Shift> ShiftAsync(Context ctx, int shiftId)
		{
			if (shiftId <= 0)
				return null;

			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);
			return shift != null && shift.DepartmentId == ctx.Actor.DepartmentId ? shift : null;
		}

		private async Task<List<ShiftDaySchedule>> SchedulesAsync(Context ctx, int shiftId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken) =>
			await _rosterService.GetSchedulesForLocalDatesAsync(ctx.Actor.DepartmentId, fromLocal.Date, toLocal.Date, shiftId, RosterChecks.None, cancellationToken) ??
			new List<ShiftDaySchedule>();

		private static ShiftDaySchedule DayOf(IEnumerable<ShiftDaySchedule> schedules, DateTime localDate) =>
			schedules.FirstOrDefault(x => x?.Day != null && x.Day.Day.Date == localDate.Date);

		/// <summary>Who holds a seat on the day (pending requests are not seats), once per member and group.</summary>
		private static List<Seat> Seated(IEnumerable<ShiftDayRosterEntry> roster)
		{
			var seats = new List<Seat>();
			foreach (var entry in (roster ?? Enumerable.Empty<ShiftDayRosterEntry>()).Where(x => x != null && !x.ApprovalPending && !String.IsNullOrWhiteSpace(x.UserId)))
			{
				var seat = new Seat { UserId = entry.UserId, GroupId = NormalizeGroupId(entry.DepartmentGroupId) };
				if (!seats.Any(x => x.Same(seat)))
					seats.Add(seat);
			}

			return seats;
		}

		/// <summary>"This day only": one change on one day.</summary>
		private RosterChangeItem PlanDay(Context ctx, Shift shift, DateTime date, ShiftDaySchedule schedule, RosterChange change)
		{
			var item = NewItem(shift.ShiftId, schedule?.Day?.ShiftDayId, date, RosterChangeScopes.DayOnly, change);

			if (!InScope(ctx, shift, change))
				return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotAllowed);

			if (change.Kind != RosterChangeKinds.Remove && change.ToGroupId.HasValue && !OnShift(shift, change.ToGroupId))
				return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.InvalidGroup);

			if (schedule == null)
				return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NoShiftDay);

			if (schedule.EndsOnUtc <= DateTime.UtcNow)
				return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.DayInPast);

			var entries = schedule.Roster.Where(x => x != null && SameUser(x.UserId, change.UserId)).ToList();
			bool Holds(int? groupId) => entries.Any(x => !x.ApprovalPending && NormalizeGroupId(x.DepartmentGroupId) == groupId);

			switch (change.Kind)
			{
				case RosterChangeKinds.Add:
					if (!ctx.IsCurrent(change.UserId))
						return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotMember);
					if (Holds(change.ToGroupId))
						return Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.AlreadyOn);
					break;

				case RosterChangeKinds.Remove:
					var leaving = entries.Where(x => !change.FromGroupId.HasValue || NormalizeGroupId(x.DepartmentGroupId) == change.FromGroupId).ToList();
					if (!leaving.Any())
						return Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.NotOn);
					if (leaving.Any(x => !ctx.Actor.Scope.CanManageShiftGroup(shift, NormalizeGroupId(x.DepartmentGroupId))))
						return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotAllowed);
					return Mark(item, RosterChangeItemStates.Apply, null);

				case RosterChangeKinds.Move:
					if (!ctx.IsCurrent(change.UserId))
						return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotMember);
					if (!Holds(change.FromGroupId))
						return Holds(change.ToGroupId)
							? Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.AlreadyOn)
							: Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotOn);
					if (Holds(change.ToGroupId))
						return Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.AlreadyOn);
					break;
			}

			if (entries.Any(x => x.OnLeave))
				item.Warnings.Add(RosterChangeReasons.OnLeave);
			QualificationWarning(ctx, shift, item);

			return Mark(item, RosterChangeItemStates.Apply, null);
		}

		/// <summary>"From this day on": every change against the standing roster as it stands (refusals of the whole request come back).</summary>
		private string PlanStanding(Context ctx, Plan plan, DateTime day, IEnumerable<RosterChange> changes)
		{
			var shift = plan.Shift;
			if (shift.AssignmentType != (int)ShiftAssignmentTypes.Assigned)
				return RosterChangeReasons.NotAssignedShift;

			if (day.Date < ctx.LocalToday)
				return RosterChangeReasons.DayInPast;

			plan.StandingDay = day.Date;
			var rows = (shift.Personnel ?? new List<ShiftPerson>()).Where(x => x != null).ToList();
			var onDay = StandingRoster.On(rows, day);
			bool Holds(int? groupId, string userId) => onDay.Any(x => SameUser(x.UserId, userId) && NormalizeGroupId(x.GroupId) == groupId);

			foreach (var change in changes)
			{
				var item = NewItem(shift.ShiftId, null, day.Date, RosterChangeScopes.FromThisDayOn, change);
				plan.Items.Add(item);

				if (!InScope(ctx, shift, change))
				{
					Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotAllowed);
					continue;
				}

				if (change.Kind != RosterChangeKinds.Remove)
				{
					// The standing roster seats a member in one of the shift's groups when it has groups (as Edit Shift does).
					var groups = shift.Groups ?? new List<ShiftGroup>();
					if (change.ToGroupId.HasValue ? !OnShift(shift, change.ToGroupId) : groups.Any())
					{
						Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.InvalidGroup);
						continue;
					}

					if (!ctx.IsCurrent(change.UserId))
					{
						Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotMember);
						continue;
					}
				}

				if (change.Kind == RosterChangeKinds.Remove && !change.FromGroupId.HasValue &&
				    onDay.Any(x => SameUser(x.UserId, change.UserId) && !ctx.Actor.Scope.CanManageShiftGroup(shift, NormalizeGroupId(x.GroupId))))
				{
					Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotAllowed);
					continue;
				}

				if (change.Kind == RosterChangeKinds.Move && !Holds(change.FromGroupId, change.UserId))
				{
					if (Holds(change.ToGroupId, change.UserId))
						Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.AlreadyOn);
					else
						Mark(item, RosterChangeItemStates.Skipped, RosterChangeReasons.NotOn);
					continue;
				}

				if (StandingRoster.Plan(shift.ShiftId, rows, day, new[] { Copy(change) }).IsEmpty)
				{
					Mark(item, RosterChangeItemStates.NoChange, change.Kind == RosterChangeKinds.Remove ? RosterChangeReasons.NotOn : RosterChangeReasons.AlreadyOn);
					continue;
				}

				if (change.Kind != RosterChangeKinds.Remove)
					QualificationWarning(ctx, shift, item);

				Mark(item, RosterChangeItemStates.Apply, null);
			}

			return null;
		}

		private static bool InScope(Context ctx, Shift shift, RosterChange change)
		{
			var scope = ctx.Actor.Scope;
			switch (change.Kind)
			{
				case RosterChangeKinds.Add:
					return scope.CanManageShiftGroup(shift, change.ToGroupId);
				case RosterChangeKinds.Remove:
					// Every group: checked against the member's groups once they are known.
					return change.FromGroupId.HasValue ? scope.CanManageShiftGroup(shift, change.FromGroupId) : scope.CanSuperviseShift(shift);
				case RosterChangeKinds.Move:
					return scope.CanManageShiftGroup(shift, change.FromGroupId) && scope.CanManageShiftGroup(shift, change.ToGroupId);
				default:
					return false;
			}
		}

		/// <summary>The member holds none of the roles the target group lists (SF-21 / D10: a warning, never a refusal).</summary>
		private static void QualificationWarning(Context ctx, Shift shift, RosterChangeItem item)
		{
			if (ctx.Qualification == RosterQualificationModes.Off || !item.ToGroupId.HasValue)
				return;

			var group = (shift.Groups ?? new List<ShiftGroup>()).FirstOrDefault(x => x != null && x.DepartmentGroupId == item.ToGroupId.Value);
			var needed = (group?.Roles ?? new List<ShiftGroupRole>()).Where(x => x != null && x.Required + x.Optional > 0).Select(x => x.PersonnelRoleId).ToList();
			if (!needed.Any())
				return;

			if (!ctx.Roles.TryGetValue(item.UserId ?? "", out var held) || !needed.Any(held.Contains))
				item.Warnings.Add(RosterChangeReasons.QualificationMissing);
		}

		private static RosterChangeItem NewItem(int shiftId, int? shiftDayId, DateTime date, RosterChangeScopes scope, RosterChange change) => new RosterChangeItem
		{
			ShiftId = shiftId,
			ShiftDayId = shiftDayId,
			Date = date.Date,
			Scope = scope,
			Kind = change.Kind,
			UserId = change.UserId,
			FromGroupId = change.FromGroupId,
			ToGroupId = change.ToGroupId,
			State = RosterChangeItemStates.Apply
		};

		private static RosterChangeItem Mark(RosterChangeItem item, RosterChangeItemStates state, string reason)
		{
			item.State = state;
			item.Reason = reason ?? "";
			return item;
		}

		private static RosterChange Copy(RosterChange change) => new RosterChange
		{
			Kind = change.Kind,
			UserId = change.UserId,
			FromGroupId = change.FromGroupId,
			ToGroupId = change.ToGroupId
		};

		private static RosterChange ChangeOf(RosterChangeItem item) => new RosterChange
		{
			Kind = item.Kind,
			UserId = item.UserId,
			FromGroupId = item.FromGroupId,
			ToGroupId = item.ToGroupId
		};

		/// <summary>The valid changes (trimmed user, normalized groups), or null when one is malformed or none is left.</summary>
		private static List<RosterChange> Clean(IEnumerable<RosterChange> changes)
		{
			var list = new List<RosterChange>();
			foreach (var change in changes ?? Enumerable.Empty<RosterChange>())
			{
				if (change == null || String.IsNullOrWhiteSpace(change.UserId) || !Enum.IsDefined(typeof(RosterChangeKinds), change.Kind))
					return null;

				var clean = new RosterChange
				{
					Kind = change.Kind,
					UserId = change.UserId.Trim(),
					FromGroupId = change.Kind == RosterChangeKinds.Add ? null : NormalizeGroupId(change.FromGroupId),
					ToGroupId = change.Kind == RosterChangeKinds.Remove ? null : NormalizeGroupId(change.ToGroupId)
				};

				if (clean.Kind == RosterChangeKinds.Move && clean.FromGroupId == clean.ToGroupId)
					return null;

				if (!list.Any(x => x.Kind == clean.Kind && SameUser(x.UserId, clean.UserId) && x.FromGroupId == clean.FromGroupId && x.ToGroupId == clean.ToGroupId))
					list.Add(clean);
			}

			return list.Count == 0 ? null : list;
		}

		private static List<DateTime> Dates(IEnumerable<DateTime> dates) =>
			(dates ?? Enumerable.Empty<DateTime>()).Where(x => x > DateTime.MinValue).Select(x => x.Date).Distinct().OrderBy(x => x).ToList();

		private static string CheckShape(RosterChangeScopes scope, List<DateTime> dates, int changes)
		{
			if (!Enum.IsDefined(typeof(RosterChangeScopes), scope))
				return RosterChangeReasons.InvalidScope;

			if (dates.Count == 0)
				return RosterChangeReasons.InvalidRequest;

			if (scope == RosterChangeScopes.FromThisDayOn && dates.Count != 1)
				return RosterChangeReasons.InvalidScope;

			if (dates.Count > DateLimit || (long)dates.Count * changes > OperationLimit)
				return RosterChangeReasons.TooMany;

			return null;
		}

		private static bool OnShift(Shift shift, int? groupId) =>
			groupId.HasValue && (shift.Groups ?? new List<ShiftGroup>()).Any(x => x != null && x.DepartmentGroupId == groupId.Value);

		private static int? NormalizeGroupId(int? groupId) => groupId.HasValue && groupId.Value > 0 ? groupId : null;

		private static bool SameUser(string a, string b) => String.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

		#endregion Planning

		#region Labor rules, apply, audit

		/// <summary>Labor-gates the planned additions; on apply writes them (refused as a whole when the gate does not proceed) and audits.</summary>
		private async Task<RosterChangeOutcome> FinishAsync(Context ctx, Plan plan, bool apply, string laborRuleReason, string note, string source,
			RosterApplyModes mode, CancellationToken cancellationToken)
		{
			var outcome = new RosterChangeOutcome { Items = plan.Items };
			var gate = await GateAsync(ctx, plan, laborRuleReason, cancellationToken);
			outcome.LaborGate = gate;
			outcome.RequiresReason = gate != null && gate.Outcome == LaborRuleGateOutcomes.ReasonRequired;
			outcome.Blocked = gate != null && gate.Outcome == LaborRuleGateOutcomes.Blocked;

			if (!apply)
				return outcome;

			if (outcome.Blocked || outcome.RequiresReason)
			{
				outcome.Error = outcome.Blocked ? RosterChangeReasons.LaborRuleBlocked : RosterChangeReasons.RequiresReason;
				return outcome;
			}

			if (plan.Scope == RosterChangeScopes.FromThisDayOn)
				await WriteStandingAsync(ctx, plan, cancellationToken);
			else
			{
				var refused = await WriteDaysAsync(ctx, plan, note, laborRuleReason, cancellationToken);
				if (refused != null)
				{
					outcome.LaborGate = refused;
					outcome.RequiresReason = refused.Outcome == LaborRuleGateOutcomes.ReasonRequired;
					outcome.Blocked = refused.Outcome == LaborRuleGateOutcomes.Blocked;
					outcome.Error = outcome.Blocked ? RosterChangeReasons.LaborRuleBlocked : RosterChangeReasons.RequiresReason;
				}
			}

			outcome.Applied = outcome.Success || plan.Items.Any(x => x.State == RosterChangeItemStates.Applied);

			if (plan.Scope == RosterChangeScopes.FromThisDayOn && gate != null && gate.Items.Any() && plan.Items.Any(x => x.State == RosterChangeItemStates.Applied))
			{
				try
				{
					await _laborRulesService.CompleteGateAsync(gate, ctx.Actor.UserId, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"ShiftId:{plan.Shift.ShiftId} roster change labor rule overrides");
				}
			}

			AuditBulk(ctx, plan, source, mode);
			return outcome;
		}

		/// <summary>One gate over every addition (DayOnly: the day; FromThisDayOn: each of the shift's days in the next 28 the member is not on).</summary>
		private async Task<LaborRuleGate> GateAsync(Context ctx, Plan plan, string reason, CancellationToken cancellationToken)
		{
			var adding = plan.Items.Where(x => x.State == RosterChangeItemStates.Apply &&
			                                   (x.Kind == RosterChangeKinds.Add || (x.Kind == RosterChangeKinds.Move && x.Scope == RosterChangeScopes.FromThisDayOn)))
				.ToList();
			if (!adding.Any())
				return null;

			try
			{
				if (!await _laborRulesService.IsEnabledAsync(ctx.Actor.DepartmentId))
					return null;

				var inputs = new List<(LaborRuleCheckInput Input, RosterChangeItem Item)>();
				if (plan.Scope == RosterChangeScopes.FromThisDayOn)
				{
					var day = plan.StandingDay ?? ctx.LocalToday;
					var days = await SchedulesAsync(ctx, plan.Shift.ShiftId, day, day.AddDays(StandingHorizonDays - 1), cancellationToken);
					foreach (var item in adding)
					{
						foreach (var schedule in days.Where(x => x?.Day != null && x.EndsOnUtc > DateTime.UtcNow &&
						                                         !x.Roster.Any(r => SameUser(r.UserId, item.UserId) && !r.ApprovalPending)))
						{
							if (inputs.Count >= LaborInputLimit)
								break;

							var input = await _laborRulesService.BuildShiftDayInputAsync(ctx.Actor.DepartmentId, schedule.Day.ShiftDayId, item.UserId,
								LaborRulePoints.Assign, cancellationToken);
							if (input != null)
								inputs.Add((input, item));
						}
					}
				}
				else
				{
					foreach (var item in adding.Where(x => x.ShiftDayId.HasValue))
					{
						if (inputs.Count >= LaborInputLimit)
							break;

						var input = await _laborRulesService.BuildShiftDayInputAsync(ctx.Actor.DepartmentId, item.ShiftDayId.Value, item.UserId,
							LaborRulePoints.Assign, cancellationToken);
						if (input != null)
							inputs.Add((input, item));
					}
				}

				if (inputs.Count >= LaborInputLimit)
					Logging.LogInfo($"ShiftRosterChanges: ShiftId:{plan.Shift.ShiftId} labor rule checks capped at {LaborInputLimit}");

				if (!inputs.Any())
					return null;

				var gate = await _laborRulesService.GateAsync(inputs.Select(x => x.Input).ToList(), ctx.Actor.UserId, reason, cancellationToken);
				if (gate == null)
					return null;

				foreach (var gateItem in gate.Items.Where(x => x != null))
				{
					var matched = inputs.Where(x => ReferenceEquals(x.Input, gateItem.Input) ||
					                                (gateItem.Input != null && SameUser(x.Input.UserId, gateItem.Input.UserId) &&
					                                 x.Input.ShiftDayId == gateItem.Input.ShiftDayId))
						.Select(x => x.Item).Distinct().ToList();

					foreach (var item in matched)
					{
						if (gateItem.Outcome == LaborRuleGateOutcomes.Blocked)
							Mark(item, RosterChangeItemStates.Blocked, RosterChangeReasons.LaborRuleBlocked);
						else if (gateItem.Outcome == LaborRuleGateOutcomes.ReasonRequired)
							Mark(item, RosterChangeItemStates.Blocked, RosterChangeReasons.RequiresReason);
						else if ((gateItem.Result?.Findings?.Any() ?? false) && !item.Warnings.Contains(RosterChangeReasons.LaborRuleWarning))
							item.Warnings.Add(RosterChangeReasons.LaborRuleWarning);
					}
				}

				return gate;
			}
			catch (Exception ex)
			{
				// The checker being down never stops scheduling (as GateAsync itself): go ahead unchecked.
				Logging.LogException(ex, $"ShiftId:{plan.Shift.ShiftId} roster change labor rules");
				return null;
			}
		}

		/// <summary>Day-level writes one by one: additions, then moves, then removals (a removal promotes the waitlist into a seat nobody else is taking).</summary>
		private async Task<LaborRuleGate> WriteDaysAsync(Context ctx, Plan plan, string note, string laborRuleReason, CancellationToken cancellationToken)
		{
			var order = plan.Items.Where(x => x.State == RosterChangeItemStates.Apply && x.ShiftDayId.HasValue)
				.OrderBy(x => x.Kind == RosterChangeKinds.Add ? 0 : x.Kind == RosterChangeKinds.Move ? 1 : 2).ThenBy(x => x.Date).ToList();
			var trimmedNote = String.IsNullOrWhiteSpace(note) ? null : note.Trim();
			LaborRuleGate refused = null;

			foreach (var item in order)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var shiftDayId = item.ShiftDayId.Value;

				try
				{
					ShiftActionErrors error;
					ShiftActionResult<ShiftSignup> admission = null;
					switch (item.Kind)
					{
						case RosterChangeKinds.Add:
							admission = await _shiftsService.AssignUserToShiftDayAsync(shiftDayId, item.UserId, item.ToGroupId, ctx.Actor.UserId, cancellationToken, laborRuleReason);
							error = admission.Error;
							break;
						case RosterChangeKinds.Move:
							admission = await _shiftsService.MoveUserOnShiftDayAsync(shiftDayId, item.UserId, item.FromGroupId, item.ToGroupId, ctx.Actor.UserId,
								trimmedNote, cancellationToken, laborRuleReason);
							error = admission.Error;
							break;
						default:
							error = item.FromGroupId.HasValue
								? (await _shiftsService.RemoveUserFromShiftDayGroupAsync(shiftDayId, item.UserId, item.FromGroupId, ctx.Actor.UserId, trimmedNote,
									cancellationToken)).Error
								: (await _shiftsService.RemoveUserFromShiftDayAsync(shiftDayId, item.UserId, ctx.Actor.UserId, trimmedNote, cancellationToken)).Error;
							break;
					}

					if (admission?.LaborGate is { Proceeds: false } gate)
					{
						Mark(item, RosterChangeItemStates.Blocked, gate.Outcome == LaborRuleGateOutcomes.ReasonRequired
							? RosterChangeReasons.RequiresReason : RosterChangeReasons.LaborRuleBlocked);
						refused ??= new LaborRuleGate { Reason = gate.Reason };
						refused.Items.AddRange(gate.Items);
					}
					else
						Written(item, error);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"ShiftDayId:{shiftDayId} roster change {item.Kind}");
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.Failed);
				}
			}
			return refused;
		}

		/// <summary>Every permanent change of the request in one standing roster edit (one transaction, published once).</summary>
		private async Task WriteStandingAsync(Context ctx, Plan plan, CancellationToken cancellationToken)
		{
			var items = plan.Items.Where(x => x.State == RosterChangeItemStates.Apply).ToList();
			if (!items.Any() || !plan.StandingDay.HasValue)
				return;

			try
			{
				var result = await _shiftsService.ChangeStandingRosterAsync(plan.Shift.ShiftId, plan.StandingDay.Value, items.Select(ChangeOf).ToList(),
					ctx.Actor.UserId, cancellationToken);

				foreach (var item in items)
					Written(item, result.Error);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftId:{plan.Shift.ShiftId} standing roster change");
				foreach (var item in items)
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.Failed);
			}
		}

		private static void Written(RosterChangeItem item, ShiftActionErrors error)
		{
			switch (error)
			{
				case ShiftActionErrors.None:
					Mark(item, RosterChangeItemStates.Applied, null);
					break;
				case ShiftActionErrors.AlreadyOnRoster:
					Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.AlreadyOn);
					break;
				case ShiftActionErrors.NotOnShift:
					Mark(item, RosterChangeItemStates.NoChange, RosterChangeReasons.NotOn);
					break;
				case ShiftActionErrors.DayInPast:
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.DayInPast);
					break;
				case ShiftActionErrors.InvalidGroup:
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.InvalidGroup);
					break;
				case ShiftActionErrors.NotAllowed:
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.NotMember);
					break;
				case ShiftActionErrors.NotFound:
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.NoShiftDay);
					break;
				default:
					Mark(item, RosterChangeItemStates.Failed, RosterChangeReasons.Failed);
					break;
			}
		}

		/// <summary>ShiftBulkChangeApplied: counts, scope, mode, date range and source (ids only, no names).</summary>
		private void AuditBulk(Context ctx, Plan plan, string source, RosterApplyModes mode)
		{
			var counts = RosterChangeCounts.Of(plan.Items);
			if (counts.Applied == 0 && counts.Failed == 0)
				return;

			var dates = plan.Items.Select(x => x.Date).ToList();
			Audit(ctx, AuditLogTypes.ShiftBulkChangeApplied, null, JsonConvert.SerializeObject(new
			{
				ShiftId = plan.Shift.ShiftId,
				Source = source,
				Scope = plan.Scope.ToString(),
				Mode = mode.ToString(),
				From = dates.Any() ? dates.Min().ToString("yyyy-MM-dd") : null,
				To = dates.Any() ? dates.Max().ToString("yyyy-MM-dd") : null,
				counts.Applied,
				counts.Failed,
				counts.Added,
				counts.Removed,
				counts.Moved,
				counts.NoChange,
				counts.Skipped
			}));
		}

		private void Audit(Context ctx, AuditLogTypes type, string before, string after)
		{
			try
			{
				_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
				{
					DepartmentId = ctx.Actor.DepartmentId,
					UserId = ctx.Actor.UserId,
					Type = type,
					Before = before,
					After = after,
					Successful = true,
					IpAddress = ctx.Actor.IpAddress,
					UserAgent = ctx.Actor.UserAgent,
					ServerName = Environment.MachineName
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DepartmentId:{ctx.Actor.DepartmentId} {type} audit");
			}
		}

		#endregion Labor rules, apply, audit
	}
}
