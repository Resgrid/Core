using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 time off (shifts plan §4.7, D14, D45): the pure rules every page, the v4 API and the sweep decide through — windows,
	/// submission checks, hours, auto-approval, escalation, member cancellation — and who may decide, override and see details.
	/// </summary>
	[TestFixture]
	public class TimeOffRulesTests
	{
		private static readonly Department Department = new Department { DepartmentId = 1, TimeZone = "Eastern Standard Time" };

		private static readonly DateTime Now = new DateTime(2027, 3, 1, 15, 0, 0, DateTimeKind.Utc); // 10:00 local (EST)
		private static readonly DateTime Today = new DateTime(2027, 3, 1);

		private static TimeOffType Vacation() => new TimeOffType { TimeOffTypeId = 1, Name = "Vacation", RequiresApproval = true, MinNoticeHours = 72 };

		private static TimeOffType Sick() => new TimeOffType { TimeOffTypeId = 2, Name = "Sick", RequiresApproval = false, PausesTraining = true };

		private static TimeOffSubmitCheck Check(TimeOffType type, TimeOffWindow window, TimeOffPolicy policy = null) => new TimeOffSubmitCheck
		{
			Type = type,
			Policy = policy ?? TimeOffPolicy.BuiltIn(1),
			Window = window,
			NowUtc = Now,
			TodayLocal = Today,
			Blackouts = new List<TimeOffBlackout>(),
			MemberLiveRequests = new List<TimeOffRequest>()
		};

		#region Windows

		[Test]
		public void Whole_days_start_and_end_at_local_midnight_and_count_inclusive_days()
		{
			var window = TimeOffRules.WholeDays(new DateTime(2027, 3, 10), new DateTime(2027, 3, 12), Department);

			window.StartsOnUtc.Should().Be(new DateTime(2027, 3, 10, 5, 0, 0)); // EST midnight
			window.EndsOnUtc.Should().Be(new DateTime(2027, 3, 13, 5, 0, 0)); // exclusive
			window.Days.Should().Be(3);
			window.LocalDates().Should().Equal(new DateTime(2027, 3, 10), new DateTime(2027, 3, 11), new DateTime(2027, 3, 12));
			window.IsPartial.Should().BeFalse();
		}

		[Test]
		public void Slot_scopes_count_each_policy_group_on_its_own()
		{
			TimeOffRules.DayScope(null).Should().Be("day:0");
			TimeOffRules.DayScope(7).Should().Be("day:7");
			TimeOffRules.ShiftDayScope(55, null).Should().Be("shiftday:55:0");
			TimeOffRules.ShiftDayScope(55, 7).Should().NotBe(TimeOffRules.ShiftDayScope(55, 8));
		}

		[Test]
		public void A_shift_day_scope_names_its_shift_day_and_no_other_scope_does()
		{
			TimeOffRules.TryParseShiftDayScope(TimeOffRules.ShiftDayScope(55, null), out var id).Should().BeTrue();
			id.Should().Be(55);
			TimeOffRules.TryParseShiftDayScope(TimeOffRules.ShiftDayScope(1234, 7), out id).Should().BeTrue();
			id.Should().Be(1234);
			foreach (var other in new[] { TimeOffRules.DayScope(null), TimeOffRules.DayScope(7), "shiftday:", "shiftday::0", "shiftday:x:0", "shiftday:-5:0", "shiftday:55", null, "" })
				TimeOffRules.TryParseShiftDayScope(other, out _).Should().BeFalse(other ?? "null");
		}

		[Test]
		public void A_backwards_range_or_an_empty_partial_day_is_no_window()
		{
			TimeOffRules.WholeDays(new DateTime(2027, 3, 12), new DateTime(2027, 3, 10), Department).Should().BeNull();
			TimeOffRules.Partial(new DateTime(2027, 3, 10), TimeSpan.FromHours(14), TimeSpan.FromHours(9), Department).Should().BeNull();
			TimeOffRules.Partial(new DateTime(2027, 3, 10), TimeSpan.FromHours(9), TimeSpan.FromHours(25), Department).Should().BeNull();
		}

		[Test]
		public void A_partial_day_is_its_hours_and_the_stored_request_reads_back_as_the_same_day()
		{
			var window = TimeOffRules.Partial(new DateTime(2027, 3, 10), TimeSpan.FromHours(9), TimeSpan.FromHours(13), Department);

			window.IsPartial.Should().BeTrue();
			window.LengthHours.Should().Be(4m);
			var back = TimeOffRules.Of(new TimeOffRequest { StartsOnUtc = window.StartsOnUtc, EndsOnUtc = window.EndsOnUtc, IsPartial = true }, Department);
			back.FirstLocalDate.Should().Be(new DateTime(2027, 3, 10));
			back.LastLocalDate.Should().Be(new DateTime(2027, 3, 10));
		}

		#endregion Windows

		#region Validate

		[Test]
		public void A_clean_request_passes()
		{
			TimeOffRules.Validate(Check(Vacation(), TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(12), Department))).Should().Be(TimeOffRefusals.None);
		}

		[Test]
		public void Archived_types_partial_days_and_missing_reasons_are_refused()
		{
			var window = TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(10), Department);
			var archived = Vacation();
			archived.IsArchived = true;
			TimeOffRules.Validate(Check(archived, window)).Should().Be(TimeOffRefusals.TypeNotFound);

			var noPartial = Vacation();
			noPartial.AllowPartialDay = false;
			TimeOffRules.Validate(Check(noPartial, TimeOffRules.Partial(Today.AddDays(10), TimeSpan.FromHours(9), TimeSpan.FromHours(12), Department)))
				.Should().Be(TimeOffRefusals.PartialNotAllowed);

			var reasoned = Vacation();
			reasoned.RequiresReason = true;
			TimeOffRules.Validate(Check(reasoned, window)).Should().Be(TimeOffRefusals.ReasonRequired);
			var withReason = Check(reasoned, window);
			withReason.Reason = "Family wedding";
			TimeOffRules.Validate(withReason).Should().Be(TimeOffRefusals.None);
		}

		[Test]
		public void The_policy_caps_length_and_how_far_ahead()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			policy.MaxRequestDays = 5;
			policy.MaxAdvanceDays = 60;

			TimeOffRules.Validate(Check(Vacation(), TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(15), Department), policy)).Should().Be(TimeOffRefusals.TooLong);
			TimeOffRules.Validate(Check(Vacation(), TimeOffRules.WholeDays(Today.AddDays(61), Today.AddDays(61), Department), policy)).Should().Be(TimeOffRefusals.TooFarAhead);
			TimeOffRules.Validate(Check(Vacation(), TimeOffRules.WholeDays(Today.AddDays(60), Today.AddDays(64), Department), policy)).Should().Be(TimeOffRefusals.None);
		}

		[Test]
		public void Notice_applies_to_members_but_not_to_a_supervisor_recording_a_sick_call()
		{
			var tomorrow = TimeOffRules.WholeDays(Today.AddDays(1), Today.AddDays(1), Department);
			TimeOffRules.Validate(Check(Vacation(), tomorrow)).Should().Be(TimeOffRefusals.NotEnoughNotice);

			var recorded = Check(Vacation(), tomorrow);
			recorded.RecordedBySupervisor = true;
			TimeOffRules.Validate(recorded).Should().Be(TimeOffRefusals.None);
		}

		[Test]
		public void A_no_notice_type_may_be_recorded_after_the_fact_within_the_retro_limit()
		{
			TimeOffRules.Validate(Check(Sick(), TimeOffRules.WholeDays(Today.AddDays(-1), Today.AddDays(-1), Department))).Should().Be(TimeOffRefusals.None);
			TimeOffRules.Validate(Check(Sick(), TimeOffRules.WholeDays(Today.AddDays(-TimeOffRules.MaxRetroDays - 1), Today.AddDays(-TimeOffRules.MaxRetroDays - 1), Department)))
				.Should().Be(TimeOffRefusals.TooLate);
		}

		[Test]
		public void Blackouts_refuse_members_unless_the_type_is_exempt_or_a_supervisor_records_it()
		{
			var window = TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(12), Department);
			var check = Check(Vacation(), window);
			check.Blackouts = new[] { new TimeOffBlackout { StartDate = Today.AddDays(12), EndDate = Today.AddDays(14), Label = "Fair week" } };
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.Blackout);

			check.Type = Vacation();
			check.Type.ExemptFromLimits = true;
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.None);

			check.Type = Vacation();
			check.RecordedBySupervisor = true;
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.None);
		}

		[Test]
		public void Overlapping_live_time_off_is_refused_but_cancelled_or_denied_time_off_is_not()
		{
			var window = TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(12), Department);
			var other = TimeOffRules.WholeDays(Today.AddDays(12), Today.AddDays(13), Department);
			var check = Check(Vacation(), window);

			check.MemberLiveRequests = new[] { new TimeOffRequest { StartsOnUtc = other.StartsOnUtc, EndsOnUtc = other.EndsOnUtc, State = (int)TimeOffRequestStates.Pending } };
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.Overlaps);

			check.MemberLiveRequests = new[]
			{
				new TimeOffRequest { StartsOnUtc = other.StartsOnUtc, EndsOnUtc = other.EndsOnUtc, State = (int)TimeOffRequestStates.Cancelled },
				new TimeOffRequest { StartsOnUtc = other.StartsOnUtc, EndsOnUtc = other.EndsOnUtc, State = (int)TimeOffRequestStates.Denied }
			};
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.None);

			// Back to back is not an overlap (end exclusive).
			var next = TimeOffRules.WholeDays(Today.AddDays(13), Today.AddDays(14), Department);
			check.MemberLiveRequests = new[] { new TimeOffRequest { StartsOnUtc = next.StartsOnUtc, EndsOnUtc = next.EndsOnUtc, State = (int)TimeOffRequestStates.Approved } };
			TimeOffRules.Validate(check).Should().Be(TimeOffRefusals.None);
		}

		#endregion Validate

		#region Hours, approval, escalation, cancel

		[Test]
		public void Hours_are_the_rostered_overlap_or_the_window_itself_when_not_rostered()
		{
			var window = TimeOffRules.WholeDays(Today.AddDays(10), Today.AddDays(11), Department);
			var shiftStart = window.StartsOnUtc.AddHours(7); // 07:00 local
			var rostered = new[] { (shiftStart, shiftStart.AddHours(24)), (shiftStart.AddDays(1), shiftStart.AddDays(1).AddHours(24)) };

			// The second 24h shift runs past the window's end: only its first 17 hours are off.
			TimeOffRules.MeasureHours(window, rostered).Should().Be((24m + 17m, 2));
			TimeOffRules.MeasureHours(window, Array.Empty<(DateTime, DateTime)>()).Should().Be((48m, 0));
		}

		[Test]
		public void Auto_approval_needs_a_type_without_approval_or_a_request_inside_the_threshold()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			TimeOffRules.AutoApproves(Sick(), policy, 100m).Should().BeTrue();
			TimeOffRules.AutoApproves(Vacation(), policy, 1m).Should().BeFalse("no threshold set");
			policy.AutoApproveMaxHours = 8m;
			TimeOffRules.AutoApproves(Vacation(), policy, 8m).Should().BeTrue();
			TimeOffRules.AutoApproves(Vacation(), policy, 8.5m).Should().BeFalse();
		}

		[Test]
		public void Escalation_is_due_once_after_the_policy_hours_in_supervisors_mode()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			policy.EscalateAfterHours = 48;
			var request = new TimeOffRequest { State = (int)TimeOffRequestStates.Pending, ApprovalMode = (int)TimeOffApprovalModes.Supervisors, SubmittedOn = Now.AddHours(-49) };

			TimeOffRules.EscalationDue(request, policy, Now).Should().BeTrue();
			TimeOffRules.EscalationDue(request, policy, Now.AddHours(-2)).Should().BeFalse();
			request.EscalatedOn = Now.AddHours(-1);
			TimeOffRules.EscalationDue(request, policy, Now).Should().BeFalse("backups are told once");
			request.EscalatedOn = null;
			request.ApprovalMode = (int)TimeOffApprovalModes.ApprovalChain;
			TimeOffRules.EscalationDue(request, policy, Now).Should().BeFalse("the approval chain escalates on its own");
		}

		[Test]
		public void A_member_withdraws_pending_time_off_anytime_and_cancels_approved_time_off_only_inside_the_window()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			policy.MemberCancelUntilHours = 24;
			var pending = new TimeOffRequest { State = (int)TimeOffRequestStates.Pending, StartsOnUtc = Now.AddHours(1), EndsOnUtc = Now.AddHours(9) };
			TimeOffRules.CanMemberCancel(pending, policy, Now).Should().Be(TimeOffRefusals.None);

			var approved = new TimeOffRequest { State = (int)TimeOffRequestStates.Approved, StartsOnUtc = Now.AddHours(30), EndsOnUtc = Now.AddHours(40) };
			TimeOffRules.CanMemberCancel(approved, policy, Now).Should().Be(TimeOffRefusals.None);
			TimeOffRules.CanMemberCancel(approved, policy, Now.AddHours(10)).Should().Be(TimeOffRefusals.TooLate);
			TimeOffRules.CanMemberCancel(approved, policy, Now.AddHours(31)).Should().Be(TimeOffRefusals.TooLate, "it already started");

			policy.MemberCancelUntilHours = null;
			TimeOffRules.CanMemberCancel(approved, policy, Now).Should().Be(TimeOffRefusals.NotAllowed, "the policy lets only approvers cancel");
		}

		[Test]
		public void Only_running_approved_time_off_can_end_early()
		{
			var running = new TimeOffRequest { State = (int)TimeOffRequestStates.Approved, StartsOnUtc = Now.AddHours(-5), EndsOnUtc = Now.AddHours(5) };
			TimeOffRules.CanEndEarly(running, Now).Should().BeTrue();
			TimeOffRules.CanEndEarly(running, Now.AddHours(-6)).Should().BeFalse("not started");
			running.State = (int)TimeOffRequestStates.Pending;
			TimeOffRules.CanEndEarly(running, Now).Should().BeFalse();
		}

		#endregion Hours, approval, escalation, cancel

		#region Authority

		private const string MemberId = "member";

		private static TimeOffRequest Request(bool chain = false) => new TimeOffRequest
		{
			UserId = MemberId,
			State = (int)TimeOffRequestStates.Pending,
			ApprovalMode = (int)(chain ? TimeOffApprovalModes.ApprovalChain : TimeOffApprovalModes.Supervisors),
			ApprovalRequestId = chain ? 900 : (int?)null
		};

		private static TimeOffActor Actor(string userId, int? group = 5, bool admin = false, int[] adminOf = null, int[] roles = null, bool holds = false, bool locked = false) =>
			new TimeOffActor
			{
				UserId = userId, GroupId = group, IsDepartmentAdmin = admin, AdminOfGroupIds = new HashSet<int>(adminOf ?? Array.Empty<int>()),
				RoleIds = new HashSet<int>(roles ?? Array.Empty<int>()), HoldsApproveTimeOff = holds, ApproveTimeOffLockedToGroup = locked
			};

		[Test]
		public void Policy_approvers_are_department_admins_the_members_group_admins_when_allowed_and_the_approver_roles()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			policy.SetApproverRoleIds(new[] { 31 });

			TimeOffAuthority.IsPolicyApprover(Actor("a", admin: true), policy, 5).Should().BeTrue();
			TimeOffAuthority.IsPolicyApprover(Actor("g", adminOf: new[] { 5 }), policy, 5).Should().BeTrue();
			TimeOffAuthority.IsPolicyApprover(Actor("g", adminOf: new[] { 6 }), policy, 5).Should().BeFalse("admin of another group");
			TimeOffAuthority.IsPolicyApprover(Actor("r", roles: new[] { 31 }), policy, 5).Should().BeTrue();
			TimeOffAuthority.IsPolicyApprover(Actor("x", roles: new[] { 32 }), policy, 5).Should().BeFalse();

			policy.GroupAdminsApprove = false;
			TimeOffAuthority.IsPolicyApprover(Actor("g", adminOf: new[] { 5 }), policy, 5).Should().BeFalse();
		}

		[Test]
		public void Nobody_but_a_department_admin_decides_their_own_time_off()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			var request = Request();

			TimeOffAuthority.DecideRights(Actor(MemberId, adminOf: new[] { 5 }, holds: true), request, policy, 5).Should().Be(TimeOffDecideRights.None);
			TimeOffAuthority.IsRefusedSelfApproval(Actor(MemberId, holds: true), request).Should().BeTrue();
			TimeOffAuthority.DecideRights(Actor(MemberId, admin: true), request, policy, 5).Should().Be(TimeOffDecideRights.OutsideChain, "audited");
			TimeOffAuthority.IsRefusedSelfApproval(Actor(MemberId, admin: true), request).Should().BeFalse();
		}

		[Test]
		public void A_chain_routed_request_is_decided_by_the_chain_or_an_Approve_Time_Off_holder_outside_it()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			var groupAdmin = Actor("g", adminOf: new[] { 5 });

			TimeOffAuthority.DecideRights(groupAdmin, Request(), policy, 5).Should().Be(TimeOffDecideRights.InPolicy);
			TimeOffAuthority.DecideRights(groupAdmin, Request(chain: true), policy, 5).Should().Be(TimeOffDecideRights.None);
			TimeOffAuthority.DecideRights(Actor("h", group: 9, holds: true), Request(chain: true), policy, 5).Should().Be(TimeOffDecideRights.OutsideChain);
			TimeOffAuthority.DecideRights(Actor("x", group: 9), Request(), policy, 5).Should().Be(TimeOffDecideRights.None);
		}

		[Test]
		public void The_group_lock_limits_an_Approve_Time_Off_holder_to_their_own_group()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			TimeOffAuthority.CanOverride(Actor("h", group: 5, holds: true, locked: true), 5).Should().BeTrue();
			TimeOffAuthority.CanOverride(Actor("h", group: 9, holds: true, locked: true), 5).Should().BeFalse();
			TimeOffAuthority.CanOverride(Actor("h", group: 9, holds: true, locked: true), null).Should().BeFalse("a member in no group is outside every group");
			TimeOffAuthority.CanOverride(Actor("h", group: 9, holds: true), 5).Should().BeTrue();
			TimeOffAuthority.DecideRights(Actor("h", group: 9, holds: true, locked: true), Request(), policy, 5).Should().Be(TimeOffDecideRights.None);
		}

		[Test]
		public void Only_the_member_approvers_and_holders_see_the_type_and_reason_everyone_else_sees_Off()
		{
			var policy = TimeOffPolicy.BuiltIn(1);
			var request = Request();

			TimeOffAuthority.SeesDetails(Actor(MemberId), request, policy, 5).Should().BeTrue();
			TimeOffAuthority.SeesDetails(Actor("g", adminOf: new[] { 5 }), request, policy, 5).Should().BeTrue();
			TimeOffAuthority.SeesDetails(Actor("h", group: 9, holds: true), request, policy, 5).Should().BeTrue();
			TimeOffAuthority.SeesDetails(Actor("peer", group: 5), request, policy, 5).Should().BeFalse();
			TimeOffAuthority.CanRecordFor(Actor("peer", group: 5), policy, 5).Should().BeFalse();
			TimeOffAuthority.CanRecordFor(Actor("g", adminOf: new[] { 5 }), policy, 5).Should().BeTrue();
		}

		#endregion Authority

		#region Roster and permission

		[Test]
		public void A_rostered_member_on_leave_is_not_on_duty()
		{
			new ShiftDayRosterEntry().IsOnDuty().Should().BeTrue();
			new ShiftDayRosterEntry { OnLeave = true }.IsOnDuty().Should().BeFalse();
			new ShiftDayRosterEntry { ApprovalPending = true }.IsOnDuty().Should().BeFalse();
		}

		[Test]
		public void Approve_Time_Off_defaults_to_department_admins_offers_the_group_lock_and_never_everyone()
		{
			var descriptor = TimeOffPermissionCatalog.Get(PermissionTypes.ApproveTimeOff);

			descriptor.Should().NotBeNull();
			descriptor.NoRowDefault.Should().Be(PermissionActions.DepartmentAdminsOnly);
			descriptor.LockToGroupMeaningful.Should().BeTrue();
			descriptor.EveryoneOffered.Should().BeFalse();
			TimeOffPermissionCatalog.All.Select(d => d.Type).Should().Equal(PermissionTypes.ApproveTimeOff);
		}

		#endregion Roster and permission
	}
}
