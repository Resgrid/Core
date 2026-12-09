using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 deployment rotation alerts, the daily sweep (worker 106): the latest due day is claimed with an insert (the unique index makes a
	/// second claim fail) and only the claimant sends; earlier due days are recorded and never sent; a day handed off is never sent again, and a
	/// claimed day whose handoff failed is retried once its lease is stale; inactive members are not told themselves; the managers get one
	/// message without the member; nothing is sent while the pack is off, the settings are unsaved, before the morning send hour, or twice in
	/// one department-local day.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class DeploymentAlertsSweepTests
	{
		private const int Dept = 808;
		private const string DeploymentId = "dep-808";
		private const string Member = "MEMBER-1", Admin = "ADMIN-1";

		// 12:00 UTC, 22 December 2026: day 22 of a deployment that started on 1 December (department and deployment in UTC).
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

		[SetUp]
		public void SetUp()
		{
			DeploymentAlertsService.ResetPassState();
			_settings = DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);
			_stored = new List<DeploymentRotationAlert>();
			_sent = new List<ShiftNotice>();
			_active = new HashSet<string> { Member, Admin };

			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(true);
			_packs.Setup(p => p.GetSettingsAsync<DeploymentAlertSettings>(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(() => (_settings, 1));

			var deployment = new Deployment
			{
				DeploymentId = DeploymentId, DepartmentId = Dept, Name = "Strike team 4", Status = (int)DeploymentStatuses.Active,
				StartOn = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
				Personnel = new List<DeploymentPersonnel> { new DeploymentPersonnel { UserId = Member, AddedOn = new DateTime(2026, 11, 30), DisplayName = "Pat Member" } }
			};
			_deployments = new Mock<IDeploymentService>();
			_deployments.Setup(d => d.GetDeploymentsForDepartmentAsync(Dept, true, It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync(new List<Deployment> { new Deployment { DeploymentId = DeploymentId, DepartmentId = Dept, Status = (int)DeploymentStatuses.Active } });
			_deployments.Setup(d => d.GetDeploymentByIdAsync(DeploymentId, Dept)).ReturnsAsync(deployment);

			_holds = new Mock<IShiftDeploymentHoldsRepository>();
			_holds.Setup(h => h.GetDepartmentsToSyncAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { Dept });

			_rows = new Mock<IWorkforceRowRepository>();
			// A store: the service reads and writes copies, as with a database.
			_rows.Setup(r => r.ListAsync<DeploymentRotationAlert>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => _stored.Select(Copy).ToList());
			// The unique index: one row per department, deployment, member and day.
			_rows.Setup(r => r.InsertAsync(It.IsAny<DeploymentRotationAlert>())).Returns((DeploymentRotationAlert row) =>
			{
				if (_stored.Any(s => s.DeploymentId == row.DeploymentId && s.UserId == row.UserId && s.Day == row.Day))
					throw new InvalidOperationException("Cannot insert duplicate key row (UX_DeploymentRotationAlerts_Dept_Deployment_UserId_Day).");
				_stored.Add(Copy(row));
				return Task.CompletedTask;
			});
			// The conditional update: only when the stored revision is the one the writer read.
			_rows.Setup(r => r.UpdateAsync(It.IsAny<DeploymentRotationAlert>(), It.IsAny<int?>())).Returns((DeploymentRotationAlert row, int? expected) =>
			{
				var index = _stored.FindIndex(s => s.Id == row.Id);
				if (index < 0 || (expected.HasValue && _stored[index].Revision != expected.Value))
					return Task.FromResult(false);
				_stored[index] = Copy(row);
				return Task.FromResult(true);
			});

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => _active);
			_departments.Setup(d => d.GetActiveAdminsForDepartmentAsync(Dept)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = Admin } });

			_notices = new Mock<IShiftNotificationService>();
			_notices.Setup(n => n.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.Callback<ShiftNotice, CancellationToken>((notice, _) => _sent.Add(notice))
				.ReturnsAsync(new ShiftNoticeResult());
		}

		[TearDown]
		public void TearDown() => DeploymentAlertsService.ResetPassState();

		internal static DeploymentRotationAlert Copy(DeploymentRotationAlert row) => new DeploymentRotationAlert
		{
			Id = row.Id, DepartmentId = row.DepartmentId, CreatedOn = row.CreatedOn, DeploymentId = row.DeploymentId, UserId = row.UserId, Day = row.Day,
			AlertedOn = row.AlertedOn, DeliveredOn = row.DeliveredOn, Revision = row.Revision
		};

		private DeploymentAlertsService Service() => new DeploymentAlertsService(_packs.Object, _deployments.Object, _holds.Object, _rows.Object, _departments.Object,
			_notices.Object, Mock.Of<IUserProfileService>(), Mock.Of<IPermissionsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>());

		[Test]
		public async Task The_latest_due_day_is_sent_once_and_the_earlier_day_recorded()
		{
			(await Service().SweepDepartmentAsync(Dept, Now)).Should().Be(1);

			_stored.Select(s => s.Day).Should().Equal(21, 14);
			_stored.Should().OnlyContain(s => s.DepartmentId == Dept && s.DeploymentId == DeploymentId && s.UserId == Member);
			_sent.Should().HaveCount(2);
			_stored.Single(s => s.Day == 21).DeliveredOn.Should().Be(Now, "the sent day records its handoff");
			_stored.Single(s => s.Day == 14).DeliveredOn.Should().Be(Now, "a skipped day is never sent, so it is settled at once");
			var self = _sent.Single(n => n.RecipientUserIds.Contains(Member));
			self.RecipientUserIds.Should().Equal(Member);
			self.Title.Should().Contain("22");
			self.Message.Should().Contain("Strike team 4").And.Contain("21");
			self.Category.Should().Be(ShiftNotificationCategories.Reminders);
			var managers = _sent.Single(n => n.RecipientUserIds.Contains(Admin));
			managers.RecipientUserIds.Should().Equal(Admin);
			managers.Message.Should().Contain("Pat Member");
		}

		[Test]
		public async Task A_second_sweep_sends_nothing()
		{
			await Service().SweepDepartmentAsync(Dept, Now);
			_sent.Clear();

			(await Service().SweepDepartmentAsync(Dept, Now.AddHours(1))).Should().Be(0);
			_sent.Should().BeEmpty();
			_stored.Should().HaveCount(2);
		}

		[Test]
		public async Task A_claim_lost_to_another_host_sends_nothing()
		{
			// Another host wrote day 21 after this pass read the history.
			_rows.Setup(r => r.ListAsync<DeploymentRotationAlert>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<DeploymentRotationAlert>());
			_stored.Add(new DeploymentRotationAlert { DepartmentId = Dept, DeploymentId = DeploymentId, UserId = Member, Day = 21 });

			(await Service().SweepDepartmentAsync(Dept, Now)).Should().Be(0);
			_sent.Should().BeEmpty();
			_stored.Select(s => s.Day).Should().Equal(21);
		}

		[Test]
		public async Task An_inactive_member_is_not_told_but_managers_are()
		{
			_active.Remove(Member);
			await Service().SweepDepartmentAsync(Dept, Now);
			_sent.Should().ContainSingle().Which.RecipientUserIds.Should().Equal(Admin);
		}

		[Test]
		public async Task Only_the_member_when_managers_are_off()
		{
			_settings.NotifyManagers = false;
			await Service().SweepDepartmentAsync(Dept, Now);
			_sent.Should().ContainSingle().Which.RecipientUserIds.Should().Equal(Member);
			_departments.Verify(d => d.GetActiveAdminsForDepartmentAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Nothing_before_the_first_alert_day()
		{
			(await Service().SweepDepartmentAsync(Dept, new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc))).Should().Be(0);
			_stored.Should().BeEmpty();
		}

		[Test]
		public async Task Nothing_while_off_unsaved_silent_or_before_the_send_hour()
		{
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(false);
			(await Service().SweepDepartmentAsync(Dept, Now)).Should().Be(0);
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.DeploymentAlerts)).ReturnsAsync(true);

			_settings = null;
			(await Service().SweepDepartmentAsync(Dept, Now)).Should().Be(0);

			_settings = DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);
			_settings.NotifyMember = false;
			_settings.NotifyManagers = false;
			(await Service().SweepDepartmentAsync(Dept, Now)).Should().Be(0);

			_settings = DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);
			(await Service().SweepDepartmentAsync(Dept, new DateTime(2026, 12, 22, 7, 59, 0, DateTimeKind.Utc))).Should().Be(0);

			_stored.Should().BeEmpty();
			_sent.Should().BeEmpty();
			_deployments.Verify(d => d.GetDeploymentByIdAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task The_daily_pass_sweeps_a_department_once_per_local_day()
		{
			var service = Service();
			(await service.RunAsync(Now)).Should().Be(1);
			// Inside the pass interval: no pass at all.
			(await service.RunAsync(Now.AddMinutes(5))).Should().Be(0);
			// A later pass the same day: the department is already swept.
			(await service.RunAsync(Now.AddHours(2))).Should().Be(0);
			_deployments.Verify(d => d.GetDeploymentsForDepartmentAsync(Dept, true, It.IsAny<int>(), It.IsAny<int>()), Times.Once);

			// Before the send hour the next day: not yet; after it: swept again (nothing new is due).
			(await service.RunAsync(new DateTime(2026, 12, 23, 7, 0, 0, DateTimeKind.Utc))).Should().Be(0);
			(await service.RunAsync(new DateTime(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc))).Should().Be(0);
			_deployments.Verify(d => d.GetDeploymentsForDepartmentAsync(Dept, true, It.IsAny<int>(), It.IsAny<int>()), Times.Exactly(2));
		}

		[Test]
		public async Task A_failing_department_does_not_stop_the_pass()
		{
			_holds.Setup(h => h.GetDepartmentsToSyncAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 999, Dept });
			_departments.Setup(d => d.GetDepartmentByIdAsync(999, false)).ThrowsAsync(new InvalidOperationException("boom"));

			(await Service().RunAsync(Now)).Should().Be(1);
		}

		[Test]
		public async Task A_send_failure_records_the_day_pending_and_a_later_pass_retries_it()
		{
			_notices.Setup(n => n.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("push down"));

			var failed = await Service().SweepAsync(Dept, Now);
			failed.Sent.Should().Be(0);
			failed.Complete.Should().BeFalse("the handoff failed, so the department is visited again");
			_stored.Single(s => s.Day == 21).DeliveredOn.Should().BeNull();
			// Inside the claim's lease the day belongs to the pass that claimed it.
			(await Service().SweepDepartmentAsync(Dept, Now.AddMinutes(5))).Should().Be(0);

			_notices.Setup(n => n.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.Callback<ShiftNotice, CancellationToken>((notice, _) => _sent.Add(notice)).ReturnsAsync(new ShiftNoticeResult());
			(await Service().SweepDepartmentAsync(Dept, Now.AddMinutes(11))).Should().Be(1);
			_sent.Should().HaveCount(2);
			_stored.Single(s => s.Day == 21).DeliveredOn.Should().Be(Now.AddMinutes(11));
			(await Service().SweepDepartmentAsync(Dept, Now.AddMinutes(30))).Should().Be(0);
			_sent.Should().HaveCount(2);
		}
	}
}
