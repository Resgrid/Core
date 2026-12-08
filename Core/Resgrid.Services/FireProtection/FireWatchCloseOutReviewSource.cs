using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The "My reviews" fire-watch close-out lane (<see cref="ReviewInboxLanes.FireWatchCloseOuts"/>, Workforce Pro SM11 §11.5; 2026-12-07): active
	/// Readiness Pro fire watches whose monitoring period is over, waiting for the member to close them out (Manage fire protection, or a
	/// watcher holding the watch). A module lane: the review inbox builds it from this registered <see cref="IReviewInboxLaneSource"/>, and the
	/// fire-protection gate stays here (Readiness Pro with Readiness.FireWatch on; history reads stay open after a lapse, but closing a watch
	/// needs the add-on, so the lane hides without it). Free of Workforce Pro: no seat is needed to see or act on it. Only the watch's id, title
	/// and times leave here.
	/// </summary>
	public sealed class FireWatchCloseOutReviewSource : IReviewInboxLaneSource
	{
		public const string BoardPath = "/User/FireProtection";

		public static string WatchPath(string watchId) => "/User/FireProtection/Watch/" + Uri.EscapeDataString(watchId ?? string.Empty);

		private readonly IFireProtectionService _fireProtection;

		public FireWatchCloseOutReviewSource(IFireProtectionService fireProtection)
		{
			_fireProtection = fireProtection;
		}

		public ReviewInboxLanes Lane => ReviewInboxLanes.FireWatchCloseOuts;

		public async Task<ReviewInboxLaneContribution> GetAsync(int departmentId, string userId, int take, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return null;
			if (!await _fireProtection.IsAvailableAsync(departmentId)) return null;
			cancellationToken.ThrowIfCancellationRequested();
			var queue = await _fireProtection.CloseOutQueueAsync(new FireProtectionActor { DepartmentId = departmentId, UserId = userId }, Math.Max(0, take));
			if (queue == null || queue.Total == 0) return null;
			return new ReviewInboxLaneContribution
			{
				Count = queue.Total, Path = BoardPath,
				Items = (queue.Items ?? new System.Collections.Generic.List<FireWatchCloseOut>()).Where(w => w != null && !string.IsNullOrWhiteSpace(w.Id)).Select(w => new ReviewInboxItem
				{
					Id = w.Id, Label = string.IsNullOrWhiteSpace(w.Title) ? w.Id : w.Title, SubmittedOn = w.StartedOn, DueOn = w.MonitoringEndOn, Path = WatchPath(w.Id)
				}).ToList()
			};
		}
	}
}
