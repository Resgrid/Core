using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// The "My reviews" timecard lane (<see cref="ReviewInboxLanes.TimecardApprovals"/>, Workforce Pro SM11 lane 10; SM7 gap pass 2026-12-07):
	/// submitted timecards the member can approve directly. A module lane: the review inbox builds it from this registered
	/// <see cref="IReviewInboxLaneSource"/>, and the pay module's gate stays in <see cref="IWorkforcePayService.GetTimecardApprovalQueueAsync"/>
	/// (Workforce.Timecards on, the add-on licensed, a seat, Approve timecards for the member, separation of duties, no active approval chain).
	/// Only the card's id, its period and who submitted it leave here: never hours or money.
	/// </summary>
	public sealed class TimecardReviewInboxSource : IReviewInboxLaneSource
	{
		public const string BoardPath = "/User/TimePay/Board";

		public static string TimecardPath(string timecardId) => "/User/TimePay/Timecard/" + Uri.EscapeDataString(timecardId ?? string.Empty);

		private readonly IWorkforcePayService _pay;

		public TimecardReviewInboxSource(IWorkforcePayService pay)
		{
			_pay = pay;
		}

		public ReviewInboxLanes Lane => ReviewInboxLanes.TimecardApprovals;

		public async Task<ReviewInboxLaneContribution> GetAsync(int departmentId, string userId, int take, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return null;
			var queue = await _pay.GetTimecardApprovalQueueAsync(new WorkforcePayActor { DepartmentId = departmentId, UserId = userId }, Math.Max(0, take));
			if (queue == null || queue.Total == 0) return null;
			return new ReviewInboxLaneContribution
			{
				Count = queue.Total, Path = BoardPath,
				Items = (queue.Items ?? new List<WorkforceTimecardApprovalQueueItem>()).Where(c => c != null && !string.IsNullOrWhiteSpace(c.TimecardId)).Select(c => new ReviewInboxItem
				{
					Id = c.TimecardId, Label = PeriodLabel(c.PeriodStart, c.PeriodEnd), SubmittedByUserId = c.UserId, SubmittedOn = c.SubmittedOn,
					Path = TimecardPath(c.TimecardId)
				}).ToList()
			};
		}

		/// <summary>The pay period as the department reads it (both dates inclusive).</summary>
		public static string PeriodLabel(DateTime start, DateTime end) =>
			start.Date == end.Date
				? start.ToString("d", CultureInfo.CurrentCulture)
				: start.ToString("d", CultureInfo.CurrentCulture) + " – " + end.ToString("d", CultureInfo.CurrentCulture);
	}
}
