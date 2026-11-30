using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM10b: the Checklists service hands the run's failed items that ask for a task to the Tasks service after its commit (the note from
	/// the answers in memory), on each submit and identical replay (the Tasks service creates each item's task once), and a failing Tasks service
	/// never affects the submission.
	/// </summary>
	public partial class ChecklistWorkflowTests
	{
		private Mock<IDepartmentTasksService> TaskHook()
		{
			var tasks = new Mock<IDepartmentTasksService>();
			_service = new ChecklistsService(_store, _authorization.Object, _access.Object, _uow.Object, _audits.Object, _outbox.Object, new Lazy<IProtectedReadService>(() => _read.Object),
				new Lazy<IProtectedWriteService>(() => _write.Object), _scanner.Object, tasks: new Lazy<IDepartmentTasksService>(() => tasks.Object));
			return tasks;
		}

		private async Task<(string Run, ChecklistForm Form)> StartWithTaskOption()
		{
			var form = new ChecklistForm
			{
				Name = "Engine 1 daily check",
				Sections = { new ChecklistSection { Name = "Pump", Items =
				{
					new ChecklistItem { Name = "Pump pressure", CreateTaskOnFail = true, TaskCategoryId = "cat-1", TaskAudience = ChecklistTaskAudience.Role, TaskAudienceRoleId = "7" },
					new ChecklistItem { Name = "Fuel adequate" },
					new ChecklistItem { Name = "Lights", CreateTaskOnFail = true }
				} } }
			};
			var definition = await _service.SaveDefinitionAsync(_actor, null, 0, form);
			await _service.PublishAsync(_actor, definition, 1);
			var run = await _service.StartAsync(_actor, definition, "77", Guid.NewGuid().ToString());
			return (run, form);
		}

		[Test]
		public async Task Failed_items_with_the_option_are_handed_over_after_commit_once_with_their_notes()
		{
			var tasks = TaskHook();
			DepartmentTaskChecklistFailure handed = null;
			var committedFirst = false;
			tasks.Setup(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()))
				.Callback((DepartmentTaskChecklistFailure f, CancellationToken _) => { handed = f; committedFirst = _uow.Invocations.Any(i => i.Method.Name == nameof(Resgrid.Model.Repositories.Queries.IUnitOfWork.CommitChanges)); })
				.ReturnsAsync(1);
			var (run, form) = await StartWithTaskOption();
			var input = Answers(form, "fail");
			input.Answers.Single(a => a.ItemId == form.Sections[0].Items[2].Id).Status = ChecklistAnswerStatus.Answered;
			input.Answers.Single(a => a.ItemId == form.Sections[0].Items[2].Id).Value = "pass";

			await _service.SaveRunAsync(_actor, run, input, false);
			tasks.Verify(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()), Times.Never, "a progress save opens nothing");

			input.Revision = 2;
			await _service.SaveRunAsync(_actor, run, input, true);
			await _service.SaveRunAsync(_actor, run, input, true);

			tasks.Verify(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()), Times.Exactly(2),
				"an identical replay of the submit hands the same failure again (PR #596 CR30): the Tasks service is idempotent per item, so a lost hand-off is retried");
			committedFirst.Should().BeTrue();
			handed.DepartmentId.Should().Be(77);
			handed.CompletionId.Should().Be(Guid.Parse(run).ToString("D"));
			handed.SubmitterUserId.Should().Be("author");
			handed.ChecklistName.Should().Be("Engine 1 daily check");
			var item = handed.Items.Single();
			item.ItemId.Should().Be(Guid.Parse(form.Sections[0].Items[0].Id).ToString("D"), "only the failed item with the option; the passing one and the one without the option are left out");
			item.ItemName.Should().Be("Pump pressure");
			item.CategoryId.Should().Be("cat-1");
			item.Audience.Should().Be((int)ChecklistTaskAudience.Role);
			item.RoleId.Should().Be("7");
			item.Note.Should().Be("Removed from service; supervisor notified", "the note comes from the answers held at submit");
		}

		[Test]
		public async Task A_failing_tasks_service_never_affects_the_submission()
		{
			var tasks = TaskHook();
			tasks.Setup(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("tasks down"));
			var (run, form) = await StartWithTaskOption();

			var revision = await _service.SaveRunAsync(_actor, run, Answers(form, "fail"), true);

			revision.Should().BeGreaterThan(1);
			(await _service.GetRunAsync(_actor, run)).Completion.State.Should().Be((int)ChecklistRunState.Submitted);
			_uow.Verify(u => u.DiscardChanges(), Times.Never);
		}

		[Test]
		public async Task A_role_audience_needs_its_role_and_a_run_without_failures_hands_nothing()
		{
			var tasks = TaskHook();
			var invalid = new ChecklistForm { Name = "Bad", Sections = { new ChecklistSection { Name = "S", Items = { new ChecklistItem { Name = "Check", CreateTaskOnFail = true, TaskAudience = ChecklistTaskAudience.Role } } } } };
			Func<Task> save = () => _service.SaveDefinitionAsync(_actor, null, 0, invalid);
			(await save.Should().ThrowAsync<ChecklistException>()).Which.Message.Should().Be("TaskAudienceRoleRequired");

			var (run, form) = await StartWithTaskOption();
			await _service.SaveRunAsync(_actor, run, Answers(form), true);
			tasks.Verify(t => t.CreateFromChecklistFailureAsync(It.IsAny<DepartmentTaskChecklistFailure>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
