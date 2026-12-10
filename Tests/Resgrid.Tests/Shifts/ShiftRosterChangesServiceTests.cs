using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM2 bulk roster changes, copy and templates (<see cref="ShiftRosterChangesService"/>): previews write nothing, re-runs find
	/// the work done, group admins act on their groups only, templates re-check every id, a labor gate that does not proceed refuses the apply.
	/// </summary>
	[TestFixture]
	public class ShiftRosterChangesServiceTests
	{
		private const int DepartmentId = 1;
		private const int ShiftId = 10;
		private const int SignupShiftId = 11;
		private const int OtherDepartmentShiftId = 30;
		private const int StationA = 100;
		private const int StationB = 200;
		private const int Medic = 1;

		private Mock<IShiftsService> _shiftsService;
		private Mock<IRosterService> _rosterService;
		private Mock<IShiftTemplatesRepository> _templates;
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<ILaborRulesService> _laborRules;
		private Mock<IEventAggregator> _eventAggregator;

		private Shift _shift;
		private Shift _signupShift;
		private List<ShiftDaySchedule> _schedules;
		private DateTime _day1;
		private DateTime _day2;
		private ShiftRosterPolicy _policy;
		private ShiftRosterChangesService _service;

		[SetUp]
		public void SetUp()
		{
			_shiftsService = new Mock<IShiftsService>();
			_rosterService = new Mock<IRosterService>();
			_templates = new Mock<IShiftTemplatesRepository>();
			_departmentsService = new Mock<IDepartmentsService>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_laborRules = new Mock<ILaborRulesService>();
			_eventAggregator = new Mock<IEventAggregator>();
			_policy = new ShiftRosterPolicy();

			_day1 = DateTime.UtcNow.Date.AddDays(3);
			_day2 = _day1.AddDays(1);

			_shift = new Shift
			{
				ShiftId = ShiftId,
				DepartmentId = DepartmentId,
				AssignmentType = (int)ShiftAssignmentTypes.Assigned,
				StartTime = "07:00",
				EndTime = "19:00",
				Groups = new List<ShiftGroup>
				{
					new ShiftGroup
					{
						ShiftGroupId = 1, ShiftId = ShiftId, DepartmentGroupId = StationA,
						Roles = new List<ShiftGroupRole> { new ShiftGroupRole { ShiftGroupId = 1, PersonnelRoleId = Medic, Required = 1 } }
					},
					new ShiftGroup { ShiftGroupId = 2, ShiftId = ShiftId, DepartmentGroupId = StationB, Roles = new List<ShiftGroupRole>() }
				},
				Personnel = new List<ShiftPerson>
				{
					new ShiftPerson { ShiftPersonId = 1, ShiftId = ShiftId, UserId = "a", GroupId = StationA }
				}
			};
			_signupShift = new Shift
			{
				ShiftId = SignupShiftId,
				DepartmentId = DepartmentId,
				AssignmentType = (int)ShiftAssignmentTypes.Signup,
				Groups = new List<ShiftGroup> { new ShiftGroup { ShiftGroupId = 3, ShiftId = SignupShiftId, DepartmentGroupId = StationA } },
				Personnel = new List<ShiftPerson>()
			};

			_schedules = new List<ShiftDaySchedule>
			{
				Schedule(501, _day1, Entry("a", StationA)),
				Schedule(502, _day2, Entry("c", StationA))
			};

			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			_departmentsService.Setup(x => x.GetAllMembersForDepartmentUnlimitedAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<DepartmentMember>
			{
				Member("a"), Member("b"), Member("c"), Member("p"),
				new DepartmentMember { UserId = "gone", DepartmentId = DepartmentId, IsDeleted = true }
			});
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				{ "a", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Medic } } },
				{ "b", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Medic } } }
			});
			_rosterService.Setup(x => x.GetPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _policy);
			_rosterService.Setup(x => x.GetSchedulesForLocalDatesAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(),
					It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, int? shiftId, RosterChecks __, CancellationToken ___) =>
					_schedules.Where(x => x.Shift.ShiftId == (shiftId ?? x.Shift.ShiftId) && x.Day.Day.Date >= from.Date && x.Day.Day.Date <= to.Date).ToList());
			_rosterService.Setup(x => x.GetScheduleForDayAsync(It.IsAny<int>(), It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int id, RosterChecks _, CancellationToken __) => _schedules.FirstOrDefault(x => x.Day.ShiftDayId == id));

			_shiftsService.Setup(x => x.GetShiftByIdAsync(ShiftId)).ReturnsAsync(() => _shift);
			_shiftsService.Setup(x => x.GetShiftByIdAsync(SignupShiftId)).ReturnsAsync(() => _signupShift);
			_shiftsService.Setup(x => x.GetShiftByIdAsync(OtherDepartmentShiftId)).ReturnsAsync(new Shift { ShiftId = OtherDepartmentShiftId, DepartmentId = 2 });
			_shiftsService.Setup(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup()));
			_shiftsService.Setup(x => x.RemoveUserFromShiftDayGroupAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<bool>.Ok(true));
			_shiftsService.Setup(x => x.ChangeStandingRosterAsync(ShiftId, It.IsAny<DateTime>(), It.IsAny<IReadOnlyList<RosterChange>>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<StandingRosterEdit>.Ok(new StandingRosterEdit()));

			_service = new ShiftRosterChangesService(_shiftsService.Object, _rosterService.Object, _templates.Object, _departmentsService.Object,
				new Mock<IDepartmentGroupsService>().Object, _personnelRolesService.Object, _laborRules.Object, new Mock<IShiftPositionsService>().Object,
				_eventAggregator.Object);
		}

		private static DepartmentMember Member(string userId) => new DepartmentMember { UserId = userId, DepartmentId = DepartmentId };

		private static ShiftDayRosterEntry Entry(string userId, int? groupId, bool pending = false) =>
			new ShiftDayRosterEntry { UserId = userId, DepartmentGroupId = groupId, ApprovalPending = pending };

		private ShiftDaySchedule Schedule(int shiftDayId, DateTime day, params ShiftDayRosterEntry[] roster) => new ShiftDaySchedule
		{
			Shift = _shift,
			Day = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = ShiftId, Day = day },
			StartsOnUtc = day.AddHours(7),
			EndsOnUtc = day.AddHours(19),
			Roster = roster.ToList()
		};

		private static RosterChangeActor Admin() =>
			new RosterChangeActor { DepartmentId = DepartmentId, UserId = "admin", Scope = new ShiftManagementScope { AllGroups = true } };

		private static RosterChangeActor GroupAdmin(int groupId) =>
			new RosterChangeActor { DepartmentId = DepartmentId, UserId = "lead", Scope = new ShiftManagementScope { GroupIds = new HashSet<int> { groupId } } };

		private RosterChangeRequest DayOnly(params RosterChange[] changes) => new RosterChangeRequest
		{
			ShiftId = ShiftId,
			Scope = RosterChangeScopes.DayOnly,
			Dates = new List<DateTime> { _day1, _day2 },
			Changes = changes.ToList()
		};

		private RosterChangeRequest FromDay(DateTime day, params RosterChange[] changes) => new RosterChangeRequest
		{
			ShiftId = ShiftId,
			Scope = RosterChangeScopes.FromThisDayOn,
			Dates = new List<DateTime> { day },
			Changes = changes.ToList()
		};

		private void NothingWritten()
		{
			_shiftsService.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.Never);
			_shiftsService.Verify(x => x.ChangeStandingRosterAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyList<RosterChange>>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		#region Bulk: day only

		[Test]
		public async Task Preview_plans_every_change_on_every_day_and_writes_nothing()
		{
			var outcome = await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Add("b", StationA)));

			outcome.Success.Should().BeTrue();
			outcome.Applied.Should().BeFalse();
			outcome.Items.Should().HaveCount(2);
			outcome.Items.Should().OnlyContain(x => x.State == RosterChangeItemStates.Apply && x.UserId == "b" && x.ToGroupId == StationA);
			outcome.Items.Select(x => x.ShiftDayId).Should().Equal(501, 502);
			NothingWritten();
		}

		[Test]
		public async Task A_member_already_on_the_day_is_no_change_so_a_re_run_writes_only_the_rest()
		{
			var outcome = await _service.ApplyBulkAsync(Admin(), DayOnly(RosterChange.Add("a", StationA)));

			outcome.Success.Should().BeTrue();
			outcome.Items.Single(x => x.ShiftDayId == 501).State.Should().Be(RosterChangeItemStates.NoChange);
			outcome.Items.Single(x => x.ShiftDayId == 501).Reason.Should().Be(RosterChangeReasons.AlreadyOn);
			outcome.Items.Single(x => x.ShiftDayId == 502).State.Should().Be(RosterChangeItemStates.Applied);
			_shiftsService.Verify(x => x.AssignUserToShiftDayAsync(502, "a", StationA, "admin", It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_shiftsService.Verify(x => x.AssignUserToShiftDayAsync(501, It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<AuditEvent>(e => e.Type == AuditLogTypes.ShiftBulkChangeApplied && e.DepartmentId == DepartmentId)),
				Times.Once);
		}

		[Test]
		public async Task Removing_someone_not_on_the_day_is_no_change()
		{
			var outcome = await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Remove("a", StationA)));

			outcome.Items.Single(x => x.ShiftDayId == 501).State.Should().Be(RosterChangeItemStates.Apply);
			outcome.Items.Single(x => x.ShiftDayId == 502).State.Should().Be(RosterChangeItemStates.NoChange);
			outcome.Items.Single(x => x.ShiftDayId == 502).Reason.Should().Be(RosterChangeReasons.NotOn);
		}

		[Test]
		public async Task Changes_that_do_not_apply_are_skipped_with_a_reason()
		{
			_schedules[1].EndsOnUtc = DateTime.UtcNow.AddMinutes(-1);
			var request = DayOnly(RosterChange.Add("gone", StationA), RosterChange.Add("b", 999));
			request.Dates.Add(_day2.AddDays(5)); // no shift day on that date

			var outcome = await _service.PreviewBulkAsync(Admin(), request);

			outcome.Items.Where(x => x.UserId == "gone" && x.ShiftDayId == 501).Single().Reason.Should().Be(RosterChangeReasons.NotMember);
			outcome.Items.Where(x => x.UserId == "b").Should().OnlyContain(x => x.Reason == RosterChangeReasons.InvalidGroup);
			outcome.Items.Where(x => x.UserId == "gone" && x.ShiftDayId == 502).Single().Reason.Should().Be(RosterChangeReasons.DayInPast);
			outcome.Items.Where(x => x.UserId == "gone" && x.ShiftDayId == null).Single().Reason.Should().Be(RosterChangeReasons.NoShiftDay);
			outcome.Items.Should().OnlyContain(x => x.State == RosterChangeItemStates.Skipped);
		}

		[Test]
		public async Task A_member_without_the_groups_role_gets_a_qualification_warning_unless_the_policy_is_off()
		{
			var outcome = await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Add("p", StationA)));
			outcome.Items.Should().OnlyContain(x => x.State == RosterChangeItemStates.Apply && x.Warnings.Contains(RosterChangeReasons.QualificationMissing));

			_policy.QualificationMode = (int)RosterQualificationModes.Off;
			outcome = await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Add("p", StationA)));
			outcome.Items.Should().OnlyContain(x => x.Warnings.Count == 0);
		}

		[Test]
		public async Task Malformed_or_oversized_requests_are_refused_as_a_whole()
		{
			(await _service.PreviewBulkAsync(Admin(), DayOnly())).Error.Should().Be(RosterChangeReasons.InvalidRequest);
			(await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Move("a", StationA, StationA)))).Error.Should().Be(RosterChangeReasons.InvalidRequest);

			var noDates = DayOnly(RosterChange.Add("b", StationA));
			noDates.Dates.Clear();
			(await _service.PreviewBulkAsync(Admin(), noDates)).Error.Should().Be(RosterChangeReasons.InvalidRequest);

			var tooManyDates = DayOnly(RosterChange.Add("b", StationA));
			tooManyDates.Dates = Enumerable.Range(0, ShiftRosterChangesService.DateLimit + 1).Select(x => _day1.AddDays(x)).ToList();
			(await _service.PreviewBulkAsync(Admin(), tooManyDates)).Error.Should().Be(RosterChangeReasons.TooMany);

			var tooManyOps = DayOnly(Enumerable.Range(0, 251).Select(x => RosterChange.Add("u" + x, StationA)).ToArray());
			(await _service.PreviewBulkAsync(Admin(), tooManyOps)).Error.Should().Be(RosterChangeReasons.TooMany);

			var twoDays = FromDay(_day1, RosterChange.Add("b", StationA));
			twoDays.Dates.Add(_day2);
			(await _service.PreviewBulkAsync(Admin(), twoDays)).Error.Should().Be(RosterChangeReasons.InvalidScope);

			var otherDepartment = DayOnly(RosterChange.Add("b", StationA));
			otherDepartment.ShiftId = OtherDepartmentShiftId;
			(await _service.PreviewBulkAsync(Admin(), otherDepartment)).Error.Should().Be(RosterChangeReasons.NotFound);
			NothingWritten();
		}

		#endregion Bulk: day only

		#region Permission scope

		[Test]
		public async Task A_group_admin_changes_only_their_own_groups()
		{
			var outcome = await _service.PreviewBulkAsync(GroupAdmin(StationB), DayOnly(RosterChange.Add("b", StationA), RosterChange.Add("c", StationB),
				RosterChange.Move("a", StationA, StationB), RosterChange.Remove("a", null)));

			outcome.Items.Where(x => x.UserId == "b").Should().OnlyContain(x => x.Reason == RosterChangeReasons.NotAllowed);
			outcome.Items.Where(x => x.UserId == "c").Should().OnlyContain(x => x.State == RosterChangeItemStates.Apply);
			outcome.Items.Where(x => x.Kind == RosterChangeKinds.Move).Should().OnlyContain(x => x.Reason == RosterChangeReasons.NotAllowed);
			// Removing from every group reaches station A on the first day: not theirs.
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Remove && x.ShiftDayId == 501).Reason.Should().Be(RosterChangeReasons.NotAllowed);
		}

		[Test]
		public async Task Someone_who_supervises_no_group_on_the_shift_is_refused()
		{
			(await _service.PreviewBulkAsync(GroupAdmin(999), DayOnly(RosterChange.Add("b", StationA)))).Error.Should().Be(RosterChangeReasons.NotAllowed);
			var none = new RosterChangeActor { DepartmentId = DepartmentId, UserId = "member" };
			(await _service.ApplyBulkAsync(none, DayOnly(RosterChange.Add("b", StationA)))).Error.Should().Be(RosterChangeReasons.NotAllowed);
			NothingWritten();
		}

		#endregion Permission scope

		#region Bulk: from this day on

		[Test]
		public async Task From_this_day_on_plans_against_the_standing_roster_and_writes_one_edit()
		{
			var outcome = await _service.ApplyBulkAsync(Admin(), FromDay(_day1, RosterChange.Add("b", StationB), RosterChange.Add("a", StationA)));

			outcome.Success.Should().BeTrue();
			outcome.Items.Single(x => x.UserId == "b").State.Should().Be(RosterChangeItemStates.Applied);
			outcome.Items.Single(x => x.UserId == "a").State.Should().Be(RosterChangeItemStates.NoChange);
			_shiftsService.Verify(x => x.ChangeStandingRosterAsync(ShiftId, _day1, It.Is<IReadOnlyList<RosterChange>>(c =>
				c.Count == 1 && c[0].UserId == "b" && c[0].ToGroupId == StationB), "admin", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task From_this_day_on_needs_an_assigned_shift_a_group_and_a_day_not_past()
		{
			var signup = FromDay(_day1, RosterChange.Add("b", StationA));
			signup.ShiftId = SignupShiftId;
			(await _service.PreviewBulkAsync(Admin(), signup)).Error.Should().Be(RosterChangeReasons.NotAssignedShift);

			(await _service.PreviewBulkAsync(Admin(), FromDay(DateTime.UtcNow.Date.AddDays(-2), RosterChange.Add("b", StationA))))
				.Error.Should().Be(RosterChangeReasons.DayInPast);

			var noGroup = await _service.PreviewBulkAsync(Admin(), FromDay(_day1, RosterChange.Add("b", null)));
			noGroup.Items.Single().Reason.Should().Be(RosterChangeReasons.InvalidGroup);
		}

		[Test]
		public async Task A_standing_move_needs_the_member_in_the_from_group_on_the_day()
		{
			var outcome = await _service.PreviewBulkAsync(Admin(), FromDay(_day1, RosterChange.Move("a", StationA, StationB), RosterChange.Move("b", StationA, StationB)));

			outcome.Items.Single(x => x.UserId == "a").State.Should().Be(RosterChangeItemStates.Apply);
			outcome.Items.Single(x => x.UserId == "b").Reason.Should().Be(RosterChangeReasons.NotOn);
		}

		[Test]
		public async Task A_standing_row_that_ended_before_the_day_is_not_on_the_standing_roster()
		{
			_shift.Personnel.First().EffectiveTo = _day1.AddDays(-1);

			var outcome = await _service.PreviewBulkAsync(Admin(), FromDay(_day1, RosterChange.Add("a", StationA), RosterChange.Remove("a", StationA)));

			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Add).State.Should().Be(RosterChangeItemStates.Apply);
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Remove).State.Should().Be(RosterChangeItemStates.NoChange);
		}

		#endregion Bulk: from this day on

		#region Labor rules

		[TestCase(LaborRuleGateOutcomes.ReasonRequired, RosterChangeReasons.RequiresReason)]
		[TestCase(LaborRuleGateOutcomes.Blocked, RosterChangeReasons.LaborRuleBlocked)]
		public async Task Day_move_reports_the_live_labor_refusal(LaborRuleGateOutcomes refusal, string reason)
		{
			var gate = new LaborRuleGate { Items = { new LaborRuleGateItem { Outcome = refusal } } };
			_shiftsService.Setup(x => x.MoveUserOnShiftDayAsync(501, "a", StationA, StationB, "admin", null, It.IsAny<CancellationToken>(), null))
				.ReturnsAsync(new ShiftActionResult<ShiftSignup> { Error = ShiftActionErrors.NotAllowed, LaborGate = gate });
			var request = DayOnly(RosterChange.Move("a", StationA, StationB));
			request.Dates = new List<DateTime> { _day1 };

			var outcome = await _service.ApplyBulkAsync(Admin(), request);

			outcome.Error.Should().Be(reason);
			outcome.Applied.Should().BeFalse();
			outcome.Items.Should().ContainSingle().Which.State.Should().Be(RosterChangeItemStates.Blocked);
			outcome.Items.Single().Reason.Should().Be(reason);
		}

		private void LaborGate(LaborRuleGateOutcomes outcome, bool findings = false)
		{
			_laborRules.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			_laborRules.Setup(x => x.BuildShiftDayInputAsync(DepartmentId, It.IsAny<int>(), It.IsAny<string>(), LaborRulePoints.Assign, It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, int shiftDayId, string userId, LaborRulePoints __, CancellationToken ___) =>
					new LaborRuleCheckInput { DepartmentId = DepartmentId, UserId = userId, ShiftDayId = shiftDayId });
			_laborRules.Setup(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((IEnumerable<LaborRuleCheckInput> inputs, string _, string __, CancellationToken ___) => new LaborRuleGate
				{
					Items = inputs.Select(i => new LaborRuleGateItem
					{
						Input = i,
						Outcome = i.ShiftDayId == 502 ? outcome : LaborRuleGateOutcomes.Proceed,
						Result = new LaborRuleCheckResult
						{
							Findings = findings && i.ShiftDayId == 502 ? new List<LaborRuleFinding> { new LaborRuleFinding() } : new List<LaborRuleFinding>()
						}
					}).ToList()
				});
		}

		[Test]
		public async Task A_labor_rule_that_needs_a_reason_marks_the_item_and_refuses_the_apply()
		{
			LaborGate(LaborRuleGateOutcomes.ReasonRequired);

			var preview = await _service.PreviewBulkAsync(Admin(), DayOnly(RosterChange.Add("b", StationA)));
			preview.RequiresReason.Should().BeTrue();
			preview.Items.Single(x => x.ShiftDayId == 502).State.Should().Be(RosterChangeItemStates.Blocked);
			preview.Items.Single(x => x.ShiftDayId == 502).Reason.Should().Be(RosterChangeReasons.RequiresReason);
			preview.Items.Single(x => x.ShiftDayId == 501).State.Should().Be(RosterChangeItemStates.Apply);

			var apply = await _service.ApplyBulkAsync(Admin(), DayOnly(RosterChange.Add("b", StationA)));
			apply.Error.Should().Be(RosterChangeReasons.RequiresReason);
			apply.Applied.Should().BeFalse();
			NothingWritten();
		}

		[Test]
		public async Task A_blocking_labor_rule_refuses_the_apply()
		{
			LaborGate(LaborRuleGateOutcomes.Blocked);

			var apply = await _service.ApplyBulkAsync(Admin(), DayOnly(RosterChange.Add("b", StationA)));

			apply.Error.Should().Be(RosterChangeReasons.LaborRuleBlocked);
			apply.Blocked.Should().BeTrue();
			NothingWritten();
		}

		[Test]
		public async Task Day_admissions_own_override_completion_and_bulk_keeps_warnings()
		{
			LaborGate(LaborRuleGateOutcomes.Proceed, findings: true);

			var apply = await _service.ApplyBulkAsync(Admin(), DayOnly(RosterChange.Add("b", StationA)));

			apply.Success.Should().BeTrue();
			apply.Items.Single(x => x.ShiftDayId == 502).Warnings.Should().Contain(RosterChangeReasons.LaborRuleWarning);
			apply.Items.Should().OnlyContain(x => x.State == RosterChangeItemStates.Applied);
			_laborRules.Verify(x => x.CompleteGateAsync(It.IsAny<LaborRuleGate>(), "admin", It.IsAny<CancellationToken>()), Times.Never);
		}

		#endregion Labor rules

		#region Copy

		[Test]
		public async Task Copy_merge_adds_the_source_seats_and_keeps_the_target_roster()
		{
			_schedules[0].Roster.Add(Entry("b", StationB));
			_schedules[0].Roster.Add(Entry("p", StationB, pending: true));
			var request = new RosterCopyRequest { SourceShiftId = ShiftId, SourceStart = _day1, Days = 1, TargetStart = _day2, Mode = RosterApplyModes.Merge };

			var outcome = await _service.PreviewCopyAsync(Admin(), request);

			outcome.Success.Should().BeTrue();
			outcome.Items.Should().OnlyContain(x => x.Kind == RosterChangeKinds.Add && x.ShiftDayId == 502);
			outcome.Items.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "a", "b" }); // the pending request is not a seat
		}

		[Test]
		public async Task Copy_replace_also_takes_off_the_target_seats_the_source_lacks_within_the_group()
		{
			_schedules[0].Roster.Add(Entry("b", StationB));
			_schedules[1].Roster.Add(Entry("p", StationB));
			var request = new RosterCopyRequest
			{
				SourceShiftId = ShiftId, SourceStart = _day1, Days = 1, TargetStart = _day2, Mode = RosterApplyModes.Replace, GroupId = StationA
			};

			var outcome = await _service.ApplyCopyAsync(Admin(), request);

			outcome.Items.Should().HaveCount(2);
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Add).UserId.Should().Be("a");
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Remove).UserId.Should().Be("c");
			_shiftsService.Verify(x => x.AssignUserToShiftDayAsync(502, "a", StationA, "admin", It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_shiftsService.Verify(x => x.RemoveUserFromShiftDayGroupAsync(502, "c", StationA, "admin", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<AuditEvent>(e => e.Type == AuditLogTypes.ShiftBulkChangeApplied && e.After.Contains("\"copy\""))),
				Times.Once);
		}

		[Test]
		public async Task Copy_refuses_onto_itself_and_more_than_two_weeks()
		{
			(await _service.PreviewCopyAsync(Admin(), new RosterCopyRequest { SourceShiftId = ShiftId, SourceStart = _day1, TargetStart = _day1, Days = 1 }))
				.Error.Should().Be(RosterChangeReasons.InvalidRequest);
			(await _service.PreviewCopyAsync(Admin(), new RosterCopyRequest { SourceShiftId = ShiftId, SourceStart = _day1, TargetStart = _day2, Days = 15 }))
				.Error.Should().Be(RosterChangeReasons.TooMany);
			(await _service.PreviewCopyAsync(Admin(), new RosterCopyRequest
				{ SourceShiftId = ShiftId, SourceStart = _day1, TargetStart = _day2, Days = 1, GroupId = 999 }))
				.Error.Should().Be(RosterChangeReasons.InvalidGroup);
		}

		#endregion Copy

		#region Templates

		private ShiftTemplate DayTemplate(int id, int? groupId, params DayRosterTemplateEntry[] entries)
		{
			var template = new ShiftTemplate
			{
				ShiftTemplateId = id,
				DepartmentId = DepartmentId,
				Kind = (int)ShiftTemplateKinds.DayRoster,
				Name = "Weekday crew",
				ShiftId = ShiftId,
				DepartmentGroupId = groupId,
				CreatedByUserId = "admin",
				PayloadJson = ShiftTemplatePayloads.Write(new DayRosterTemplatePayload { Entries = entries.ToList() })
			};
			_templates.Setup(x => x.GetByIdForDepartmentAsync(DepartmentId, id)).ReturnsAsync(template);
			return template;
		}

		[Test]
		public async Task Applying_a_template_re_checks_every_member_and_group()
		{
			DayTemplate(7, null,
				new DayRosterTemplateEntry { UserId = "a", GroupId = StationA },
				new DayRosterTemplateEntry { UserId = "b", GroupId = StationA },
				new DayRosterTemplateEntry { UserId = "gone", GroupId = StationA },
				new DayRosterTemplateEntry { UserId = "c", GroupId = 999 });

			var outcome = await _service.PreviewApplyTemplateAsync(Admin(), new RosterTemplateApplyRequest
			{
				ShiftTemplateId = 7, Dates = new List<DateTime> { _day1 }, Scope = RosterChangeScopes.DayOnly
			});

			outcome.Success.Should().BeTrue();
			outcome.Id.Should().Be(7);
			outcome.Items.Single(x => x.UserId == "a").State.Should().Be(RosterChangeItemStates.NoChange);
			outcome.Items.Single(x => x.UserId == "b").State.Should().Be(RosterChangeItemStates.Apply);
			outcome.Items.Single(x => x.UserId == "gone").Reason.Should().Be(RosterChangeReasons.NotMember);
			outcome.Items.Single(x => x.UserId == "c").Reason.Should().Be(RosterChangeReasons.InvalidGroup);
			NothingWritten();
		}

		[Test]
		public async Task Applying_a_group_template_in_replace_mode_clears_only_that_group()
		{
			_schedules[1].Roster.Add(Entry("p", StationB));
			DayTemplate(8, StationA, new DayRosterTemplateEntry { UserId = "b", GroupId = StationA });

			var outcome = await _service.PreviewApplyTemplateAsync(Admin(), new RosterTemplateApplyRequest
			{
				ShiftTemplateId = 8, Dates = new List<DateTime> { _day2 }, Scope = RosterChangeScopes.DayOnly, Mode = RosterApplyModes.Replace
			});

			outcome.Items.Should().HaveCount(2);
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Add).UserId.Should().Be("b");
			outcome.Items.Single(x => x.Kind == RosterChangeKinds.Remove).UserId.Should().Be("c");
		}

		[Test]
		public async Task A_deleted_empty_or_definition_template_is_not_applied()
		{
			DayTemplate(9, null, new DayRosterTemplateEntry { UserId = "b", GroupId = StationA }).IsDeleted = true;
			DayTemplate(10, null);
			DayTemplate(11, null, new DayRosterTemplateEntry { UserId = "b", GroupId = StationA }).Kind = (int)ShiftTemplateKinds.ShiftDefinition;

			RosterTemplateApplyRequest Request(int id) => new RosterTemplateApplyRequest { ShiftTemplateId = id, Dates = new List<DateTime> { _day1 } };

			(await _service.ApplyTemplateAsync(Admin(), Request(9))).Error.Should().Be(RosterChangeReasons.NotFound);
			(await _service.ApplyTemplateAsync(Admin(), Request(10))).Error.Should().Be(RosterChangeReasons.EmptyTemplate);
			(await _service.ApplyTemplateAsync(Admin(), Request(11))).Error.Should().Be(RosterChangeReasons.InvalidRequest);
			NothingWritten();
		}

		[Test]
		public async Task Saving_a_day_template_keeps_seats_only_and_needs_scope_over_what_it_covers()
		{
			_schedules[0].Roster.Add(Entry("b", StationB));
			_schedules[0].Roster.Add(Entry("p", StationB, pending: true));
			ShiftTemplate saved = null;
			_templates.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftTemplate>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftTemplate t, CancellationToken _, bool __) =>
				{
					t.ShiftTemplateId = 40;
					saved = t;
					return t;
				});

			(await _service.SaveDayTemplateAsync(GroupAdmin(StationB), 501, "Whole day", null)).Error.Should().Be(RosterChangeReasons.NotAllowed);
			(await _service.SaveDayTemplateAsync(Admin(), 501, "  ", null)).Error.Should().Be(RosterChangeReasons.NameRequired);

			var outcome = await _service.SaveDayTemplateAsync(GroupAdmin(StationB), 501, "Station B", StationB);

			outcome.Success.Should().BeTrue();
			outcome.Id.Should().Be(40);
			saved.DepartmentGroupId.Should().Be(StationB);
			ShiftTemplatePayloads.ReadDayRoster(saved).Entries.Select(x => x.UserId).Should().Equal("b");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<AuditEvent>(e => e.Type == AuditLogTypes.ShiftTemplateChanged)), Times.Once);
		}

		[Test]
		public async Task Only_a_manager_of_the_templates_group_or_its_creator_renames_or_deletes_it()
		{
			var template = DayTemplate(12, StationA, new DayRosterTemplateEntry { UserId = "b", GroupId = StationA });
			_templates.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftTemplate>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftTemplate t, CancellationToken _, bool __) => t);

			(await _service.DeleteTemplateAsync(GroupAdmin(StationB), 12)).Error.Should().Be(RosterChangeReasons.NotAllowed);
			template.IsDeleted.Should().BeFalse();

			(await _service.RenameTemplateAsync(GroupAdmin(StationA), 12, "Renamed")).Success.Should().BeTrue();
			template.Name.Should().Be("Renamed");

			(await _service.DeleteTemplateAsync(Admin(), 12)).Success.Should().BeTrue();
			template.IsDeleted.Should().BeTrue();
		}

		#endregion Templates
	}
}
