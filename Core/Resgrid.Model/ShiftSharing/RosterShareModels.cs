using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Resgrid.Model.ShiftSharing
{
	/// <summary>Why a roster share change was refused (shifts plan SM1 VS49, SM2 VS7 / station display). Each has a localized text "Error.{name}".</summary>
	public enum RosterShareErrors
	{
		None = 0,

		/// <summary>The Shifts module is off for the department, or (links and displays) the Shifts.Workspace flag is off.</summary>
		Disabled,

		/// <summary>The member may not share rosters (permission 152) or does not own the token.</summary>
		NotAllowed,

		NotFound,

		InvalidKind,

		/// <summary>A name is required for department feeds, links and displays (1–100 characters).</summary>
		InvalidName,

		/// <summary>A group in the scope is not one of the department's.</summary>
		InvalidScope,

		InvalidExpiry,

		/// <summary>A station display needs one of the department's groups.</summary>
		InvalidStation,

		/// <summary>A holder locked to their group may only share their own groups' rosters, and must name them.</summary>
		GroupNotAllowed,

		/// <summary>Only current members have a shift calendar.</summary>
		NotMember
	}

	/// <summary>
	/// What a member may do with roster sharing (permission 152 Share Shift Rosters, <see cref="ShiftSharingPermissionCatalog"/>). Every current
	/// member may subscribe to their own shifts; department feeds, live roster links and station displays need the permission. A holder locked to
	/// group shares only their own groups' rosters (their group and the groups they administer).
	/// </summary>
	public sealed class RosterShareAccess
	{
		/// <summary>The Shifts module is on for the department.</summary>
		public bool Enabled { get; set; }

		/// <summary>The Shifts.Workspace flag (SM2 staged rollout) is on: live roster links and station displays.</summary>
		public bool WorkspaceEnabled { get; set; }

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Share Shift Rosters (152).</summary>
		public bool CanShare { get; set; }

		public bool LockedToGroup { get; set; }

		/// <summary>The member's own group and the groups they administer.</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		/// <summary>May share any roster of the department (department admins, or holders not locked to a group).</summary>
		public bool CanShareDepartment => Enabled && IsMember && (IsDepartmentAdmin || (CanShare && !LockedToGroup));

		/// <summary>May share at least some roster (department-wide, or a locked holder with a group).</summary>
		public bool CanShareAny => CanShareDepartment || (Enabled && IsMember && CanShare && LockedToGroup && GroupIds.Count > 0);

		/// <summary>
		/// May share a scope over <paramref name="groupIds"/>: department-wide sharers any scope; a locked holder only a non-empty list of their own
		/// groups (an empty list means "every group", which they may not share).
		/// </summary>
		public bool CanShareGroups(IEnumerable<int> groupIds)
		{
			if (CanShareDepartment)
				return true;
			if (!CanShareAny)
				return false;

			var ids = (groupIds ?? Enumerable.Empty<int>()).Where(x => x > 0).Distinct().ToList();
			return ids.Count > 0 && ids.All(GroupIds.Contains);
		}

		/// <summary>May rotate or revoke a department token (feed, link or display) with this scope.</summary>
		public bool CanManage(RosterShareToken token)
		{
			if (token == null || token.Kind == (int)RosterShareKinds.MemberCalendar)
				return false;
			var scope = token.Scope;
			var groups = scope.StationGroupId.HasValue ? new List<int> { scope.StationGroupId.Value } : scope.GroupIds;
			return CanShareGroups(groups);
		}
	}

	/// <summary>A new department feed, live roster link or station display, or the member's own calendar feed.</summary>
	public sealed class RosterShareRequest
	{
		public int DepartmentId { get; set; }

		public RosterShareKinds Kind { get; set; }

		public string Name { get; set; }

		public RosterShareScope Scope { get; set; } = new RosterShareScope();

		/// <summary>Live roster links only: days until the link stops working (1–365); null uses the default (90 days).</summary>
		public int? ExpiresInDays { get; set; }
	}

	/// <summary>
	/// The result of a change. <see cref="PlainToken"/> is set only when a token was issued or rotated: it is the only time the token exists
	/// outside the caller's hands (only its hash is stored), so show it once and never log it.
	/// </summary>
	public sealed class RosterShareOutcome
	{
		public RosterShareErrors Error { get; set; }

		public RosterShareToken Token { get; set; }

		public string PlainToken { get; set; }

		public bool Success => Error == RosterShareErrors.None;

		public static RosterShareOutcome Fail(RosterShareErrors error) => new RosterShareOutcome { Error = error };

		public static RosterShareOutcome Ok(RosterShareToken token, string plainToken = null) => new RosterShareOutcome { Token = token, PlainToken = plainToken };
	}

	/// <summary>An anonymous request's token, resolved: active, of the kind asked for, for a department that still exists with Shifts on.</summary>
	public sealed class RosterShareResolution
	{
		public RosterShareToken Token { get; set; }

		public Department Department { get; set; }

		public RosterShareScope Scope { get; set; }
	}

	/// <summary>
	/// Shifts SM2 sharing (free, shifts plan §12.4): Share Shift Rosters (152) as a Records-family descriptor, so the Security screen offers it
	/// (actions 0, 1, 2 and 4 with the group lock; Everyone is never offered) and RosterShareService evaluates the same no-row default. No claim:
	/// the service reads the row on every call.
	/// </summary>
	public static class ShiftSharingPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 152: department calendar feeds, live roster links and station displays (create, rotate, revoke). The lock limits a holder to their own
			// groups' rosters. No row: department admins. A member's own calendar feed needs nothing.
			new RecordPermissionDescriptor(PermissionTypes.ShareShiftRosters, PermissionActions.DepartmentAdminsOnly, true, "ShareShiftRostersNote", false, false)
		};

		/// <summary>The descriptor of a sharing permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}

	/// <summary>The public routes a roster share token opens (paths only; the caller adds the site or API base URL).</summary>
	public static class RosterShareUrls
	{
		private static readonly Regex Shape = new Regex("^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		/// <summary>A token from <see cref="RosterShareTokens.NewToken"/>: 43 URL-safe base64 characters. Anything else is never looked up.</summary>
		public static bool IsTokenShape(string token) => !String.IsNullOrEmpty(token) && Shape.IsMatch(token);

		/// <summary>The token part of a calendar feed route, without a trailing ".ics" some calendar apps want.</summary>
		public static string TrimFeedToken(string token)
		{
			if (String.IsNullOrWhiteSpace(token))
				return token;
			token = token.Trim();
			return token.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ? token.Substring(0, token.Length - 4) : token;
		}

		/// <summary>API path of a calendar feed (Resgrid.Web.Services v4 ShiftCalendarFeedController).</summary>
		public static string CalendarFeedPath(RosterShareKinds kind, string token) =>
			kind == RosterShareKinds.MemberCalendar ? $"/api/v4/ShiftCalendarFeed/Member/{token}.ics" : $"/api/v4/ShiftCalendarFeed/Department/{token}.ics";

		/// <summary>Website path of a live roster link or a station display (Resgrid.Web PublicShiftsController).</summary>
		public static string PagePath(RosterShareKinds kind, string token) =>
			kind == RosterShareKinds.StationDisplay ? $"/public/shifts/display/{token}" : $"/public/shifts/roster/{token}";

		/// <summary>The full URL for a token of <paramref name="kind"/>: calendar feeds on the API host, pages on the website.</summary>
		public static string FullUrl(RosterShareKinds kind, string token)
		{
			if (kind == RosterShareKinds.MemberCalendar || kind == RosterShareKinds.DepartmentCalendar)
				return (Config.SystemBehaviorConfig.ResgridApiBaseUrl ?? String.Empty).TrimEnd('/') + CalendarFeedPath(kind, token);
			return (Config.SystemBehaviorConfig.ResgridBaseUrl ?? String.Empty).TrimEnd('/') + PagePath(kind, token);
		}

		/// <summary>The webcal: form of a feed URL (calendar apps subscribe instead of downloading).</summary>
		public static string Webcal(string url) =>
			String.IsNullOrWhiteSpace(url) ? url : Regex.Replace(url, "^https?://", "webcal://", RegexOptions.IgnoreCase);
	}
}
