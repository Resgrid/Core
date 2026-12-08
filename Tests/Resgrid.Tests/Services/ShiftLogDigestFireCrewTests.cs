using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// SM12 digest lines closed 2026-12-07: fire watches run and impairments in effect during the window (Readiness Pro with Readiness.FireWatch;
	/// references and times only, labels read live as the viewer), and a Crew-anchored log counting its crew's Crew and OnDutyCrew tasks.
	/// </summary>
	public partial class ShiftLogDigestServiceTests
	{
		private Mock<IFireProtectionService> _fireDigest;

		private void BuildWithFire(FireProtectionActivity activity, bool gate = true)
		{
			_readiness.Setup(r => r.CanUseFireProtectionAsync(Dept)).ReturnsAsync(gate);
			_fireDigest = new Mock<IFireProtectionService>();
			_fireDigest.Setup(f => f.ActivityAsync(Dept, Start, End)).ReturnsAsync(activity);
			_sut = new ShiftLogDigestService(_rows, _workforcePro.Object, _flags.Object, _calls.Object, _units.Object, _states.Object, _departments.Object,
				_checklists.Object, _orders.Object, _readiness.Object, _lms.Object, new Lazy<IShiftLogTrainingSource>(() => new LmsShiftLogTrainingSource(_classes.Object)), _inventory.Object,
				_store, new Lazy<IDepartmentTasksService>(() => _tasks.Object), new Clock(), new Lazy<IFireProtectionService>(() => _fireDigest.Object));
		}

		private static FireProtectionActivity Activity() => new FireProtectionActivity
		{
			Watches = new List<FireWatchActivity>
			{
				new FireWatchActivity { Id = "fw1", StartedOn = Start.AddHours(1) },                                                            // no lead group: site-wide
				new FireWatchActivity { Id = "fw2", StartedOn = Start.AddHours(2), LeadGroupId = GroupId },                                     // this station's
				new FireWatchActivity { Id = "fw3", StartedOn = Start.AddHours(3), LeadGroupId = OtherGroup, WatcherUserIds = new List<string> { "CREW-B" } }, // a crew member watched
				new FireWatchActivity { Id = "fw4", StartedOn = Start.AddHours(4), LeadGroupId = OtherGroup, WatcherUserIds = new List<string> { "someone-else" } }
			},
			Impairments = new List<FireImpairmentActivity>
			{
				new FireImpairmentActivity { Id = "imp1", StartedOn = Start.AddHours(-30) }, new FireImpairmentActivity { Id = "imp2", StartedOn = Start.AddHours(5), EndedOn = Start.AddHours(7) }
			}
		};

		[Test]
		public async Task Fire_watches_are_the_groups_or_the_crews_and_impairments_are_site_wide()
		{
			BuildWithFire(Activity());
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);

			Ids(digest, ShiftLogDigestSources.FireWatches).Should().Equal("fw1", "fw2", "fw3");
			Ids(digest, ShiftLogDigestSources.Impairments).Should().Equal("imp1", "imp2");
			digest.Source(ShiftLogDigestSources.FireWatches).Count.Should().Be(3);
			digest.Source(ShiftLogDigestSources.Impairments).References[0].At.Should().Be(Start.AddHours(-30), "an impairment in effect since before the window still counts");
		}

		[Test]
		public async Task Without_Readiness_Pro_fire_protection_the_lines_are_left_out_and_a_failed_read_is_unavailable()
		{
			BuildWithFire(Activity(), gate: false);
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			digest.Sources.Select(s => s.Key).Should().NotContain(new[] { ShiftLogDigestSources.FireWatches, ShiftLogDigestSources.Impairments });
			_fireDigest.Verify(f => f.ActivityAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);

			BuildWithFire(Activity());
			_fireDigest.Setup(f => f.ActivityAsync(Dept, Start, End)).ThrowsAsync(new TimeoutException());
			digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			digest.Source(ShiftLogDigestSources.FireWatches).Unavailable.Should().BeTrue();
			digest.Source(ShiftLogDigestSources.Impairments).Unavailable.Should().BeTrue();
			digest.Source(ShiftLogDigestSources.Calls).Unavailable.Should().BeFalse("the rest still count");
		}

		[Test]
		public async Task Fire_lines_link_to_the_live_items_and_take_labels_read_as_the_viewer()
		{
			BuildWithFire(Activity());
			var viewer = new DepartmentTaskActor { DepartmentId = Dept, UserId = "crew-a" };
			_fireDigest.Setup(f => f.ReferenceLabelsAsync(It.Is<FireProtectionActor>(a => a.UserId == "crew-a" && a.DepartmentId == Dept), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
				.ReturnsAsync(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fw1"] = "Hot work, bay 2", ["imp2"] = "IMP-12 Riser 3" });
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			ShiftLogDigest.Serialize(digest).Should().NotContain("Hot work", "references and times only are stored");

			var view = await _sut.ViewAsync(Dept, "rec-1", digest, false, viewer);
			var watches = view.Sections.Single(s => s.Source == ShiftLogDigestSources.FireWatches);
			watches.Lines.Single(l => l.Id == "fw1").Label.Should().Be("Hot work, bay 2");
			watches.Lines.Single(l => l.Id == "fw2").Label.Should().Be("fw2", "no label the viewer may read: the id");
			watches.Lines.Single(l => l.Id == "fw1").Path.Should().Be("/User/FireProtection/Watch/fw1");
			var impairments = view.Sections.Single(s => s.Source == ShiftLogDigestSources.Impairments);
			impairments.Lines.Single(l => l.Id == "imp2").Label.Should().Be("IMP-12 Riser 3");
			impairments.Lines.Single(l => l.Id == "imp1").Path.Should().Be("/User/FireProtection/Impairment/imp1");

			(await _sut.ViewAsync(Dept, "rec-1", digest, false)).Sections.Single(s => s.Source == ShiftLogDigestSources.FireWatches).Lines.Single(l => l.Id == "fw1").Label
				.Should().Be("fw1", "no viewer, no live label");
		}

		[Test]
		public async Task A_crew_anchored_log_counts_the_crews_and_the_on_duty_crews_tasks()
		{
			_rows.All.Add(new ShiftLogAnchor { Id = "anchor-1", DepartmentId = Dept, Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = GroupId, Crew = "A", IsActive = true });
			_rows.All.Add(new DepartmentTask { Id = "t7", DepartmentId = Dept, AudienceKind = (int)DepartmentTaskAudienceKinds.Crew, AudienceId = "A", State = (int)DepartmentTaskStates.Open, CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t8", DepartmentId = Dept, AudienceKind = (int)DepartmentTaskAudienceKinds.OnDutyCrew, AudienceId = DepartmentTaskAudiences.AnyCrew, State = (int)DepartmentTaskStates.Open, DueOn = Start.AddHours(2), CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t9", DepartmentId = Dept, AudienceKind = (int)DepartmentTaskAudienceKinds.Crew, AudienceId = "B", State = (int)DepartmentTaskStates.Open, CreatedOn = Start });

			Ids(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks), ShiftLogDigestSources.TasksOpen).Should().BeEquivalentTo(new[] { "t3", "t4", "t7", "t8" }, "crew B's task is not crew A's");
			Ids(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity), ShiftLogDigestSources.TasksOverdue).Should().BeEquivalentTo(new[] { "t3", "t8" });

			// The same log under a ShiftGroup anchor: crew audiences are not the group's.
			_rows.All.RemoveAll(r => r is ShiftLogAnchor);
			_rows.All.Add(new ShiftLogAnchor { Id = "anchor-1", DepartmentId = Dept, Kind = (int)ShiftLogAnchorKinds.ShiftGroup, GroupId = GroupId, ShiftId = 3, IsActive = true });
			Ids(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks), ShiftLogDigestSources.TasksOpen).Should().BeEquivalentTo(new[] { "t3", "t4" });
		}
	}
}
