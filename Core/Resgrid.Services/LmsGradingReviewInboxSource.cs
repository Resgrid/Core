using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Lms;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The LMS layer's part of the "My reviews" Training lane (Workforce Pro SM11): assessment attempts waiting for the member to grade, while the
	/// LMS flag is on and the member holds Grade assessments (133). The review inbox reaches it through <see cref="IReviewInboxLaneSource"/>, so
	/// baseline code never depends on course types (§17.3). Only the attempt's id, the course and lesson titles and who submitted it leave here:
	/// never the answers or questions the queue carries.
	/// </summary>
	public sealed class LmsGradingReviewInboxSource : IReviewInboxLaneSource
	{
		public const string GradingPath = "/User/Courses/Grading";

		private readonly ILmsGateService _gate;
		private readonly ILmsAssessmentService _assessments;

		public LmsGradingReviewInboxSource(ILmsGateService gate, ILmsAssessmentService assessments)
		{
			_gate = gate;
			_assessments = assessments;
		}

		public ReviewInboxLanes Lane => ReviewInboxLanes.TrainingSubmissions;

		public async Task<ReviewInboxLaneContribution> GetAsync(int departmentId, string userId, int take, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return null;
			var actor = await _gate.GetActorAsync(departmentId, userId);
			if (actor == null || !actor.MayGrade || actor.Gate?.FlagOn != true) return null;
			var queue = await _assessments.GetGradingQueueAsync(actor) ?? new List<LmsGradingItem>();
			var waiting = queue.Where(q => q?.Attempt != null).ToList();
			return new ReviewInboxLaneContribution
			{
				Count = waiting.Count, Path = GradingPath,
				Items = waiting.Take(Math.Max(0, take)).Select(q => new ReviewInboxItem
				{
					Id = q.Attempt.LmsAssessmentAttemptId.ToString(CultureInfo.InvariantCulture),
					Label = string.Join(" · ", new[] { q.CourseTitle, q.LessonTitle }.Where(s => !string.IsNullOrWhiteSpace(s))), SubmittedByUserId = q.Attempt.UserId,
					SubmittedOn = q.Attempt.SubmittedOn, Path = GradingPath
				}).ToList()
			};
		}
	}
}
