using System;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Resgrid.Model.Events
{
	/// <summary>
	/// A shift roster changed (EventingTypes 22, hub event <c>shiftRosterUpdated</c>; shifts plan SM1): web shift pages, the board and Omni
	/// refetch what they show. A refetch hint only, never the record and never a notification: ids, the local day and a change code, no
	/// names, notes or reasons. Sent with <c>IEventAggregator.SendMessageAsync</c> after the write and the roster invalidation, by every
	/// service that changes a roster: one per changed day, or one for the whole shift (<see cref="ShiftDayId"/> null).
	/// </summary>
	public class ShiftRosterUpdatedEvent
	{
		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		/// <summary>The changed day; null when the change is shift-wide (definition, times, standing roster, days, groups, delete).</summary>
		public int? ShiftDayId { get; set; }

		/// <summary>The changed day's department-local date; null for a shift-wide change.</summary>
		public DateTime? Day { get; set; }

		/// <summary>One of <see cref="ShiftRosterChanges"/>.</summary>
		public string Change { get; set; }

		/// <summary>The hub event's item id: the shift day id, or empty for a shift-wide change.</summary>
		public string ItemId => ShiftDayId.HasValue && ShiftDayId.Value > 0 ? ShiftDayId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;

		/// <summary>The hub event's payload: camel-cased JSON { shiftId, shiftDayId (0 = shift-wide), day ("yyyy-MM-dd" or null), change }.</summary>
		public string ToPayload() => JsonConvert.SerializeObject(new
		{
			ShiftId,
			ShiftDayId = ShiftDayId.HasValue && ShiftDayId.Value > 0 ? ShiftDayId.Value : 0,
			Day = ShiftDayId.HasValue && ShiftDayId.Value > 0 && Day.HasValue ? Day.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
			Change = string.IsNullOrWhiteSpace(Change) ? ShiftRosterChanges.Updated : Change
		}, PayloadSettings);

		private static readonly JsonSerializerSettings PayloadSettings = new JsonSerializerSettings
		{
			ContractResolver = new CamelCasePropertyNamesContractResolver(),
			NullValueHandling = NullValueHandling.Include
		};

		/// <summary>A day change.</summary>
		public static ShiftRosterUpdatedEvent ForDay(int departmentId, int shiftId, int shiftDayId, DateTime day, string change) => new ShiftRosterUpdatedEvent
		{
			DepartmentId = departmentId, ShiftId = shiftId, ShiftDayId = shiftDayId > 0 ? shiftDayId : (int?)null, Day = day.Date, Change = change
		};

		/// <summary>A change to the whole shift.</summary>
		public static ShiftRosterUpdatedEvent ForShift(int departmentId, int shiftId, string change) => new ShiftRosterUpdatedEvent
		{
			DepartmentId = departmentId, ShiftId = shiftId, Change = change
		};
	}

	/// <summary>The change codes of <see cref="ShiftRosterUpdatedEvent"/> (the hub payload's <c>change</c>).</summary>
	public static class ShiftRosterChanges
	{
		public const string Signup = "signup";
		public const string Assigned = "assigned";
		public const string Removed = "removed";
		public const string Reviewed = "reviewed";
		public const string Trade = "trade";
		public const string Created = "created";
		public const string Updated = "updated";
		public const string Times = "times";
		public const string Standing = "standing";
		public const string Days = "days";
		public const string Groups = "groups";
		public const string Deleted = "deleted";
		public const string Bulk = "bulk";
		public const string Template = "template";
	}
}
