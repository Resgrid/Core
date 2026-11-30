using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review, fork D: the failed-item task hand-off reads the schedule's assignment after the commit (a lookup failure never rolls the
	/// submission back, CR29), a replayed submit hands the same failure again so a hand-off lost after the commit is retried (CR30), and a Role
	/// audience accepts exactly the ids its lookup resolves (CR68).
	/// </summary>
	public partial class ChecklistWorkflowTests
	{
		/// <summary>The store with its schedule reads failing once armed (after the first one), so the read inside the submission's own run
		/// assignment check still succeeds and only a later read fails.</summary>
		public class FailingScheduleStore : DispatchProxy
		{
			public IChecklistRepository Inner;
			public bool Armed;
			public int ScheduleReads;

			protected override object Invoke(MethodInfo targetMethod, object[] args)
			{
				if (Armed && targetMethod.Name == nameof(IChecklistRepository.GetAsync) && targetMethod.IsGenericMethod && targetMethod.GetGenericArguments()[0] == typeof(ChecklistSchedule)
					&& ++ScheduleReads > 1)
					return Task.FromException<ChecklistSchedule>(new TimeoutException("schedule read timed out"));
				try { return targetMethod.Invoke(Inner, args); }
				catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
			}
		}

		private (FailingScheduleStore Proxy, Mock<IDepartmentTasksService> Tasks) ScheduledTaskHook()
		{
			var store = DispatchProxy.Create<IChecklistRepository, FailingScheduleStore>();
			var proxy = (FailingScheduleStore)(object)store;
			proxy.Inner = _store;
			var assignments = new Mock<IChecklistAssignmentService>();
			assignments.Setup(a => a.CanPerformAsync(It.IsAny<ChecklistActor>(), It.IsAny<ChecklistSchedule>())).ReturnsAsync(true);
			var tasks = new Mock<IDepartmentTasksService>();
			_service = new ChecklistsService(store, _authorization.Object, _access.Object, _uow.Object, _audits.Object, _outbox.Object, new Lazy<IProtectedReadService>(() => _read.Object),
				new Lazy<IProtectedWriteService>(() => _write.Object), _scanner.Object, assignments: assignments.Object, tasks: new Lazy<IDepartmentTasksService>(() => tasks.Object));
			return (proxy, tasks);
		}

		/// <summary>Makes the run a scheduled one: its occurrence names a schedule assigned to member u-9.</summary>
		private async Task ScheduleAsync(string run)
		{
			var completion = await _store.GetAsync<ChecklistCompletion>(77, run);
			var occurrence = await _store.GetAsync<ChecklistOccurrence>(77, completion.OccurrenceId);
			var schedule = new ChecklistSchedule
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, ParentId = completion.ParentId, CreatedBy = "author", CreatedOn = DateTime.UtcNow, UpdatedOn = DateTime.UtcNow,
				AssignmentType = (int)ChecklistAssignmentType.User, AssignmentId = "u-9", Content = "{}"
			};
			await _store.WriteAsync(schedule, true);
			occurrence.ScheduleId = schedule.Id;
			await _store.WriteAsync(occurrence, false);
		}

		[Test]
		public async Task A_failing_schedule_lookup_after_the_commit_never_rolls_the_submission_back()
		{
			var (proxy, tasks) = ScheduledTaskHook();
			var (run, form) = await StartWithTaskOption();
			await ScheduleAsync(run);
			proxy.Armed = true;

			var revision = await _service.SaveRunAsync(_actor, run, Answers(form, "fail"), true);

			revision.Should().BeGreaterThan(1);
			(await _store.GetAsync<ChecklistCompletion>(77, run)).State.Should().Be((int)ChecklistRunState.Submitted, "the submission committed before the assignee was looked up");
			_uow.Verify(u => u.DiscardChanges(), Times.Never);
			tasks.Verify(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()), Times.Never,
				"a lookup that failed is logged like a failed hand-off; the replay retries it");
		}

		[Test]
		public async Task The_schedules_assignment_still_reaches_the_tasks_service_after_the_commit()
		{
			var (_, tasks) = ScheduledTaskHook();
			DepartmentTaskChecklistFailure handed = null;
			tasks.Setup(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()))
				.Callback((DepartmentTaskChecklistFailure f, CancellationToken _) => handed = f).ReturnsAsync(1);
			var (run, form) = await StartWithTaskOption();
			await ScheduleAsync(run);

			await _service.SaveRunAsync(_actor, run, Answers(form, "fail"), true);

			handed.AssigneeType.Should().Be((int)ChecklistAssignmentType.User);
			handed.AssigneeId.Should().Be("u-9");
		}

		[Test]
		public async Task A_replayed_submit_hands_the_same_failed_items_again_so_a_lost_hand_off_is_retried()
		{
			var tasks = TaskHook();
			var handed = new List<DepartmentTaskChecklistFailure>();
			tasks.Setup(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()))
				.Callback((DepartmentTaskChecklistFailure f, CancellationToken _) => handed.Add(f))
				.Returns(() => handed.Count == 1 ? Task.FromException<int>(new TimeoutException("tasks down")) : Task.FromResult(2));
			var (run, form) = await StartWithTaskOption();
			var input = Answers(form, "fail");

			var revision = await _service.SaveRunAsync(_actor, run, input, true);
			(await _service.SaveRunAsync(_actor, run, input, true)).Should().Be(revision, "the replay changes nothing in the run");

			handed.Should().HaveCount(2);
			handed[1].CompletionId.Should().Be(handed[0].CompletionId);
			handed[1].Items.Select(i => (i.ItemId, i.Note)).Should().Equal(handed[0].Items.Select(i => (i.ItemId, i.Note)), "the same answers, so the same items and notes");
			_events.Count(e => e.Trigger == Resgrid.Model.WorkflowTriggerEventType.ChecklistCompleted).Should().Be(1, "the replay writes nothing");
		}

		[TestCase("١٢")]   // Arabic-Indic digits: char.IsDigit, but not an id the role lookup parses
		[TestCase("99999999999")]    // past int
		[TestCase("0")]
		public async Task A_role_audience_accepts_only_ids_its_lookup_resolves(string roleId)
		{
			TaskHook();
			var form = new ChecklistForm
			{
				Name = "Bad role", Sections = { new ChecklistSection { Name = "S", Items = { new ChecklistItem { Name = "Check", CreateTaskOnFail = true, TaskAudience = ChecklistTaskAudience.Role, TaskAudienceRoleId = roleId } } } }
			};
			Func<Task> save = () => _service.SaveDefinitionAsync(_actor, null, 0, form);
			(await save.Should().ThrowAsync<ChecklistException>()).Which.Message.Should().Be("TaskAudienceRoleRequired");

			form.Sections[0].Items[0].TaskAudienceRoleId = " 12 ";
			(await _service.SaveDefinitionAsync(_actor, null, 0, form)).Should().NotBeNullOrEmpty();
			ChecklistsService.IsTaskRoleId("12").Should().BeTrue();
		}
	}
}
