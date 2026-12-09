using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Result = Resgrid.Model.ShiftActionResult<Resgrid.Model.ShiftSignup>;

namespace Resgrid.Services
{
	/// <summary>All contenders for a day read capacity after taking the same database lock.
	/// The caller publishes roster notifications only after the admission returns.</summary>
	public sealed class ShiftAdmissionService : IShiftAdmissionService
	{
		private readonly IUnitOfWork _work;
		private readonly IShiftDaysRepository _days;
		private readonly IShiftSignupRepository _signups;
		private readonly Lazy<IRosterService> _roster;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentSettingsService _settings;
		private readonly IPersonnelRolesService _roles;
		private readonly Lazy<ILaborRulesService> _labor;
		private readonly Lazy<IAuthorizationService> _authorization;

		public ShiftAdmissionService(IUnitOfWork work, IShiftDaysRepository days, IShiftSignupRepository signups, Lazy<IRosterService> roster,
			IDepartmentsService departments, IDepartmentSettingsService settings, IPersonnelRolesService roles, Lazy<ILaborRulesService> labor, Lazy<IAuthorizationService> authorization)
		{
			_work = work;
			_days = days;
			_signups = signups;
			_roster = roster;
			_departments = departments;
			_settings = settings;
			_roles = roles;
			_labor = labor;
			_authorization = authorization;
		}

		// Scoped with the unit of work. A vacancy claim can contain an admission. Publish only
		// after the outer claim commits, so a refused fill never sends an assignment notice.
		private List<Func<Task>> _afterCommit;
		private (StaffingVacancy Vacancy, string Member)? _vacancy;
		private (DateTime? Start, DateTime? End) _assignmentWindow;

		public Task AfterCommitAsync(Func<Task> publish)
		{
			if (_afterCommit == null) return publish();
			_afterCommit.Add(publish);
			return Task.CompletedTask;
		}

		public Task<bool> TryFillAsync(StaffingVacancy vacancy, string member, Func<Task<bool>> fill, CancellationToken cancellationToken) =>
			CommitTogetherAsync(async () =>
			{
				_vacancy = (vacancy, member);
				_assignmentWindow = (vacancy.StartsOnUtc, vacancy.EndsOnUtc);
				if (vacancy.ShiftDayId.HasValue)
				{
					await _days.LockForAdmissionAsync(vacancy.ShiftDayId.Value, cancellationToken);
					if (!await _days.LockMemberForAdmissionAsync(vacancy.DepartmentId, member, wait: true, cancellationToken))
						return false;
				}
				return await fill();
			}, cancellationToken);

		public async Task<Result> MoveAsync(int dayId, int? fromGroup, string member, string actor, Func<Task<Result>> move, CancellationToken cancellationToken)
		{
			Result result = null;
			await CommitTogetherAsync(async () =>
			{
				await _days.LockForAdmissionAsync(dayId, cancellationToken);
				var day = await _roster.Value.GetScheduleForDayAsync(dayId, cancellationToken: cancellationToken);
				if (day?.Shift == null)
					result = Result.Fail(ShiftActionErrors.NotFound);
				else if (!await CanAssignAsync(day, fromGroup, member, actor))
					result = Result.Fail(ShiftActionErrors.NotAllowed);
				else
				{
					var source = day.Roster.FirstOrDefault(x => Same(x.UserId, member) && x.DepartmentGroupId == fromGroup);
					if (source == null)
						result = Result.Fail(ShiftActionErrors.NotOnShift);
					else
					{
						_assignmentWindow = (source.AssignedStartsOnUtc, source.AssignedEndsOnUtc);
						result = await move();
					}
				}
				return result.Success;
			}, cancellationToken);
			return result;
		}

