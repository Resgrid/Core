using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM12 Crew anchors (D37; gap closed 2026-12-07): a crew label (SM3) in a group opens one log per tour the crew works, through the
	/// shift-day windows of the shifts the label is bound to, and the handover goes to the crew that comes on next in the group (A to B).
	/// Crew A is bound to shift 5 (the 28th with Lead and Crew2, the 30th again), crew B to shift 6 (the 29th with Next), crew C to shift 7, which
	/// another group works.
	/// </summary>
	public partial class ShiftLogServiceTests
	{
		private const int ShiftB = 6;
		private const int ShiftC = 7;
		private Mock<IShiftRotationService> _rotations;
		private List<CrewSummary> _crewBindings;

		private ShiftLogService CrewSut()
		{
			var a = _shifts.Object.GetShiftByIdAsync(ShiftId).Result;
			var b = new Shift { ShiftId = ShiftB, DepartmentId = Dept, Name = "B shift", StartTime = "07:00", EndTime = "19:00", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = GroupId, ShiftId = ShiftB } } };
			var c = new Shift { ShiftId = ShiftC, DepartmentId = Dept, Name = "C shift", StartTime = "07:00", EndTime = "19:00", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 99, ShiftId = ShiftC } } };
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftB)).ReturnsAsync(b);
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftC)).ReturnsAsync(c);
			_shifts.Setup(s => s.GetShiftDaySchedulesForDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), ShiftId)).ReturnsAsync(() => new List<ShiftDaySchedule>
			{
				Schedule(a, 801, new DateTime(2026, 11, 28), Lead, Crew2), Schedule(a, 803, new DateTime(2026, 11, 30), Lead, Crew2)
			});
			_shifts.Setup(s => s.GetShiftDaySchedulesForDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), ShiftB)).ReturnsAsync(() => new List<ShiftDaySchedule>
			{
				Schedule(b, 802, new DateTime(2026, 11, 29), Next)
			});
			_crewBindings = new List<CrewSummary>
			{
				new CrewSummary { Crew = "A", ShiftId = ShiftId, ShiftName = "A shift" },
				new CrewSummary { Crew = "B", ShiftId = ShiftB, ShiftName = "B shift" },
				new CrewSummary { Crew = "C", ShiftId = ShiftC, ShiftName = "C shift" }
			};
			_rotations = new Mock<IShiftRotationService>();
			_rotations.Setup(r => r.GetCrewsAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => _crewBindings.ToList());
			return new ShiftLogService(_rows, new ShiftLogStore(_rows), _workforcePro.Object, _flags.Object, _h.Departments.Object, _h.Groups.Object, _shifts.Object, _records,
				_definitions, _digests, _signatures.Object, new Mock<IUnitOfWork>().Object, _audit.Object, _events.Object, _h.Store.RecordsRepo.Object, _outbox, _clock,
				new Lazy<IShiftRotationService>(() => _rotations.Object));
		}

		private static ShiftLogAnchorInput CrewAnchor(string crew) => new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = GroupId, Crew = crew };

		[Test]
		public async Task A_crew_anchor_needs_a_crew_the_rotations_bind_to_a_shift_the_group_works()
		{
			var sut = CrewSut();
			(await FluentActions.Awaiting(() => sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("Z"))).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("CrewNotFound");
			(await FluentActions.Awaiting(() => sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("c"))).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("GroupNotOnShift");

			var saved = await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("a"));
			saved.Crew.Should().Be("A", "stored with the binding's spelling");
			saved.Kind.Should().Be((int)ShiftLogAnchorKinds.Crew);
			(await FluentActions.Awaiting(() => sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("A"))).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("AnchorExists");
			(await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("B"))).Crew.Should().Be("B", "one anchor per label in a group");
			_audits.Should().NotBeEmpty();

			_crewBindings.Clear();
			(await FluentActions.Awaiting(() => sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("A"))).Should().ThrowAsync<ShiftLogException>())
				.Which.Code.Should().Be("AnchorKindNotSupported", "no crews while the rotations bind none");
			(await sut.ListAnchorsAsync(As(Admin))).Select(x => x.Crew).Should().BeEquivalentTo(new[] { "A", "B" }, "saved anchors keep their label");
		}

		[Test]
		public async Task A_crew_anchor_opens_a_log_for_each_tour_the_crew_works_with_that_days_roster()
		{
			var sut = CrewSut();
			await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("A"));
			await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("B"));
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			(await sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1, "only crew A works the 28th");
			var first = _rows.Of<ShiftLogLink>().Single();
			first.WindowStartUtc.Should().Be(Utc(28, 12));
			first.ShiftId.Should().Be(ShiftId, "the window's own shift");
			first.ShiftDayId.Should().Be(801);
			first.RosterUserIds.Should().BeEquivalentTo(new[] { Lead, Crew2 });

			_clock.Now = new DateTimeOffset(Utc(29, 12, 5));
			(await sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1);
			var second = _rows.Of<ShiftLogLink>().Single(l => l.Id != first.Id);
			second.ShiftId.Should().Be(ShiftB);
			second.RosterUserIds.Should().BeEquivalentTo(new[] { Next });
			second.AnchorId.Should().NotBe(first.AnchorId);

			// The rotations stop binding A: its anchor opens nothing more and the sweep does not fail.
			_crewBindings.RemoveAll(x => x.Crew == "A");
			_clock.Now = new DateTimeOffset(Utc(30, 12, 5));
			var third = await sut.SweepDepartmentAsync(Dept);
			third.Opened.Should().Be(0);
			third.Failed.Should().Be(0);
		}

		[Test]
		public async Task The_handover_goes_to_the_crew_that_comes_on_next_not_the_same_crews_next_tour()
		{
			var sut = CrewSut();
			await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("A"));
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			await sut.SweepDepartmentAsync(Dept);
			var link = _rows.Of<ShiftLogLink>().Single();
			await sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Engine 3 pump packing leaks");
			await sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null);

			// No anchor for B in the group: B's scheduled crew on the 29th acknowledges; crew A (back on the 30th) does not.
			(await FluentActions.Awaiting(() => sut.AcknowledgeHandoverAsync(As(Crew2), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("NextCrewRequired");
			var acknowledged = await sut.AcknowledgeHandoverAsync(As(Next), link.Id);
			acknowledged.Log.State.Should().Be((int)ShiftLogStates.HandoverAcknowledged);
			acknowledged.Log.AcknowledgedByUserId.Should().Be(Next);
		}

		[Test]
		public async Task With_the_next_crews_log_open_its_roster_acknowledges()
		{
			var sut = CrewSut();
			await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("A"));
			await sut.SaveAnchorAsync(As(Admin), null, CrewAnchor("B"));
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			await sut.SweepDepartmentAsync(Dept);
			var link = _rows.Of<ShiftLogLink>().Single();
			await sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null);
			_clock.Now = new DateTimeOffset(Utc(29, 12, 5));
			await sut.SweepDepartmentAsync(Dept);
			// B's opened log carries its roster, which wins over the schedule's (a swap on the day put Crew2 on instead of Next).
			var bLog = _rows.Of<ShiftLogLink>().Single(l => l.Id != link.Id);
			bLog.RosterUserIdsJson = ShiftLogRules.WriteIds(new[] { Crew2 });
			await _rows.UpdateAsync(bLog);

			(await FluentActions.Awaiting(() => sut.AcknowledgeHandoverAsync(As(Next), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("NextCrewRequired");
			(await sut.AcknowledgeHandoverAsync(As(Crew2), link.Id)).Log.AcknowledgedByUserId.Should().Be(Crew2, "the opened log's roster is the next crew");
		}

		[Test]
		public async Task Crew_labels_come_from_the_rotations_sorted_and_once()
		{
			var sut = CrewSut();
			_crewBindings.Add(new CrewSummary { Crew = "a", ShiftId = ShiftB });
			(await sut.GetCrewLabelsAsync(As(Lead))).Should().Equal("A", "B", "C");
			(await _sut.GetCrewLabelsAsync(As(Lead))).Should().BeEmpty("no rotations wired");
		}
	}
}
