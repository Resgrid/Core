using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM2 VS10 templates: a day's roster (ids only) to apply to other days or to the standing roster, and a shift definition (times,
	/// groups with role needs, positions) to start a new shift from. Applying re-checks every id: a member no longer current is skipped
	/// (not_member), a group no longer on the shift is skipped (invalid_group), additions are labor-gated, and a member holding none of the
	/// group's roles is flagged (qualification_missing, never refused).
	/// </summary>
	public partial class ShiftRosterChangesService
	{
		/// <summary>Most days a shift created from a template starts with (as the v4 CreateShift).</summary>
		public const int MaxNewShiftDays = 400;

		public async Task<List<ShiftTemplate>> GetTemplatesAsync(int departmentId, int? kind = null, int? shiftId = null)
		{
			if (departmentId <= 0)
				return new List<ShiftTemplate>();

			var templates = await _templatesRepository.GetForDepartmentAsync(departmentId, kind) ?? new List<ShiftTemplate>();
			return templates.Where(x => x != null && !x.IsDeleted && x.DepartmentId == departmentId && (!shiftId.HasValue || x.ShiftId == shiftId)).ToList();
		}

		public async Task<ShiftTemplate> GetTemplateAsync(int departmentId, int shiftTemplateId)
		{
			if (departmentId <= 0 || shiftTemplateId <= 0)
				return null;

			var template = await _templatesRepository.GetByIdForDepartmentAsync(departmentId, shiftTemplateId);
			return template == null || template.IsDeleted || template.DepartmentId != departmentId ? null : template;
		}

		public async Task<RosterChangeOutcome> SaveDayTemplateAsync(RosterChangeActor actor, int shiftDayId, string name, int? groupId,
			CancellationToken cancellationToken = default)
		{
			var nameError = CheckName(name, out var cleanName);
			if (nameError != null)
				return RosterChangeOutcome.Fail(nameError);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var schedule = shiftDayId > 0 ? await _rosterService.GetScheduleForDayAsync(shiftDayId, RosterChecks.None, cancellationToken) : null;
			var shift = schedule?.Shift != null ? await ShiftAsync(ctx, schedule.Shift.ShiftId) : null;
			if (shift == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			var group = NormalizeGroupId(groupId);
			if (group.HasValue && !OnShift(shift, group))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidGroup);

			if (group.HasValue ? !ctx.Actor.Scope.CanManageGroup(group) : !ctx.Actor.Scope.CanManageShift(shift))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var seats = Seated(schedule.Roster).Where(x => !group.HasValue || x.GroupId == group).ToList();
			if (!seats.Any())
				return RosterChangeOutcome.Fail(RosterChangeReasons.EmptyTemplate);

			var roles = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(ctx.Actor.DepartmentId) ?? new Dictionary<string, List<PersonnelRole>>();
			var byUser = new Dictionary<string, List<PersonnelRole>>(roles.Where(x => !String.IsNullOrWhiteSpace(x.Key))
				.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First().Value), StringComparer.OrdinalIgnoreCase);

			var payload = new DayRosterTemplatePayload
			{
				Entries = seats.Select(x => new DayRosterTemplateEntry
				{
					UserId = x.UserId,
					GroupId = x.GroupId,
					RoleIds = (byUser.TryGetValue(x.UserId, out var held) ? held : new List<PersonnelRole>()).Where(r => r != null)
						.Select(r => r.PersonnelRoleId).Distinct().OrderBy(r => r).ToList()
				}).ToList()
			};

			var now = DateTime.UtcNow;
			var template = new ShiftTemplate
			{
				DepartmentId = ctx.Actor.DepartmentId,
				Kind = (int)ShiftTemplateKinds.DayRoster,
				Name = cleanName,
				ShiftId = shift.ShiftId,
				DepartmentGroupId = group,
				PayloadJson = ShiftTemplatePayloads.Write(payload),
				CreatedByUserId = ctx.Actor.UserId,
				CreatedOnUtc = now,
				UpdatedByUserId = ctx.Actor.UserId,
				UpdatedOnUtc = now
			};

			var saved = await _templatesRepository.SaveOrUpdateAsync(template, cancellationToken, true);
			if (saved == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.Failed);

			Audit(ctx, AuditLogTypes.ShiftTemplateChanged, null, TemplateSnapshot(saved, "created"));
			return new RosterChangeOutcome { Id = saved.ShiftTemplateId, Applied = true };
		}

		public async Task<RosterChangeOutcome> SaveDefinitionTemplateAsync(RosterChangeActor actor, int shiftId, string name,
			CancellationToken cancellationToken = default)
		{
			var nameError = CheckName(name, out var cleanName);
			if (nameError != null)
				return RosterChangeOutcome.Fail(nameError);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var shift = await ShiftAsync(ctx, shiftId);
			if (shift == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (!ctx.Actor.Scope.CanManageShift(shift))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var times = ShiftTimes.Resolve(shift);
			var positions = new List<ShiftPosition>();
			try
			{
				positions = (await _shiftPositionsService.GetPositionsAsync(ctx.Actor.DepartmentId, shift.ShiftId) ?? new List<ShiftPosition>())
					.Where(x => x != null && !x.IsDeleted).ToList();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftId:{shift.ShiftId} positions for a shift template");
			}

			var payload = new ShiftDefinitionTemplatePayload
			{
				StartMinuteOfDay = times.StartMinute,
				DurationMinutes = times.DurationMinutes,
				StartTime = shift.StartTime,
				EndTime = shift.EndTime,
				Color = shift.Color,
				Code = shift.Code,
				AssignmentType = shift.AssignmentType,
				RequireApproval = shift.RequireApproval ?? false,
				Groups = (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null).Select(x => new ShiftDefinitionTemplateGroup
				{
					GroupId = x.DepartmentGroupId,
					Roles = (x.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null).Select(r => new ShiftDefinitionTemplateRole
					{
						RoleId = r.PersonnelRoleId,
						Required = r.Required,
						Optional = r.Optional
					}).ToList()
				}).ToList(),
				Positions = positions.OrderBy(x => x.SortOrder).Select(x => new ShiftDefinitionTemplatePosition
				{
					Name = x.Name,
					GroupId = x.DepartmentGroupId,
					RoleId = x.RequiredRoleId,
					UnitId = x.UnitId,
					MinimumCount = x.MinimumCount,
					IsRequired = x.IsRequired,
					QualificationMode = x.QualificationMode,
					ActiveFromMinute = x.ActiveFromMinute,
					ActiveToMinute = x.ActiveToMinute,
					SortOrder = x.SortOrder
				}).ToList()
			};

			// A group supervisor's template of a one-group shift belongs to that group (the group's other supervisors may manage it too).
			var groups = payload.Groups.Select(x => x.GroupId).Distinct().ToList();
			var now = DateTime.UtcNow;
			var template = new ShiftTemplate
			{
				DepartmentId = ctx.Actor.DepartmentId,
				Kind = (int)ShiftTemplateKinds.ShiftDefinition,
				Name = cleanName,
				ShiftId = null,
				DepartmentGroupId = !ctx.Actor.Scope.AllGroups && groups.Count == 1 ? groups[0] : (int?)null,
				PayloadJson = ShiftTemplatePayloads.Write(payload),
				CreatedByUserId = ctx.Actor.UserId,
				CreatedOnUtc = now,
				UpdatedByUserId = ctx.Actor.UserId,
				UpdatedOnUtc = now
			};

			var saved = await _templatesRepository.SaveOrUpdateAsync(template, cancellationToken, true);
			if (saved == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.Failed);

			Audit(ctx, AuditLogTypes.ShiftTemplateChanged, null, TemplateSnapshot(saved, "created"));
			return new RosterChangeOutcome { Id = saved.ShiftTemplateId, Applied = true };
		}

		public async Task<RosterChangeOutcome> RenameTemplateAsync(RosterChangeActor actor, int shiftTemplateId, string name,
			CancellationToken cancellationToken = default)
		{
			var nameError = CheckName(name, out var cleanName);
			if (nameError != null)
				return RosterChangeOutcome.Fail(nameError);

			return await ChangeTemplateAsync(actor, shiftTemplateId, "renamed", x => x.Name = cleanName, cancellationToken);
		}

		public Task<RosterChangeOutcome> DeleteTemplateAsync(RosterChangeActor actor, int shiftTemplateId, CancellationToken cancellationToken = default) =>
			ChangeTemplateAsync(actor, shiftTemplateId, "deleted", x => x.IsDeleted = true, cancellationToken);

		private async Task<RosterChangeOutcome> ChangeTemplateAsync(RosterChangeActor actor, int shiftTemplateId, string action, Action<ShiftTemplate> change,
			CancellationToken cancellationToken)
		{
			if (actor == null || actor.DepartmentId <= 0 || String.IsNullOrWhiteSpace(actor.UserId))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var template = await GetTemplateAsync(actor.DepartmentId, shiftTemplateId);
			if (template == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (!ShiftTemplatePayloads.CanManage(actor.Scope ?? ShiftManagementScope.None(), template, actor.UserId))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var before = TemplateSnapshot(template, null);
			change(template);
			template.UpdatedByUserId = actor.UserId;
			template.UpdatedOnUtc = DateTime.UtcNow;

			var saved = await _templatesRepository.SaveOrUpdateAsync(template, cancellationToken, true);
			if (saved == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.Failed);

			Audit(new Context { Actor = actor }, AuditLogTypes.ShiftTemplateChanged, before, TemplateSnapshot(saved, action));
			return new RosterChangeOutcome { Id = saved.ShiftTemplateId, Applied = true };
		}

		public Task<RosterChangeOutcome> PreviewApplyTemplateAsync(RosterChangeActor actor, RosterTemplateApplyRequest request,
			CancellationToken cancellationToken = default) =>
			ApplyTemplateCoreAsync(actor, request, false, cancellationToken);

		public Task<RosterChangeOutcome> ApplyTemplateAsync(RosterChangeActor actor, RosterTemplateApplyRequest request,
			CancellationToken cancellationToken = default) =>
			ApplyTemplateCoreAsync(actor, request, true, cancellationToken);

		private async Task<RosterChangeOutcome> ApplyTemplateCoreAsync(RosterChangeActor actor, RosterTemplateApplyRequest request, bool apply,
			CancellationToken cancellationToken)
		{
			if (request == null || !Enum.IsDefined(typeof(RosterApplyModes), request.Mode))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var template = await GetTemplateAsync(ctx.Actor.DepartmentId, request.ShiftTemplateId);
			if (template == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (template.Kind != (int)ShiftTemplateKinds.DayRoster)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var entries = new List<Seat>();
			foreach (var entry in ShiftTemplatePayloads.ReadDayRoster(template).Entries.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)))
			{
				var seat = new Seat { UserId = entry.UserId.Trim(), GroupId = NormalizeGroupId(entry.GroupId) };
				if (!entries.Any(x => x.Same(seat)))
					entries.Add(seat);
			}

			if (!entries.Any())
				return RosterChangeOutcome.Fail(RosterChangeReasons.EmptyTemplate);

			var shift = await ShiftAsync(ctx, request.ShiftId > 0 ? request.ShiftId : template.ShiftId ?? 0);
			if (shift == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (!ctx.Actor.Scope.CanSuperviseShift(shift))
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);

			var dates = Dates(request.Dates);
			var shape = CheckShape(request.Scope, dates, entries.Count);
			if (shape != null)
				return RosterChangeOutcome.Fail(shape);

			// Replace clears only what the template covers: its group, or the whole shift.
			bool Covered(int? groupId) => !template.DepartmentGroupId.HasValue || groupId == template.DepartmentGroupId;
			var replace = request.Mode == RosterApplyModes.Replace;
			var plan = new Plan(shift, request.Scope);

			if (request.Scope == RosterChangeScopes.FromThisDayOn)
			{
				var day = dates[0];
				var changes = entries.Select(x => RosterChange.Add(x.UserId, x.GroupId)).ToList();
				if (replace)
				{
					var standing = StandingRoster.On(shift.Personnel ?? new List<ShiftPerson>(), day)
						.Select(x => new Seat { UserId = x.UserId, GroupId = NormalizeGroupId(x.GroupId) });
					foreach (var seat in standing.Where(x => Covered(x.GroupId) && !entries.Any(e => e.Same(x))))
						if (!changes.Any(c => c.Kind == RosterChangeKinds.Remove && SameUser(c.UserId, seat.UserId) && c.FromGroupId == seat.GroupId))
							changes.Add(RosterChange.Remove(seat.UserId, seat.GroupId));
				}

				var error = PlanStanding(ctx, plan, day, changes);
				if (error != null)
					return RosterChangeOutcome.Fail(error);
			}
			else
			{
				var schedules = await SchedulesAsync(ctx, shift.ShiftId, dates.First(), dates.Last(), cancellationToken);
				foreach (var date in dates)
				{
					var schedule = DayOf(schedules, date);
					foreach (var seat in entries)
						plan.Items.Add(PlanDay(ctx, shift, date, schedule, RosterChange.Add(seat.UserId, seat.GroupId)));

					if (replace && schedule != null)
					{
						foreach (var seat in Seated(schedule.Roster).Where(x => Covered(x.GroupId) && !entries.Any(e => e.Same(x))))
							plan.Items.Add(PlanDay(ctx, shift, date, schedule, RosterChange.Remove(seat.UserId, seat.GroupId)));
					}
				}
			}

			if (plan.Items.Count > OperationLimit)
				return RosterChangeOutcome.Fail(RosterChangeReasons.TooMany);

			var outcome = await FinishAsync(ctx, plan, apply, request.LaborRuleReason, request.Note, SourceTemplate, request.Mode, cancellationToken);
			outcome.Id = template.ShiftTemplateId;
			return outcome;
		}

		public async Task<RosterChangeOutcome> CreateShiftFromTemplateAsync(RosterChangeActor actor, int shiftTemplateId, string name, List<DateTime> days,
			CancellationToken cancellationToken = default)
		{
			var nameError = CheckName(name, out var cleanName);
			if (nameError != null)
				return RosterChangeOutcome.Fail(nameError);

			var ctx = await ContextAsync(actor);
			if (ctx == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var template = await GetTemplateAsync(ctx.Actor.DepartmentId, shiftTemplateId);
			if (template == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotFound);

			if (template.Kind != (int)ShiftTemplateKinds.ShiftDefinition)
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var payload = ShiftTemplatePayloads.ReadDefinition(template);
			var dates = Dates(days);
			if (dates.Count > MaxNewShiftDays)
				return RosterChangeOutcome.Fail(RosterChangeReasons.TooMany);

			// Groups and roles that are gone since the template was saved are dropped.
			var groupIds = new HashSet<int>((await _departmentGroupsService.GetAllGroupsForDepartmentAsync(ctx.Actor.DepartmentId) ?? new List<DepartmentGroup>())
				.Where(x => x != null).Select(x => x.DepartmentGroupId));
			var roleIds = new HashSet<int>((await _personnelRolesService.GetRolesForDepartmentAsync(ctx.Actor.DepartmentId) ?? new List<PersonnelRole>())
				.Where(x => x != null).Select(x => x.PersonnelRoleId));

			var groups = new List<ShiftGroup>();
			foreach (var value in payload.Groups.Where(x => x != null && groupIds.Contains(x.GroupId)))
			{
				var group = groups.FirstOrDefault(x => x.DepartmentGroupId == value.GroupId);
				if (group == null)
					groups.Add(group = new ShiftGroup { DepartmentGroupId = value.GroupId, Roles = new Collection<ShiftGroupRole>() });

				foreach (var role in (value.Roles ?? new List<ShiftDefinitionTemplateRole>()).Where(x => x != null && roleIds.Contains(x.RoleId)))
				{
					if (group.Roles.All(x => x.PersonnelRoleId != role.RoleId))
						group.Roles.Add(new ShiftGroupRole { PersonnelRoleId = role.RoleId, Required = role.Required, Optional = role.Optional });
				}
			}

			var assignmentType = payload.AssignmentType == (int)ShiftAssignmentTypes.Signup ? (int)ShiftAssignmentTypes.Signup : (int)ShiftAssignmentTypes.Assigned;
			var scope = ctx.Actor.Scope;
			if (scope.SignupShiftsOnly)
			{
				// D21 (SF-12): a member who may only create sign-up shifts creates sign-up shifts.
				if (assignmentType != (int)ShiftAssignmentTypes.Signup)
					return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);
			}
			else if (!scope.IsSupervisor)
			{
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);
			}
			else if (!scope.AllGroups && (!groups.Any() || groups.Any(x => !scope.GroupIds.Contains(x.DepartmentGroupId))))
			{
				return RosterChangeOutcome.Fail(RosterChangeReasons.NotAllowed);
			}

			var startMinute = payload.StartMinuteOfDay;
			var duration = payload.DurationMinutes;
			if (!startMinute.HasValue || !duration.HasValue)
			{
				var fromText = ShiftTimes.FromText(payload.StartTime, payload.EndTime, null);
				startMinute = startMinute ?? fromText.StartMinute;
				duration = duration ?? fromText.DurationMinutes;
			}

			if (!ShiftTimes.IsValidStartMinute(startMinute.Value) || !ShiftTimes.IsValidDuration(duration.Value))
				return RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			var shift = new Shift
			{
				DepartmentId = ctx.Actor.DepartmentId,
				Name = cleanName,
				Code = payload.Code?.Trim(),
				Color = payload.Color?.Trim(),
				AssignmentType = assignmentType,
				ScheduleType = (int)ShiftScheduleTypes.Manual,
				RequireApproval = payload.RequireApproval,
				StartDay = dates.Any() ? dates.First() : ctx.LocalToday
			};
			ShiftTimes.Apply(shift, startMinute.Value, duration.Value, ctx.Department.Use24HourTime ?? false);

			if (groups.Any())
				shift.Groups = new Collection<ShiftGroup>(groups);

			if (dates.Any())
				shift.Days = new Collection<ShiftDay>(dates.Select(x => new ShiftDay { Day = x }).ToList());

			var saved = await _shiftsService.SaveShiftAsync(shift, cancellationToken);
			if (saved == null)
				return RosterChangeOutcome.Fail(RosterChangeReasons.Failed);

			var positions = 0;
			foreach (var value in payload.Positions.Where(x => x != null && !String.IsNullOrWhiteSpace(x.Name)))
			{
				if (value.GroupId.HasValue && !groups.Any(x => x.DepartmentGroupId == value.GroupId.Value))
					continue;

				try
				{
					var result = await _shiftPositionsService.SavePositionAsync(new ShiftPosition
					{
						DepartmentId = ctx.Actor.DepartmentId,
						ShiftId = saved.ShiftId,
						DepartmentGroupId = value.GroupId,
						Name = value.Name,
						RequiredRoleId = value.RoleId.HasValue && roleIds.Contains(value.RoleId.Value) ? value.RoleId : null,
						UnitId = value.UnitId,
						MinimumCount = value.MinimumCount,
						IsRequired = value.IsRequired,
						QualificationMode = value.QualificationMode,
						ActiveFromMinute = value.ActiveFromMinute,
						ActiveToMinute = value.ActiveToMinute,
						SortOrder = value.SortOrder
					}, ctx.Actor.UserId, cancellationToken);

					if (result != null && result.Succeeded)
						positions++;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"ShiftId:{saved.ShiftId} position from template {template.ShiftTemplateId}");
				}
			}

			return new RosterChangeOutcome { Id = saved.ShiftId, Applied = true };
		}

		private static string CheckName(string name, out string clean)
		{
			clean = name?.Trim();
			if (String.IsNullOrWhiteSpace(clean))
				return RosterChangeReasons.NameRequired;

			return clean.Length > ShiftTemplatePayloads.MaxNameLength ? RosterChangeReasons.NameTooLong : null;
		}

		/// <summary>The ShiftTemplateChanged snapshot: ids, kind, name and counts (no member names).</summary>
		private static string TemplateSnapshot(ShiftTemplate template, string action)
		{
			var day = template.Kind == (int)ShiftTemplateKinds.DayRoster ? ShiftTemplatePayloads.ReadDayRoster(template) : null;
			var definition = template.Kind == (int)ShiftTemplateKinds.ShiftDefinition ? ShiftTemplatePayloads.ReadDefinition(template) : null;

			return JsonConvert.SerializeObject(new
			{
				template.ShiftTemplateId,
				Kind = ((ShiftTemplateKinds)template.Kind).ToString(),
				template.Name,
				template.ShiftId,
				GroupId = template.DepartmentGroupId,
				EntryCount = day?.Entries?.Count ?? 0,
				GroupCount = definition?.Groups?.Count ?? 0,
				PositionCount = definition?.Positions?.Count ?? 0,
				template.IsDeleted,
				Action = action
			});
		}
	}
}