		private async Task<bool> CommitTogetherAsync(Func<Task<bool>> write, CancellationToken cancellationToken)
		{
			if (_work.Transaction != null || _afterCommit != null)
				throw new InvalidOperationException("A compound shift change must own its transaction.");
			var notifications = new List<Func<Task>>();
			await _work.CreateOrGetConnectionAsync(cancellationToken);
			_afterCommit = notifications;
			try
			{
				if (!await write())
				{
					_work.DiscardChanges();
					return false;
				}
				cancellationToken.ThrowIfCancellationRequested();
				_work.CommitChanges();
			}
			catch
			{
				_work.DiscardChanges();
				throw;
			}
			finally { _afterCommit = null; _vacancy = null; _assignmentWindow = default; }

			foreach (var notify in notifications)
			{
				try { await notify(); }
				catch (Exception ex) { Framework.Logging.LogException(ex, "Post-commit shift notification failed."); }
			}
			return true;
		}

		public async Task<(ShiftDaySchedule Schedule, Result Result)> AdmitAsync(int dayId, int? groupId, string userId,
			ShiftAdmissionKind kind, string actor, string reason, CancellationToken cancellationToken)
		{
			if (!Enum.IsDefined(kind) || (kind != ShiftAdmissionKind.Promote && string.IsNullOrWhiteSpace(userId)))
				return (null, Result.Fail(ShiftActionErrors.InvalidRequest));

			var owns = _work.Transaction == null && _afterCommit == null;
			ShiftDaySchedule schedule;
			Result result;
			await _work.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await _days.LockForAdmissionAsync(dayId, cancellationToken);
				schedule = await _roster.Value.GetScheduleForDayAsync(dayId, cancellationToken: cancellationToken);
				result = schedule?.Shift == null || schedule.Day == null
					? Result.Fail(ShiftActionErrors.NotFound)
					: await DecideAsync(schedule, groupId > 0 ? groupId : null, userId, kind, actor, reason, cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				if (owns) _work.CommitChanges();
			}
			catch
			{
				if (owns) _work.DiscardChanges();
				throw;
			}

			if (result.Success && result.LaborGate?.RecordsOverride == true)
				await AfterCommitAsync(async () => { result.RecordedOverrides = await _labor.Value.CompleteGateAsync(result.LaborGate, actor, CancellationToken.None); });
			return (schedule, result);
		}

		private async Task<Result> DecideAsync(ShiftDaySchedule day, int? groupId, string userId, ShiftAdmissionKind kind,
			string actor, string reason, CancellationToken token)
		{
			var shift = day.Shift;
			var departmentId = shift.DepartmentId;
			var assigning = kind == ShiftAdmissionKind.Assign;
			var promoting = kind == ShiftAdmissionKind.Promote;
			var joining = kind == ShiftAdmissionKind.JoinWaitlist;
			var waiting = ShiftsService.WaitlistRows(day);
			if (kind == ShiftAdmissionKind.LeaveWaitlist)
			{
				var leaving = waiting.Where(x => Same(x.UserId, userId) && (!groupId.HasValue || x.DepartmentGroupId == groupId)).ToList();
				if (leaving.Count == 0) return Result.Fail(ShiftActionErrors.NotOnWaitlist);
				foreach (var row in leaving) await _signups.DeleteAsync(row, token);
				return Result.Ok(leaving[0]);
			}

			if (ShiftsService.IsOver(day)) return Result.Fail(ShiftActionErrors.DayInPast);
			var groupError = ShiftsService.ValidateGroup(shift, groupId, !assigning);
			if (groupError != ShiftActionErrors.None) return Result.Fail(groupError);
			if (!assigning && !groupId.HasValue && shift.AssignmentType != (int)ShiftAssignmentTypes.Signup)
				return Result.Fail(ShiftActionErrors.InvalidRequest);

			if (assigning && !await CanAssignAsync(day, groupId, userId, actor))
				return Result.Fail(ShiftActionErrors.NotAllowed);

			var queue = waiting.Where(x => x.DepartmentGroupId == groupId).ToList();
			if (promoting && queue.Count == 0) return Result.Fail(ShiftActionErrors.NotOnWaitlist);
			var group = shift.Groups?.FirstOrDefault(x => x.DepartmentGroupId == groupId);
			var eligibility = new ShiftSignupEligibility { Group = group, Roster = day.Roster };
			if (!assigning && ShiftSignupEligibility.SlotsByRole(group).Count > 0)
			{
				eligibility.AllowOverSignup = await _settings.GetAllowShiftOverSignupAsync(departmentId);
				var roles = await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId);
				foreach (var pair in roles ?? new Dictionary<string, List<PersonnelRole>>())
					eligibility.RoleIdsByUser[pair.Key] = (pair.Value ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId).ToList();
			}

