using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Identity;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Rotations;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// PR #602 review fixes (fork D3), deployment rotation alerts: the sweep reads every open deployment, not only the most recent 100 (CR036);
	/// a claimed alert whose handoff failed or never happened is retried once its lease is stale, within a day (CR037); a pass stopped at the
	/// alert cap leaves the department to be visited again (CR038); the deployed member who is the only manager still gets the managers'
	/// notice when their own is off (CR121).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class DeploymentAlertsPr602D3Tests
	{
		private const int Dept = 9602;
		private const string Admin = "ADMIN-D3";

		// 12:00 UTC, 22 December 2026 (department in UTC).
		private static readonly DateTime Now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

		private Mock<IShiftPacksService> _packs;
		private Mock<IDeploymentService> _deployments;
		private Mock<IShiftDeploymentHoldsRepository> _holds;
		private Mock<IWorkforceRowRepository> _rows;
		private Mock<IDepartmentsService> _departments;
		private Mock<IShiftNotificationService> _notices;
		private List<DeploymentRotationAlert> _stored;
		private List<ShiftNotice> _sent;
		private DeploymentAlertSettings _settings;
		private HashSet<string> _active;
		private List<Deployment> _open;
		private List<IdentityUser> _admins;

		[SetUp]
		public void SetUp()
		{
			DeploymentAlertsService.ResetPassState();
			_settings = DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);
			_stored = new List<DeploymentRotationAlert>();
			_sent = new List<ShiftNotice>();
			_active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin };
			_open = new List<Deployment>();
			_admins = new List<IdentityUser> { new IdentityUser { Id = Admin } };

			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(true);
			_packs.Setup(p => p.GetSettingsAsync<DeploymentAlertSettings>(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(() => (_settings, 1));
			_packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(new ShiftPackAccess
			{
				ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, DeploymentAlerts = true
			});

			// Most recent first, paged as the repository pages (skip/take).
			_deployments = new Mock<IDeploymentService>();
			_deployments.Setup(d => d.GetDeploymentsForDepartmentAsync(Dept, true, It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int _, bool _, int skip, int take) => _open.Skip(skip).Take(take)
					.Select(d => new Deployment { DeploymentId = d.DeploymentId, DepartmentId = Dept, Status = d.Status }).ToList());
			_deployments.Setup(d => d.GetDeploymentByIdAsync(It.IsAny<string>(), Dept))
				.ReturnsAsync((string id, int _) => _open.FirstOrDefault(d => d.DeploymentId == id));

			_holds = new Mock<IShiftDeploymentHoldsRepository>();
			_holds.Setup(h => h.GetDepartmentsToSyncAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { Dept });

			_rows = new Mock<IWorkforceRowRepository>();
			_rows.Setup(r => r.ListAsync<DeploymentRotationAlert>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, object filter, int skip, int take, bool _, CancellationToken _) =>
				{
					var id = (string)filter.GetType().GetProperty("DeploymentId")?.GetValue(filter);
					return _stored.Where(s => id == null || s.DeploymentId == id).Skip(skip).Take(take).Select(DeploymentAlertsSweepTests.Copy).ToList();
				});
			_rows.Setup(r => r.InsertAsync(It.IsAny<DeploymentRotationAlert>())).Returns((DeploymentRotationAlert row) =>
			{
				if (_stored.Any(s => s.DeploymentId == row.DeploymentId && s.UserId == row.UserId && s.Day == row.Day))
					throw new Npgsql.PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505");
				_stored.Add(DeploymentAlertsSweepTests.Copy(row));
				return Task.CompletedTask;
			});
			_rows.Setup(r => r.UpdateAsync(It.IsAny<DeploymentRotationAlert>(), It.IsAny<int?>())).Returns((DeploymentRotationAlert row, int? expected) =>
			{
				var index = _stored.FindIndex(s => s.Id == row.Id);
				if (index < 0 || (expected.HasValue && _stored[index].Revision != expected.Value))
					return Task.FromResult(false);
				_stored[index] = DeploymentAlertsSweepTests.Copy(row);
				return Task.FromResult(true);
			});

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => _active);
			_departments.Setup(d => d.GetActiveAdminsForDepartmentAsync(Dept)).ReturnsAsync(() => _admins);

			_notices = new Mock<IShiftNotificationService>();
			_notices.Setup(n => n.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.Callback<ShiftNotice, CancellationToken>((notice, _) => _sent.Add(notice))
				.ReturnsAsync(new ShiftNoticeResult());
		}

		[TearDown]
		public void TearDown() => DeploymentAlertsService.ResetPassState();

		private DeploymentAlertsService Service() => new DeploymentAlertsService(_packs.Object, _deployments.Object, _holds.Object, _rows.Object, _departments.Object,
			_notices.Object, Mock.Of<IUserProfileService>(), Mock.Of<IPermissionsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>());

		/// <summary>An open deployment (appended: the list is most recent first, so later calls add older deployments).</summary>
		private Deployment Open(string id, DateTime startUtc, params string[] members)
		{
			var deployment = new Deployment
			{
				DeploymentId = id, DepartmentId = Dept, Name = "Deployment " + id, Status = (int)DeploymentStatuses.Active, StartOn = startUtc,
				Personnel = members.Select(m => new DeploymentPersonnel { UserId = m, AddedOn = startUtc.AddDays(-1), DisplayName = "Member " + m }).ToList()
			};
			_open.Add(deployment);
			foreach (var member in members)
				_active.Add(member);
			return deployment;
		}

		/// <summary>An earlier alert day the claiming pass recorded as skipped (settled, never sent).</summary>
		private void Settled(string userId, int day) => _stored.Add(new DeploymentRotationAlert
		{
			Id = "settled-" + userId + "-" + day, DepartmentId = Dept, DeploymentId = "dep-1", UserId = userId, Day = day, CreatedOn = Now.AddDays(-1),
			AlertedOn = Now.AddDays(-1), DeliveredOn = Now.AddDays(-1), Revision = 1
		});

		// ---------------------------------------------------------------- CR036

		[Test]
		public async Task The_sweep_reaches_a_deployment_past_the_most_recent_hundred_and_past_one_page()
		{
			// 600 open deployments, the 599 most recent with nobody due; the oldest one's member is on day 22.
			for (var i = 0; i < 599; i++)
				Open("recent-" + i, Now.AddDays(-2));
			Open("oldest", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), "OLD-1");

			var pass = await Service().SweepAsync(Dept, Now);

			pass.Sent.Should().Be(1);
			pass.Complete.Should().BeTrue();
			_sent.Should().Contain(n => n.RecipientUserIds.Contains("OLD-1"));
			_deployments.Verify(d => d.GetDeploymentsForDepartmentAsync(Dept, true, 0, It.IsAny<int>()), Times.Once);
			_deployments.Verify(d => d.GetDeploymentsForDepartmentAsync(Dept, true, 500, It.IsAny<int>()), Times.Once);
		}

		[Test]
		public async Task The_page_counts_every_open_deployment_and_says_how_many_it_lists()
		{
			for (var i = 0; i < 101; i++)
				Open("dep-" + i, Now.AddDays(-2), "M-" + i);

			var view = await Service().GetAsync(Dept, Admin);

			view.Deployments.Should().Be(101);
			view.DeploymentsShown.Should().Be(DeploymentAlertsService.MaxDeployments);
			view.Members.Select(m => m.DeploymentId).Distinct().Should().HaveCount(DeploymentAlertsService.MaxDeployments);
			view.Members.Should().NotContain(m => m.DeploymentId == "dep-100", "the page lists the most recent deployments");
		}

		// ---------------------------------------------------------------- CR037

		[Test]
		public async Task A_claim_left_pending_by_a_stopped_pass_is_sent_once_its_lease_is_stale()
		{
			Open("dep-1", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), "MEMBER-1");
			Settled("MEMBER-1", 14);
			// A pass claimed day 21 at 11:55 and stopped before the handoff.
			_stored.Add(new DeploymentRotationAlert
			{
				Id = "claim-1", DepartmentId = Dept, DeploymentId = "dep-1", UserId = "MEMBER-1", Day = 21, CreatedOn = Now.AddMinutes(-5), AlertedOn = Now.AddMinutes(-5),
				Revision = 1
			});

			var inLease = await Service().SweepAsync(Dept, Now);
			inLease.Sent.Should().Be(0);
			inLease.Complete.Should().BeFalse("the claim's pass may still hand it off; the department is visited again");
			_sent.Should().BeEmpty();

			var stale = await Service().SweepAsync(Dept, Now.AddMinutes(10));
			stale.Sent.Should().Be(1);
			stale.Complete.Should().BeTrue();
			_sent.Should().Contain(n => n.RecipientUserIds.Contains("MEMBER-1"));
			var row = _stored.Single(s => s.Day == 21);
			row.DeliveredOn.Should().Be(Now.AddMinutes(10));
			row.Revision.Should().Be(3, "re-claimed, then marked delivered");

			_sent.Clear();
			(await Service().SweepAsync(Dept, Now.AddHours(1))).Sent.Should().Be(0);
			_sent.Should().BeEmpty("a delivered alert is never sent again");
		}

		[Test]
		public async Task A_pending_claim_older_than_the_retry_window_is_left()
		{
			Open("dep-1", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), "MEMBER-1");
			Settled("MEMBER-1", 14);
			_stored.Add(new DeploymentRotationAlert
			{
				Id = "claim-1", DepartmentId = Dept, DeploymentId = "dep-1", UserId = "MEMBER-1", Day = 21, CreatedOn = Now.AddHours(-25), AlertedOn = Now.AddHours(-25),
				Revision = 1
			});

			var pass = await Service().SweepAsync(Dept, Now);

			pass.Sent.Should().Be(0);
			pass.Complete.Should().BeTrue();
			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task Two_passes_racing_for_a_stale_claim_send_it_once()
		{
			Open("dep-1", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), "MEMBER-1");
			Settled("MEMBER-1", 14);
			_stored.Add(new DeploymentRotationAlert
			{
				Id = "claim-1", DepartmentId = Dept, DeploymentId = "dep-1", UserId = "MEMBER-1", Day = 21, CreatedOn = Now.AddMinutes(-30), AlertedOn = Now.AddMinutes(-30),
				Revision = 1
			});
			// The other pass re-claims the row between this pass's read and its conditional update.
			var read = false;
			_rows.Setup(r => r.ListAsync<DeploymentRotationAlert>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() =>
				{
					var copies = _stored.Select(DeploymentAlertsSweepTests.Copy).ToList();
					if (!read)
					{
						read = true;
						var claim = _stored.Single(s => s.Id == "claim-1");
						claim.Revision = 2;
						claim.AlertedOn = Now;
					}
					return copies;
				});

			var pass = await Service().SweepAsync(Dept, Now);

			pass.Sent.Should().Be(0);
			pass.Complete.Should().BeFalse();
			_sent.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR038

		[Test]
		public async Task A_pass_stopped_at_the_alert_cap_leaves_the_department_for_the_next_pass()
		{
			_settings.NotifyManagers = false;
			var members = Enumerable.Range(0, DeploymentAlertsService.MaxAlertsPerPass + 1).Select(i => "BULK-" + i).ToArray();
			Open("big", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), members);
			var service = Service();

			(await service.RunAsync(Now)).Should().Be(DeploymentAlertsService.MaxAlertsPerPass);
			(await service.RunAsync(Now.AddHours(2))).Should().Be(1, "the department was not marked done, so the member past the cap is reached the same day");
			(await service.RunAsync(Now.AddHours(4))).Should().Be(0);

			_sent.SelectMany(n => n.RecipientUserIds).Should().OnlyHaveUniqueItems().And.HaveCount(members.Length);
			_deployments.Verify(d => d.GetDeploymentsForDepartmentAsync(Dept, true, 0, It.IsAny<int>()), Times.Exactly(2),
				"the third pass finds the department done for the day");
		}

		// ---------------------------------------------------------------- CR121

		[Test]
		public async Task The_member_who_is_the_only_manager_gets_the_managers_notice_when_their_own_is_off()
		{
			_settings.NotifyMember = false;
			_settings.NotifyManagers = true;
			Open("dep-1", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), "BOSS-1");
			_admins = new List<IdentityUser> { new IdentityUser { Id = "BOSS-1" } };

			(await Service().SweepAsync(Dept, Now)).Sent.Should().Be(1);

			var notice = _sent.Should().ContainSingle().Subject;
			notice.RecipientUserIds.Should().Equal("BOSS-1");
			notice.Message.Should().Contain("Member BOSS-1", "it is the managers' notice, which names the member");
		}

		[Test]
		public void The_member_is_left_out_of_the_managers_notice_only_when_they_get_their_own()
		{
			var both = new DeploymentAlertSettings { NotifyMember = true, NotifyManagers = true };
			DeploymentAlertsService.Recipients(both, "U1", true, new[] { "U1", "A1" })
				.Should().Equal(("U1", true), ("A1", false));
			DeploymentAlertsService.Recipients(both, "U1", false, new[] { "U1", "A1" })
				.Should().Equal(("U1", false), ("A1", false));

			var managersOnly = new DeploymentAlertSettings { NotifyMember = false, NotifyManagers = true };
			DeploymentAlertsService.Recipients(managersOnly, "U1", true, new[] { "U1", "u1", null })
				.Should().Equal(("U1", false));
		}
	}

	/// <summary>
	/// PR #602 review fixes (fork D3), CR047: a seat fill made without the standing seat holders (their read failed) says so, so the ECC
	/// same-position check can treat it as unavailable; other callers keep using the fallback fill.
	/// </summary>
	[TestFixture]
	public class ShiftPositionsPr602D3Tests
	{
		private const int Dept = 9604;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int Firefighter = 4;

		private Mock<IWorkforceRowRepository> _workforceRows;
		private ShiftPositionsService _service;

		[SetUp]
		public void SetUp()
		{
			var startsOnUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(7), DateTimeKind.Utc);
			var positions = new Mock<IShiftPositionsRepository>();
			positions.Setup(p => p.GetForShiftAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition { ShiftPositionId = 31, DepartmentId = Dept, ShiftId = ShiftId, Name = "Firefighter", RequiredRoleId = Firefighter, MinimumCount = 2, IsRequired = true }
			});
			var overrides = new Mock<IShiftSeatOverridesRepository>();
			overrides.Setup(o => o.GetForDayAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftSeatOverride>());
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.IsEnabledAsync(Dept)).ReturnsAsync(true);
			var roster = new Mock<IRosterService>();
			roster.Setup(r => r.GetScheduleForDayAsync(ShiftDayId, It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new ShiftDaySchedule
			{
				Day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = startsOnUtc.Date },
				Shift = new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" },
				Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "ff1" }, new ShiftDayRosterEntry { UserId = "ff2" } },
				StartsOnUtc = startsOnUtc, EndsOnUtc = startsOnUtc.AddDays(1)
			});
			roster.Setup(r => r.GetPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy());
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["ff2"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			});
			roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = Dept } });
			var coverages = new Mock<IPersonnelRoleCoveragesRepository>();
			coverages.Setup(c => c.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>());
			_workforceRows = new Mock<IWorkforceRowRepository>();

			_service = new ShiftPositionsService(positions.Object, coverages.Object, overrides.Object, rotations.Object, Mock.Of<IShiftsService>(), roles.Object,
				Mock.Of<IUnitsService>(), new Lazy<IRosterService>(() => roster.Object), new Lazy<ICertificationService>(Mock.Of<ICertificationService>),
				Mock.Of<IEventAggregator>(), Mock.Of<IDepartmentsService>(), Mock.Of<IDepartmentGroupsService>(), Mock.Of<IMemberLeaveService>(),
				new Lazy<IMemberAvailabilityService>(Mock.Of<IMemberAvailabilityService>), _workforceRows.Object);
		}

		[Test]
		public async Task A_failed_standing_holder_read_still_fills_the_seats_and_says_the_holders_are_missing()
		{
			_workforceRows.Setup(w => w.ListAsync<Resgrid.Model.ShiftBids.WorkforcePositionHolder>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(),
				It.IsAny<bool>())).ThrowsAsync(new TimeoutException("store down"));

			var day = await _service.EvaluateDayAsync(Dept, ShiftDayId);

			day.SeatHoldersUnavailable.Should().BeTrue();
			day.Positions.Should().ContainSingle().Which.Seats.Should().HaveCount(2, "other callers keep the fallback fill");
		}

		[Test]
		public async Task A_holder_read_that_succeeds_leaves_the_fill_complete()
		{
			_workforceRows.Setup(w => w.ListAsync<Resgrid.Model.ShiftBids.WorkforcePositionHolder>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(),
				It.IsAny<bool>())).ReturnsAsync(new List<Resgrid.Model.ShiftBids.WorkforcePositionHolder>());

			(await _service.EvaluateDayAsync(Dept, ShiftDayId)).SeatHoldersUnavailable.Should().BeFalse();
		}
	}

	/// <summary>
	/// PR #602 review fixes (fork D3), the other operational packs and their pages: EMS demand counts elapsed time across daylight-saving changes
	/// and commitments crossing the window's start, from the call rows alone (CR044-CR046); ECC pairing checks by day only where seats are
	/// unknown (CR047, CR048) and keeps one console position per preset (CR049); EOC refuses a start day past the calendar and level numbers
	/// outside 0-99 (CR126, CR139); pack settings commit with their audit event and only a competing insert is a conflict (CR043, CR127); the
	/// scheduled reports apply the delivery's membership rule, the program's own year and the built report's link (CR042, CR123, CR145); the
	/// pages keep stored precision and refuse unreadable numbers (CR057, CR134-CR141).
	/// </summary>
	[TestFixture]
	public class ShiftPacksPr602D3Tests
	{
		private const int Dept = 9603;
		private const string Admin = "ADMIN-D3";

		private static Mock<IShiftPacksService> Packs(ShiftPackAccess access = null)
		{
			var packs = new Mock<IShiftPacksService>();
			packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(access ?? new ShiftPackAccess
			{
				ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, Ecc = true, EmsDemand = true, Eoc = true, DeploymentAlerts = true,
				ActivityPoints = true, ResponseObjectives = true, CanManageActivityPoints = true
			});
			packs.Setup(p => p.IsPackEnabledAsync(Dept, It.IsAny<string>())).ReturnsAsync(true);
			return packs;
		}

		private static Mock<IDepartmentsService> Departments(string timeZone = "UTC")
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = timeZone, Name = "D3" });
			departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string> { Admin });
			return departments;
		}

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try
			{
				await call();
			}
			catch (ShiftPackException ex)
			{
				return ex;
			}
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}

		// ---------------------------------------------------------------- EMS demand (CR044, CR045, CR046)

		private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

		private static DateTime ToPacific(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Pacific);

		[Test]
		public void A_commitment_in_the_repeated_fall_back_hour_counts_its_elapsed_hour()
		{
			// 1 November 2026, Pacific: 08:30-09:30 UTC is 01:30 PDT to 01:30 PST, one hour of elapsed time.
			// Monday 26 October 00:00 PDT to Monday 2 November 00:00 PST: one week (and the extra hour).
			var fromUtc = new DateTime(2026, 10, 26, 7, 0, 0, DateTimeKind.Utc);
			var toUtc = new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
			var commitment = new UnitCommitment
			{
				UnitId = 1, StartUtc = new DateTime(2026, 11, 1, 8, 30, 0, DateTimeKind.Utc), EndUtc = new DateTime(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc)
			};
			commitment.StartLocal = ToPacific(commitment.StartUtc.Value);
			commitment.EndLocal = ToPacific(commitment.EndUtc.Value);
			commitment.StartLocal.Should().Be(commitment.EndLocal, "both ends read 01:30 local");

			var curve = DemandCurveCalculator.Build(new EmsDemandSettings { Weeks = 1 }, ToPacific(fromUtc), ToPacific(toUtc), null, new[] { commitment }, fromUtc, toUtc, ToPacific);

			curve.TotalCommittedUnitHours.Should().Be(1d);
			// Sunday 01:00 local holds the whole hour (both halves fall in the local 01:00 hour, before and after the change).
			curve.Hours.Single(h => h.HourOfWeek == 1).CommittedUnitHours.Should().Be(1d);

			// The local endpoints alone lose it (the behaviour without instants).
			DemandCurveCalculator.Build(new EmsDemandSettings { Weeks = 1 }, ToPacific(fromUtc), ToPacific(toUtc), null,
				new[] { new UnitCommitment { UnitId = 1, StartLocal = commitment.StartLocal, EndLocal = commitment.EndLocal } }).TotalCommittedUnitHours.Should().Be(0d);
		}

		[Test]
		public void A_commitment_across_the_spring_forward_counts_one_hour_not_two()
		{
			// 8 March 2026, Pacific: 09:30-10:30 UTC is 01:30 PST to 03:30 PDT; elapsed one hour.
			var fromUtc = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
			var toUtc = fromUtc.AddDays(14);
			var commitment = new UnitCommitment
			{
				UnitId = 1, StartUtc = new DateTime(2026, 3, 8, 9, 30, 0, DateTimeKind.Utc), EndUtc = new DateTime(2026, 3, 8, 10, 30, 0, DateTimeKind.Utc)
			};
			commitment.StartLocal = ToPacific(commitment.StartUtc.Value);
			commitment.EndLocal = ToPacific(commitment.EndUtc.Value);

			var curve = DemandCurveCalculator.Build(new EmsDemandSettings { Weeks = 2 }, ToPacific(fromUtc), ToPacific(toUtc), null, new[] { commitment }, fromUtc, toUtc, ToPacific);

			// Two weeks: the hour-of-week averages are halved.
			curve.TotalCommittedUnitHours.Should().Be(0.5d);
			curve.Hours.Single(h => h.HourOfWeek == 1).CommittedUnitHours.Should().Be(0.25d);
			curve.Hours.Single(h => h.HourOfWeek == 3).CommittedUnitHours.Should().Be(0.25d);
			curve.Hours.Single(h => h.HourOfWeek == 2).CommittedUnitHours.Should().Be(0d, "02:00 does not exist that night");
		}

		[Test]
		public void A_commitment_across_the_window_start_counts_only_its_time_inside()
		{
			var fromUtc = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
			var toUtc = fromUtc.AddDays(7);
			var commitment = new UnitCommitment { UnitId = 1, StartUtc = fromUtc.AddMinutes(-15), EndUtc = fromUtc.AddMinutes(45) };

			var curve = DemandCurveCalculator.Build(new EmsDemandSettings { Weeks = 1 }, fromUtc, toUtc, null, new[] { commitment }, fromUtc, toUtc, u => u);

			curve.TotalCommittedUnitHours.Should().Be(0.75d);
		}

		[Test]
		public async Task The_curve_reads_call_rows_from_one_commitment_before_the_window_and_counts_only_window_call_starts()
		{
			var today = DateTime.UtcNow.Date;
			var fromUtc = today.AddDays(-7);
			var packs = Packs();
			packs.Setup(p => p.GetSettingsAsync<EmsDemandSettings>(Dept, ShiftPackKeys.EmsDemand)).ReturnsAsync((new EmsDemandSettings { Weeks = 1 }, 1));
			var before = new Call { CallId = 1, DepartmentId = Dept, LoggedOn = fromUtc.AddMinutes(-15), Type = "Medical" };
			var inside = new Call { CallId = 2, DepartmentId = Dept, LoggedOn = fromUtc.AddHours(1), Type = "Medical" };
			var callRows = new Mock<ICallsRepository>();
			callRows.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<Call> { before, inside });
			var attribution = new Mock<ICallStatusAttributionService>();
			attribution.Setup(a => a.GetUnitTimelinesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<UnitState>>());
			attribution.Setup(a => a.GetUnitDispatchesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<CallDispatchUnit>>
			{
				// Dispatched 15 minutes before the window, released 45 minutes into it.
				[1] = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = 1, UnitId = 5, DispatchedOn = fromUtc.AddMinutes(-15), ReleasedOn = fromUtc.AddMinutes(45) } }
			});
			var units = new Mock<IUnitsService>();
			units.Setup(u => u.GetCustomUnitStateBaseTypesAsync(Dept)).ReturnsAsync(new Dictionary<int, int>());
			units.Setup(u => u.GetUnitsForDepartmentIncludingDeletedAsync(Dept)).ReturnsAsync(new List<Unit> { new Unit { UnitId = 5, DepartmentId = Dept, Type = "ALS" } });
			var calls = new Mock<ICallsService>(MockBehavior.Strict);
			var service = new EmsDemandService(packs.Object, Departments().Object, calls.Object, units.Object, attribution.Object, callRows.Object);

			var view = await service.BuildCurveAsync(Dept, Admin);

			callRows.Verify(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, fromUtc - EmsDemandService.MaxCommitment, today), Times.Once);
			view.Curve.Calls.Should().Be(1, "a call logged before the window is not a call start in it");
			view.Commitments.Should().Be(1);
			view.Curve.TotalCommittedUnitHours.Should().Be(0.75d, "its unit's 45 minutes inside the window count");
		}

		// ---------------------------------------------------------------- ECC (CR047, CR048, CR049)

		private const int TraineeRole = 1, CtoRole = 2;

		[Test]
		public void A_day_without_seat_data_is_checked_by_day_only()
		{
			var settings = new EccPackSettings { PairingEnabled = true, SamePosition = true, TraineeRoleIds = new List<int> { TraineeRole }, CtoRoleIds = new List<int> { CtoRole } };
			PairingDay Day(bool unavailable) => new PairingDay
			{
				ShiftDayId = 1, ShiftId = 1, Day = new DateTime(2026, 12, 1), PositionsUnavailable = unavailable,
				Members = new List<PairingDayMember>
				{
					new PairingDayMember { UserId = "t1", RoleIds = new HashSet<int> { TraineeRole } },
					new PairingDayMember { UserId = "c1", RoleIds = new HashSet<int> { CtoRole } }
				}
			};

			EccPairingChecker.Check(settings, new[] { Day(true) }).Should().BeEmpty("a CTO is on the day and the seats are unknown");
			EccPairingChecker.Check(settings, new[] { Day(false) }).Should().ContainSingle("the seats were read and the CTO holds none of the trainee's");
		}

		private static (EccPackService Service, Mock<IShiftPositionsService> Positions) Ecc(int days, Func<int, ShiftDayPositions> fill)
		{
			var packs = Packs();
			packs.Setup(p => p.GetSettingsAsync<EccPackSettings>(Dept, ShiftPackKeys.Ecc)).ReturnsAsync((new EccPackSettings
			{
				PairingEnabled = true, SamePosition = true, TraineeRoleIds = new List<int> { TraineeRole }, CtoRoleIds = new List<int> { CtoRole }
			}, 1));
			var day1 = new DateTime(2026, 12, 1);
			var window = new RosterWindow
			{
				Schedules = Enumerable.Range(1, days).Select(i => new ShiftDaySchedule
				{
					Day = new ShiftDay { ShiftDayId = i, ShiftId = 7, Day = day1.AddDays(i) }, Shift = new Shift { ShiftId = 7, Name = "A" }
				}).ToList(),
				Segments = Enumerable.Range(1, days).SelectMany(i => new[]
				{
					new RosterSegment { ShiftDayId = i, UserId = "t1", Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed },
					new RosterSegment { ShiftDayId = i, UserId = "c1", Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed }
				}).ToList()
			};
			var roster = new Mock<IRosterService>();
			roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(window);
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				["t1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = TraineeRole, DepartmentId = Dept } },
				["c1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = CtoRole, DepartmentId = Dept } }
			});
			var positions = new Mock<IShiftPositionsService>();
			positions.Setup(p => p.EvaluateDayAsync(Dept, It.IsAny<int>(), null, false)).ReturnsAsync((int _, int shiftDayId, DateTime? _, bool _) => fill(shiftDayId));
			return (new EccPackService(packs.Object, positions.Object, Mock.Of<IShiftsService>(), roles.Object, roster.Object, Departments().Object,
				Mock.Of<IUserProfileService>()), positions);
		}

		/// <summary>Trainee and CTO seated on the same position.</summary>
		private static ShiftDayPositions Paired() => new ShiftDayPositions
		{
			Positions = new List<PositionFill>
			{
				new PositionFill
				{
					Position = new ShiftPosition { ShiftPositionId = 3, DepartmentId = Dept, Name = "Console 1" },
					Seats = new List<SeatAssignment> { new SeatAssignment { UserId = "t1" }, new SeatAssignment { UserId = "c1" } }
				}
			}
		};

		[Test]
		public async Task A_seat_fill_made_without_the_standing_holders_is_treated_as_unavailable()
		{
			// The fallback fill seats nobody on a shared position (the holders' read failed); judged by it, the trainee would be unpaired.
			var (service, _) = Ecc(1, _ => new ShiftDayPositions { SeatHoldersUnavailable = true });

			var view = await service.GetPairingFindingsAsync(Dept, Admin, 7);

			view.PositionsUnavailable.Should().BeTrue();
			view.Findings.Should().BeEmpty("the day is checked by day only, and a CTO is on it");
		}

		[Test]
		public async Task Days_past_the_seat_read_limit_are_checked_by_day_only()
		{
			var (service, positions) = Ecc(EccPackService.MaxSeatEvaluations + 3, _ => Paired());

			var view = await service.GetPairingFindingsAsync(Dept, Admin, EccPackService.MaxPairingDays);

			view.PositionsUnavailable.Should().BeTrue();
			view.Findings.Should().BeEmpty();
			positions.Verify(p => p.EvaluateDayAsync(Dept, It.IsAny<int>(), null, false), Times.Exactly(EccPackService.MaxSeatEvaluations));
		}

		/// <summary>What the store throws when M0464's UX_ShiftPositions_Dept_Shift_PresetKey refuses a second live seat for a preset.</summary>
		private static Npgsql.PostgresException PresetTaken() =>
			new Npgsql.PostgresException("duplicate key value violates unique constraint \"ux_shiftpositions_dept_shift_presetkey\"", "ERROR", "ERROR", "23505");

		/// <summary>
		/// The ECC service over a positions service whose reads of shift 9 come from <paramref name="reads"/> (one call each, the last repeated) and
		/// whose inserts run <paramref name="insert"/>; every position handed to SavePositionAsync is captured.
		/// </summary>
		private static (EccPackService Service, Mock<IShiftPositionsService> Positions, List<ShiftPosition> Saved) Presets(
			Func<ShiftPosition, Task<RotationOutcome<ShiftPosition>>> insert = null, params Func<List<ShiftPosition>>[] reads)
		{
			var shifts = new Mock<IShiftsService>();
			shifts.Setup(s => s.GetShiftByIdAsync(9)).ReturnsAsync(new Shift { ShiftId = 9, DepartmentId = Dept, Name = "A" });
			var positions = new Mock<IShiftPositionsService>();
			var read = 0;
			positions.Setup(p => p.GetPositionsAsync(Dept, 9)).Returns(() =>
			{
				var next = reads.Length == 0 ? () => new List<ShiftPosition>() : reads[Math.Min(read++, reads.Length - 1)];
				return Task.FromResult(next());
			});
			var saved = new List<ShiftPosition>();
			positions.Setup(p => p.SavePositionAsync(It.IsAny<ShiftPosition>(), Admin, It.IsAny<CancellationToken>()))
				.Returns((ShiftPosition p, string _, CancellationToken _) =>
				{
					saved.Add(p);
					return insert != null
						? insert(p)
						: Task.FromResult(RotationOutcome<ShiftPosition>.Ok(new ShiftPosition { ShiftPositionId = 20 + saved.Count, Name = p.Name, PresetKey = p.PresetKey }));
				});
			return (new EccPackService(Packs().Object, positions.Object, shifts.Object, Mock.Of<IPersonnelRolesService>(), Mock.Of<IRosterService>(), Departments().Object,
				Mock.Of<IUserProfileService>()), positions, saved);
		}

		[Test]
		public async Task A_preset_another_request_inserted_first_is_reported_as_existing_and_nothing_is_removed()
		{
			// Both requests read the shift before either inserted; the unique index refuses this one's insert.
			var (service, positions, saved) = Presets(_ => Task.FromException<RotationOutcome<ShiftPosition>>(PresetTaken()),
				() => new List<ShiftPosition>(),
				() => new List<ShiftPosition> { new ShiftPosition { ShiftPositionId = 7, DepartmentId = Dept, ShiftId = 9, Name = "Call taker", PresetKey = "call-taker" } });

			var result = await service.AddConsolePositionsAsync(Dept, Admin, 9, new[] { "call-taker" });

			var outcome = result.Positions.Should().ContainSingle().Subject;
			outcome.Outcome.Should().Be(EccPositionOutcomes.Exists);
			outcome.ShiftPositionId.Should().Be(7, "the seat the other request added is the one kept");
			saved.Should().ContainSingle().Which.PresetKey.Should().Be("call-taker");
			positions.Verify(p => p.DeletePositionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task The_first_insert_of_a_preset_is_added_with_its_key_and_not_read_back()
		{
			var (service, positions, saved) = Presets();

			var result = await service.AddConsolePositionsAsync(Dept, Admin, 9, new[] { "CALL-TAKER", "supervisor" });

			result.Positions.Select(p => (p.Key, p.Outcome, p.ShiftPositionId)).Should().Equal(
				("call-taker", EccPositionOutcomes.Added, (int?)21), ("supervisor", EccPositionOutcomes.Added, (int?)22));
			saved.Select(p => p.PresetKey).Should().Equal("call-taker", "supervisor");
			positions.Verify(p => p.GetPositionsAsync(Dept, 9), Times.Once);
			positions.Verify(p => p.DeletePositionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_preset_seat_the_department_renamed_still_counts_as_the_preset()
		{
			var (service, _, saved) = Presets(null,
				() => new List<ShiftPosition> { new ShiftPosition { ShiftPositionId = 5, DepartmentId = Dept, ShiftId = 9, Name = "Intake", PresetKey = "call-taker" } });

			var result = await service.AddConsolePositionsAsync(Dept, Admin, 9, new[] { "call-taker" });

			result.Positions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Outcome = EccPositionOutcomes.Exists, ShiftPositionId = (int?)5 });
			saved.Should().BeEmpty();
		}

		[Test]
		public async Task A_refused_preset_whose_winner_cannot_be_read_is_still_existing_and_the_rest_are_added()
		{
			var (service, _, _) = Presets(p => p.PresetKey == "call-taker"
					? Task.FromException<RotationOutcome<ShiftPosition>>(PresetTaken())
					: Task.FromResult(RotationOutcome<ShiftPosition>.Ok(new ShiftPosition { ShiftPositionId = 30, Name = p.Name, PresetKey = p.PresetKey })),
				() => new List<ShiftPosition>(),
				() => throw new TimeoutException("read lost"));

			var result = await service.AddConsolePositionsAsync(Dept, Admin, 9, new[] { "call-taker", "supervisor" });

			result.Positions.Select(p => (p.Key, p.Outcome, p.ShiftPositionId)).Should().Equal(
				("call-taker", EccPositionOutcomes.Exists, (int?)null), ("supervisor", EccPositionOutcomes.Added, (int?)30));
		}

		[Test]
		public async Task Other_store_errors_on_a_preset_insert_are_not_read_as_existing()
		{
			var (service, _, _) = Presets(_ => Task.FromException<RotationOutcome<ShiftPosition>>(new TimeoutException("connection lost")));

			Func<Task> add = () => service.AddConsolePositionsAsync(Dept, Admin, 9, new[] { "call-taker" });

			await add.Should().ThrowAsync<TimeoutException>();
		}

		// ---------------------------------------------------------------- EOC (CR126, CR139)

		[Test]
		public async Task A_start_day_whose_periods_run_past_the_calendar_is_refused()
		{
			var packs = Packs();
			packs.Setup(p => p.GetSettingsAsync<EocPackSettings>(Dept, ShiftPackKeys.Eoc)).ReturnsAsync((EocPresets.NimsStyle(), 1));
			var service = new EocPackService(packs.Object, Mock.Of<IPersonnelRolesService>(), Departments().Object);

			var refusal = await Refusal(() => service.PlanAsync(Dept, Admin, 1, "12h", new DateTime(9999, 12, 31), 2));

			refusal.StatusCode.Should().Be(400);
			refusal.Errors.Should().Equal("StartDay");
			(await service.PlanAsync(Dept, Admin, 1, "12h", new DateTime(9999, 12, 30), 2)).Periods.Should().HaveCount(2, "the last period ends on 31 December 9999");
		}

		[Test]
		public void Periods_fit_only_when_the_last_one_ends_on_a_representable_date()
		{
			var template = new EocPeriodTemplate { Key = "12h", Name = "12h", Hours = 12, StartMinute = 7 * 60 };
			EocPlanner.Fits(template, new DateTime(9999, 12, 31), 1).Should().BeTrue("07:00 to 19:00 on the last day");
			EocPlanner.Fits(template, new DateTime(9999, 12, 31), 2).Should().BeFalse("the second period ends past the end of 9999");
			EocPlanner.Fits(template, new DateTime(9999, 12, 30), 2).Should().BeTrue();
			EocPlanner.Fits(template, new DateTime(2026, 12, 8), 60).Should().BeTrue();
			EocPlanner.Fits(null, DateTime.MaxValue, 60).Should().BeTrue("no template, no periods");
		}

		[Test]
		public void Level_numbers_outside_the_editor_range_are_refused()
		{
			EocPackSettings With(int level)
			{
				var settings = EocPresets.NimsStyle();
				settings.Levels[0].Level = level;
				return settings;
			}

			With(100).Validate().Should().Contain("LevelNumber:100");
			With(-1).Validate().Should().Contain("LevelNumber:-1");
			With(EocActivationLevel.MaxLevel).Validate().Should().NotContain(e => e.StartsWith("LevelNumber"));
			With(EocActivationLevel.MinLevel).Validate().Should().NotContain(e => e.StartsWith("LevelNumber"));
		}

		// ---------------------------------------------------------------- pack settings (CR043, CR127)

		private sealed class SettingsHarness
		{
			public Mock<IWorkforceRowRepository> Rows = new Mock<IWorkforceRowRepository>();
			public Mock<IAuditLogsRepository> Audit = new Mock<IAuditLogsRepository>();
			public Mock<IUnitOfWork> UnitOfWork = new Mock<IUnitOfWork>();
			public ShiftPackSetting Stored;

			public ShiftPacksService Service()
			{
				Rows.Setup(r => r.ListAsync<ShiftPackSetting>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
					.ReturnsAsync(() => Stored == null ? new List<ShiftPackSetting>() : new List<ShiftPackSetting> { Stored });
				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.IsEnabledAsync(It.IsAny<string>(), Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
				var departments = Departments();
				departments.Setup(d => d.GetDepartmentMemberAsync(Admin, Dept, false)).ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = Admin, IsAdmin = true });
				UnitOfWork.Setup(u => u.CreateOrGetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync((DbConnection)null);
				return new ShiftPacksService(Rows.Object, departments.Object, Mock.Of<IDepartmentSettingsService>(), flags.Object, Mock.Of<IPersonnelRolesService>(),
					Mock.Of<IPermissionsService>(), Audit.Object, Mock.Of<IDepartmentGroupsService>(), UnitOfWork.Object);
			}
		}

		private static DeploymentAlertSettings AlertSettings() => DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);

		[Test]
		public async Task A_settings_update_and_its_audit_event_commit_together()
		{
			var harness = new SettingsHarness { Stored = new ShiftPackSetting { Id = "row-1", DepartmentId = Dept, PackKey = ShiftPackKeys.DeploymentAlerts, Json = "{}", Revision = 3 } };
			harness.Rows.Setup(r => r.UpdateAsync(It.IsAny<ShiftPackSetting>(), 3)).ReturnsAsync(true);
			harness.Audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog a, CancellationToken _, bool _) => a);

			(await harness.Service().SaveSettingsAsync(Dept, Admin, ShiftPackKeys.DeploymentAlerts, AlertSettings(), 3)).Should().Be(4);

			harness.UnitOfWork.Verify(u => u.CommitChanges(), Times.Once);
			harness.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Never);
		}

		[Test]
		public async Task A_failed_audit_insert_rolls_the_settings_update_back()
		{
			var harness = new SettingsHarness { Stored = new ShiftPackSetting { Id = "row-1", DepartmentId = Dept, PackKey = ShiftPackKeys.DeploymentAlerts, Json = "{}", Revision = 3 } };
			harness.Rows.Setup(r => r.UpdateAsync(It.IsAny<ShiftPackSetting>(), 3)).ReturnsAsync(true);
			harness.Audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException("audit down"));

			Func<Task> save = () => harness.Service().SaveSettingsAsync(Dept, Admin, ShiftPackKeys.DeploymentAlerts, AlertSettings(), 3);

			await save.Should().ThrowAsync<TimeoutException>();
			harness.Rows.Verify(r => r.UpdateAsync(It.IsAny<ShiftPackSetting>(), 3), Times.Once);
			harness.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
			harness.UnitOfWork.Verify(u => u.CommitChanges(), Times.Never);
		}

		[Test]
		public async Task A_transaction_already_open_is_joined_not_committed()
		{
			var harness = new SettingsHarness { Stored = new ShiftPackSetting { Id = "row-1", DepartmentId = Dept, PackKey = ShiftPackKeys.DeploymentAlerts, Json = "{}", Revision = 3 } };
			harness.UnitOfWork.SetupGet(u => u.Transaction).Returns(Mock.Of<DbTransaction>());
			harness.Rows.Setup(r => r.UpdateAsync(It.IsAny<ShiftPackSetting>(), 3)).ReturnsAsync(true);
			harness.Audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog a, CancellationToken _, bool _) => a);

			await harness.Service().SaveSettingsAsync(Dept, Admin, ShiftPackKeys.DeploymentAlerts, AlertSettings(), 3);

			harness.UnitOfWork.Verify(u => u.CommitChanges(), Times.Never);
			harness.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Never);
		}

		[Test]
		public async Task Only_a_competing_first_insert_is_a_conflict()
		{
			var lost = new SettingsHarness();
			lost.Rows.Setup(r => r.InsertAsync(It.IsAny<ShiftPackSetting>())).ThrowsAsync(new Npgsql.PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505"));
			var conflict = await Refusal(() => lost.Service().SaveSettingsAsync(Dept, Admin, ShiftPackKeys.DeploymentAlerts, AlertSettings(), null));
			conflict.StatusCode.Should().Be(409);
			lost.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Once);

			var down = new SettingsHarness();
			down.Rows.Setup(r => r.InsertAsync(It.IsAny<ShiftPackSetting>())).ThrowsAsync(new TimeoutException("connection lost"));
			Func<Task> save = () => down.Service().SaveSettingsAsync(Dept, Admin, ShiftPackKeys.DeploymentAlerts, AlertSettings(), null);
			await save.Should().ThrowAsync<TimeoutException>("a store failure is not a conflict a reload resolves");
			down.Audit.Verify(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public void Unique_violations_are_told_apart_from_other_store_errors()
		{
			ShiftPackStoreErrors.IsUniqueViolation(new Npgsql.PostgresException("dup", "ERROR", "ERROR", "23505")).Should().BeTrue();
			ShiftPackStoreErrors.IsUniqueViolation(new Npgsql.PostgresException("fk", "ERROR", "ERROR", "23503")).Should().BeFalse();
			ShiftPackStoreErrors.IsUniqueViolation(new InvalidOperationException("wrapped", new Npgsql.PostgresException("dup", "ERROR", "ERROR", "23505"))).Should().BeTrue();
			ShiftPackStoreErrors.IsUniqueViolation(new InvalidOperationException("Cannot insert duplicate key row in object 'dbo.X'")).Should().BeTrue();
			ShiftPackStoreErrors.IsUniqueViolation(new TimeoutException("connection lost")).Should().BeFalse();
			ShiftPackStoreErrors.IsUniqueViolation(null).Should().BeFalse();
		}

		// ---------------------------------------------------------------- scheduled reports (CR042, CR123, CR145)

		private sealed class FixedClock : TimeProvider
		{
			private readonly DateTimeOffset _now;
			public FixedClock(DateTime utc) => _now = new DateTimeOffset(utc, TimeSpan.Zero);
			public override DateTimeOffset GetUtcNow() => _now;
		}

		private sealed class ReportHarness
		{
			public Mock<IActivityPointsService> Points = new Mock<IActivityPointsService>();
			public Mock<IResponseObjectivesService> Objectives = new Mock<IResponseObjectivesService>();
			public Mock<IScheduledTasksService> Scheduled = new Mock<IScheduledTasksService>();
			public Mock<IDepartmentsService> Departments = ShiftPacksPr602D3Tests.Departments();
			public DepartmentMember Member = new DepartmentMember { DepartmentId = Dept, UserId = Admin };

			public ShiftPackScheduledReportService Service(DateTime nowUtc)
			{
				Departments.Setup(d => d.GetDepartmentMemberAsync(Admin, Dept, true)).ReturnsAsync(() => Member);
				var users = new Mock<IUsersService>();
				users.Setup(u => u.GetUserById(Admin, true)).Returns(new IdentityUser { Id = Admin, Email = "admin@example.test" });
				var pdf = new Mock<IPdfProvider>();
				pdf.Setup(p => p.ConvertHtmlToPdf(It.IsAny<string>())).Returns(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 test"));
				return new ShiftPackScheduledReportService(Packs().Object, Points.Object, Objectives.Object, Scheduled.Object, users.Object, Mock.Of<IUserProfileService>(),
					Departments.Object, pdf.Object, new FixedClock(nowUtc));
			}

			public void Task(ReportTypes type) => Scheduled.Setup(s => s.GetScheduledTaskByIdAsync(42)).ReturnsAsync(new ScheduledTask
			{
				ScheduledTaskId = 42, DepartmentId = Dept, UserId = Admin, Active = true, TaskType = (int)TaskTypes.ReportDelivery, Data = ((int)type).ToString()
			});
		}

		private static ScheduledTask Queued(ReportTypes type) => new ScheduledTask
		{
			ScheduledTaskId = 42, DepartmentId = Dept, UserId = Admin, Active = true, TaskType = (int)TaskTypes.ReportDelivery, Data = ((int)type).ToString()
		};

		[Test]
		public async Task A_hidden_member_cannot_subscribe_to_a_report_the_delivery_would_refuse()
		{
			var harness = new ReportHarness();
			var service = harness.Service(DateTime.UtcNow);
			(await service.CanReceiveScheduledAsync(Dept, Admin, ReportTypes.ResponseObjectives)).Should().BeTrue();

			harness.Member = new DepartmentMember { DepartmentId = Dept, UserId = Admin, IsHidden = true };
			(await service.CanReceiveScheduledAsync(Dept, Admin, ReportTypes.ResponseObjectives)).Should().BeFalse();
		}

		[Test]
		public async Task The_delivery_year_follows_the_program_the_report_was_built_with()
		{
			var harness = new ReportHarness();
			harness.Task(ReportTypes.VolunteerServiceCredit);
			// The context still holds a January program; the report reloads it after the admin moved the start to July.
			harness.Points.Setup(p => p.GetContextAsync(Dept, Admin)).ReturnsAsync(new ActivityPointsContext { Program = new ActivityPointsProgram { YearStartMonth = 1 } });
			harness.Points.Setup(p => p.GetReportForDeliveryAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, int year, CancellationToken _) => new ActivityPointsReport { Year = year, Start = new DateTime(year, 7, 1), End = new DateTime(year + 1, 7, 1) });

			var mail = await harness.Service(new DateTime(2026, 5, 15, 12, 0, 0, DateTimeKind.Utc)).BuildScheduledAsync(Queued(ReportTypes.VolunteerServiceCredit));

			harness.Points.Verify(p => p.GetReportForDeliveryAsync(Dept, 2025, It.IsAny<CancellationToken>()), Times.Once, "July 2025 to June 2026 is the July program's current year");
			mail.AttachmentName.Should().StartWith("service-credit-2025-");
			mail.Should().BeOfType<ShiftPackReportNotification>().Which.LivePath.Should().Be("/User/ActivityPoints/Report");
		}

		[Test]
		public async Task The_live_link_is_the_report_type_that_was_built_not_the_queued_one()
		{
			var harness = new ReportHarness();
			// Queued as service credit; the owner changed the task to response objectives before it ran.
			harness.Task(ReportTypes.ResponseObjectives);
			harness.Objectives.Setup(o => o.GetReportForDeliveryAsync(Dept, It.IsAny<CancellationToken>())).ReturnsAsync(new ResponseObjectivesReport { SetName = "NFPA 1710" });

			var mail = await harness.Service(DateTime.UtcNow).BuildScheduledAsync(Queued(ReportTypes.VolunteerServiceCredit));

			mail.Should().BeOfType<ShiftPackReportNotification>().Which.LivePath.Should().Be("/User/ResponseObjectives/Report");
			ShiftPackScheduledReportService.LivePath(ReportTypes.VolunteerServiceCredit).Should().Be("/User/ActivityPoints/Report");
		}

		// ---------------------------------------------------------------- pages (CR057, CR134-CR141)

		[Test]
		public void Editable_numbers_keep_every_stored_digit()
		{
			ShiftPackFormat.Exact(1.234m).Should().Be("1.234");
			ShiftPackFormat.Exact(2080m).Should().Be("2080");
			ShiftPackFormat.Exact(75.0500m).Should().Be("75.05");
			ShiftPackFormat.Exact(0.0000005m).Should().Be("0.0000005");
			ShiftsPacksRoundTrip("1.234").Should().Be(1.234m);
		}

		private static decimal ShiftsPacksRoundTrip(string posted) => ShiftPacksController.Number(posted);

		[Test]
		public void The_threshold_is_shown_and_posted_back_without_rounding()
		{
			EmsDemandSettingsView View(decimal threshold) => ShiftPacksController.SettingsView(new EmsDemandView { Settings = new EmsDemandSettings { UhuHighWater = threshold } }, null);

			var precise = View(0.7505m);
			precise.UhuHighWaterPercent.Should().Be(75.05m);
			(ShiftPacksController.Number(ShiftPackFormat.Exact(precise.UhuHighWaterPercent)) / 100m).Should().Be(0.7505m, "an untouched field saves the stored value");

			var small = View(0.005m);
			ShiftPackFormat.Exact(small.UhuHighWaterPercent).Should().Be("0.5", "below one percent is shown, not blocked by the input's minimum");
		}

		[Test]
		public void Unreadable_fields_map_to_the_pack_validation_codes()
		{
			ShiftPacksController.BindingErrorCode("PlannedUnits[0]").Should().Be("PlannedUnits");
			ShiftPacksController.BindingErrorCode("input.PlannedUnits[167]").Should().Be("PlannedUnits");
			ShiftPacksController.BindingErrorCode("Weeks").Should().Be("Weeks");
			ShiftPacksController.BindingErrorCode("Levels[2].Positions[0].Count").Should().Be("Position");
			ShiftPacksController.BindingErrorCode("Levels[2].Level").Should().Be("LevelNumber");
			ShiftPacksController.BindingErrorCode("Templates[1].Hours").Should().Be("PeriodTemplate");
			ShiftPacksController.BindingErrorCode("Revision").Should().Be("Unreadable");

			var modelState = new ModelStateDictionary();
			ShiftPacksController.BindingErrorCodes(modelState).Should().BeEmpty();
			modelState.SetModelValue("Levels[0].Positions[3].Count", "", "");
			modelState.AddModelError("Levels[0].Positions[3].Count", "The value '' is invalid.");
			modelState.AddModelError("Levels[1].Positions[0].DepthTarget", "The value 'x' is invalid.");
			ShiftPacksController.BindingErrorCodes(modelState).Should().Equal("Position");
		}

		[Test]
		public void The_eoc_form_accepts_the_largest_valid_pack()
		{
			var largest = EocPackSettings.MaxLevels * (2 + EocPackSettings.MaxPositionsPerLevel * 4) + EocPackSettings.MaxPeriodTemplates * 4 + 2;
			ShiftPacksController.EocSettingsFormValueLimit.Should().BeGreaterThanOrEqualTo(largest).And.BeGreaterThan(1024);

			var post = typeof(ShiftPacksController).GetMethod(nameof(ShiftPacksController.EocSettings), new[] { typeof(EocSettingsInput) });
			post.Should().NotBeNull();
			post.GetCustomAttribute<RequestFormLimitsAttribute>().Should().NotBeNull().And.Match<RequestFormLimitsAttribute>(a => a.ValueCountLimit == ShiftPacksController.EocSettingsFormValueLimit);
		}
	}
}
