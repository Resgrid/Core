using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2, fork A (Kody K4735477789), on the ShiftLogDigestServiceTests harness: the crew's task sources read the completion
	/// window in the store, and a task read larger than the digest's cap makes its source unavailable instead of a short count.
	/// </summary>
	public partial class ShiftLogDigestServiceTests
	{
		private void ForkATasks(int count, string prefix, DepartmentTaskStates state, System.DateTime? completedOn = null, System.DateTime? dueOn = null, int audienceKind = 1,
			string audienceId = "crew-a")
		{
			for (var i = 0; i < count; i++)
				_rows.All.Add(new DepartmentTask
				{
					Id = prefix + i, DepartmentId = Dept, AudienceKind = audienceKind, AudienceId = audienceId, State = (int)state, CompletedOn = completedOn, DueOn = dueOn, CreatedOn = Start
				});
		}

		[Test]
		public async Task ForkA_done_tasks_outside_the_window_never_count_against_the_read_cap()
		{
			// More completions before the window than the cap, stored ahead of one more completion inside it.
			ForkATasks(ShiftLogDigestService.SourceCap + 10, "old-", DepartmentTaskStates.Done, completedOn: Start.AddDays(-2));
			ForkATasks(1, "late-", DepartmentTaskStates.Verified, completedOn: Start.AddHours(6));

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);

			var done = digest.Source(ShiftLogDigestSources.TasksDone);
			done.Unavailable.Should().BeFalse();
			done.References.Select(r => r.Id).Should().BeEquivalentTo(new[] { "t1", "t6", "late-0" });
		}

		[Test]
		public async Task ForkA_more_crew_tasks_than_the_cap_make_their_source_unavailable_not_short()
		{
			ForkATasks(ShiftLogDigestService.SourceCap + 1, "done-", DepartmentTaskStates.Done, completedOn: Start.AddHours(2));
			ForkATasks(ShiftLogDigestService.SourceCap + 1, "due-", DepartmentTaskStates.Open, dueOn: Start.AddHours(1), audienceKind: 3, audienceId: GroupId.ToString());

			var activity = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var open = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks);

			activity.Source(ShiftLogDigestSources.TasksDone).Unavailable.Should().BeTrue();
			activity.Source(ShiftLogDigestSources.TasksOverdue).Unavailable.Should().BeTrue();
			open.Source(ShiftLogDigestSources.TasksOpen).Unavailable.Should().BeTrue();
			activity.Source(ShiftLogDigestSources.Calls).Unavailable.Should().BeFalse("only the truncated sources are");
		}
	}
}
