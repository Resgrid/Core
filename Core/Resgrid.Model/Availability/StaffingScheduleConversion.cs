using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Resgrid.Model.Availability
{
	/// <summary>What converting a member's Staffing Schedules produced.</summary>
	public sealed class StaffingConversionResult
	{
		/// <summary>The availability rows to write (not yet saved), in task order.</summary>
		public List<MemberAvailability> Rows { get; set; } = new List<MemberAvailability>();

		/// <summary>
		/// Tasks to deactivate: converted, or a one-off date already past and beyond the scheduler's same-day catch-up (it would never run
		/// again).
		/// </summary>
		public List<int> ConvertedTaskIds { get; set; } = new List<int>();

		/// <summary>Tasks left as they are: an unreadable time, no days, or data that is not a staffing level.</summary>
		public List<int> SkippedTaskIds { get; set; } = new List<int>();
	}

	/// <summary>
	/// Staffing Schedules (ScheduledTask <see cref="TaskTypes.UserStaffingLevel"/>) as availability rows (shifts plan §4.6: "existing tasks
	/// migrate into availability rows mapped to staffing levels"), pure. A weekly task becomes weekly rows starting at the task's
	/// department-local time on its days, carrying its staffing level, so the availability staffing pass writes the same level at the same
	/// local times the scheduler did. A row lasts until the member's next scheduled change (a level stays in effect until the next one; a
	/// lone task lasts the week), so one task can become a row per distinct length. A one-off dated task becomes a one-off window lasting
	/// until the next change (a day when there is none).
	/// </summary>
	public static class StaffingScheduleConversion
	{
		public const int MinutesPerWeek = 7 * AvailabilityExpander.MinutesPerDay;

		/// <summary>A one-off change with no later change lasts a day.</summary>
		public const int OneOffDefaultMinutes = AvailabilityExpander.MinutesPerDay;

		/// <summary>An active staffing schedule of the member in the department.</summary>
		public static bool IsStaffingSchedule(ScheduledTask task, int departmentId, string userId) =>
			task != null && task.Active && task.TaskType == (int)TaskTypes.UserStaffingLevel && task.DepartmentId == departmentId &&
			string.Equals(task.UserId, userId, StringComparison.OrdinalIgnoreCase);

		/// <summary>The task's staffing level (its Data), or null when it is not a number.</summary>
		public static int? LevelOf(ScheduledTask task) =>
			int.TryParse(task?.Data?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) ? level : (int?)null;

		/// <param name="kindForLevel">The availability kind for a staffing level (Available when null).</param>
		/// <param name="catchUp">
		/// The staffing scheduler's catch-up interval (WorkerConfig.ScheduledTaskCatchUpMinutes). A one-off whose time has passed but that
		/// the scheduler could still run late (the same department-local day, within this interval, not before the task was added) is carried
		/// over as a one-off row starting at its time, so the availability staffing pass catches it up instead (unless its staffing was
		/// written already); none is carried over when zero.
		/// </param>
		public static StaffingConversionResult Convert(IEnumerable<ScheduledTask> tasks, int departmentId, string userId, DateTime nowUtc, Department department,
			Func<int, int> kindForLevel = null, TimeSpan catchUp = default)
		{
			var result = new StaffingConversionResult();
			var weekly = new List<(ScheduledTask Task, int Level, int Minute, List<DayOfWeek> Days)>();
			var oneOff = new List<(ScheduledTask Task, int Level, DateTime LocalStart)>();

			foreach (var task in (tasks ?? Enumerable.Empty<ScheduledTask>()).Where(t => IsStaffingSchedule(t, departmentId, userId)).OrderBy(t => t.ScheduledTaskId))
			{
				var level = LevelOf(task);
				if (!level.HasValue)
				{
					result.SkippedTaskIds.Add(task.ScheduledTaskId);
					continue;
				}

				if (task.ScheduleType == (int)ScheduleTypes.SpecifcDateTime)
				{
					if (!task.SpecifcDate.HasValue)
					{
						result.SkippedTaskIds.Add(task.ScheduledTaskId);
						continue;
					}
					var local = DateTime.SpecifyKind(task.SpecifcDate.Value, DateTimeKind.Unspecified);
					if (AvailabilityExpander.ToUtc(local, department) <= nowUtc && !StillDueForCatchUp(task, local, nowUtc, department, catchUp))
						result.ConvertedTaskIds.Add(task.ScheduledTaskId); // already ran (or never will): nothing to carry over
					else
						oneOff.Add((task, level.Value, local));
					continue;
				}

				var days = task.GetDaysOfWeek();
				if (days.Count == 0 || !ScheduledTask.TryParseTimeOfDay(task.Time, out var timeOfDay))
				{
					result.SkippedTaskIds.Add(task.ScheduledTaskId);
					continue;
				}
				weekly.Add((task, level.Value, (int)Math.Floor(timeOfDay.TotalMinutes), days));
			}

			// Every weekly change point of the member, as minutes from Sunday 00:00.
			var points = weekly.SelectMany(w => w.Days.Select(d => (int)d * AvailabilityExpander.MinutesPerDay + w.Minute)).Distinct().OrderBy(p => p).ToList();

			foreach (var (task, level, minute, days) in weekly)
			{
				foreach (var group in days.GroupBy(d => Clamp(GapAfter(points, (int)d * AvailabilityExpander.MinutesPerDay + minute))).OrderBy(g => g.Min(d => (int)d)))
				{
					result.Rows.Add(new MemberAvailability
					{
						DepartmentId = departmentId,
						UserId = userId,
						Kind = kindForLevel?.Invoke(level) ?? (int)MemberAvailabilityKinds.Available,
						DaysOfWeek = AvailabilityExpander.DaysOf(group),
						StartMinuteOfDay = minute,
						DurationMinutes = group.Key,
						StaffingLevel = level,
						Source = (int)MemberAvailabilitySources.Converted,
						ScheduledTaskId = task.ScheduledTaskId
					});
				}
				result.ConvertedTaskIds.Add(task.ScheduledTaskId);
			}

			foreach (var (task, level, localStart) in oneOff)
			{
				var next = NextChangeAfter(localStart, weekly.Select(w => (w.Minute, w.Days)), oneOff.Select(o => o.LocalStart));
				var minutes = next.HasValue ? Clamp((int)Math.Round((next.Value - localStart).TotalMinutes)) : OneOffDefaultMinutes;
				result.Rows.Add(new MemberAvailability
				{
					DepartmentId = departmentId,
					UserId = userId,
					Kind = kindForLevel?.Invoke(level) ?? (int)MemberAvailabilityKinds.Available,
					DaysOfWeek = 0,
					StartsOnUtc = AvailabilityExpander.ToUtc(localStart, department),
					EndsOnUtc = AvailabilityExpander.ToUtc(localStart.AddMinutes(minutes), department),
					StaffingLevel = level,
					Source = (int)MemberAvailabilitySources.Converted,
					ScheduledTaskId = task.ScheduledTaskId
				});
				result.ConvertedTaskIds.Add(task.ScheduledTaskId);
			}

			return result;
		}

		/// <summary>
		/// A past one-off the staffing scheduler would still run late (ScheduledTask.GetDueOccurrence): its department-local day is today's,
		/// it is at most <paramref name="catchUp"/> old, and it is not before the task was added.
		/// </summary>
		private static bool StillDueForCatchUp(ScheduledTask task, DateTime local, DateTime nowUtc, Department department, TimeSpan catchUp)
		{
			if (catchUp <= TimeSpan.Zero)
				return false;
			var startUtc = AvailabilityExpander.ToUtc(local, department);
			if (nowUtc - startUtc > catchUp || local.Date != AvailabilityExpander.LocalDate(nowUtc, department))
				return false;
			return !task.AddedOn.HasValue || startUtc >= DateTime.SpecifyKind(task.AddedOn.Value, DateTimeKind.Utc);
		}

		/// <summary>Minutes from a weekly point to the next one (cyclic); a lone point lasts the week.</summary>
		private static int GapAfter(List<int> points, int point)
		{
			var next = points.Where(p => p > point).DefaultIfEmpty(points.Count > 0 ? points[0] + MinutesPerWeek : point + MinutesPerWeek).First();
			var gap = next - point;
			return gap <= 0 ? MinutesPerWeek : gap;
		}

		private static DateTime? NextChangeAfter(DateTime localStart, IEnumerable<(int Minute, List<DayOfWeek> Days)> weekly, IEnumerable<DateTime> oneOffs)
		{
			DateTime? next = null;
			foreach (var (minute, days) in weekly)
			{
				for (var date = localStart.Date; date <= localStart.Date.AddDays(7); date = date.AddDays(1))
				{
					if (!days.Contains(date.DayOfWeek))
						continue;
					var at = date.AddMinutes(minute);
					if (at > localStart && (!next.HasValue || at < next.Value))
						next = at;
				}
			}
			foreach (var at in oneOffs.Where(o => o > localStart))
				if (!next.HasValue || at < next.Value)
					next = at;
			return next;
		}

		private static int Clamp(int minutes) =>
			Math.Max(AvailabilityExpander.MinDurationMinutes, Math.Min(MemberAvailability.MaxDurationMinutes, minutes));
	}
}
