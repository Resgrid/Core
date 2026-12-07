using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Events;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 coverage service (worker 105's pass and the analyzer reads): alerts are upserted by fingerprint (an insert lost to the unique
	/// index updates the stored row), filled needs resolve and short ones reopen, the schedulers are told once per alert in one digest, Understaffed
	/// and Restored are raised, the flag or module off skips the department, started days are never analyzed and an availability failure
	/// counts nobody.
	/// </summary>
	[TestFixture]
	public class ShiftCoverageServiceTests
	{
		private const int Dept = 7;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int Station1 = 100;
		private const int Firefighter = 4;
		private const int Captain = 1;
		private const string Admin = "admin";
		private const string GroupAdmin = "gadm";

		private Mock<IShiftCoverageAlertsRepository> _alerts;
		private Mock<IRosterReadRepository> _definitions;
		private Mock<IRosterService> _roster;
		private Mock<IShiftPositionsService> _positions;
		private Mock<IShiftRotationService> _rotations;
		private Mock<IMemberAvailabilityService> _availability;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IAuthorizationService> _authorization;
		private Mock<ICommunicationService> _communication;
		private Mock<IEventAggregator> _events;
		private ShiftCoverageService _service;

		private List<ShiftCoverageAlert> _store;
		private List<ShiftCoverageWorkflowEvent> _raised;
		private int _nextId;
		private int _open;
		private bool _leaveUnavailable;
		private bool _flagOn;
		private bool _moduleOff;
		private bool _delivered;
		private HashSet<string> _active;
		private DateTime _now;
		private DateTime _day;
		private DateTime _startsOnUtc;

		[SetUp]
		public void SetUp()
		{
			// The analyzer's own reads (AnalyzeAsync) use the clock: the shift day is two days ahead of now.
			_now = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(8), DateTimeKind.Utc);
			_day = _now.Date.AddDays(2);
			_startsOnUtc = DateTime.SpecifyKind(_day.AddHours(7), DateTimeKind.Utc);
			_store = new List<ShiftCoverageAlert>();
			_raised = new List<ShiftCoverageWorkflowEvent>();
			_nextId = 0;
			_open = 1;
			_leaveUnavailable = false;
			_flagOn = true;
			_moduleOff = false;
			_delivered = true;
			_active = new HashSet<string> { Admin, GroupAdmin, "ff1" };

			_alerts = new Mock<IShiftCoverageAlertsRepository>();
			_definitions = new Mock<IRosterReadRepository>();
			_roster = new Mock<IRosterService>();
			_positions = new Mock<IShiftPositionsService>();
			_rotations = new Mock<IShiftRotationService>();
			_availability = new Mock<IMemberAvailabilityService>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_flags = new Mock<IFeatureToggleService>();
			_authorization = new Mock<IAuthorizationService>();
			_communication = new Mock<ICommunicationService>();
			_events = new Mock<IEventAggregator>();

			_alerts.Setup(a => a.GetDepartmentIdsWithShiftDaysAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int> { Dept });
			_alerts.Setup(a => a.GetDepartmentIdsWithOpenAlertsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int>());
			_alerts.Setup(a => a.GetForDaysAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int d, DateTime from, DateTime to) => _store.Where(x => x.Day >= from.Date && x.Day <= to.Date).ToList());
			_alerts.Setup(a => a.GetOpenAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int d, DateTime from, DateTime to) => _store.Where(x => !x.ResolvedOn.HasValue && x.Day >= from.Date && x.Day <= to.Date).ToList());
			_alerts.Setup(a => a.GetByFingerprintAsync(Dept, It.IsAny<string>()))
				.ReturnsAsync((int d, string fingerprint) => _store.FirstOrDefault(x => x.Fingerprint == fingerprint));
			_alerts.Setup(a => a.InsertAsync(It.IsAny<ShiftCoverageAlert>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftCoverageAlert x, CancellationToken c, bool f) =>
				{
					x.ShiftCoverageAlertId = ++_nextId;
					_store.Add(x);
					return x;
				});
			_alerts.Setup(a => a.UpdateAsync(It.IsAny<ShiftCoverageAlert>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftCoverageAlert x, CancellationToken c, bool f) => x);

			_roster.Setup(r => r.GetSchedulesForLocalDatesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<RosterChecks>(),
				It.IsAny<CancellationToken>())).ReturnsAsync(() => new List<ShiftDaySchedule> { Schedule() });

			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC", ManagingUserId = Admin });
			_departments.Setup(d => d.GetActiveAdminsForDepartmentAsync(Dept)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = Admin } });
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => _active);
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept))
				.ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = Station1, DepartmentId = Dept, Name = "Station 1" } });
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>
			{
				new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Station1, UserId = GroupAdmin, IsAdmin = true }
			});
			_roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = Dept, Name = "Firefighter" },
				new PersonnelRole { PersonnelRoleId = Captain, DepartmentId = Dept, Name = "Captain" }
			});
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(() => new DepartmentModuleSettings { ShiftsDisabled = _moduleOff });
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsCoverage, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>()))
				.ReturnsAsync(() => _flagOn);
			_communication.Setup(c => c.SendNotificationAsync(It.IsAny<string>(), Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(),
				It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>())).ReturnsAsync(() => _delivered);
			_events.Setup(e => e.SendMessage(It.IsAny<ShiftCoverageWorkflowEvent>())).Callback<ShiftCoverageWorkflowEvent>(e => _raised.Add(e));

			_service = new ShiftCoverageService(_alerts.Object, _definitions.Object, new Lazy<IRosterService>(() => _roster.Object),
				new Lazy<IShiftPositionsService>(() => _positions.Object), new Lazy<IShiftRotationService>(() => _rotations.Object),
				new Lazy<IMemberAvailabilityService>(() => _availability.Object), _departments.Object, _groups.Object, _roles.Object, _settings.Object,
				_flags.Object, new Lazy<IAuthorizationService>(() => _authorization.Object), new Lazy<ICommunicationService>(() => _communication.Object),
				new Mock<IUserProfileService>().Object, _events.Object);
		}

		/// <summary>Station 1 needs two firefighters; one is on duty, so <see cref="_open"/> is what the roster resolver says is still needed.</summary>
		private ShiftDaySchedule Schedule()
		{
			var shift = new Shift
			{
				ShiftId = ShiftId,
				DepartmentId = Dept,
				Name = "A Shift",
				Groups = new List<ShiftGroup>
				{
					new ShiftGroup
					{
						DepartmentGroupId = Station1,
						DepartmentGroup = new DepartmentGroup { DepartmentGroupId = Station1, Name = "Station 1" },
						Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = Firefighter, Required = 2 } }
					}
				}
			};

			return new ShiftDaySchedule
			{
				Day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = _day },
				Shift = shift,
				Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "ff1", DepartmentGroupId = Station1 } },
				Needs = new Dictionary<int, Dictionary<int, int>> { [Station1] = new Dictionary<int, int> { [Firefighter] = _open } },
				StartsOnUtc = _startsOnUtc,
				EndsOnUtc = _startsOnUtc.AddDays(1),
				LeaveUnavailable = _leaveUnavailable
			};
		}

		private void VerifySent(string userId, Func<Times> times) =>
			_communication.Verify(c => c.SendNotificationAsync(userId, Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(),
				It.IsAny<UserProfile>(), It.IsAny<bool>(), "NSC:" + Dept), times);

		[Test]
		public async Task A_new_shortfall_is_stored_and_the_schedulers_told_once()
		{
			(await _service.RunAsync(_now)).Should().Be(1);

			var alert = _store.Should().ContainSingle().Subject;
			alert.DepartmentId.Should().Be(Dept);
			alert.Fingerprint.Should().Be($"{ShiftDayId}:0:{Station1}:{Firefighter}:0");
			alert.Kind.Should().Be((int)ShiftCoverageAlertKinds.GroupRole);
			alert.Day.Should().Be(_day);
			alert.Required.Should().Be(2);
			alert.Filled.Should().Be(1);
			alert.FirstSeenOn.Should().Be(_now);
			alert.NotifiedOn.Should().Be(_now);
			alert.ResolvedOn.Should().BeNull();
			VerifySent(Admin, Times.Once);
			VerifySent(GroupAdmin, Times.Once);
			var raised = _raised.Should().ContainSingle().Subject;
			raised.Change.Should().Be(ShiftCoverageWorkflowChanges.Understaffed);
			((int)raised.Trigger).Should().Be(340);
			raised.AlertId.Should().Be(alert.ShiftCoverageAlertId);
			raised.ShiftDayId.Should().Be(ShiftDayId);
			raised.GroupId.Should().Be(Station1);
			raised.RoleId.Should().Be(Firefighter);
			raised.Required.Should().Be(2);
			raised.Filled.Should().Be(1);
			raised.HoursAhead.Should().Be(ShiftCoverageAnalyzer.HoursAhead(_startsOnUtc, _now));

			// The next pass finds the same need: the alert is refreshed, nobody is told again and nothing is raised.
			(await _service.RunAsync(_now.AddHours(1))).Should().Be(0);

			_store.Should().ContainSingle();
			alert.LastSeenOn.Should().Be(_now.AddHours(1));
			alert.NotifiedOn.Should().Be(_now);
			VerifySent(Admin, Times.Once);
			VerifySent(GroupAdmin, Times.Once);
			_raised.Should().ContainSingle();
		}

		[Test]
		public async Task A_digest_reaches_active_members_only()
		{
			_active = new HashSet<string> { Admin };

			await _service.RunAsync(_now);

			VerifySent(Admin, Times.Once);
			VerifySent(GroupAdmin, Times.Never);
			_store.Single().NotifiedOn.Should().Be(_now);
		}

		[Test]
		public async Task With_nobody_to_tell_the_alert_counts_as_told()
		{
			_active = new HashSet<string>();

			await _service.RunAsync(_now);

			_communication.Verify(c => c.SendNotificationAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(),
				It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
			_store.Single().NotifiedOn.Should().Be(_now, "an alert nobody could be told about is not retried every hour");
			_raised.Should().ContainSingle(e => e.Change == ShiftCoverageWorkflowChanges.Understaffed);
		}

		[Test]
		public async Task A_changed_count_updates_the_alert_without_a_second_digest()
		{
			await _service.RunAsync(_now);
			_open = 2;

			(await _service.RunAsync(_now.AddHours(1))).Should().Be(1);

			var alert = _store.Single();
			alert.Filled.Should().Be(0);
			alert.Required.Should().Be(2);
			alert.LastSeenOn.Should().Be(_now.AddHours(1));
			VerifySent(Admin, Times.Once);
			_raised.Should().ContainSingle();
		}

		[Test]
		public async Task A_filled_need_resolves_and_raises_restored()
		{
			await _service.RunAsync(_now);
			_open = 0;

			(await _service.RunAsync(_now.AddHours(1))).Should().Be(1);

			var alert = _store.Single();
			alert.ResolvedOn.Should().Be(_now.AddHours(1));
			_raised.Select(e => e.Change).Should().Equal(ShiftCoverageWorkflowChanges.Understaffed, ShiftCoverageWorkflowChanges.Restored);
			((int)_raised[1].Trigger).Should().Be(341);
			_raised[1].AlertId.Should().Be(alert.ShiftCoverageAlertId);
		}

		[Test]
		public async Task A_digest_nobody_received_is_retried_and_its_alert_resolves_quietly()
		{
			_delivered = false;
			await _service.RunAsync(_now);

			var alert = _store.Single();
			alert.NotifiedOn.Should().BeNull("no scheduler received it");
			_raised.Should().BeEmpty();

			await _service.RunAsync(_now.AddHours(1));
			VerifySent(Admin, () => Times.Exactly(2));
			alert.NotifiedOn.Should().BeNull();

			_open = 0;
			await _service.RunAsync(_now.AddHours(2));
			alert.ResolvedOn.Should().Be(_now.AddHours(2));
			_raised.Should().BeEmpty("nobody was told it was short, so nobody is told it is restored");
		}

		[Test]
		public async Task A_resolved_alert_short_again_reopens_without_a_second_digest()
		{
			await _service.RunAsync(_now);
			_open = 0;
			await _service.RunAsync(_now.AddHours(1));
			_open = 1;

			(await _service.RunAsync(_now.AddHours(2))).Should().Be(1);

			var alert = _store.Should().ContainSingle().Subject;
			alert.ResolvedOn.Should().BeNull();
			alert.FirstSeenOn.Should().Be(_now);
			alert.LastSeenOn.Should().Be(_now.AddHours(2));
			alert.NotifiedOn.Should().Be(_now);
			VerifySent(Admin, Times.Once);
			_raised.Select(e => e.Change).Should().Equal(ShiftCoverageWorkflowChanges.Understaffed, ShiftCoverageWorkflowChanges.Restored,
				ShiftCoverageWorkflowChanges.Understaffed);
		}

		[Test]
		public async Task An_insert_lost_to_the_unique_index_updates_the_stored_row()
		{
			var stored = new ShiftCoverageAlert
			{
				ShiftCoverageAlertId = 90, DepartmentId = Dept, ShiftId = ShiftId, ShiftDayId = ShiftDayId, Day = _day.AddDays(-1), StartsOnUtc = _startsOnUtc,
				EndsOnUtc = _startsOnUtc.AddDays(1), Kind = (int)ShiftCoverageAlertKinds.GroupRole, DepartmentGroupId = Station1, RoleId = Firefighter,
				Required = 2, Filled = 2, Fingerprint = $"{ShiftDayId}:0:{Station1}:{Firefighter}:0", FirstSeenOn = _now.AddDays(-3),
				LastSeenOn = _now.AddDays(-2), NotifiedOn = _now.AddDays(-3), ResolvedOn = _now.AddDays(-2)
			};
			// Another host wrote it (or it sits on a date outside the read): the read misses it and the insert hits the unique index.
			_alerts.Setup(a => a.GetForDaysAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<ShiftCoverageAlert>());
			_alerts.Setup(a => a.InsertAsync(It.IsAny<ShiftCoverageAlert>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("duplicate key"));
			_alerts.Setup(a => a.GetByFingerprintAsync(Dept, stored.Fingerprint)).ReturnsAsync(stored);

			(await _service.RunAsync(_now)).Should().Be(1);

			_alerts.Verify(a => a.UpdateAsync(stored, It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.AtLeastOnce);
			stored.ResolvedOn.Should().BeNull();
			stored.Filled.Should().Be(1);
			stored.Day.Should().Be(_day);
			stored.FirstSeenOn.Should().Be(_now.AddDays(-3));
			stored.NotifiedOn.Should().Be(_now.AddDays(-3), "it was told before: no second digest");
			VerifySent(Admin, Times.Never);
			_raised.Should().ContainSingle(e => e.Change == ShiftCoverageWorkflowChanges.Understaffed && e.AlertId == 90);
		}

		[TestCase(false, false)]
		[TestCase(true, true)]
		public async Task The_flag_or_the_module_off_skips_the_department(bool flagOn, bool moduleOff)
		{
			_flagOn = flagOn;
			_moduleOff = moduleOff;

			(await _service.RunAsync(_now)).Should().Be(0);

			_roster.Verify(r => r.GetSchedulesForLocalDatesAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(),
				It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()), Times.Never);
			_store.Should().BeEmpty();
			_raised.Should().BeEmpty();
			(await _service.GetOpenAlertsAsync(Dept, 7)).Should().BeEmpty();
		}

		[Test]
		public async Task Started_days_are_never_analyzed_and_their_alerts_stay_as_they_are()
		{
			var started = _startsOnUtc.AddHours(1);
			(await _service.RunAsync(started)).Should().Be(0);
			_store.Should().BeEmpty("a day that has started is never analyzed");

			await _service.RunAsync(_now);
			_open = 0;
			(await _service.RunAsync(started)).Should().Be(0);

			_store.Single().ResolvedOn.Should().BeNull("an alert on a running day is left as it is");
			_raised.Should().ContainSingle(e => e.Change == ShiftCoverageWorkflowChanges.Understaffed);
		}

		[Test]
		public async Task A_day_whose_leave_could_not_be_read_keeps_its_alerts()
		{
			await _service.RunAsync(_now);
			_open = 0;
			_leaveUnavailable = true;

			(await _service.RunAsync(_now.AddHours(1))).Should().Be(0);

			_store.Single().ResolvedOn.Should().BeNull();
			_raised.Should().ContainSingle();
		}

		[Test]
		public async Task Seat_shortfalls_are_stored_and_a_day_whose_seats_cannot_be_evaluated_keeps_its_alerts()
		{
			_open = 0;
			var officer = new ShiftPosition { ShiftPositionId = 31, ShiftId = ShiftId, DepartmentId = Dept, Name = "Officer", RequiredRoleId = Captain, MinimumCount = 1, IsRequired = true };
			_rotations.Setup(r => r.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_positions.Setup(p => p.GetPositionsAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition> { officer });
			_positions.Setup(p => p.EvaluateDayAsync(Dept, ShiftDayId, It.IsAny<DateTime?>())).ReturnsAsync(new ShiftDayPositions
			{
				ShiftId = ShiftId, ShiftDayId = ShiftDayId, Positions = new List<PositionFill> { new PositionFill { Position = officer, Shortfall = 1 } }
			});

			await _service.RunAsync(_now);

			var alert = _store.Should().ContainSingle().Subject;
			alert.Kind.Should().Be((int)ShiftCoverageAlertKinds.Position);
			alert.ShiftPositionId.Should().Be(31);
			alert.RoleId.Should().Be(Captain);
			alert.Required.Should().Be(1);
			alert.Filled.Should().Be(0);

			_positions.Setup(p => p.EvaluateDayAsync(Dept, ShiftDayId, It.IsAny<DateTime?>())).ReturnsAsync((ShiftDayPositions)null);
			await _service.RunAsync(_now.AddHours(1));

			alert.ResolvedOn.Should().BeNull("the seats could not be read, so the shortfall is not taken as filled");
		}

		[Test]
		public async Task Available_members_not_on_the_day_are_counted()
		{
			_availability.Setup(a => a.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_availability.Setup(a => a.GetAvailableForAsync(Dept, _startsOnUtc, _startsOnUtc.AddDays(1))).ReturnsAsync(new List<AvailabilityWindow>
			{
				new AvailabilityWindow { UserId = "a" }, new AvailabilityWindow { UserId = "b" }, new AvailabilityWindow { UserId = "b" },
				new AvailabilityWindow { UserId = "ff1" }
			});

			var needs = await _service.AnalyzeAsync(Dept, _now.Date, _now.Date.AddDays(7));

			needs.Should().ContainSingle().Which.AvailableCount.Should().Be(2, "ff1 is already on the day and b is counted once");
		}

		[Test]
		public async Task An_availability_failure_counts_nobody()
		{
			_availability.Setup(a => a.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_availability.Setup(a => a.GetAvailableForAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ThrowsAsync(new TimeoutException());

			(await _service.AnalyzeAsync(Dept, _now.Date, _now.Date.AddDays(7))).Should().ContainSingle().Which.AvailableCount.Should().Be(0);

			_availability.Setup(a => a.IsEnabledAsync(Dept)).ThrowsAsync(new InvalidOperationException("not registered"));
			(await _service.AnalyzeAsync(Dept, _now.Date, _now.Date.AddDays(7))).Should().ContainSingle().Which.AvailableCount.Should().Be(0);

			(await _service.RunAsync(_now)).Should().Be(1, "the pass still stores the shortfall");
		}

		[Test]
		public async Task Availability_off_reads_no_windows()
		{
			(await _service.AnalyzeAsync(Dept, _now.Date, _now.Date.AddDays(7))).Single().AvailableCount.Should().Be(0);

			_availability.Verify(a => a.GetAvailableForAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
		}

		[Test]
		public async Task Open_alerts_within_the_week_are_what_the_admin_assist_rule_counts()
		{
			await _service.RunAsync(_now);

			(await _service.GetOpenAlertsAsync(Dept, ShiftCoverageService.LookAheadDays)).Should().ContainSingle();
			(await _service.GetOpenAlertsAsync(Dept, 1)).Should().BeEmpty("the shortfall is two days out");

			_open = 0;
			await _service.RunAsync(_now.AddHours(1));
			(await _service.GetOpenAlertsAsync(Dept, ShiftCoverageService.LookAheadDays)).Should().BeEmpty();
		}

		[Test]
		public async Task A_group_admin_sees_their_groups_alerts_and_a_member_who_supervises_nothing_sees_none()
		{
			await _service.RunAsync(_now);
			_authorization.Setup(a => a.GetShiftManagementScopeAsync(GroupAdmin, Dept)).ReturnsAsync(new ShiftManagementScope { GroupIds = new HashSet<int> { Station1 } });
			_authorization.Setup(a => a.GetShiftManagementScopeAsync("other", Dept)).ReturnsAsync(new ShiftManagementScope { GroupIds = new HashSet<int> { 999 } });
			_authorization.Setup(a => a.GetShiftManagementScopeAsync("ff1", Dept)).ReturnsAsync(new ShiftManagementScope());

			var lookAhead = await _service.GetLookAheadAsync(Dept, GroupAdmin, 14);
			lookAhead.Needs.Should().ContainSingle().Which.GroupName.Should().Be("Station 1");
			lookAhead.OpenAlerts.Should().ContainSingle();
			lookAhead.ShiftNames[ShiftId].Should().Be("A Shift");
			lookAhead.RoleNames[Firefighter].Should().Be("Firefighter");

			var other = await _service.GetLookAheadAsync(Dept, "other", 14);
			other.Needs.Should().BeEmpty();
			other.OpenAlerts.Should().BeEmpty();

			(await _service.GetLookAheadAsync(Dept, "ff1", 14)).Should().BeNull();
			(await _service.GetOpenAlertsForUserAsync(Dept, "ff1", 7)).Should().BeNull();
			(await _service.GetOpenAlertsForUserAsync(Dept, GroupAdmin, 7)).OpenAlerts.Should().ContainSingle();
		}

		[Test]
		public void The_digest_names_the_needs_counts_the_rest_and_links_to_the_look_ahead()
		{
			var department = new Department { DepartmentId = Dept, TimeZone = "UTC" };
			ShiftCoverageAlert A(int i) => new ShiftCoverageAlert
			{
				ShiftCoverageAlertId = i, ShiftId = ShiftId, ShiftDayId = ShiftDayId + i, Day = _day.AddDays(i % 3), StartsOnUtc = _startsOnUtc.AddDays(i % 3),
				Kind = (int)ShiftCoverageAlertKinds.Position, DepartmentGroupId = Station1, ShiftPositionId = 31, Required = 2, Filled = 1, Fingerprint = "f" + i
			};
			var names = new Dictionary<int, string> { [ShiftId] = "A Shift" };
			var groups = new Dictionary<int, string> { [Station1] = "Station 1" };
			var positions = new Dictionary<int, string> { [31] = "Officer" };
			var english = CultureInfo.GetCultureInfo("en");

			var many = ShiftCoverageService.Digest(Enumerable.Range(1, 14).Select(A).ToList(), names, groups, null, positions, department, english);
			many.Title.Should().Be("Staffing gaps ahead: 14");
			var lines = many.Message.Split('\n');
			lines.Should().HaveCount(ShiftCoverageAnalyzer.MaxDigestLines + 2);
			lines[0].Should().StartWith("A Shift, ").And.EndWith(": position Officer in Station 1 short by 1 of 2");
			lines[ShiftCoverageAnalyzer.MaxDigestLines].Should().Be("and 2 more");
			lines.Last().Should().EndWith("/User/ShiftCoverage");

			var one = ShiftCoverageService.Digest(new List<ShiftCoverageAlert> { A(3) }, names, groups, null, positions, department, english);
			one.Title.Should().Be("Staffing gap: A Shift on " + _day.ToString("d", english));

			var german = ShiftCoverageService.Digest(new List<ShiftCoverageAlert> { A(3) }, names, groups, null, positions, department, CultureInfo.GetCultureInfo("de"));
			german.Title.Should().NotBe(one.Title);

			var complement = A(1);
			complement.Kind = (int)ShiftCoverageAlertKinds.Complement;
			complement.DepartmentGroupId = null;
			ShiftCoverageService.NeedText(complement, groups, null, positions, english).Should().Be("minimum complement Officer");
			var role = A(1);
			role.Kind = (int)ShiftCoverageAlertKinds.GroupRole;
			role.RoleId = Firefighter;
			ShiftCoverageService.NeedText(role, groups, new Dictionary<int, string> { [Firefighter] = "Firefighter" }, positions, english)
				.Should().Be("Firefighter in Station 1");
			role.RoleId = 77;
			ShiftCoverageService.NeedText(role, null, null, null, english).Should().Be("#77 in #100");
			ShiftCoverageService.EventCode(Dept).Should().Be("NSC:7");
		}
	}
}
