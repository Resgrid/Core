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
	/// The LMS layer's part of a Workforce Pro shift log's activity digest (SM12): the class sessions overlapping the log's window, not deleted or
	/// cancelled, that a crew member is enrolled in. Only the session id and its start leave here (references and counts, §11.2 item 3).
	/// </summary>
	public sealed class LmsShiftLogTrainingSource : IShiftLogTrainingSource
	{
		private readonly ILmsClassService _classes;

		public LmsShiftLogTrainingSource(ILmsClassService classes)
		{
			_classes = classes;
		}

		public async Task<List<ShiftLogDigestReference>> SessionsForCrewAsync(int departmentId, DateTime startUtc, DateTime endUtc, IReadOnlyCollection<string> crewUserIds, int take,
			CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var crew = new HashSet<string>((crewUserIds ?? Array.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			if (departmentId <= 0 || crew.Count == 0 || endUtc <= startUtc) return new List<ShiftLogDigestReference>();
			// Every overlapping session is matched against the crew's enrollments first (the enrollment read chunks its ids), and the limit
			// applies to the matches: a limit on the department's sessions could stop before the one a crew member attended.
			var sessions = ((await _classes.GetSessionsAsync(departmentId, startUtc, endUtc)) ?? new List<LmsClassSession>())
				.Where(s => s != null && s.DepartmentId == departmentId && !s.IsDeleted && s.Status != (int)LmsClassSessionStatuses.Cancelled && s.StartsOn < endUtc && s.EndsOn > startUtc)
				.OrderBy(s => s.StartsOn).ThenBy(s => s.LmsClassSessionId).ToList();
			if (sessions.Count == 0 || take <= 0) return new List<ShiftLogDigestReference>();
			cancellationToken.ThrowIfCancellationRequested();
			var enrolled = ((await _classes.GetEnrollmentsAsync(departmentId, sessions.Select(s => s.LmsClassSessionId).ToList())) ?? new List<LmsClassEnrollment>())
				.Where(e => e != null && crew.Contains(e.UserId ?? string.Empty)).Select(e => e.LmsClassSessionId).ToHashSet();
			return sessions.Where(s => enrolled.Contains(s.LmsClassSessionId)).Take(take)
				.Select(s => new ShiftLogDigestReference { Id = s.LmsClassSessionId.ToString(CultureInfo.InvariantCulture), At = s.StartsOn }).ToList();
		}
	}
}
