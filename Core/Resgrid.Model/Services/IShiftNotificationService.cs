using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftNotifications;

namespace Resgrid.Model.ShiftNotifications
{
	/// <summary>
	/// One shift notice for <see cref="Resgrid.Model.Services.IShiftNotificationService.NotifyAsync"/> (shifts plan SM1, SF-19). The text is
	/// composed by the caller (outbound shift notices are English, like every outbound message); the service decides per member whether it
	/// goes now, waits for quiet hours, joins the member's digest or is dropped by an opt-out.
	/// </summary>
	public sealed class ShiftNotice
	{
		public int DepartmentId { get; set; }

		/// <summary>Optional: loaded when null.</summary>
		public Department Department { get; set; }

		/// <summary>Optional: the department's text number, read when null.</summary>
		public string DepartmentNumber { get; set; }

		/// <summary>Who the notice is for. Blank and repeated ids are ignored.</summary>
		public IEnumerable<string> RecipientUserIds { get; set; }

		/// <summary>Never sent to these (for example the member who made the change); applied after the approver roles are added.</summary>
		public IEnumerable<string> ExcludeUserIds { get; set; }

		/// <summary>A single category. <see cref="ShiftNotificationCategories.Approvals"/> also reaches the policy's approver roles.</summary>
		public ShiftNotificationCategories Category { get; set; }

		/// <summary>
		/// Assignment changes for a day starting within 24 hours, and recall: sent at once to everyone, never deferred, digested or dropped by an
		/// opt-out (shifts plan §8 "Notification noise").
		/// </summary>
		public bool Urgent { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public string Title { get; set; }

		public string Message { get; set; }

		/// <summary>The push code; <see cref="ShiftNotificationGate.PushCodeFor"/> of <see cref="ShiftDayId"/> when null.</summary>
		public string EventCode { get; set; }

		/// <summary>Tests: the clock (UTC); now when null.</summary>
		public DateTime? NowUtc { get; set; }
	}

	/// <summary>What happened to a <see cref="ShiftNotice"/>, counted per member.</summary>
	public sealed class ShiftNoticeResult
	{
		/// <summary>Members it was for, after approver roles and exclusions.</summary>
		public int Recipients { get; set; }

		/// <summary>Sent now (the gate said SendNow).</summary>
		public int Sent { get; set; }

		/// <summary>Sent now and at least one channel reported it delivered.</summary>
		public int Delivered { get; set; }

		/// <summary>Held until quiet hours end.</summary>
		public int Deferred { get; set; }

		/// <summary>Held for the member's digest.</summary>
		public int Digested { get; set; }

		/// <summary>The member opted out (or the department turned the category off).</summary>
		public int Dropped { get; set; }

		/// <summary>Members the notice was dealt with for: delivered, held or deliberately dropped. Zero with recipients means "try again".</summary>
		public int Handled => Delivered + Deferred + Digested + Dropped;
	}

	/// <summary>A member's own shift notice choices for the "My shift notifications" page.</summary>
	public sealed class ShiftNotificationChoices
	{
		/// <summary>A <see cref="ShiftNotificationCategories"/> bitmask of what the member opted out of.</summary>
		public int OptOutCategories { get; set; }

		public bool Digest { get; set; }

		/// <summary>The department allows digests (<see cref="ShiftNotificationPolicy.DigestAllowed"/>).</summary>
		public bool DigestAllowed { get; set; }

		/// <summary>The department sends the before-shift reminder (<see cref="ShiftNotificationPolicy.RemindersEnabled"/>).</summary>
		public bool RemindersEnabled { get; set; }

		/// <summary>The department-local digest time (minute of day).</summary>
		public int DigestMinuteOfDay { get; set; }
	}
}

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The one way shift notices go out (shifts plan SM1, SF-19, §8 "Notification noise"): targeted recipients, the department policy
	/// (setting 158), each member's opt-outs and digest choice, quiet hours, approver roles, the staffing-suppression exemption and the "SH:"
	/// push code. Worker 107 sends what was held, folds digests and raises the before-shift reminder and ShiftDayStarting (356).
	/// </summary>
	public interface IShiftNotificationService
	{
		/// <summary>Applies the gate per member and sends, holds or drops the notice. Never throws for a single member's failure.</summary>
		Task<ShiftNoticeResult> NotifyAsync(ShiftNotice notice, CancellationToken cancellationToken = default);

		/// <summary>The department policy (defaults when unset).</summary>
		Task<ShiftNotificationPolicy> GetPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>Saves the policy (normalized) and audits ShiftNotificationPolicyChanged with before and after snapshots.</summary>
		Task<ShiftNotificationPolicy> SavePolicyAsync(int departmentId, ShiftNotificationPolicy policy, string actorUserId, string ipAddress, string userAgent,
			CancellationToken cancellationToken = default);

		/// <summary>The member's choices (everything on, single notices, when they never chose).</summary>
		Task<ShiftNotificationChoices> GetChoicesAsync(int departmentId, string userId);

		/// <summary>Saves the member's opt-outs and digest choice (digest only kept while the department allows it).</summary>
		Task<ShiftNotificationChoices> SaveChoicesAsync(int departmentId, string userId, int optOutCategories, bool digest, CancellationToken cancellationToken = default);

		/// <summary>
		/// Worker 107 (every 5 minutes): sends due deferred notices, folds due digest entries into one notice per member, removes entries past
		/// retention, and for shift days starting within each department's lead time sends the reminder and raises ShiftDayStarting once per day
		/// and start instant. Returns the number of notices and events handled.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
	}
}