			// Only an explicit assignment from an authorized staffing workflow may bypass role and capacity limits.
			// A promotion acts as the waiting member, never as the supervisor who opened the slot.
			var queuedByMember = queue.ToLookup(x => x.UserId, StringComparer.OrdinalIgnoreCase);
			var candidates = promoting ? queuedByMember.Select(x => x.Key) : new[] { userId };
			foreach (var member in candidates)
			{
				token.ThrowIfCancellationRequested();
				var queued = queuedByMember[member];
				var placements = day.Roster.Where(x => Same(x.UserId, member)).ToList();
				var here = placements.Where(x => x.DepartmentGroupId == groupId).ToList();
				if (promoting && here.Count > 0)
				{
					foreach (var stale in queued) await _signups.DeleteAsync(stale, token);
					continue;
				}
				if (assigning && here.Any(x => x.IsOnDuty()))
				{
					if (_vacancy.HasValue && !here.Any(x => x.IsOnDuty() &&
						(x.AssignedStartsOnUtc ?? day.StartsOnUtc) <= _assignmentWindow.Start &&
						(x.AssignedEndsOnUtc ?? day.EndsOnUtc) >= _assignmentWindow.End))
						return Result.Fail(ShiftActionErrors.NotEligible);
					return Result.Fail(ShiftActionErrors.AlreadyOnRoster);
				}
				if (!assigning && placements.Count > 0 && (here.Count > 0 || !await _settings.GetAllowSignupsForMultipleShiftGroupsAsync(departmentId)))
				{
					if (promoting) continue;
					return Result.Fail(joining && here.Count > 0 ? ShiftActionErrors.AlreadyOnRoster : ShiftActionErrors.AlreadySignedUp);
				}
				if (!DepartmentMemberStateHelper.IsCurrentMember(await _departments.GetDepartmentMemberAsync(member, departmentId, true), departmentId))
				{
					if (promoting) continue;
					return Result.Fail(ShiftActionErrors.NotAllowed);
				}

				var fit = assigning ? ShiftActionErrors.None : eligibility.Check(member);
				if (joining)
				{
					if (queued.Any()) return Result.Fail(ShiftActionErrors.AlreadyWaitlisted);
					if (fit == ShiftActionErrors.None) return Result.Fail(ShiftActionErrors.SeatAvailable);
					if (fit != ShiftActionErrors.GroupFull) return Result.Fail(fit);
				}
				else if (fit != ShiftActionErrors.None)
				{
					if (promoting) continue;
					return Result.Fail(fit);
				}

				var gate = LaborRuleGate.Open;
				// The vacancy claim already checks its own window under the same member lock.
				if (!joining && !(assigning && _vacancy.HasValue))
				{
					// Promotion can hold locks for multiple candidates. Never wait on a second candidate's lock.
					var locked = await _days.LockMemberForAdmissionAsync(departmentId, member, wait: !promoting, token);
					if (!locked)
						return Result.Fail(ShiftActionErrors.RetryAdmission);
					gate = await CheckLaborAsync(day, member, assigning, assigning ? actor : member, promoting ? null : reason, token);
					if (promoting && gate.Items.Any(i => i.Result?.CheckFailed == true))
						return Result.Fail(ShiftActionErrors.RetryAdmission);
				}
				if (!gate.Proceeds)
				{
					if (promoting) continue;
					return new Result { Error = ShiftActionErrors.NotAllowed, LaborGate = gate };
				}

				var saved = await SaveAsync(day, groupId, member, actor, kind, queued, token);
				return new Result { Item = saved, LaborGate = gate };
			}
			return Result.Fail(ShiftActionErrors.NotEligible);
		}

