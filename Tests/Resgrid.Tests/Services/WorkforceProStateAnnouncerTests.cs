using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class WorkforceProStateAnnouncerTests
	{
		private const int Dept = 52;
		private static readonly DateTime PaidThrough = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

		private WorkforceProAccess _access;
		private WorkforceProAddonState _state;
		private bool _casWins;
		private List<(int? Expected, int State)> _cas;
		private List<WorkforceProAdminWorkflowEvent> _published;
		private List<AuditLog> _audits;
		private Mock<IWorkforceProAccessService> _gate;
		private Mock<IWorkforceProAddonStatesRepository> _states;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IEventAggregator> _events;
		private Mock<IUnitOfWork> _uow;
		private List<string> _steps;
		private int? _markerAtBegin;

		[SetUp]
		public void SetUp()
		{
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 2, PackSize = 25, PaidThroughUtc = PaidThrough.AddDays(30) };
			_state = new WorkforceProAddonState { DepartmentId = Dept, Packs = 2, PaidThroughUtc = PaidThrough };
			_casWins = true;
			_cas = new List<(int?, int)>();
			_published = new List<WorkforceProAdminWorkflowEvent>();
			_audits = new List<AuditLog>();

			_gate = new Mock<IWorkforceProAccessService>();
			_gate.Setup(g => g.GetAccessAsync(Dept)).ReturnsAsync(() => _access);
			_states = new Mock<IWorkforceProAddonStatesRepository>();
			_states.Setup(s => s.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _state);
			_states.Setup(s => s.TrySetLastNotifiedStateAsync(Dept, It.IsAny<int?>(), It.IsAny<int>()))
				.ReturnsAsync((int _, int? expected, int state) =>
				{
					_cas.Add((expected, state));
					if (!_casWins || _state.LastNotifiedState != expected) return false;
					_state.LastNotifiedState = state;
					return true;
				});
			_states.Setup(s => s.DepartmentIdsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int> { Dept });
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<WorkforceProAdminWorkflowEvent>())).Callback<WorkforceProAdminWorkflowEvent>(e => { _steps.Add("publish"); _published.Add(e); });

			// The unit of work as a transaction: begin snapshots the marker, discard restores it (the rolled-back update), commit keeps it.
			_steps = new List<string>();
			_uow = new Mock<IUnitOfWork>();
			_uow.Setup(u => u.CreateOrGetConnectionAsync(It.IsAny<CancellationToken>())).Callback(() => { _steps.Add("begin"); _markerAtBegin = _state?.LastNotifiedState; })
				.ReturnsAsync((System.Data.Common.DbConnection)null);
			_uow.Setup(u => u.DiscardChanges()).Callback(() => { _steps.Add("discard"); if (_state != null) _state.LastNotifiedState = _markerAtBegin; });
			_uow.Setup(u => u.CommitChanges()).Callback(() => _steps.Add("commit"));
			_states.Setup(s => s.TrySetLastNotifiedStateAsync(Dept, It.IsAny<int?>(), It.IsAny<int>()))
				.ReturnsAsync((int _, int? expected, int state) =>
				{
					_steps.Add("marker");
					_cas.Add((expected, state));
					if (!_casWins || _state.LastNotifiedState != expected) return false;
					_state.LastNotifiedState = state;
					return true;
				});
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => { _steps.Add("audit"); _audits.Add(log); })
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
		}

		private WorkforceProStateAnnouncer Announcer() => new WorkforceProStateAnnouncer(_gate.Object, _states.Object, _audit.Object, _events.Object, _uow.Object, Mock.Of<IDepartmentsService>());

		// ---------------------------------------------------------------- PR #596 CR44: the marker and its audit evidence commit together

		[Test]
		public async Task The_marker_and_the_audit_row_commit_in_one_transaction_before_the_event_is_published()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };

			(await Announcer().AnnounceAsync(Dept)).Should().BeTrue();

			_steps.Should().Equal("begin", "marker", "audit", "commit", "publish");
		}

		[Test]
		public async Task A_failed_audit_row_rolls_the_marker_back_so_the_next_sweep_retries_the_transition()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.DunningGrace, GraceEndsUtc = PaidThrough.AddDays(7) };
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("audit store down"));

			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse("nothing was recorded");
			_state.LastNotifiedState.Should().Be((int)WorkforceProSubscriptionStates.Active, "the marker update was rolled back with the audit row");
			_published.Should().BeEmpty("a transition is announced only once its audit row is stored");
			_uow.Verify(u => u.CommitChanges(), Times.Never);

			// The store is back: the next sweep records and announces the same transition, once.
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			(await Announcer().AnnounceAsync(Dept)).Should().BeTrue();
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_published.Should().ContainSingle(e => e.Change == WorkforceProAdminWorkflowChanges.GraceStarted);
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.WorkforceProStateChanged);
			_state.LastNotifiedState.Should().Be((int)WorkforceProSubscriptionStates.DunningGrace);
		}

		[Test]
		public async Task A_lost_compare_and_set_discards_its_transaction_without_an_audit_row()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };
			_casWins = false;

			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_steps.Should().Equal("begin", "marker", "discard");
		}

		[Test]
		public async Task An_open_transaction_on_the_sweeps_unit_of_work_is_never_joined()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };
			_uow.SetupGet(u => u.Transaction).Returns(new Mock<System.Data.Common.DbTransaction>().Object);

			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_cas.Should().BeEmpty("the marker is not moved inside someone else's transaction");
			_published.Should().BeEmpty();
			_state.LastNotifiedState.Should().Be((int)WorkforceProSubscriptionStates.Active);
		}

		[Test]
		public async Task The_first_observation_records_the_state_without_announcing()
		{
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_cas.Should().Equal(((int?)null, (int)WorkforceProSubscriptionStates.Active));
			_state.LastNotifiedState.Should().Be((int)WorkforceProSubscriptionStates.Active);
			_published.Should().BeEmpty();
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task An_unchanged_state_announces_nothing()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_cas.Should().BeEmpty();
			_published.Should().BeEmpty();
		}

		[Test]
		public async Task Entering_the_grace_is_announced_once_with_an_audit_row()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.DunningGrace, Packs = 2, PackSize = 25, PaidThroughUtc = PaidThrough, GraceEndsUtc = PaidThrough.AddDays(7) };

			(await Announcer().AnnounceAsync(Dept)).Should().BeTrue();
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse("the marker moved, so the next sweep sees no change");

			_published.Should().ContainSingle();
			var evt = _published[0];
			evt.Change.Should().Be(WorkforceProAdminWorkflowChanges.GraceStarted);
			evt.Trigger.Should().Be(WorkflowTriggerEventType.WorkforceProGraceStarted);
			evt.GraceEndsOn.Should().Be(PaidThrough.AddDays(7));
			evt.PaidThrough.Should().Be(PaidThrough);
			evt.Packs.Should().Be(2);
			evt.UserId.Should().BeNull();
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.WorkforceProStateChanged && a.UserId == WorkforceProStateAnnouncer.SystemUserId && a.DepartmentId == Dept);
			_audits[0].Data.Should().Contain("GraceStarted").And.Contain("DunningGrace");
		}

		[Test]
		public async Task A_lost_compare_and_set_announces_nothing()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };
			_casWins = false; // another sweep moved the marker first

			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_cas.Should().ContainSingle();
			_published.Should().BeEmpty();
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task A_lapse_after_the_grace_is_a_payment_failure_with_the_last_packs()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.DunningGrace;
			_state.LapsedSinceUtc = PaidThrough.AddDays(7);
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };

			(await Announcer().AnnounceAsync(Dept)).Should().BeTrue();
			var evt = _published.Should().ContainSingle().Subject;
			evt.Change.Should().Be(WorkforceProAdminWorkflowChanges.AddonLapsed);
			evt.LapseReason.Should().Be("PaymentFailed");
			evt.LapsedSince.Should().Be(PaidThrough.AddDays(7));
			evt.Packs.Should().Be(2);
		}

		[Test]
		public async Task Coming_back_after_a_lapse_is_a_reactivation()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.None;
			(await Announcer().AnnounceAsync(Dept)).Should().BeTrue();
			_published.Should().ContainSingle(e => e.Change == WorkforceProAdminWorkflowChanges.AddonReactivated && e.LapseReason == null);
		}

		[Test]
		public void Lapse_reasons_come_from_the_stored_state()
		{
			WorkforceProStateAnnouncer.LapseReason(new WorkforceProAddonState { RenewalCancelled = true, PaidThroughUtc = PaidThrough, LapsedSinceUtc = PaidThrough }, 2).Should().Be("RenewalCancelled");
			WorkforceProStateAnnouncer.LapseReason(new WorkforceProAddonState { PaidThroughUtc = PaidThrough, LapsedSinceUtc = PaidThrough.AddDays(-3) }, 2).Should().Be("Refunded");
			WorkforceProStateAnnouncer.LapseReason(new WorkforceProAddonState { PaidThroughUtc = PaidThrough, LapsedSinceUtc = PaidThrough.AddDays(7) }, 3).Should().Be("PaymentFailed");
			WorkforceProStateAnnouncer.LapseReason(new WorkforceProAddonState(), 2).Should().Be("Unknown");
		}

		[Test]
		public async Task Nothing_is_concluded_while_not_offered_unknown_or_without_a_state_row()
		{
			_state.LastNotifiedState = (int)WorkforceProSubscriptionStates.Active;
			_access = WorkforceProAccess.NotOffered(Dept);
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Unknown };
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_access = new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.None };
			_state = null;
			(await Announcer().AnnounceAsync(Dept)).Should().BeFalse();
			_cas.Should().BeEmpty();
			_published.Should().BeEmpty();
		}

		[Test]
		public async Task Departments_come_from_the_state_rows()
		{
			(await Announcer().DepartmentsAsync(0)).Should().Equal(Dept);
		}
	}
}
