using System;

namespace Resgrid.Model
{
	/// <summary>
	/// The cache marker saying whether a user runs the Dispatch app in a department. Every Dispatch app registration sets
	/// <see cref="Present"/> (Devices/RegisterDevice with Source "Dispatch" in PushService, and DispatcherDesk/RegisterDevice in
	/// the desk push provider); a Novu lookup that finds no Dispatch subscriber remembers <see cref="Absent"/> for a while. Messages,
	/// chat and dispatcher notices reach the Dispatch app only for a marked user, because a Novu trigger creates the subscriber it
	/// names and sending to everyone would give every member a Dispatch subscriber.
	/// </summary>
	public static class DispatchAppUserMarker
	{
		/// <summary>The user runs the Dispatch app in the department.</summary>
		public const string Present = "1";

		/// <summary>Novu has no Dispatch subscriber for the user.</summary>
		public const string Absent = "0";

		/// <summary>How long a Dispatch app registration counts as "this person has the Dispatch app"; every registration renews it.</summary>
		public static readonly TimeSpan PresentLength = TimeSpan.FromDays(30);

		/// <summary>How long "no Dispatch app subscriber" is remembered before Novu is asked again.</summary>
		public static readonly TimeSpan AbsentLength = TimeSpan.FromHours(1);

		/// <summary>The cache key of the marker for a user in a department (by department code).</summary>
		public static string CacheKey(string code, string userId) => $"DispatchAppUser_{code}_{userId}";
	}
}
