using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM11: the Checklists service asks the review service about a run only after the run's transaction committed it as Submitted
	/// (directly, or once its witness attested), and a failing review service never affects the submission.
	/// </summary>
	public partial class ChecklistWorkflowTests
	{
		private Mock<IChecklistReviewService> ReviewHook()
		{
			var reviews = new Mock<IChecklistReviewService>();
			_service = new ChecklistsService(_store, _authorization.Object, _access.Object, _uow.Object, _audits.Object, _outbox.Object, new Lazy<IProtectedReadService>(() => _read.Object),
				new Lazy<IProtectedWriteService>(() => _write.Object), _scanner.Object, reviews: new Lazy<IChecklistReviewService>(() => reviews.Object));
			return reviews;
		}

		[Test]
		public async Task A_submitted_run_is_handed_to_the_review_service_after_commit_and_progress_saves_are_not()
		{
			var reviews = ReviewHook();
			var committedFirst = false;
			reviews.Setup(r => r.OnRunSubmittedAsync(77, It.IsAny<string>(), "author", null, It.IsAny<CancellationToken>()))
				.Callback(() => committedFirst = _uow.Invocations.Any(i => i.Method.Name == nameof(Resgrid.Model.Repositories.Queries.IUnitOfWork.CommitChanges)))
				.Returns(Task.CompletedTask);
			var run = await Start();

			await _service.SaveRunAsync(_actor, run.Run, Answers(run.Form), false);
			reviews.Verify(r => r.OnRunSubmittedAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

			var input = Answers(run.Form); input.Revision = 2;
			await _service.SaveRunAsync(_actor, run.Run, input, true);
			await _service.SaveRunAsync(_actor, run.Run, input, true);

			reviews.Verify(r => r.OnRunSubmittedAsync(77, run.Run, "author", null, It.IsAny<CancellationToken>()), Times.Once, "an identical replay of the submit opens nothing again");
			committedFirst.Should().BeTrue("the review service reads the committed run");
		}

		[Test]
		public async Task A_failing_review_service_never_affects_the_submission()
		{
			var reviews = ReviewHook();
			reviews.Setup(r => r.OnRunSubmittedAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("review tables missing"));
			var run = await Start();

			var revision = await _service.SaveRunAsync(_actor, run.Run, Answers(run.Form, "fail"), true);

			revision.Should().BeGreaterThan(1);
			var stored = await _service.GetRunAsync(_actor, run.Run);
			stored.Completion.State.Should().Be((int)ChecklistRunState.Submitted);
			stored.Completion.SubmissionHash.Should().NotBeNullOrEmpty();
			_uow.Verify(u => u.DiscardChanges(), Times.Never);
		}

		[Test]
		public async Task A_run_awaiting_its_witness_is_reviewed_once_it_is_witnessed()
		{
			var reviews = ReviewHook();
			var run = await Start(witness: true);
			await _service.SaveRunAsync(_actor, run.Run, Answers(run.Form), true);
			reviews.Verify(r => r.OnRunSubmittedAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
				"a run awaiting its witness is not submitted yet");

			var current = await _service.GetRunAsync(_actor, run.Run);
			var witness = new ChecklistActor { DepartmentId = 77, UserId = "witness" };
			_authorization.Setup(a => a.CanReadAsync(witness, It.IsAny<ChecklistCompletion>())).ReturnsAsync(true);
			reviews.Setup(r => r.OnRunSubmittedAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("boom"));
			await _service.WitnessAsync(witness, run.Run, current.Completion.SubmissionHash, "I independently verified the count.");
			await _service.WitnessAsync(witness, run.Run, current.Completion.SubmissionHash, "I independently verified the count.");

			reviews.Verify(r => r.OnRunSubmittedAsync(77, run.Run, It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Once, "the replayed attestation opens nothing again");
			(await _service.GetRunAsync(_actor, run.Run)).Completion.State.Should().Be((int)ChecklistRunState.Submitted);
		}
	}
}
