using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>In-memory IReadinessRowRepository with the real filter semantics (equality, null, array IN) for service tests.</summary>
	public sealed class InMemoryReadinessRows : IReadinessRowRepository
	{
		public readonly List<ReadinessRow> Rows = new List<ReadinessRow>();
		public int Locks;

		private static T Copy<T>(T row) where T : ReadinessRow => (T)Newtonsoft.Json.JsonConvert.DeserializeObject(Newtonsoft.Json.JsonConvert.SerializeObject(row), row.GetType());

		private static bool Matches(ReadinessRow row, object filter)
		{
			if (filter == null) return true;
			foreach (var property in filter.GetType().GetProperties())
			{
				var column = row.GetType().GetProperty(property.Name) ?? throw new ArgumentException("Unknown readiness column " + property.Name + ".");
				var expected = property.GetValue(filter);
				var actual = column.GetValue(row);
				if (expected == null) { if (actual != null) return false; continue; }
				if (expected is IEnumerable sequence && !(expected is string))
				{
					var items = sequence.Cast<object>().Select(i => i is Enum ? Convert.ToInt32(i) : i).ToList();
					if (!items.Any(i => Equals(i, actual))) return false;
					continue;
				}
				if (!Equals(expected is Enum ? Convert.ToInt32(expected) : expected, actual)) return false;
			}
			return true;
		}

		public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow =>
			Task.FromResult(Rows.OfType<T>().Where(r => r.DepartmentId == departmentId && r.Id == id).Select(Copy).FirstOrDefault());

		public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow
		{
			var rows = Rows.OfType<T>().Where(r => r.DepartmentId == departmentId && Matches(r, filter));
			rows = newestFirst ? rows.OrderByDescending(r => r.CreatedOn).ThenByDescending(r => r.Id) : rows.OrderBy(r => r.CreatedOn).ThenBy(r => r.Id);
			return Task.FromResult(rows.Skip(skip).Take(take).Select(Copy).ToList());
		}

		public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow =>
			Task.FromResult(Rows.OfType<T>().Count(r => r.DepartmentId == departmentId && Matches(r, filter)));

		public Task InsertAsync<T>(T row) where T : ReadinessRow
		{
			if (Rows.Any(r => r.GetType() == row.GetType() && r.Id == row.Id)) throw new InvalidOperationException("duplicate key");
			Rows.Add(Copy(row));
			return Task.CompletedTask;
		}

		public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow
		{
			if (ReadinessTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
			var index = Rows.FindIndex(r => r.GetType() == typeof(T) && r.Id == row.Id && r.DepartmentId == row.DepartmentId);
			if (index < 0) return Task.FromResult(false);
			if (expectedRevision.HasValue && (int)typeof(T).GetProperty("Revision").GetValue(Rows[index]) != expectedRevision.Value) return Task.FromResult(false);
			Rows[index] = Copy(row);
			return Task.FromResult(true);
		}

		public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => Task.FromResult(Rows.RemoveAll(r => r is T && r.DepartmentId == departmentId && r.Id == id));
		public Task LockDepartmentAsync(int departmentId) { Locks++; return Task.CompletedTask; }

		public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => Task.FromResult(
			Rows.Where(r => r is FireImpairment i && i.State is (int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended || r is FireWatch w && w.State == (int)FireWatchState.Active)
				.Select(r => r.DepartmentId).Where(d => d > afterDepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());

		public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(
			Rows.OfType<AssetRequirementState>().Where(s => s.Applies && s.NextDueOn <= horizon && s.DueEmittedFor != s.NextDueOn && s.DepartmentId > afterDepartmentId)
				.Select(s => s.DepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());

		public Task<ReadinessLabel> LabelByCodeAsync(string code) => Task.FromResult(Rows.OfType<ReadinessLabel>().Where(l => l.Code == code).Select(Copy).FirstOrDefault());
	}

	[TestFixture]
	public partial class FireProtectionServiceTests
	{
		private const int Department = 77;
		private const string Admin = "admin-user";
		private const string Watcher = "watcher-user";
		private const string Operator = "operator-user";
		private const string Supervisor = "supervisor-user";
		private const string Member = "member-user";

		private InMemoryReadinessRows _rows;
		private Mock<IReadinessAccessService> _access;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IPermissionsService> _permissions;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<ICommunicationService> _communication;
		private Mock<IUnitOfWork> _uow;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IDomainEventOutboxService> _outbox;
		private Mock<IRmsPermitsRepository> _permits;
		private List<DomainEventEnvelope> _events;
		private List<AuditLog> _audits;
		private List<(string User, string Message)> _sent;
		private DateTimeOffset _now;
		private Clock _clock;

		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		[SetUp]
		public void SetUp()
		{
			_rows = new InMemoryReadinessRows();
			_now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
			_clock = new Clock { Now = _now };
			_access = new Mock<IReadinessAccessService>();
			_access.Setup(a => a.CanUseFireProtectionAsync(Department)).ReturnsAsync(true);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(true);
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, It.IsAny<int>())).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			_permissions = new Mock<IPermissionsService>();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Department, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Department, ManagingUserId = Admin, TimeZone = "UTC" });
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Department, It.IsAny<bool>()))
				.ReturnsAsync((string user, int department, bool _) => user == "removed-user" ? null : new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin });
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Department)).ReturnsAsync(new List<DepartmentMember> { new DepartmentMember { UserId = Admin, DepartmentId = Department, IsAdmin = true } });
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Department)).ReturnsAsync(new List<PersonnelRole>());
			_roles.Setup(r => r.GetAllMembersOfRoleAsync(It.IsAny<int>())).ReturnsAsync(new List<PersonnelRoleUser>());
			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Department, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			_profiles.Setup(p => p.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync((string user, bool _) => new UserProfile { UserId = user, Language = "en" });
			_settings = new Mock<IDepartmentSettingsService>();
			_sent = new List<(string, string)>();
			_communication = new Mock<ICommunicationService>();
			_communication.Setup(c => c.SendNotificationDeliveredAsync(It.IsAny<string>(), Department, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), false, It.IsAny<string>()))
				.Callback((string user, int _, string message, string _, Department _, string _, UserProfile _, bool _, string _) => _sent.Add((user, message))).ReturnsAsync(true);
			_uow = new Mock<IUnitOfWork>();
			_audits = new List<AuditLog>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log)).ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_events = new List<DomainEventEnvelope>();
			_outbox = new Mock<IDomainEventOutboxService>();
			_outbox.Setup(o => o.EnqueueAsync(Department, FireProtectionWorkflowPayload.Producer, It.IsAny<DomainEventEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((int _, string _, DomainEventEnvelope envelope, CancellationToken _) => _events.Add(envelope))
				.ReturnsAsync(() => new DomainEventOutboxEntry { DomainEventOutboxId = _events.Count });
			_permits = new Mock<IRmsPermitsRepository>();
			// A watch start claims the permit's row version before it links the permit; no concurrent completion unless a test says so.
			_permits.Setup(p => p.TryBumpRowVersionAsync(Department, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		}

		private FireProtectionService Service(IReadinessRowRepository rows = null) => new FireProtectionService(rows ?? _rows, _access.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object, _roles.Object,
			_profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _outbox.Object, _permits.Object, _clock);

		private static FireProtectionActor As(string user) => new FireProtectionActor { DepartmentId = Department, UserId = user };

		private static FireImpairmentInput Impairment(FireImpairmentKind kind = FireImpairmentKind.Emergency, bool startNow = true) => new FireImpairmentInput
		{
			Title = "Riser 2 valve repair", Kind = kind, Area = "Building B", TagNumber = "RT-031", StartNow = startNow,
			Systems = new List<FireImpairmentSystemInput> { new FireImpairmentSystemInput { SystemType = FireProtectionSystemType.SprinklerRiser, Label = "Riser 2" } }
		};

		private void Advance(TimeSpan by) => _clock.Now = _clock.Now.Add(by);

		// ---------------------------------------------------------------- clocks

		[Test]
		public void Rolling_minutes_count_only_the_last_24_hours_and_open_intervals_run_to_now()
		{
			var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
			var intervals = new List<FireImpairmentInterval>
			{
				new FireImpairmentInterval { StartedOn = now.AddHours(-30), EndedOn = now.AddHours(-20) }, // 4 h inside the window
				new FireImpairmentInterval { StartedOn = now.AddHours(-3), EndedOn = null }                 // 3 h, still open
			};
			FireImpairmentClock.RollingMinutes(intervals, now).Should().BeApproximately(7 * 60, 0.001);
			FireImpairmentClock.TotalMinutes(intervals, now).Should().BeApproximately(13 * 60, 0.001);
		}

		[Test]
		public void Reaches_threshold_projects_the_crossing_and_is_null_when_closed_or_already_over()
		{
			var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
			var open = new List<FireImpairmentInterval> { new FireImpairmentInterval { StartedOn = now.AddHours(-9) } };
			FireImpairmentClock.ReachesThresholdOn(open, now, 600).Should().Be(now.AddHours(1));
			FireImpairmentClock.ReachesThresholdOn(new List<FireImpairmentInterval> { new FireImpairmentInterval { StartedOn = now.AddHours(-9), EndedOn = now } }, now, 600).Should().BeNull();
			FireImpairmentClock.ReachesThresholdOn(new List<FireImpairmentInterval> { new FireImpairmentInterval { StartedOn = now.AddHours(-11) } }, now, 600).Should().BeNull();
		}

		[Test]
		public void Reaches_threshold_is_exact_to_the_second_whatever_the_time_of_the_request()
		{
			var started = new DateTime(2026, 11, 28, 3, 0, 17, DateTimeKind.Utc);
			var open = new List<FireImpairmentInterval> { new FireImpairmentInterval { StartedOn = started } };
			foreach (var offset in new[] { 0, 11, 42, 59 })
				FireImpairmentClock.ReachesThresholdOn(open, started.AddHours(2).AddSeconds(offset), 600).Should().Be(started.AddHours(10));
		}

		[Test]
		public void Watch_clock_stops_rounds_after_monitoring_and_open_ended_watches_never_stop()
		{
			var start = new DateTime(2026, 11, 28, 15, 0, 0, DateTimeKind.Utc);
			var type = FireWatchPresets.All().First(t => t.Kind == (int)FireWatchKind.PostHotWork);
			var (minimum, monitoring) = FireWatchClock.Ends(type, start);
			minimum.Should().Be(start.AddMinutes(60)); monitoring.Should().Be(start.AddMinutes(240));
			var watch = new FireWatch { StartedOn = start, MinimumEndOn = minimum, MonitoringEndOn = monitoring, RoundIntervalMinutes = 15, State = (int)FireWatchState.Active };
			FireWatchClock.NextDue(watch, null).Should().Be(start.AddMinutes(15));
			FireWatchClock.NextDue(watch, start.AddMinutes(230)).Should().BeNull();
			FireWatchClock.CanClose(watch, start.AddMinutes(239)).Should().BeFalse();
			FireWatchClock.CanClose(watch, start.AddMinutes(240)).Should().BeTrue();
			var openEnded = FireWatchClock.Ends(FireWatchPresets.All().First(t => t.Kind == (int)FireWatchKind.Impairment), start);
			openEnded.MinimumEnd.Should().BeNull(); openEnded.MonitoringEnd.Should().BeNull();
			var impairmentWatch = new FireWatch { StartedOn = start, RoundIntervalMinutes = 60, State = (int)FireWatchState.Active };
			FireWatchClock.NextDue(impairmentWatch, start.AddDays(3)).Should().Be(start.AddDays(3).AddHours(1));
			FireWatchClock.CanClose(impairmentWatch, start.AddMinutes(1)).Should().BeTrue();
		}

		// ---------------------------------------------------------------- gates

		[Test]
		public async Task Writes_need_the_flag_the_add_on_and_manage_fire_protection()
		{
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await FluentActions.Awaiting(() => Service().SaveImpairmentAsync(As(Admin), Impairment())).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(404);

			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			_access.Setup(a => a.CanUseFireProtectionAsync(Department)).ReturnsAsync(false);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			(await FluentActions.Awaiting(() => Service().SaveImpairmentAsync(As(Admin), Impairment())).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(402);

			_access.Setup(a => a.CanUseFireProtectionAsync(Department)).ReturnsAsync(true);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(true);
			(await FluentActions.Awaiting(() => Service().SaveImpairmentAsync(As(Member), Impairment())).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("PermissionRequired");
			(await FluentActions.Awaiting(() => Service().BoardAsync(As("removed-user"))).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(403);
			_rows.Rows.Should().BeEmpty();
			_events.Should().BeEmpty();
		}

		[Test]
		public async Task A_role_granted_manage_fire_protection_can_manage_and_no_row_means_admins_only()
		{
			(await Service().CanManageAsync(As(Member))).Should().BeFalse();
			(await Service().CanManageAsync(As(Admin))).Should().BeTrue();
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Department, PermissionTypes.ManageFireProtection))
				.ReturnsAsync(new Permission { Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = "5" });
			_roles.Setup(r => r.GetRolesForUserAsync(Member, Department)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5, DepartmentId = Department } });
			(await Service().CanManageAsync(As(Member))).Should().BeTrue();
		}

		// ---------------------------------------------------------------- impairments

		[Test]
		public async Task An_emergency_impairment_starts_its_clock_audits_and_raises_opened_without_free_text()
		{
			var id = await Service().SaveImpairmentAsync(As(Admin), Impairment());
			var row = _rows.Rows.OfType<FireImpairment>().Single();
			row.Id.Should().Be(id); row.State.Should().Be((int)FireImpairmentState.Active); row.ThresholdMinutes.Should().Be(600);
			_rows.Rows.OfType<FireImpairmentInterval>().Should().ContainSingle(i => i.EndedOn == null && i.StartedOn == _now.UtcDateTime);
			_rows.Rows.OfType<FireImpairmentSystem>().Should().ContainSingle(s => s.SystemType == (int)FireProtectionSystemType.SprinklerRiser && s.Label == "Riser 2");
			_audits.Select(a => a.LogType).Should().OnlyContain(t => t == (int)AuditLogTypes.FireImpairmentChanged);
			_events.Should().ContainSingle(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentOpened);
			var routed = JObject.Parse(FireProtectionWorkflowPayload.Routing(JObject.FromObject(_events.Single().Payload)));
			routed["ImpairmentId"].Value<string>().Should().Be(id);
			routed["TagNumber"].Value<string>().Should().Be("RT-031");
			routed["Systems"].Value<int>().Should().Be(1);
			routed.ToString().Should().NotContain("Building B").And.NotContain("Riser 2 valve repair");
			_rows.Locks.Should().BeGreaterThan(0);
		}

		[Test]
		public async Task A_planned_impairment_must_be_authorized_before_it_goes_out_of_service()
		{
			var service = Service();
			var id = await service.SaveImpairmentAsync(As(Admin), Impairment(FireImpairmentKind.Planned, startNow: false));
			var row = _rows.Rows.OfType<FireImpairment>().Single();
			row.State.Should().Be((int)FireImpairmentState.Planned);
			(await FluentActions.Awaiting(() => service.StartImpairmentAsync(As(Admin), id, row.Revision)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ImpairmentNotAuthorized");
			await service.AuthorizeImpairmentAsync(As(Admin), id, row.Revision);
			row = _rows.Rows.OfType<FireImpairment>().Single();
			row.AuthorizedBy.Should().Be(Admin);
			(await FluentActions.Awaiting(() => service.StartImpairmentAsync(As(Admin), id, row.Revision - 1)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ChangedSinceLoaded");
			await service.StartImpairmentAsync(As(Admin), id, row.Revision);
			_rows.Rows.OfType<FireImpairment>().Single().State.Should().Be((int)FireImpairmentState.Active);
			_events.Should().ContainSingle(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentOpened);
		}

		[Test]
		public async Task Suspending_stops_the_clock_and_restoring_reports_the_total_and_tests()
		{
			var service = Service();
			var id = await service.SaveImpairmentAsync(As(Admin), Impairment());
			Advance(TimeSpan.FromHours(4));
			await service.SuspendImpairmentAsync(As(Admin), id, _rows.Rows.OfType<FireImpairment>().Single().Revision);
			Advance(TimeSpan.FromHours(10));
			await service.StartImpairmentAsync(As(Admin), id, _rows.Rows.OfType<FireImpairment>().Single().Revision);
			Advance(TimeSpan.FromHours(2));
			var view = await service.ImpairmentAsync(As(Member), id);
			view.RollingMinutes.Should().BeApproximately(6 * 60, 0.001);
			await service.RestoreImpairmentAsync(As(Admin), id, view.Impairment.Revision, tested: true);
			var row = _rows.Rows.OfType<FireImpairment>().Single();
			row.State.Should().Be((int)FireImpairmentState.Restored); row.RestorationTested.Should().BeTrue();
			_rows.Rows.OfType<FireImpairmentInterval>().Should().HaveCount(2).And.OnlyContain(i => i.EndedOn != null);
			var restored = JObject.FromObject(_events.Single(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentRestored).Payload);
			restored["OutOfServiceMinutes"].Value<int>().Should().Be(6 * 60);
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentOpened).Should().Be(1, "resuming after a suspension is not a new impairment");
		}

		[Test]
		public async Task Notifications_are_append_only_and_fill_the_shut_off_checklist()
		{
			var service = Service();
			var id = await service.SaveImpairmentAsync(As(Admin), Impairment());
			await service.RecordNotificationAsync(As(Admin), new FireNotificationInput { ImpairmentId = id, Party = FireNotificationParty.FireDepartment, Phase = FireNotificationPhase.ShutOff, Method = FireNotificationMethod.Phone, ContactName = "Dispatch desk", Reference = "INC-4471" });
			var view = await service.ImpairmentAsync(As(Member), id);
			view.Requirements.Single(r => r.Party == FireNotificationParty.FireDepartment && r.Phase == FireNotificationPhase.ShutOff).Done.Should().NotBeNull();
			view.Requirements.Where(r => r.Phase == FireNotificationPhase.ShutOff && r.Party != FireNotificationParty.FireDepartment).Should().OnlyContain(r => r.Done == null);
			FluentActions.Awaiting(() => _rows.UpdateAsync(_rows.Rows.OfType<FireImpairmentNotification>().Single())).Should().ThrowAsync<InvalidOperationException>();
			(await FluentActions.Awaiting(() => service.RecordNotificationAsync(As(Admin), new FireNotificationInput { ImpairmentId = id, Party = FireNotificationParty.Insurer, Phase = FireNotificationPhase.ShutOff, Method = FireNotificationMethod.Email, NotifiedOn = _now.UtcDateTime.AddHours(2) }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("FutureTime");
		}

		[Test]
		public async Task The_sweep_alerts_once_when_the_rolling_total_reaches_the_threshold()
		{
			var service = Service();
			var id = await service.SaveImpairmentAsync(As(Admin), Impairment());
			_events.Clear(); _sent.Clear();
			Advance(TimeSpan.FromHours(9));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(0);
			Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromMinutes(1)));
			var result = await service.SweepAsync(_clock.Now.UtcDateTime);
			result.ThresholdAlerts.Should().Be(1);
			_rows.Rows.OfType<FireImpairment>().Single().ThresholdExceededOn.Should().NotBeNull();
			_events.Should().ContainSingle(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentThresholdExceeded);
			_sent.Select(s => s.User).Should().Contain(Admin);
			_sent.Should().OnlyContain(s => s.Message.Contains("Riser 2 valve repair") && s.Message.Contains("fire watch"));
			Advance(TimeSpan.FromMinutes(5));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(0);
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentThresholdExceeded).Should().Be(1);
			(await service.ImpairmentAsync(As(Member), id)).NeedsMeasure.Should().BeTrue();
		}

		[Test]
		public async Task The_sweep_skips_a_department_with_the_flag_off()
		{
			var service = Service();
			await service.SaveImpairmentAsync(As(Admin), Impairment());
			Advance(TimeSpan.FromHours(11));
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			var result = await service.SweepAsync(_clock.Now.UtcDateTime);
			result.Departments.Should().Be(0); result.ThresholdAlerts.Should().Be(0);
		}

		[Test]
		public async Task The_sweep_keeps_alerting_when_the_add_on_lapses_because_it_is_life_safety()
		{
			var service = Service();
			await service.SaveImpairmentAsync(As(Admin), Impairment());
			_access.Setup(a => a.CanUseFireProtectionAsync(Department)).ReturnsAsync(false);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			Advance(TimeSpan.FromHours(11));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(1);
		}

		// ---------------------------------------------------------------- watches

		private async Task<FireWatchType> TypeAsync(FireProtectionService service, FireWatchKind kind = FireWatchKind.PostHotWork)
		{
			await service.AddPresetWatchTypesAsync(As(Admin));
			var type = _rows.Rows.OfType<FireWatchType>().Single(t => t.Kind == (int)kind);
			type.SupervisorUserId = Supervisor;
			await _rows.UpdateAsync(type);
			return type;
		}

		[Test]
		public async Task The_operator_cannot_watch_and_a_watch_from_an_impairment_becomes_its_measure()
		{
			var service = Service();
			var type = await TypeAsync(service, FireWatchKind.Impairment);
			var impairmentId = await service.SaveImpairmentAsync(As(Admin), Impairment());
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Watch", OperatorUserId = Watcher, WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Impairment, FireImpairmentId = impairmentId, Title = "Riser 2 watch", WatcherUserIds = new List<string> { Watcher } });
			var impairment = _rows.Rows.OfType<FireImpairment>().Single();
			impairment.FireWatchId.Should().Be(watchId); impairment.Measure.Should().Be((int)FireImpairmentMeasure.FireWatch);
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.MonitoringEndOn.Should().BeNull("an impairment watch is open-ended");
			watch.NextRoundDueOn.Should().Be(_now.UtcDateTime.AddMinutes(60));
			_rows.Rows.OfType<FireWatchWatcher>().Should().ContainSingle(w => w.UserId == Watcher && w.AcceptedOn == null);
			_events.Should().Contain(e => e.Trigger == WorkflowTriggerEventType.FireWatchStarted);
			_sent.Should().Contain(s => s.User == Watcher);
		}

		[Test]
		public async Task A_repeated_start_request_makes_one_watch()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var request = Guid.NewGuid().ToString("D");
			var input = new FireWatchStartInput { RequestId = request, FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } };
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request);
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request);
			_rows.Rows.OfType<FireWatch>().Should().ContainSingle();
		}

		[Test]
		public async Task Only_an_accepted_watcher_records_rounds_and_a_resent_round_is_stored_once()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			var round = new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D") };
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Watcher), round)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("NotWatcher");
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Member), round)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("NotWatcher");
			await service.AcceptWatchAsync(As(Watcher), watchId);
			Advance(TimeSpan.FromMinutes(14));
			var first = await service.RecordRoundAsync(As(Watcher), round);
			var again = await service.RecordRoundAsync(As(Watcher), round);
			again.Id.Should().Be(first.Id);
			_rows.Rows.OfType<FireWatchRound>().Should().ContainSingle();
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.Rounds.Should().Be(1); watch.NextRoundDueOn.Should().Be(_clock.Now.UtcDateTime.AddMinutes(15));
			first.Late.Should().BeFalse(); first.Method.Should().Be((int)FireWatchRoundMethod.Attestation);
		}

		[Test]
		public async Task An_offline_round_keeps_its_device_time_when_plausible()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Admin } });
			Advance(TimeSpan.FromMinutes(40));
			var device = _now.UtcDateTime.AddMinutes(14);
			await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), RecordedOffline = true, DeviceRecordedOn = device });
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.LastRoundOn.Should().Be(device); watch.NextRoundDueOn.Should().Be(device.AddMinutes(15));
			_rows.Rows.OfType<FireWatchRound>().Single().RecordedOffline.Should().BeTrue();
		}

		[Test]
		public async Task Scanned_codes_must_match_the_watch_checkpoints_and_require_scan_refuses_attestation()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.RequireScan = true; await _rows.UpdateAsync(type);
			var label = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime, Code = "7KQ2M9XZ4P", TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, Caption = "Boiler door" };
			await _rows.InsertAsync(label);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Boiler room", WatcherUserIds = new List<string> { Admin }, CheckpointLabelIds = new List<string> { label.Id } });
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D") }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ScanRequired");
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Method = FireWatchRoundMethod.Scan, LabelCodes = new List<string> { "AAAAAAAAAA" } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("CheckpointNotOnWatch");
			var round = await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Method = FireWatchRoundMethod.Scan, LabelCodes = new List<string> { "https://resgrid.example/r/7kq2-m9xz-4p" } });
			round.Method.Should().Be((int)FireWatchRoundMethod.Scan); round.CheckpointsScanned.Should().Be(1); round.CheckpointsTotal.Should().Be(1);
		}

		[Test]
		public async Task A_missed_round_raises_once_then_climbs_the_ladder_skipping_empty_steps()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			_events.Clear(); _sent.Clear();
			Advance(TimeSpan.FromMinutes(19));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).RoundsMissed.Should().Be(0, "the grace has not ended");
			Advance(TimeSpan.FromMinutes(1));
			var first = await service.SweepAsync(_clock.Now.UtcDateTime);
			first.RoundsMissed.Should().Be(1); first.EscalationsSent.Should().Be(1);
			_sent.Should().ContainSingle(s => s.User == Watcher);
			_events.Should().ContainSingle(e => e.Trigger == WorkflowTriggerEventType.FireWatchRoundMissed);
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.EscalationStep.Should().Be(1); watch.MissedRounds.Should().Be(1); watch.MissedSince.Should().NotBeNull();

			Advance(TimeSpan.FromMinutes(2));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).EscalationsSent.Should().Be(0, "the next step waits StepMinutes");
			Advance(TimeSpan.FromMinutes(3));
			await service.SweepAsync(_clock.Now.UtcDateTime);
			_sent.Should().Contain(s => s.User == Supervisor);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(2);
			Advance(TimeSpan.FromMinutes(5));
			await service.SweepAsync(_clock.Now.UtcDateTime);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(4, "steps 3 and 4 have nobody and are passed over");
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.FireWatchRoundMissed).Should().Be(1);
			_rows.Rows.OfType<FireWatchEvent>().Count(e => e.Kind == (int)FireWatchEventKind.Escalated).Should().Be(2);

			await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D") });
			watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.MissedSince.Should().BeNull(); watch.EscalationStep.Should().Be(0);
			_rows.Rows.OfType<FireWatchRound>().Single().Late.Should().BeTrue();
		}

		[Test]
		public async Task Handover_ends_the_givers_watch_when_the_taker_accepts()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.HandOverAsync(As(Watcher), watchId, Member);
			_rows.Rows.OfType<FireWatchWatcher>().Single(w => w.UserId == Watcher).EndedOn.Should().BeNull("the giver keeps watching until the taker accepts");
			await service.AcceptWatchAsync(As(Member), watchId);
			_rows.Rows.OfType<FireWatchWatcher>().Single(w => w.UserId == Watcher).EndedOn.Should().NotBeNull();
			_rows.Rows.OfType<FireWatchWatcher>().Single(w => w.UserId == Member).HandoverFromUserId.Should().Be(Watcher);
			_rows.Rows.OfType<FireWatchEvent>().Select(e => e.Kind).Should().Contain(new[] { (int)FireWatchEventKind.HandoverOffered, (int)FireWatchEventKind.HandoverAccepted });
		}

		[Test]
		public async Task A_watch_closes_only_after_monitoring_and_raises_closed()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			(await FluentActions.Awaiting(() => service.CloseWatchAsync(As(Watcher), watchId, _rows.Rows.OfType<FireWatch>().Single().Revision)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("WatchNotFinished");
			Advance(TimeSpan.FromMinutes(240));
			await service.CloseWatchAsync(As(Watcher), watchId, _rows.Rows.OfType<FireWatch>().Single().Revision);
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.State.Should().Be((int)FireWatchState.Closed); watch.ClosedBy.Should().Be(Watcher); watch.NextRoundDueOn.Should().BeNull();
			_rows.Rows.OfType<FireWatchWatcher>().Should().OnlyContain(w => w.EndedOn != null);
			_events.Should().Contain(e => e.Trigger == WorkflowTriggerEventType.FireWatchClosed);
			_audits.Should().Contain(a => a.LogType == (int)AuditLogTypes.FireWatchChanged && a.Data.Contains("Closed"));
		}

		[Test]
		public async Task A_watch_from_a_permit_links_both_ways_and_takes_the_operator()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = new RmsPermit { RmsPermitId = Guid.NewGuid().ToString("D"), DepartmentId = Department, PermitNumber = "PRM-2026-0042", OperatorUserId = Operator, WorkArea = "Bay 4", WorkCompletedOn = _now.UtcDateTime.AddMinutes(-10) };
			_permits.Setup(p => p.GetByIdForDepartmentAsync(Department, permit.RmsPermitId)).ReturnsAsync(permit);
			_permits.Setup(p => p.UpdateAsync(It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((RmsPermit p, CancellationToken _, bool _) => p);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Operator } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } });
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.StartedOn.Should().Be(permit.WorkCompletedOn.Value); watch.OperatorUserId.Should().Be(Operator); watch.Area.Should().Be("Bay 4");
			permit.FireWatchId.Should().Be(watchId);
			_permits.Verify(p => p.UpdateAsync(It.Is<RmsPermit>(x => x.FireWatchId == watchId), It.IsAny<CancellationToken>(), true), Times.Once);
		}

		// ---------------------------------------------------------------- PR #595 review regressions

		/// <summary>Runs <see cref="OnLock"/> when a write takes the department lock: the moment a concurrent edit would land.</summary>
		private sealed class LockHookRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			public Action OnLock;
			public LockHookRows(InMemoryReadinessRows inner) { _inner = inner; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow => _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) { OnLock?.Invoke(); return _inner.LockDepartmentAsync(departmentId); }
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		private RmsPermit Permit(string operatorUserId = Operator, DateTime? completedOn = null)
		{
			var permit = new RmsPermit { RmsPermitId = Guid.NewGuid().ToString("D"), DepartmentId = Department, PermitNumber = "PRM-2026-0042", OperatorUserId = operatorUserId, WorkArea = "Bay 4", WorkCompletedOn = completedOn };
			_permits.Setup(p => p.GetByIdForDepartmentAsync(Department, permit.RmsPermitId)).ReturnsAsync(permit);
			_permits.Setup(p => p.UpdateAsync(It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((RmsPermit p, CancellationToken _, bool _) => p);
			return permit;
		}

		[Test]
		public async Task A_permit_watch_starts_at_the_recorded_completion_and_a_retried_start_returns_the_same_watch()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit(completedOn: _now.UtcDateTime.AddMinutes(-10));
			var request = Guid.NewGuid().ToString("D");
			var input = new FireWatchStartInput { RequestId = request, FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher }, StartedOn = _now.UtcDateTime.AddMinutes(-40) };
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request);
			_rows.Rows.OfType<FireWatch>().Single().StartedOn.Should().Be(permit.WorkCompletedOn.Value, "the permit's recorded completion is the clock, not a conflicting submitted time");
			// The first reply was lost: the same request comes again after the permit is linked to its watch.
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request);
			_rows.Rows.OfType<FireWatch>().Should().ContainSingle();
			input.RequestId = Guid.NewGuid().ToString("D");
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), input)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("PermitHasWatch");
		}

		[Test]
		public async Task A_start_that_finds_the_permit_linked_under_the_lock_is_refused_and_writes_nothing()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var id = Guid.NewGuid().ToString("D");
			var unlinked = new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-1", OperatorUserId = Operator };
			var linked = new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-1", OperatorUserId = Operator, FireWatchId = Guid.NewGuid().ToString("D") };
			_permits.SetupSequence(p => p.GetByIdForDepartmentAsync(Department, id)).ReturnsAsync(unlinked).ReturnsAsync(linked);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = id, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("PermitHasWatch");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
			_permits.Verify(p => p.UpdateAsync(It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_departed_permit_operator_is_refused_like_an_explicit_one()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit(operatorUserId: "removed-user");
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("MemberNotFound");
		}

		[Test]
		public async Task A_round_request_id_already_used_on_another_watch_is_refused()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var a = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Bay A", WatcherUserIds = new List<string> { Admin } });
			var b = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Bay B", WatcherUserIds = new List<string> { Admin } });
			var request = Guid.NewGuid().ToString("D");
			await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = a, RequestId = request });
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = b, RequestId = request }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("InvalidInput");
			(await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = a, RequestId = request })).FireWatchId.Should().Be(a, "a resend for the same watch still returns its round");
			_rows.Rows.OfType<FireWatch>().Single(w => w.Id == b).Rounds.Should().Be(0);
		}

		[Test]
		public async Task Require_scan_is_not_satisfied_by_a_manual_tick_on_a_labelled_checkpoint()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.RequireScan = true; await _rows.UpdateAsync(type);
			var door = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime, Code = "7KQ2M9XZ4P", TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, Caption = "Boiler door" };
			var valve = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime, Code = "M9XZ4P7KQ2", TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, Caption = "Gas valve" };
			await _rows.InsertAsync(door); await _rows.InsertAsync(valve);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Boiler room", WatcherUserIds = new List<string> { Admin }, CheckpointLabelIds = new List<string> { door.Id, valve.Id } });
			var valveCheckpoint = _rows.Rows.OfType<FireWatchCheckpoint>().Single(c => c.LabelId == valve.Id).Id;
			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Method = FireWatchRoundMethod.Scan, LabelCodes = new List<string> { door.Code }, CheckpointIds = new List<string> { valveCheckpoint } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ScanRequired");
			var round = await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Method = FireWatchRoundMethod.Scan, LabelCodes = new List<string> { door.Code, valve.Code } });
			round.CheckpointsScanned.Should().Be(2);
		}

		[Test]
		public async Task An_offline_round_older_than_the_latest_keeps_the_escalation_ladder()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			Advance(TimeSpan.FromMinutes(14));
			await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D") });
			Advance(TimeSpan.FromMinutes(21));
			(await service.SweepAsync(_clock.Now.UtcDateTime)).RoundsMissed.Should().Be(1);
			var missed = _rows.Rows.OfType<FireWatch>().Single();
			missed.EscalationStep.Should().Be(1);
			await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), RecordedOffline = true, DeviceRecordedOn = _now.UtcDateTime.AddMinutes(10) });
			var watch = _rows.Rows.OfType<FireWatch>().Single();
			watch.Rounds.Should().Be(2, "the older round is still history");
			watch.NextRoundDueOn.Should().Be(missed.NextRoundDueOn);
			watch.EscalationStep.Should().Be(1, "a round that does not move the deadline does not restart the ladder");
			watch.MissedSince.Should().Be(missed.MissedSince);
		}

		[Test]
		public async Task An_issue_on_a_watch_with_no_supervisor_or_lead_alerts_the_managers()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.SupervisorUserId = null; type.LeadUserId = null; await _rows.UpdateAsync(type);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			_sent.Clear();
			await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Observation = FireWatchObservation.IssueFound });
			_sent.Select(s => s.User).Should().Contain(Admin);
		}

		[Test]
		public async Task The_threshold_alert_decides_again_on_the_threshold_read_under_the_lock()
		{
			var hook = new LockHookRows(_rows);
			var service = Service(hook);
			await service.SaveImpairmentAsync(As(Admin), Impairment());
			_events.Clear(); _sent.Clear();
			Advance(TimeSpan.FromHours(11));
			// An authorized edit raises the threshold after the sweep read the row and before its write.
			hook.OnLock = () => _rows.Rows.OfType<FireImpairment>().Single().ThresholdMinutes = 900;
			(await service.SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(0);
			_rows.Rows.OfType<FireImpairment>().Single().ThresholdExceededOn.Should().BeNull();
			_events.Should().NotContain(e => e.Trigger == WorkflowTriggerEventType.FireImpairmentThresholdExceeded);
			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task Handover_offers_respect_the_assignment_limit_and_a_resent_offer_is_one_offer()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchers = Enumerable.Range(0, FireProtectionService.MaxWatchers - 1).Select(i => "watcher-" + i).Append(Watcher).ToList();
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = watchers });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			_sent.Clear();
			await service.HandOverAsync(As(Watcher), watchId, Member);
			await service.HandOverAsync(As(Watcher), watchId, Member);
			_rows.Rows.OfType<FireWatchWatcher>().Count(w => w.UserId == Member).Should().Be(1, "a resent offer is the same offer");
			_sent.Count(s => s.User == Member).Should().Be(1);
			(await FluentActions.Awaiting(() => service.HandOverAsync(As(Watcher), watchId, "other-user")).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("TooMany");
			(await FluentActions.Awaiting(() => service.HandOverAsync(As(Admin), watchId, "other-user")).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("TooMany");
		}

		[Test]
		public async Task A_resent_accept_or_close_returns_the_committed_result()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.AcceptWatchAsync(As(Watcher), watchId);
			_rows.Rows.OfType<FireWatchEvent>().Count(e => e.Kind == (int)FireWatchEventKind.WatcherAccepted).Should().Be(1);
			(await FluentActions.Awaiting(() => service.AcceptWatchAsync(As(Member), watchId)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("NoPendingAssignment");
			Advance(TimeSpan.FromMinutes(240));
			var revision = _rows.Rows.OfType<FireWatch>().Single().Revision;
			await service.CloseWatchAsync(As(Watcher), watchId, revision);
			await service.CloseWatchAsync(As(Watcher), watchId, revision);
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.FireWatchClosed).Should().Be(1);
			(await FluentActions.Awaiting(() => service.CloseWatchAsync(As(Admin), watchId, revision)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ChangedSinceLoaded");
		}

		[Test]
		public async Task A_threshold_that_rounds_to_zero_minutes_is_refused()
		{
			var input = Impairment(); input.ThresholdHours = 0.001m;
			(await FluentActions.Awaiting(() => Service().SaveImpairmentAsync(As(Admin), input)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ThresholdInvalid");
		}

		[Test]
		public async Task The_board_counts_every_system_past_one_repository_page()
		{
			var created = _now.UtcDateTime.AddDays(-1);
			for (var i = 0; i < 101; i++)
			{
				var impairment = new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), State = (int)FireImpairmentState.Active, ThresholdMinutes = 600, Title = "Zone " + i };
				_rows.Rows.Add(impairment);
				for (var s = 0; s < 50; s++)
					_rows.Rows.Add(new FireImpairmentSystem { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), FireImpairmentId = impairment.Id, SystemType = (int)FireProtectionSystemType.SprinklerZone });
			}
			var board = await Service().BoardAsync(As(Member));
			board.Impairments.Should().HaveCount(101).And.OnlyContain(i => i.Systems == 50);
			board.ImpairedSystems.Should().Be(5050);
		}

		[Test]
		public async Task Counts_filter_the_whole_history_by_interval_not_the_newest_page()
		{
			var from = _now.UtcDateTime.AddDays(-30); var to = _now.UtcDateTime.AddDays(-29);
			_rows.Rows.Add(new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = from.AddHours(-1), StartedOn = from.AddHours(1), State = (int)FireImpairmentState.Restored, ThresholdMinutes = 600 });
			for (var i = 0; i < 5000; i++)
				_rows.Rows.Add(new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = to.AddHours(1).AddSeconds(i), StartedOn = to.AddHours(2), State = (int)FireImpairmentState.Restored, ThresholdMinutes = 600 });
			(await Service().CountsAsync(Department, from, to)).ImpairmentsOpened.Should().Be(1);
		}

		[Test]
		public async Task The_watch_sweep_reaches_watches_past_the_first_thousand()
		{
			var created = _now.UtcDateTime.AddHours(-2);
			for (var i = 0; i < 1001; i++)
				_rows.Rows.Add(new FireWatch
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), State = (int)FireWatchState.Active, StartedOn = created, RoundIntervalMinutes = 15,
					GraceMinutes = 5, StepMinutes = 5, Title = "Watch " + i, NextRoundDueOn = i == 1000 ? _now.UtcDateTime.AddMinutes(-30) : null
				});
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).RoundsMissed.Should().Be(1);
			_rows.Rows.OfType<FireWatch>().Single(w => w.MissedSince.HasValue).Title.Should().Be("Watch 1000");
		}

		[Test]
		public void The_repair_work_order_request_id_is_one_per_impairment()
		{
			var impairment = Guid.NewGuid().ToString("D");
			var first = Resgrid.Web.Areas.User.Controllers.FireProtectionController.RepairRequestId(Department, impairment);
			Guid.TryParseExact(first, "D", out _).Should().BeTrue();
			Resgrid.Web.Areas.User.Controllers.FireProtectionController.RepairRequestId(Department, impairment).Should().Be(first);
			Resgrid.Web.Areas.User.Controllers.FireProtectionController.RepairRequestId(Department, Guid.NewGuid().ToString("D")).Should().NotBe(first);
			Resgrid.Web.Areas.User.Controllers.FireProtectionController.RepairRequestId(Department + 1, impairment).Should().NotBe(first);
		}

		// ---------------------------------------------------------------- workflow payload

		[Test]
		public void Fire_payloads_route_through_the_readiness_boundary_and_drop_free_text()
		{
			var payload = JObject.FromObject(new { ImpairmentId = Guid.NewGuid().ToString("D"), WorkOrderId = Guid.NewGuid().ToString("D"), State = 2, Title = "secret", Area = "Building B", TagNumber = "RT-031; DROP", Systems = 3, StartedOn = "2026-11-28T07:30:00Z" });
			var routed = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(ChecklistWorkflowPayload.Routing(payload.ToString(), "x"), new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });
			routed["ImpairmentId"].Should().NotBeNull("fire protection routes before the work-order branch");
			routed["State"].Value<int>().Should().Be(2);
			routed["Title"].Should().BeNull(); routed["Area"].Should().BeNull(); routed["TagNumber"].Should().BeNull("a tag with punctuation outside the whitelist is dropped");
			routed["StartedOn"].Value<string>().Should().StartWith("2026-11-28T07:30:00");
			ChecklistWorkflowPayload.IsReadinessProducer(FireProtectionWorkflowPayload.Producer).Should().BeTrue();
			ChecklistWorkflowPayload.IsChecklist((int)WorkflowTriggerEventType.FireWatchRoundMissed).Should().BeTrue();
			FireProtectionWorkflowPayload.Triggers.Should().BeEquivalentTo(new[] { 299, 300, 301, 302, 303, 304 });
			var reparsed = JObject.Parse(FireProtectionWorkflowPayload.Routing(JObject.Parse(FireProtectionWorkflowPayload.Routing(payload))));
			reparsed["StartedOn"].Type.Should().Be(JTokenType.Date, "a projected payload is parsed again before it is routed a second time");
			((DateTime)reparsed["StartedOn"]).ToUniversalTime().Should().Be(new DateTime(2026, 11, 28, 7, 30, 0, DateTimeKind.Utc));
		}

		[Test]
		public void Every_fire_trigger_has_template_variables_and_sample_data()
		{
			foreach (var trigger in FireProtectionWorkflowPayload.Triggers.Select(t => (WorkflowTriggerEventType)t))
			{
				var variables = WorkflowTemplateVariableCatalog.GetVariableCatalog(trigger).Select(v => v.Name).ToList();
				var prefix = FireProtectionWorkflowPayload.ImpairmentTriggers.Contains((int)trigger) ? "impairment." : "fire_watch.";
				variables.Should().Contain(prefix + "id").And.Contain(prefix + "url");
				var sample = (Scriban.Runtime.ScriptObject)WorkflowSampleDataGenerator.GenerateSampleData(trigger);
				sample.ContainsKey(prefix.TrimEnd('.')).Should().BeTrue(trigger.ToString());
			}
		}

		// ---------------------------------------------------------------- PR #595 review regressions, round 3

		/// <summary>Throws on interval reads (the impairment sweep) and passes everything else through.</summary>
		private sealed class FailingIntervalRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			public FailingIntervalRows(InMemoryReadinessRows inner) { _inner = inner; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow =>
				typeof(T) == typeof(FireImpairmentInterval) ? throw new InvalidOperationException("interval read failed") : _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => _inner.LockDepartmentAsync(departmentId);
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		[Test]
		public async Task A_start_request_id_resent_for_another_permit_is_refused_and_an_exact_retry_outlives_a_deactivated_type()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var first = Permit(completedOn: _now.UtcDateTime.AddMinutes(-10));
			var second = Permit(completedOn: _now.UtcDateTime.AddMinutes(-10));
			var request = Guid.NewGuid().ToString("D");
			var input = new FireWatchStartInput { RequestId = request, FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = first.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } };
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request);
			type.IsActive = false; await _rows.UpdateAsync(type);
			(await service.StartWatchAsync(As(Admin), input)).Should().Be(request, "the committed start is recognised before the checks only a new watch needs");
			input.RmsPermitId = second.RmsPermitId;
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), input)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("InvalidInput");
			second.FireWatchId.Should().BeNull("another permit's watch is never reported as this permit's start");
			_rows.Rows.OfType<FireWatch>().Should().ContainSingle();
		}

		[Test]
		public async Task A_completion_recorded_after_the_first_permit_read_is_the_watch_clock()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var id = Guid.NewGuid().ToString("D");
			var recorded = _now.UtcDateTime.AddMinutes(-20);
			var unrecorded = new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-1", OperatorUserId = Operator, RowVersion = 3 };
			var completed = new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-1", OperatorUserId = Operator, RowVersion = 4, WorkCompletedOn = recorded };
			_permits.SetupSequence(p => p.GetByIdForDepartmentAsync(Department, id)).ReturnsAsync(unrecorded).ReturnsAsync(completed);
			_permits.Setup(p => p.UpdateAsync(It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((RmsPermit p, CancellationToken _, bool _) => p);
			await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = id, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher }, StartedOn = _now.UtcDateTime.AddMinutes(-5) });
			_rows.Rows.OfType<FireWatch>().Single().StartedOn.Should().Be(recorded);
			completed.WorkCompletedOn.Should().Be(recorded);
			_permits.Verify(p => p.TryBumpRowVersionAsync(Department, id, 4, It.IsAny<CancellationToken>()), Times.Once, "the claim is on the version read under the lock");
			completed.RowVersion.Should().Be(5);
		}

		[Test]
		public async Task A_start_whose_permit_version_moved_on_writes_nothing()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit();
			_permits.Setup(p => p.TryBumpRowVersionAsync(Department, permit.RmsPermitId, It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ChangedSinceLoaded");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
			_permits.Verify(p => p.UpdateAsync(It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_permit_completion_older_than_a_day_still_starts_its_watch_but_a_submitted_one_does_not()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit(completedOn: _now.UtcDateTime.AddHours(-30));
			await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } });
			_rows.Rows.OfType<FireWatch>().Single().StartedOn.Should().Be(permit.WorkCompletedOn.Value);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher }, StartedOn = _now.UtcDateTime.AddHours(-30) }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("StartTimeInvalid");
		}

		[Test]
		public async Task A_require_scan_watch_needs_a_labelled_checkpoint()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.RequireScan = true; await _rows.UpdateAsync(type);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Boiler room", WatcherUserIds = new List<string> { Admin }, CheckpointNames = new List<string> { "Boiler door" } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ScanCheckpointRequired");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
		}

		[Test]
		public async Task A_round_stores_its_accepted_time_and_keeps_a_refused_device_time_apart()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Admin } });
			Advance(TimeSpan.FromMinutes(40));
			var device = _now.UtcDateTime.AddMinutes(14);
			var offline = await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), RecordedOffline = true, DeviceRecordedOn = device });
			offline.PerformedOn.Should().Be(device); offline.CreatedOn.Should().Be(_clock.Now.UtcDateTime, "receipt time stays in CreatedOn");
			var future = _clock.Now.UtcDateTime.AddDays(1);
			var refused = await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), RecordedOffline = true, DeviceRecordedOn = future });
			refused.PerformedOn.Should().Be(_clock.Now.UtcDateTime, "an implausible device time is not the round time");
			refused.DeviceRecordedOn.Should().Be(future);
		}

		[Test]
		public async Task Accepting_a_handover_expires_the_givers_other_offers_and_never_ends_a_later_assignment()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.HandOverAsync(As(Watcher), watchId, Member);
			await service.HandOverAsync(As(Watcher), watchId, "other-user");
			Advance(TimeSpan.FromMinutes(1));
			await service.AcceptWatchAsync(As(Member), watchId);
			_rows.Rows.OfType<FireWatchWatcher>().Single(w => w.UserId == "other-user").EndedOn.Should().NotBeNull("the assignment it offered has been handed over");
			Advance(TimeSpan.FromMinutes(1));
			await service.AssignWatcherAsync(As(Admin), watchId, Watcher);
			await service.AcceptWatchAsync(As(Watcher), watchId);
			(await FluentActions.Awaiting(() => service.AcceptWatchAsync(As("other-user"), watchId)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("NoPendingAssignment");
			_rows.Rows.OfType<FireWatchWatcher>().Single(w => w.UserId == Watcher && w.EndedOn == null).AcceptedOn.Should().NotBeNull("the later assignment stays");
		}

		[Test]
		public async Task A_committed_start_succeeds_even_when_its_alert_cannot_be_built()
		{
			var service = Service();
			var type = await TypeAsync(service);
			// The alert's department settings read fails after the watch has committed.
			_settings.Setup(s => s.GetTextToCallNumberForDepartmentAsync(Department)).ThrowsAsync(new InvalidOperationException("settings read failed"));
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			_rows.Rows.OfType<FireWatch>().Single().Id.Should().Be(watchId);
		}

		[Test]
		public async Task A_failing_impairment_sweep_does_not_stop_the_departments_watch_escalation()
		{
			var service = Service();
			var type = await TypeAsync(service);
			await service.SaveImpairmentAsync(As(Admin), Impairment());
			await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			Advance(TimeSpan.FromMinutes(25));
			var result = await Service(new FailingIntervalRows(_rows)).SweepAsync(_clock.Now.UtcDateTime);
			result.Failures.Should().Be(1);
			result.RoundsMissed.Should().Be(1, "the watch sweep runs although the impairment sweep failed");
		}

		[Test]
		public async Task The_threshold_sweep_sees_the_current_interval_past_the_first_repository_page()
		{
			var impairment = new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime.AddDays(-60), State = (int)FireImpairmentState.Active, ThresholdMinutes = 600, Title = "Riser 2" };
			_rows.Rows.Add(impairment);
			var old = _now.UtcDateTime.AddDays(-60);
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new FireImpairmentInterval { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = old.AddMinutes(i), FireImpairmentId = impairment.Id, StartedOn = old.AddMinutes(i), EndedOn = old.AddMinutes(i).AddSeconds(30) });
			_rows.Rows.Add(new FireImpairmentInterval { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime.AddHours(-11), FireImpairmentId = impairment.Id, StartedOn = _now.UtcDateTime.AddHours(-11) });
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(1);
			_rows.Rows.OfType<FireImpairment>().Single().ThresholdExceededOn.Should().NotBeNull();
		}

		[Test]
		public async Task Watch_lists_and_details_read_past_one_repository_page()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var created = _now.UtcDateTime.AddDays(-3);
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), Name = "Type " + i, Kind = (int)FireWatchKind.Standby, IsActive = true });
			(await service.AddPresetWatchTypesAsync(As(Admin))).Should().Be(0, "presets past the first page are already there");
			(await service.WatchTypesAsync(As(Admin), true)).Should().HaveCount(503);

			for (var i = 0; i < 201; i++)
			{
				var watch = new FireWatch { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), State = (int)FireWatchState.Active, StartedOn = created, Title = "Watch " + i };
				_rows.Rows.Add(watch);
				_rows.Rows.Add(new FireWatchWatcher { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), FireWatchId = watch.Id, UserId = Watcher, AcceptedOn = created });
			}
			(await service.MyWatchesAsync(As(Watcher))).Should().HaveCount(201);

			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Admin } });
			var watchRow = _rows.Rows.OfType<FireWatch>().Single(w => w.Id == watchId);
			foreach (var row in _rows.Rows.OfType<FireWatchWatcher>().Where(w => w.FireWatchId == watchId)) row.CreatedOn = _now.UtcDateTime.AddSeconds(1);
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new FireWatchWatcher { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), FireWatchId = watchId, UserId = "past-" + i, AcceptedOn = created, EndedOn = created.AddMinutes(1) });
			for (var i = 1; i <= 5001; i++)
				_rows.Rows.Add(new FireWatchRound { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), FireWatchId = watchId, Sequence = i, PerformedOn = created.AddSeconds(i), PerformedBy = Admin });
			watchRow.Rounds = 5001;
			var view = await service.WatchAsync(As(Admin), watchId);
			view.IsWatcher.Should().BeTrue("the current assignment comes after 500 ended ones");
			view.Rounds.Should().HaveCount(5001);
			view.Rounds.First().Sequence.Should().Be(5001, "the export keeps the latest rounds");
		}

		// ---------------------------------------------------------------- PR #595 review regressions, round 4

		private int ImpairmentRevision => _rows.Rows.OfType<FireImpairment>().Single().Revision;

		[Test]
		public async Task A_notice_given_for_an_earlier_outage_does_not_cover_the_current_one()
		{
			var service = Service();
			var id = await service.SaveImpairmentAsync(As(Admin), Impairment());
			FireNotificationInput Notice(FireNotificationPhase phase) => new FireNotificationInput { ImpairmentId = id, Party = FireNotificationParty.FireDepartment, Phase = phase, Method = FireNotificationMethod.Phone };
			FireNotificationRequirement Requirement(FireImpairmentView v, FireNotificationPhase phase) => v.Requirements.Single(r => r.Party == FireNotificationParty.FireDepartment && r.Phase == phase);
			await service.RecordNotificationAsync(As(Admin), Notice(FireNotificationPhase.ShutOff));
			Advance(TimeSpan.FromHours(1));
			await service.SuspendImpairmentAsync(As(Admin), id, ImpairmentRevision);
			Advance(TimeSpan.FromMinutes(10));
			await service.RecordNotificationAsync(As(Admin), Notice(FireNotificationPhase.Restoration));
			var suspended = await service.ImpairmentAsync(As(Member), id);
			Requirement(suspended, FireNotificationPhase.ShutOff).Done.Should().NotBeNull("the shut-off notice was given for this outage");
			Requirement(suspended, FireNotificationPhase.Restoration).Done.Should().NotBeNull();

			Advance(TimeSpan.FromHours(1));
			await service.StartImpairmentAsync(As(Admin), id, ImpairmentRevision);
			var resumed = await service.ImpairmentAsync(As(Member), id);
			Requirement(resumed, FireNotificationPhase.ShutOff).Done.Should().BeNull("the earlier outage's notice is not proof for the new one");
			resumed.Notifications.Should().HaveCount(2, "every notice stays in the history");
			Advance(TimeSpan.FromMinutes(5));
			await service.RecordNotificationAsync(As(Admin), Notice(FireNotificationPhase.ShutOff));
			Advance(TimeSpan.FromHours(1));
			await service.SuspendImpairmentAsync(As(Admin), id, ImpairmentRevision);
			var again = await service.ImpairmentAsync(As(Member), id);
			Requirement(again, FireNotificationPhase.ShutOff).Done.Should().NotBeNull();
			Requirement(again, FireNotificationPhase.Restoration).Done.Should().BeNull("the restoration notice was given before this outage began");
		}

		[Test]
		public async Task The_permits_operator_never_watches_whoever_the_start_names_as_operator()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit();
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", WatcherUserIds = new List<string> { Operator } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");
			// Round 5: naming someone else as operator is refused outright (see the round 5 tests), so it cannot be used to slip the permit's operator in.
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", OperatorUserId = Member, WatcherUserIds = new List<string> { Operator } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorNotOnPermit");

			// The operator is recorded on the permit between the first read and the read under the lock.
			var id = Guid.NewGuid().ToString("D");
			_permits.SetupSequence(p => p.GetByIdForDepartmentAsync(Department, id))
				.ReturnsAsync(new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-2" })
				.ReturnsAsync(new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-2", OperatorUserId = Watcher });
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = id, Title = "Post hot work", WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
		}

		[Test]
		public async Task A_require_scan_watch_refuses_a_named_checkpoint_beside_a_labelled_one()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.RequireScan = true; await _rows.UpdateAsync(type);
			var label = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime, Code = "7KQ2M9XZ4P", TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, Caption = "Boiler door" };
			await _rows.InsertAsync(label);
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Boiler room", WatcherUserIds = new List<string> { Admin }, CheckpointLabelIds = new List<string> { label.Id }, CheckpointNames = new List<string> { "Gas valve" } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ScanCheckpointRequired");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
			type.RequireScan = false; await _rows.UpdateAsync(type);
			await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Boiler room", WatcherUserIds = new List<string> { Admin }, CheckpointLabelIds = new List<string> { label.Id }, CheckpointNames = new List<string> { "Gas valve" } });
			_rows.Rows.OfType<FireWatchCheckpoint>().Should().HaveCount(2, "a watch that allows manual confirmation keeps its named checkpoints");
		}

		[Test]
		public async Task A_departed_supervisor_leaves_the_issue_alert_to_the_managers_and_is_an_empty_ladder_step()
		{
			var service = Service();
			var type = await TypeAsync(service);
			type.SupervisorUserId = "removed-user"; type.LeadUserId = null; await _rows.UpdateAsync(type);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			_sent.Clear();
			await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Observation = FireWatchObservation.IssueFound });
			_sent.Select(s => s.User).Should().Contain(Admin, "nobody configured can receive it, so the managers do");

			Advance(TimeSpan.FromMinutes(20));
			await service.SweepAsync(_clock.Now.UtcDateTime);
			Advance(TimeSpan.FromMinutes(5));
			await service.SweepAsync(_clock.Now.UtcDateTime);
			_rows.Rows.OfType<FireWatchEvent>().Where(e => e.Kind == (int)FireWatchEventKind.Escalated).Select(e => e.Step).Should().Equal(new[] { 1 }, "the departed supervisor's step has nobody and is passed over");
		}

		[Test]
		public async Task Ending_an_impairments_watch_brings_back_the_measure_warning_unless_another_measure_or_watch_covers_it()
		{
			var service = Service();
			var type = await TypeAsync(service, FireWatchKind.Impairment);
			var input = Impairment(); input.ThresholdHours = 1m;
			var id = await service.SaveImpairmentAsync(As(Admin), input);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Impairment, FireImpairmentId = id, Title = "Riser 2 watch", WatcherUserIds = new List<string> { Watcher } });
			Advance(TimeSpan.FromHours(2));
			(await service.ImpairmentAsync(As(Member), id)).NeedsMeasure.Should().BeFalse("the watch is the measure");
			await service.CancelWatchAsync(As(Admin), watchId, _rows.Rows.OfType<FireWatch>().Single().Revision);
			var view = await service.ImpairmentAsync(As(Member), id);
			view.Impairment.Measure.Should().Be((int)FireImpairmentMeasure.None);
			view.NeedsMeasure.Should().BeTrue("nothing protects the impairment once its watch has ended");
			view.Watch.Id.Should().Be(watchId, "the ended watch stays linked as history");

			// Two watches for the impairment: ending the linked one hands the link to the one still running.
			var first = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Impairment, FireImpairmentId = id, Title = "Riser 2 watch A", WatcherUserIds = new List<string> { Watcher } });
			var second = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Impairment, FireImpairmentId = id, Title = "Riser 2 watch B", WatcherUserIds = new List<string> { Watcher } });
			await service.CancelWatchAsync(As(Admin), second, _rows.Rows.OfType<FireWatch>().Single(w => w.Id == second).Revision);
			var handed = _rows.Rows.OfType<FireImpairment>().Single();
			handed.FireWatchId.Should().Be(first); handed.Measure.Should().Be((int)FireImpairmentMeasure.FireWatch);

			// An independent measure stays when the watch ends.
			await service.SetMeasureAsync(As(Admin), id, ImpairmentRevision, FireImpairmentMeasure.Evacuation);
			await service.CancelWatchAsync(As(Admin), first, _rows.Rows.OfType<FireWatch>().Single(w => w.Id == first).Revision);
			_rows.Rows.OfType<FireImpairment>().Single().Measure.Should().Be((int)FireImpairmentMeasure.Evacuation);
		}

		[Test]
		public async Task One_threshold_candidate_that_rolls_back_does_not_stop_the_next()
		{
			var started = _now.UtcDateTime.AddHours(-11);
			for (var i = 0; i < 2; i++)
			{
				var impairment = new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started.AddSeconds(i), State = (int)FireImpairmentState.Active, ThresholdMinutes = 600, Title = "Zone " + i };
				_rows.Rows.Add(impairment);
				_rows.Rows.Add(new FireImpairmentInterval { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started, FireImpairmentId = impairment.Id, StartedOn = started });
			}
			var failed = false;
			var hook = new LockHookRows(_rows) { OnLock = () => { if (!failed) { failed = true; throw new InvalidOperationException("audit write failed"); } } };
			var result = await Service(hook).SweepAsync(_clock.Now.UtcDateTime);
			result.Failures.Should().Be(1); result.ThresholdAlerts.Should().Be(1);
			_rows.Rows.OfType<FireImpairment>().Count(i => i.ThresholdExceededOn == null).Should().Be(1, "the failed candidate is left for the next pass");
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).ThresholdAlerts.Should().Be(1);
		}

		[Test]
		public async Task One_watch_that_rolls_back_does_not_stop_the_next_watchs_escalation()
		{
			var created = _now.UtcDateTime.AddHours(-2);
			for (var i = 0; i < 2; i++)
				_rows.Rows.Add(new FireWatch
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), State = (int)FireWatchState.Active, StartedOn = created, RoundIntervalMinutes = 15,
					GraceMinutes = 5, StepMinutes = 5, Title = "Watch " + i, NextRoundDueOn = _now.UtcDateTime.AddMinutes(-30)
				});
			var failed = false;
			var hook = new LockHookRows(_rows) { OnLock = () => { if (!failed) { failed = true; throw new InvalidOperationException("outbox enqueue failed"); } } };
			var result = await Service(hook).SweepAsync(_clock.Now.UtcDateTime);
			result.Failures.Should().Be(1); result.RoundsMissed.Should().Be(1, "only the watch whose write committed counts");
			_rows.Rows.OfType<FireWatch>().Count(w => w.MissedSince.HasValue).Should().Be(1);
		}

		[Test]
		public async Task A_final_escalation_that_reaches_nobody_is_paged_again_on_the_next_step()
		{
			_groups.Setup(g => g.GetGroupByIdAsync(9, false)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 9, DepartmentId = Department, Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = Member } } });
			_rows.Rows.Add(new FireWatch
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.UtcDateTime.AddHours(-2), State = (int)FireWatchState.Active, StartedOn = _now.UtcDateTime.AddHours(-2),
				RoundIntervalMinutes = 15, GraceMinutes = 5, StepMinutes = 5, Title = "Unstaffed", PageGroupId = 9, NextRoundDueOn = _now.UtcDateTime.AddMinutes(-30)
			});
			_communication.Setup(c => c.SendNotificationDeliveredAsync(Member, Department, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), false, It.IsAny<string>())).ReturnsAsync(false);
			var first = await Service().SweepAsync(_clock.Now.UtcDateTime);
			first.EscalationsSent.Should().Be(0); first.Failures.Should().Be(1);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(3, "the page reached nobody, so the last step stays to do");

			_communication.Setup(c => c.SendNotificationDeliveredAsync(Member, Department, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), false, It.IsAny<string>())).ReturnsAsync(true);
			Advance(TimeSpan.FromMinutes(2));
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).EscalationsSent.Should().Be(0, "the retry waits StepMinutes like any step");
			Advance(TimeSpan.FromMinutes(3));
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).EscalationsSent.Should().Be(1);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(4);
			Advance(TimeSpan.FromMinutes(5));
			(await Service().SweepAsync(_clock.Now.UtcDateTime)).EscalationsSent.Should().Be(0, "a delivered final page is not repeated");
			_rows.Rows.OfType<FireWatch>().Single().MissedRounds.Should().Be(1, "retrying the page does not count the miss again");
		}

		[Test]
		public async Task An_offline_round_timed_just_before_its_watch_started_counts_in_its_own_day()
		{
			var day = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
			var watch = new FireWatch { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = day.AddMinutes(2), State = (int)FireWatchState.Active, StartedOn = day.AddMinutes(2), RoundIntervalMinutes = 15, Title = "Night watch" };
			_rows.Rows.Add(watch);
			_rows.Rows.Add(new FireWatchRound { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = day.AddMinutes(10), FireWatchId = watch.Id, Sequence = 1, PerformedOn = day.AddMinutes(-2), RecordedOffline = true, PerformedBy = Admin });
			(await Service().CountsAsync(Department, day.AddDays(-1), day)).RoundsRecorded.Should().Be(1, "the round's accepted time is the previous day");
			(await Service().CountsAsync(Department, day, day.AddDays(1))).RoundsRecorded.Should().Be(0);
		}
	}

	[TestFixture]
	public class ReadinessLabelServiceTests
	{
		private const int Department = 77;
		private InMemoryReadinessRows _rows;
		private Mock<IDepartmentsService> _departments;
		private Mock<IPermissionsService> _permissions;
		private Mock<IAuditLogsRepository> _audit;

		[SetUp]
		public void SetUp()
		{
			_rows = new InMemoryReadinessRows();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int department, bool _) => new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == "admin" });
			_departments.Setup(d => d.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool _) => new Department { DepartmentId = id, ManagingUserId = "owner" });
			_permissions = new Mock<IPermissionsService>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog l, CancellationToken _, bool _) => l);
		}

		private ReadinessLabelService Service()
		{
			var groups = new Mock<IDepartmentGroupsService>();
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<PersonnelRole>());
			var inventory = new Mock<IInventoryAuthorizationService>();
			inventory.Setup(i => i.RequireAsync(It.Is<Resgrid.Model.Inventories.InventoryActor>(a => a.UserId == "stock-keeper"), true, PermissionTypes.AdjustInventory, null)).Returns(Task.CompletedTask);
			inventory.Setup(i => i.RequireAsync(It.Is<Resgrid.Model.Inventories.InventoryActor>(a => a.UserId != "stock-keeper"), true, PermissionTypes.AdjustInventory, null)).ThrowsAsync(new Resgrid.Model.Inventories.InventoryException(403, "PermissionRequired"));
			return new ReadinessLabelService(_rows, _departments.Object, _permissions.Object, groups.Object, roles.Object, _audit.Object, inventory.Object, Mock.Of<IUnitOfWork>());
		}

		[Test]
		public void Codes_are_ten_unambiguous_characters_and_normalize_from_urls_and_look_alikes()
		{
			var code = ReadinessLabelService.NewCode();
			code.Should().HaveLength(10).And.MatchRegex("^[0-9A-HJKMNP-TV-Z]{10}$");
			ReadinessLabelService.NormalizeCode("https://app.example.org/r/7kq2-m9xz-4p?src=print").Should().Be("7KQ2M9XZ4P");
			ReadinessLabelService.NormalizeCode(" o1il o1il 22 ").Should().Be("01110111" + "22");
			ReadinessLabelService.NormalizeCode(null).Should().BeEmpty();
		}

		[Test]
		public async Task Another_departments_label_reads_as_not_found_and_retired_labels_say_so()
		{
			var service = Service();
			var label = await service.CreateAsync(Department, "admin", ReadinessLabelTarget.InventoryAsset, Guid.NewGuid().ToString("D"), "EXT-0042");
			_audit.Verify(a => a.InsertAsync(It.Is<AuditLog>(l => l.LogType == (int)AuditLogTypes.ReadinessLabelChanged), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			var resolved = await service.ResolveAsync(Department, "anyone", label.Code.ToLowerInvariant());
			resolved.Path.Should().StartWith("/User/Inventory/Index?tab=Assets&id=");
			(await FluentActions.Awaiting(() => service.ResolveAsync(88, "anyone", label.Code)).Should().ThrowAsync<ReadinessLabelException>()).Which.StatusCode.Should().Be(404);
			await service.RetireAsync(Department, "admin", label.Id);
			var retired = await service.ResolveAsync(Department, "anyone", label.Code);
			retired.Retired.Should().BeTrue(); retired.Path.Should().BeNull();
		}

		[Test]
		public async Task Inventory_labels_need_adjust_inventory_and_checkpoint_labels_need_a_caption()
		{
			var service = Service();
			(await FluentActions.Awaiting(() => service.CreateAsync(Department, "member", ReadinessLabelTarget.InventoryAsset, Guid.NewGuid().ToString("D"), "EXT-1")).Should().ThrowAsync<ReadinessLabelException>()).Which.StatusCode.Should().Be(403);
			(await service.CreateAsync(Department, "stock-keeper", ReadinessLabelTarget.InventoryAsset, Guid.NewGuid().ToString("D"), "EXT-1")).Code.Should().HaveLength(10);
			(await FluentActions.Awaiting(() => service.CreateAsync(Department, "admin", ReadinessLabelTarget.FireWatchCheckpoint, null, " ")).Should().ThrowAsync<ReadinessLabelException>()).Which.Code.Should().Be("CaptionRequired");
			(await service.CreateAsync(Department, "admin", ReadinessLabelTarget.FireWatchCheckpoint, null, "Boiler door")).TargetId.Should().BeNull();
		}
	}
}
