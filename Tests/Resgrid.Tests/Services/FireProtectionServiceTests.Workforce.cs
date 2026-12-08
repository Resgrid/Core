using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// What Workforce Pro reads from fire protection (2026-12-07): the SM12 digest's activity (watches that ran and impairments in effect during a
	/// window, with the watchers accepted in it), the SM11 close-out queue (watches whose monitoring is over: every one for a manager, the held
	/// ones for a watcher), and live reference labels behind the read gate.
	/// </summary>
	public partial class FireProtectionServiceTests
	{
		private DateTime At(int hours) => _now.UtcDateTime.AddHours(hours);

		private FireWatch AddWatch(string id, int startedHours, FireWatchState state = FireWatchState.Active, int? closedHours = null, int? monitoringEndHours = null,
			int? leadGroup = null, string title = null, int department = Department)
		{
			var watch = new FireWatch
			{
				Id = id, DepartmentId = department, CreatedOn = At(startedHours), Title = title ?? id, State = (int)state, StartedOn = At(startedHours),
				ClosedOn = closedHours.HasValue ? At(closedHours.Value) : null, UpdatedOn = At(closedHours ?? startedHours),
				MonitoringEndOn = monitoringEndHours.HasValue ? At(monitoringEndHours.Value) : null, LeadGroupId = leadGroup, Revision = 3
			};
			_rows.Rows.Add(watch);
			return watch;
		}

		private void AddWatcher(string watchId, string user, int? acceptedHours, int? endedHours = null) => _rows.Rows.Add(new FireWatchWatcher
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = At(-48), FireWatchId = watchId, UserId = user,
			AcceptedOn = acceptedHours.HasValue ? At(acceptedHours.Value) : null, EndedOn = endedHours.HasValue ? At(endedHours.Value) : null
		});

		private void AddImpairment(string id, int? startedHours, int? restoredHours = null, int? cancelledHours = null, string tag = null, string title = null) => _rows.Rows.Add(new FireImpairment
		{
			Id = id, DepartmentId = Department, CreatedOn = At(-72), TagNumber = tag, Title = title, StartedOn = startedHours.HasValue ? At(startedHours.Value) : null,
			RestoredOn = restoredHours.HasValue ? At(restoredHours.Value) : null, CancelledOn = cancelledHours.HasValue ? At(cancelledHours.Value) : null
		});

		[Test]
		public async Task Activity_is_every_watch_and_impairment_that_ran_in_the_window_with_the_watchers_accepted_in_it()
		{
			AddWatch("w-active", -30, leadGroup: 4);                                          // started before the window, still running
			AddWatch("w-closed-in", -2, FireWatchState.Closed, closedHours: 3);              // ended inside the window
			AddWatch("w-closed-before", -30, FireWatchState.Closed, closedHours: -1);        // ended before the window
			AddWatch("w-later", 30);                                                          // starts after the window
			AddWatch("w-other", -2, department: 99);
			AddWatcher("w-active", "early", -29, -20);                                        // held only before the window
			AddWatcher("w-active", "on-now", 2);
			AddWatcher("w-active", "pending", null);                                          // never accepted
			AddWatcher("w-closed-in", "WELDER", -2, 3);
			AddImpairment("i-open", -50);
			AddImpairment("i-restored-before", -50, restoredHours: -1);
			AddImpairment("i-cancelled-in", -5, cancelledHours: 5);
			AddImpairment("i-planned", null);
			AddImpairment("i-later", 30);

			var activity = await Service().ActivityAsync(Department, At(0), At(24));

			activity.Watches.Select(w => w.Id).Should().Equal("w-active", "w-closed-in");
			var active = activity.Watches[0];
			active.EndedOn.Should().BeNull();
			active.LeadGroupId.Should().Be(4);
			active.WatcherUserIds.Should().Equal("on-now");
			activity.Watches[1].EndedOn.Should().Be(At(3));
			activity.Watches[1].WatcherUserIds.Should().Equal("WELDER");
			activity.Impairments.Select(i => i.Id).Should().Equal("i-open", "i-cancelled-in");
			activity.Impairments[1].EndedOn.Should().Be(At(5));

			(await Service().ActivityAsync(Department, At(24), At(0))).Watches.Should().BeEmpty("an inverted window is empty");
			(await Service().ActivityAsync(0, At(0), At(24))).Impairments.Should().BeEmpty();
		}

		[Test]
		public async Task The_close_out_queue_is_every_watch_past_monitoring_for_a_manager_and_the_held_ones_for_a_watcher()
		{
			AddWatch("w-due-late", -10, monitoringEndHours: -1, title: "Weld bay");
			AddWatch("w-due-early", -12, monitoringEndHours: -3);
			AddWatch("w-monitoring", -1, monitoringEndHours: 2);                // still monitoring
			AddWatch("w-open-ended", -5);                                       // no monitoring end: closed when the system is back, not from here
			AddWatch("w-closed", -12, FireWatchState.Closed, closedHours: -2, monitoringEndHours: -4);
			AddWatcher("w-due-late", Watcher, -10);
			AddWatcher("w-due-early", Watcher, -12, -6);                         // handed over: no longer held

			var admin = await Service().CloseOutQueueAsync(As(Admin), 10);
			admin.Total.Should().Be(2);
			admin.Items.Select(i => i.Id).Should().Equal("w-due-early", "w-due-late");
			admin.Items[1].Should().Match<FireWatchCloseOut>(i => i.Title == "Weld bay" && i.MonitoringEndOn == At(-1) && i.Revision == 3);
			(await Service().CloseOutQueueAsync(As(Admin), 1)).Should().Match<FireWatchCloseOutQueue>(q => q.Total == 2 && q.Items.Count == 1);

			var watcher = await Service().CloseOutQueueAsync(As(Watcher), 10);
			watcher.Items.Select(i => i.Id).Should().Equal("w-due-late");
			watcher.Total.Should().Be(1);
			(await Service().CloseOutQueueAsync(As(Member), 10)).Total.Should().Be(0);
		}

		[Test]
		public async Task The_close_out_queue_and_labels_stay_behind_the_read_gate()
		{
			AddWatch("w-due", -10, monitoringEndHours: -1, title: "Weld bay");
			AddImpairment("i-1", -5, tag: "IMP-7", title: "Riser 3");
			AddImpairment("i-2", -5);
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await Service().CloseOutQueueAsync(As(Admin), 10)).Total.Should().Be(0);
			(await Service().ReferenceLabelsAsync(As(Admin), new[] { "w-due" }, new[] { "i-1" })).Should().BeEmpty();

			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			var labels = await Service().ReferenceLabelsAsync(As(Member), new[] { "w-due", "w-missing", null }, new[] { "i-1", "i-2" });
			labels.Should().BeEquivalentTo(new Dictionary<string, string> { ["w-due"] = "Weld bay", ["i-1"] = "IMP-7 Riser 3" }, "an impairment with no tag or title has no label");
			(await Service().ReferenceLabelsAsync(new FireProtectionActor { DepartmentId = Department, UserId = "removed-user" }, new[] { "w-due" }, null)).Should().BeEmpty("not a member");
		}
	}
}
