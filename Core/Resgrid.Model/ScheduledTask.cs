using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text.RegularExpressions;
using Resgrid.Model.Identity;
using System.Linq;
using ProtoBuf;
using Resgrid.Framework;
using Resgrid.Model.Helpers;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("ScheduledTasks")]
	public class ScheduledTask : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int ScheduledTaskId { get; set; }

		[Required]
		[ProtoMember(2)]
		public string UserId { get; set; }

		[ProtoMember(3)]
		public int ScheduleType { get; set; }

		[ProtoMember(4)]
		public DateTime? SpecifcDate { get; set; }

		[ProtoMember(5)]
		public bool Sunday { get; set; }

		[ProtoMember(6)]
		public bool Monday { get; set; }

		[ProtoMember(7)]
		public bool Tuesday { get; set; }

		[ProtoMember(8)]
		public bool Wednesday { get; set; }

		[ProtoMember(9)]
		public bool Thursday { get; set; }

		[ProtoMember(10)]
		public bool Friday { get; set; }

		[ProtoMember(11)]
		public bool Saturday { get; set; }

		[MaxLength(50)]
		[ProtoMember(12)]
		public string Time { get; set; }

		[ProtoMember(13)]
		public bool Active { get; set; }

		[ProtoMember(14)]
		public int TaskType { get; set; }

		[MaxLength(3000)]
		[ProtoMember(15)]
		public string Data { get; set; }

		[ProtoMember(16)]
		public DateTime? AddedOn { get; set; }

		[ForeignKey("UserId")]
		public virtual IdentityUser User { get; set; }

		[ProtoMember(17)]
		public string Note { get; set; }

		[ProtoMember(18)]
		public int DepartmentId { get; set; }

		//[ForeignKey("DepartmentId")]
		//public virtual Department Department { get; set; }

		[NotMapped]
		[ProtoMember(19)]
		public string DepartmentTimeZone { get; set; }

		[NotMapped]
		[ProtoMember(20)]
		public string UserEmailAddress { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ScheduledTaskId; }
			set { ScheduledTaskId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ScheduledTasks";

		[NotMapped]
		public string IdName => "ScheduledTaskId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "User", "DepartmentTimeZone", "UserEmailAddress" };

		public List<DayOfWeek> GetDaysOfWeek()
		{
			var days = new List<DayOfWeek>();

			if (Sunday)
				days.Add(DayOfWeek.Sunday);

			if (Monday)
				days.Add(DayOfWeek.Monday);

			if (Tuesday)
				days.Add(DayOfWeek.Tuesday);

			if (Wednesday)
				days.Add(DayOfWeek.Wednesday);

			if (Thursday)
				days.Add(DayOfWeek.Thursday);

			if (Friday)
				days.Add(DayOfWeek.Friday);

			if (Saturday)
				days.Add(DayOfWeek.Saturday);

			return days;
		}

		/// <summary>
		/// The scheduled occurrence nearest <paramref name="currentLocalTime"/> (department-local wall clock): for a weekly task, its time
		/// on the current local day; in the last hour of the day a first-hour time (00:xx) means the coming midnight instead. Either way the
		/// weekday is the weekday of the day the occurrence falls on. A specific-date task returns its date. Null when the task does not run
		/// that day or its time cannot be read (see <see cref="TryParseTimeOfDay"/>).
		/// </summary>
		public DateTime? WhenShouldJobBeRun(DateTime currentLocalTime)
		{
			if (ScheduleType == (int)ScheduleTypes.SpecifcDateTime)
				return SpecifcDate;

			if (!TryGetTimeOfDay(out var timeOfDay))
				return null;

			var day = currentLocalTime.Date;

			// From 11 PM a 12:xx AM time is the coming midnight (so a reset at 00:00 is not a day away), on that day's weekday.
			if (currentLocalTime.Hour == 23 && timeOfDay.Hours == 0)
				day = day.AddDays(1);

			if (!RunsOn(day.DayOfWeek))
				return null;

			return day.Add(timeOfDay);
		}

		/// <summary>
		/// The occurrence a scheduler tick at <paramref name="currentLocalTime"/> (department-local wall clock) should run, or null when
		/// nothing is due. Due means the task's time on the current local day is no more than <paramref name="lookAhead"/> ahead (the tick
		/// before picks it up) or no more than <paramref name="catchUp"/> behind, so a missed tick, a department-lock deferral or a failed
		/// attempt runs late instead of never. Only the current local day counts, early or late: every run of an occurrence lands on the
		/// local day its run log is keyed on, so with the log check the task runs at most once per local day. An occurrence from before the
		/// task was added (<paramref name="addedOnLocal"/>) is never caught up, so saving a schedule does not fire the time just passed.
		/// </summary>
		public DateTime? GetDueOccurrence(DateTime currentLocalTime, TimeSpan lookAhead, TimeSpan catchUp, DateTime? addedOnLocal = null)
		{
			DateTime occurrence;

			if (ScheduleType == (int)ScheduleTypes.SpecifcDateTime)
			{
				if (!SpecifcDate.HasValue)
					return null;

				occurrence = SpecifcDate.Value;
			}
			else
			{
				if (!TryGetTimeOfDay(out var timeOfDay) || !RunsOn(currentLocalTime.DayOfWeek))
					return null;

				occurrence = currentLocalTime.Date.Add(timeOfDay);
			}

			if (occurrence.Date != currentLocalTime.Date)
				return null;

			if (occurrence > currentLocalTime)
				return occurrence - currentLocalTime <= lookAhead ? occurrence : (DateTime?)null;

			if (currentLocalTime - occurrence > (catchUp < TimeSpan.Zero ? TimeSpan.Zero : catchUp))
				return null;

			if (addedOnLocal.HasValue && occurrence < addedOnLocal.Value)
				return null;

			return occurrence;
		}

		/// <summary>
		/// <see cref="GetDueOccurrence(DateTime, TimeSpan, TimeSpan, DateTime?)"/> for a UTC tick, read in the department's zone (Pacific
		/// when it has none; unchanged when the department is null, as the scheduler always has).
		/// </summary>
		public DateTime? GetDueOccurrence(Department department, DateTime utcNow, TimeSpan lookAhead, TimeSpan catchUp)
		{
			var localNow = utcNow.TimeConverter(department);
			DateTime? addedOnLocal = AddedOn.HasValue ? AddedOn.Value.TimeConverter(department) : (DateTime?)null;

			return GetDueOccurrence(localNow, lookAhead, catchUp, addedOnLocal);
		}

		private bool RunsOn(DayOfWeek day)
		{
			return GetDaysOfWeek().Contains(day);
		}

		// Unreadable times are reported once per task and value, not on every scheduler tick (bounded so it cannot grow without limit).
		private static readonly ConcurrentDictionary<string, byte> _reportedUnreadableTimes = new ConcurrentDictionary<string, byte>();
		private const int MaxReportedUnreadableTimes = 1000;

		private bool TryGetTimeOfDay(out TimeSpan timeOfDay)
		{
			if (TryParseTimeOfDay(Time, out timeOfDay))
				return true;

			var key = $"{ScheduledTaskId}|{Time}";
			if (_reportedUnreadableTimes.Count < MaxReportedUnreadableTimes && _reportedUnreadableTimes.TryAdd(key, 0))
			{
				var shown = Time == null ? "(none)" : $"'{(Time.Length > 50 ? Time.Substring(0, 50) : Time)}'";
				Logging.LogWarning($"Scheduled task {ScheduledTaskId} (department {DepartmentId}, type {TaskType}) has a time that cannot be read: {shown}. It will not run until the time is saved again.");
			}

			return false;
		}

		private static readonly Regex MeridiemSuffix = new Regex(@"^(?<time>.*?)\s*(?<meridiem>[ap])\s*\.?\s*m\s*\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		// [0-9], not \d: .NET's \d also matches other scripts' digits ("١:00"), which Int32.Parse then refuses with a
		// FormatException, so a stored time in them would throw on every page that shows it instead of reading as unreadable.
		private static readonly Regex HourAndMinute = new Regex(@"^(?<hour>[0-9]{1,2})\s*[:.h]\s*(?<minute>[0-9]{2})(?:\s*:\s*(?<second>[0-9]{2}))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		private static readonly Regex HourOnly = new Regex(@"^(?<hour>[0-9]{1,2})$", RegexOptions.CultureInvariant);
		private static readonly Regex CompactHourMinute = new Regex(@"^(?<hour>[0-9]{1,2})(?<minute>[0-9]{2})$", RegexOptions.CultureInvariant);

		/// <summary>
		/// Reads a stored schedule time as a time of day. 24-hour ("14:00", "9:30", "00:15", "1430", "17") and 12-hour ("7:30 PM", "07:30pm",
		/// "5 PM", "5 p.m.", "12:00 AM") forms are accepted in any case, with or without a space before AM/PM, and with optional seconds
		/// (ignored). 12 AM is 00 and 12 PM is 12; a 24-hour hour with PM ("14:00 PM") keeps its hour. Anything else, including an hour or
		/// minute out of range or AM on a 13–23 hour, is rejected (false) rather than guessed.
		/// </summary>
		public static bool TryParseTimeOfDay(string value, out TimeSpan timeOfDay)
		{
			timeOfDay = TimeSpan.Zero;

			if (String.IsNullOrWhiteSpace(value))
				return false;

			var text = value.Trim();
			char? meridiem = null;

			var meridiemMatch = MeridiemSuffix.Match(text);
			if (meridiemMatch.Success)
			{
				meridiem = Char.ToLowerInvariant(meridiemMatch.Groups["meridiem"].Value[0]);
				text = meridiemMatch.Groups["time"].Value.Trim();
			}

			Match match;
			if ((match = HourAndMinute.Match(text)).Success || (match = HourOnly.Match(text)).Success || (match = CompactHourMinute.Match(text)).Success)
			{
				var hour = Int32.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
				var minute = match.Groups["minute"].Success ? Int32.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
				var second = match.Groups["second"].Success ? Int32.Parse(match.Groups["second"].Value, CultureInfo.InvariantCulture) : 0;

				if (minute > 59 || second > 59)
					return false;

				if (meridiem == 'a')
				{
					if (hour > 12)
						return false;

					if (hour == 12)
						hour = 0;
				}
				else if (meridiem == 'p')
				{
					if (hour == 0 || hour > 23)
						return false;

					if (hour < 12)
						hour += 12;
				}
				else if (hour > 23)
				{
					return false;
				}

				timeOfDay = new TimeSpan(hour, minute, 0);
				return true;
			}

			return false;
		}

		/// <summary>
		/// A weekly task's time as the 24-hour "HH:mm" the time pickers use (<c>H:i</c>), so a 12-hour value saved by the old picker
		/// ("7:30 PM", "12:00 AM") shows, and saves back, as the same time. A value <see cref="TryParseTimeOfDay"/> can't read comes back
		/// unchanged (null stays null).
		/// </summary>
		public static string NormalizeTime(string time)
		{
			return TryParseTimeOfDay(time, out var timeOfDay) ? timeOfDay.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : time;
		}
	}
}
