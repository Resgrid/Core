using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Web.Areas.User.Models.ShiftLogs
{
	/// <summary>What every shift log page's shell needs (ShiftLogs/_Shell): the module access, the flashed messages and the dunning grace.</summary>
	public sealed class ShiftLogShellView
	{
		public ShiftLogModuleAccess Access { get; set; } = new ShiftLogModuleAccess();
		/// <summary>When the Workforce Pro dunning grace ends (UTC); set for department admins only.</summary>
		public DateTime? GraceEndsUtc { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	public sealed class ShiftLogIndexView
	{
		public List<ShiftLogSummary> Logs { get; set; } = new List<ShiftLogSummary>();
		public List<ShiftLogAnchorView> Anchors { get; set; } = new List<ShiftLogAnchorView>();
		/// <summary>The "awaiting review" filter: <see cref="Logs"/> are the finalized logs waiting on the member's review, oldest first.</summary>
		public bool AwaitingReview { get; set; }
		/// <summary>How many logs wait (the list shows at most ShiftLogRules.MaxReviewQueue).</summary>
		public int AwaitingReviewCount { get; set; }
	}

	public sealed class ShiftLogPageView
	{
		public ShiftLogDetail Detail { get; set; }
		public string Statement { get; set; }
	}

	public sealed class ShiftLogAnchorsView
	{
		public List<ShiftLogAnchorView> Anchors { get; set; } = new List<ShiftLogAnchorView>();
		public List<SelectListItem> Shifts { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
		/// <summary>SM3 crew labels for a Crew anchor (empty while the rotations bind none: the Crew kind is then not offered for a new anchor).</summary>
		public List<SelectListItem> Crews { get; set; } = new List<SelectListItem>();
		public ShiftLogAnchorForm Form { get; set; } = new ShiftLogAnchorForm();
		public bool CanManage { get; set; }
	}

	/// <summary>The anchor form (create when Id is empty). DailyStart is "HH:mm" in the department's zone.</summary>
	public sealed class ShiftLogAnchorForm
	{
		public string Id { get; set; }
		public int Kind { get; set; } = (int)ShiftLogAnchorKinds.ShiftGroup;
		public int? ShiftId { get; set; }
		public int GroupId { get; set; }
		public string DailyStart { get; set; } = "07:00";
		/// <summary>A Crew anchor's SM3 crew label.</summary>
		public string Crew { get; set; }
		public bool IsActive { get; set; } = true;
		public int Revision { get; set; }

		/// <summary>Minutes after midnight from "HH:mm" (null when unreadable).</summary>
		public static int? Minutes(string value)
		{
			var time = Resgrid.Model.Helpers.ShiftTimeWindow.TryParseTimeOfDay(value);
			return time.HasValue ? (int)time.Value.TotalMinutes : null;
		}

		public static string Clock(int? minutes) => minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value).ToString(@"hh\:mm", System.Globalization.CultureInfo.InvariantCulture) : null;
	}
}