		private async Task<bool> CanAssignAsync(ShiftDaySchedule day, int? groupId, string member, string actor)
		{
			// Callback authority is restricted to the claimed seat. A deleted group may fall back
			// to an ungrouped assignment only when the shift itself no longer has groups.
			if (_vacancy is { } seat)
				return seat.Vacancy.DepartmentId == day.Shift.DepartmentId && seat.Vacancy.ShiftDayId == day.Day.ShiftDayId && Same(seat.Member, member)
					&& (seat.Vacancy.DepartmentGroupId == groupId || (!groupId.HasValue && day.Shift.Groups?.Any() != true));

			var scope = await _authorization.Value.GetShiftManagementScopeAsync(actor, day.Shift.DepartmentId);
			return scope?.CanManageShiftGroup(day.Shift, groupId) == true;
		}

		private async Task<ShiftSignup> SaveAsync(ShiftDaySchedule day, int? groupId, string member, string actor,
			ShiftAdmissionKind kind, IEnumerable<ShiftSignup> queued, CancellationToken token)
		{
			var assigning = kind == ShiftAdmissionKind.Assign;
			var joining = kind == ShiftAdmissionKind.JoinWaitlist;
			var now = DateTime.UtcNow;
			var existing = day.Signups.Where(x => Same(x.UserId, member) && x.DepartmentGroupId == groupId).ToList();
			var signup = assigning ? existing.FirstOrDefault(x => x.ApprovalPending && !x.Denied) : null;
			signup ??= queued.FirstOrDefault();
			if (assigning) signup ??= existing.FirstOrDefault(x => x.Denied);
			signup ??= new ShiftSignup { ShiftId = day.Shift.ShiftId, ShiftDay = day.Day.Day, UserId = member, SignupTimestamp = now, DepartmentGroupId = groupId };
			if (kind == ShiftAdmissionKind.Signup)
				signup.SignupTimestamp = now;
			signup.Kind = (int)(joining ? ShiftSignupKinds.Waitlist : assigning && !string.IsNullOrWhiteSpace(actor) && !Same(actor, member)
				? ShiftSignupKinds.SupervisorAssigned : ShiftSignupKinds.Signup);
			signup.Denied = joining;
			signup.ApprovalPending = !joining && !assigning && day.Shift.RequireApproval == true;
			signup.AssignedByUserId = signup.ReviewedByUserId = assigning ? actor : null;
			signup.ReviewedOn = assigning ? now : null;
			signup.ReviewNote = null;
			if (assigning)
			{
				signup.AssignedStartsOnUtc = _assignmentWindow.Start;
				signup.AssignedEndsOnUtc = _assignmentWindow.End;
			}
			var saved = await _signups.SaveOrUpdateAsync(signup, token, true) ?? throw new InvalidOperationException("Shift signup was not saved.");
			foreach (var stale in queued.Where(x => x.ShiftSignupId != saved.ShiftSignupId))
				await _signups.DeleteAsync(stale, token);
			return saved;
		}

		private Task<LaborRuleGate> CheckLaborAsync(ShiftDaySchedule day, string member, bool assigning, string actor, string reason, CancellationToken token)
		{
			var input = new LaborRuleCheckInput
			{
				DepartmentId = day.Shift.DepartmentId, UserId = member, ShiftDayId = day.Day.ShiftDayId,
				Point = assigning ? LaborRulePoints.Assign : LaborRulePoints.SignUp,
				StartsOnUtc = _assignmentWindow.Start ?? day.StartsOnUtc, EndsOnUtc = _assignmentWindow.End ?? day.EndsOnUtc,
				SubjectKind = LaborRulesService.SubjectShiftDay, SubjectId = day.Day.ShiftDayId.ToString(CultureInfo.InvariantCulture)
			};
			return _labor.Value.GateAsync(new[] { input }, actor, reason, token);
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}
}
