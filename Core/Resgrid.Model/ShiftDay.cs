using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using Resgrid.Model.Helpers;

namespace Resgrid.Model
{
	[Table("ShiftDays")]
	public class ShiftDay : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftDayId { get; set; }

		[Required]
		[ForeignKey("Shift"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int ShiftId { get; set; }

		[JsonIgnore]
		public virtual Shift Shift { get; set; }

		public DateTime Day { get; set; }

		public bool? Processed { get; set; }

		/// <summary>
		/// The day's start instant (UTC) in the department's zone (shifts plan §4.2). Written when the day is added and recomputed for future
		/// days when the shift's times change; a past day keeps its value, so editing a shift never rewrites history. NULL on rows saved before
		/// SM1: <see cref="Resgrid.Model.Roster.ShiftTimes.UtcWindow(ShiftDay, Shift, Department)"/> then computes it from the shift.
		/// </summary>
		public DateTime? StartsOnUtc { get; set; }

		/// <summary>The day's end instant (UTC); see <see cref="StartsOnUtc"/>.</summary>
		public DateTime? EndsOnUtc { get; set; }

		/// <summary>
		/// Department-local wall-clock start of this day's shift (Day plus the shift's StartTime; midnight when the shift has
		/// no start time). Needs <see cref="Shift"/> loaded.
		/// </summary>
		[NotMapped]
		public DateTime Start
		{
			get { return LocalWindow().Start; }
		}

		/// <summary>
		/// Department-local wall-clock end of this day's shift. An end time at or before the start time runs into the next
		/// day (a 19:00 to 07:00 night shift); a shift with no end time runs for its Hours, or a full day.
		/// </summary>
		[NotMapped]
		public DateTime End
		{
			get { return LocalWindow().End; }
		}

		/// <summary>
		/// The local window: the stored instants converted with the department's zone when the day has them and the shift's department is
		/// loaded (a frozen past day keeps the times it ran with), else computed from the shift's current times.
		/// </summary>
		private (DateTime Start, DateTime End) LocalWindow()
		{
			if (StartsOnUtc.HasValue && EndsOnUtc.HasValue && EndsOnUtc.Value > StartsOnUtc.Value && Shift?.Department != null)
				return (DateTime.SpecifyKind(StartsOnUtc.Value, DateTimeKind.Utc).TimeConverter(Shift.Department),
					DateTime.SpecifyKind(EndsOnUtc.Value, DateTimeKind.Utc).TimeConverter(Shift.Department));

			return ShiftTimeWindow.GetWindow(Day, Shift);
		}

		[NotMapped]
		[JsonIgnore]public object IdValue
		{
			get { return ShiftDayId; }
			set { ShiftDayId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftDays";

		[NotMapped]
		public string IdName => "ShiftDayId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Shift" };
	}
}
