using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model.ShiftNotifications
{
	/// <summary>
	/// The kinds of shift notice a member can opt out of (shifts plan SM1, SF-19). Flags: a member's opt-outs are stored as one bitmask in
	/// <see cref="ShiftNotificationPreference.OptOutCategories"/>. Never renumber.
	/// </summary>
	[Flags]
	public enum ShiftNotificationCategories
	{
		None = 0,
		/// <summary>A shift the member is rostered on (or whose groups they belong to) was created or changed, or days were added.</summary>
		ShiftChanges = 1,
		/// <summary>The member was put on, or taken off, a shift day more than 24 hours ahead (inside 24 hours it is never optional).</summary>
		Assignments = 2,
		/// <summary>A decision on the member's own sign-up request.</summary>
		SignupDecisions = 4,
		/// <summary>Trade requests, offers and outcomes.</summary>
		Trades = 8,
		/// <summary>Approval requests for supervisors, group admins and approver roles.</summary>
		Approvals = 16,
		/// <summary>The reminder before a shift day the member works starts.</summary>
		Reminders = 32
	}

	/// <summary>What the notification gate does with one notice. Not persisted.</summary>
	public enum ShiftNotificationDecisions
	{
		/// <summary>Send it now.</summary>
		SendNow = 0,
		/// <summary>Hold it until quiet hours end (<see cref="ShiftNotificationDecision.DueOnUtc"/>).</summary>
		Defer = 1,
		/// <summary>Put it in the member's next digest.</summary>
		Digest = 2,
		/// <summary>The member opted out of this category: nothing is sent.</summary>
		Drop = 3
	}

	/// <summary>The gate's answer for one notice.</summary>
	public sealed class ShiftNotificationDecision
	{
		public ShiftNotificationDecisions Decision { get; set; }

		/// <summary>When a deferred or digested notice is due (UTC); null for SendNow and Drop.</summary>
		public DateTime? DueOnUtc { get; set; }
	}

	/// <summary>
	/// ProtoBuf-serialized <see cref="DepartmentSettingTypes.ShiftNotificationPolicy"/> (setting 158; shifts plan §8 "Notification noise",
	/// SM1, SF-19): how shift notices reach members. Recipients are always targeted (a new shift is announced to the members of its groups and
	/// its roster, never the whole department); a save that changes nothing sends nothing. A missing or unreadable row means the defaults.
	/// Members choose per-category opt-outs and a daily digest themselves (<see cref="ShiftNotificationPreference"/>).
	/// </summary>
	[ProtoContract]
	public class ShiftNotificationPolicy
	{
		public const int MinutesPerDay = 24 * 60;
		public const int DefaultDigestMinute = 18 * 60;
		public const int DefaultQuietStartMinute = 22 * 60;
		public const int DefaultQuietEndMinute = 7 * 60;
		public const int DefaultStartingLeadMinutes = 60;
		public const int MaxStartingLeadMinutes = 24 * 60;
		public const int MaxApproverRoles = 50;

		/// <summary>Members may choose a daily digest instead of single notices (non-urgent categories only). On by default.</summary>
		[ProtoMember(1), DefaultValue(true)]
		public bool DigestAllowed { get; set; } = true;

		/// <summary>The department-local minute of day the digest goes out (0–1439); 18:00 by default.</summary>
		[ProtoMember(2), DefaultValue(DefaultDigestMinute)]
		public int DigestMinuteOfDay { get; set; } = DefaultDigestMinute;

		/// <summary>Quiet hours: non-urgent shift notices wait until they end. Off by default.</summary>
		[ProtoMember(3)]
		public bool QuietHoursEnabled { get; set; }

		[ProtoMember(4), DefaultValue(DefaultQuietStartMinute)]
		public int QuietStartMinute { get; set; } = DefaultQuietStartMinute;

		[ProtoMember(5), DefaultValue(DefaultQuietEndMinute)]
		public int QuietEndMinute { get; set; } = DefaultQuietEndMinute;

		/// <summary>
		/// Shift notices reach members whose staffing level would otherwise suppress notifications (for example Unavailable): a member taken
		/// off tomorrow's shift still hears about it. Off by default (the department's staffing rules apply as for every notice).
		/// </summary>
		[ProtoMember(6)]
		public bool ExemptFromStaffingSuppression { get; set; }

		/// <summary>
		/// Personnel roles whose members also receive approval notices (sign-up and trade approvals), in addition to the department and
		/// group admins who can decide them.
		/// </summary>
		[ProtoMember(7)]
		public List<int> ApproverRoleIds { get; set; } = new List<int>();

		/// <summary>How many minutes before a shift day starts its members get the reminder and the ShiftDayStarting trigger fires (0 = at start).</summary>
		[ProtoMember(8), DefaultValue(DefaultStartingLeadMinutes)]
		public int StartingLeadMinutes { get; set; } = DefaultStartingLeadMinutes;

		/// <summary>Members get a reminder before each shift day they work. On by default (members can opt out of Reminders).</summary>
		[ProtoMember(9), DefaultValue(true)]
		public bool RemindersEnabled { get; set; } = true;

		/// <summary>True when <paramref name="localMinuteOfDay"/> is inside quiet hours (a window may cross midnight).</summary>
		public bool IsQuietAt(int localMinuteOfDay)
		{
			if (!QuietHoursEnabled || QuietStartMinute == QuietEndMinute)
				return false;

			return QuietStartMinute < QuietEndMinute
				? localMinuteOfDay >= QuietStartMinute && localMinuteOfDay < QuietEndMinute
				: localMinuteOfDay >= QuietStartMinute || localMinuteOfDay < QuietEndMinute;
		}

		/// <summary>A copy fit to store: minutes in range, distinct positive role ids.</summary>
		public ShiftNotificationPolicy Normalized()
		{
			return new ShiftNotificationPolicy
			{
				DigestAllowed = DigestAllowed,
				DigestMinuteOfDay = Math.Clamp(DigestMinuteOfDay, 0, MinutesPerDay - 1),
				QuietHoursEnabled = QuietHoursEnabled,
				QuietStartMinute = Math.Clamp(QuietStartMinute, 0, MinutesPerDay - 1),
				QuietEndMinute = Math.Clamp(QuietEndMinute, 0, MinutesPerDay - 1),
				ExemptFromStaffingSuppression = ExemptFromStaffingSuppression,
				ApproverRoleIds = (ApproverRoleIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(MaxApproverRoles).ToList(),
				StartingLeadMinutes = Math.Clamp(StartingLeadMinutes, 0, MaxStartingLeadMinutes),
				RemindersEnabled = RemindersEnabled
			};
		}
	}

	/// <summary>
	/// A member's own shift-notice choices in one department (M0454): the categories they opted out of and whether non-urgent notices come as a
	/// daily digest. No row = everything on, single notices. Operational data (ids and flags only).
	/// </summary>
	public class ShiftNotificationPreference : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftNotificationPreferenceId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>A <see cref="ShiftNotificationCategories"/> bitmask of what the member does not want.</summary>
		public int OptOutCategories { get; set; }

		/// <summary>Non-urgent notices are collected into one daily digest (when the department allows it).</summary>
		public bool Digest { get; set; }

		public DateTime UpdatedOnUtc { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftNotificationPreferenceId; }
			set { ShiftNotificationPreferenceId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftNotificationPreferences";

		[NotMapped]
		public string IdName => "ShiftNotificationPreferenceId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// A shift notice held for later (M0454): deferred past quiet hours or waiting for the member's digest. Deleted once sent (the worker also
	/// removes anything older than <see cref="ShiftNotificationGate.RetentionDays"/>). The text is the notice as it would have been sent.
	/// </summary>
	public class ShiftNotificationQueueEntry : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftNotificationQueueEntryId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>A single <see cref="ShiftNotificationCategories"/> value.</summary>
		public int Category { get; set; }

		/// <summary>A <see cref="ShiftNotificationDecisions"/> value: Defer or Digest.</summary>
		public int Decision { get; set; }

		public string Title { get; set; }

		public string Message { get; set; }

		/// <summary>The push code (deep link) the notice carries, e.g. "SH:123".</summary>
		public string EventCode { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public DateTime CreatedOnUtc { get; set; }

		public DateTime DueOnUtc { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftNotificationQueueEntryId; }
			set { ShiftNotificationQueueEntryId = Convert.ToInt32(value); }
		}

		[NotMapped]
		public string TableName => "ShiftNotificationQueue";

		[NotMapped]
		public string IdName => "ShiftNotificationQueueEntryId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// The pure notification gate (shifts plan §8 "Notification noise"): decides per notice and member whether it goes now, waits for quiet
	/// hours to end, joins the digest, or is dropped by an opt-out. Urgent notices (assignment changes inside 24 hours, recall) are never
	/// dropped, deferred or digested.
	/// </summary>
	public static class ShiftNotificationGate
	{
		public const int RetentionDays = 7;

		/// <summary>The push code prefix of shift notices; the rest is the shift day id (Omni opens the day screen).</summary>
		public const string PushCodePrefix = "SH:";

		/// <summary>The categories that may be collected into a digest (approvals and reminders are time-bound and always go singly).</summary>
		public const ShiftNotificationCategories DigestibleCategories =
			ShiftNotificationCategories.ShiftChanges | ShiftNotificationCategories.Assignments | ShiftNotificationCategories.SignupDecisions |
			ShiftNotificationCategories.Trades;

		public static string PushCodeFor(int? shiftDayId) => shiftDayId.HasValue && shiftDayId.Value > 0 ? PushCodePrefix + shiftDayId.Value : null;

		/// <param name="policy">The department policy (defaults when null).</param>
		/// <param name="preference">The member's choices (none = all on, single notices).</param>
		/// <param name="category">A single category.</param>
		/// <param name="urgent">Assignment changes inside 24 hours and recall: always sent at once.</param>
		/// <param name="nowLocal">Department-local now.</param>
		/// <param name="toUtc">Converts a department-local time to UTC.</param>
		public static ShiftNotificationDecision Decide(ShiftNotificationPolicy policy, ShiftNotificationPreference preference,
			ShiftNotificationCategories category, bool urgent, DateTime nowLocal, Func<DateTime, DateTime> toUtc)
		{
			policy ??= new ShiftNotificationPolicy();
			toUtc ??= (x => x);

			if (urgent)
				return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.SendNow };

			if (preference != null && (preference.OptOutCategories & (int)category) != 0)
				return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.Drop };

			if (category == ShiftNotificationCategories.Reminders && !policy.RemindersEnabled)
				return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.Drop };

			if (policy.DigestAllowed && preference != null && preference.Digest && (DigestibleCategories & category) == category)
				return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.Digest, DueOnUtc = toUtc(NextDigestLocal(policy, nowLocal)) };

			var minute = nowLocal.Hour * 60 + nowLocal.Minute;
			if (policy.IsQuietAt(minute))
				return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.Defer, DueOnUtc = toUtc(QuietEndLocal(policy, nowLocal)) };

			return new ShiftNotificationDecision { Decision = ShiftNotificationDecisions.SendNow };
		}

		/// <summary>The next digest time at or after <paramref name="nowLocal"/>.</summary>
		public static DateTime NextDigestLocal(ShiftNotificationPolicy policy, DateTime nowLocal)
		{
			var at = nowLocal.Date.AddMinutes(Math.Clamp(policy.DigestMinuteOfDay, 0, ShiftNotificationPolicy.MinutesPerDay - 1));
			return at >= nowLocal ? at : at.AddDays(1);
		}

		/// <summary>The local time the current quiet window ends (today or tomorrow).</summary>
		public static DateTime QuietEndLocal(ShiftNotificationPolicy policy, DateTime nowLocal)
		{
			var end = nowLocal.Date.AddMinutes(policy.QuietEndMinute);
			return end > nowLocal ? end : end.AddDays(1);
		}

		/// <summary>True when a change to a member's day is urgent: the day starts within 24 hours of now.</summary>
		public static bool IsWithin24Hours(DateTime dayStartsOnUtc, DateTime nowUtc) => dayStartsOnUtc - nowUtc <= TimeSpan.FromHours(24);
	}
}
