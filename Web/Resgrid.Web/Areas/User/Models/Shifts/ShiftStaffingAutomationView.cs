using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Shifts
{
	/// <summary>Shifts → Staffing Automation (shift-driven staffing, shifts plan §13): the Settings, Preview and History tabs.</summary>
	public class ShiftStaffingAutomationView
	{
		public const string SettingsTab = "settings";
		public const string PreviewTab = "preview";
		public const string HistoryTab = "history";

		// The form (ShiftStaffingAutomationConfig).
		public bool Enabled { get; set; }
		public bool SelectedShiftsOnly { get; set; }
		public List<int> ShiftIds { get; set; } = new List<int>();
		public string StartTarget { get; set; }
		public string EndTarget { get; set; }
		public int StartLeadMinutes { get; set; }
		public int EndLagMinutes { get; set; }
		public List<int> ProtectedMeanings { get; set; } = new List<int>();
		public bool HoldoverOn { get; set; }
		public int HoldoverMaxMinutes { get; set; } = ShiftStaffingAutomationConfig.SuggestedHoldoverMinutes;

		// What the page shows.
		public string Message { get; set; }
		public string Tab { get; set; } = SettingsTab;
		public List<SelectListItem> StartTargets { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> EndTargets { get; set; } = new List<SelectListItem>();
		public string StartTargetWarning { get; set; }
		public string EndTargetWarning { get; set; }
		public List<ShiftStaffingAutomationShiftOption> Shifts { get; set; } = new List<ShiftStaffingAutomationShiftOption>();
		public List<ShiftStaffingAutomationMeaningOption> Meanings { get; set; } = new List<ShiftStaffingAutomationMeaningOption>();
		public bool DepartmentStaffingResetOn { get; set; }
		public int MemberStaffingSchedules { get; set; }
		public List<ShiftStaffingPreviewRow> Preview { get; set; } = new List<ShiftStaffingPreviewRow>();
		public List<ShiftStaffingHistoryRow> History { get; set; } = new List<ShiftStaffingHistoryRow>();
		public string HistoryUserId { get; set; }
		public int? HistoryShiftId { get; set; }
		public List<SelectListItem> HistoryMembers { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> HistoryShifts { get; set; } = new List<SelectListItem>();

		public static ShiftStaffingAutomationView From(ShiftStaffingAutomationConfig config)
		{
			config = config ?? new ShiftStaffingAutomationConfig();

			return new ShiftStaffingAutomationView
			{
				Enabled = config.Enabled,
				SelectedShiftsOnly = config.SelectedShiftsOnly,
				ShiftIds = (config.ShiftIds ?? new List<int>()).ToList(),
				StartTarget = config.GetStartTarget(),
				EndTarget = config.GetEndTarget(),
				StartLeadMinutes = config.StartLeadMinutes,
				EndLagMinutes = config.EndLagMinutes,
				ProtectedMeanings = (config.ProtectedMeanings ?? new List<int>()).ToList(),
				HoldoverOn = config.HoldoverMaxMinutes > 0,
				HoldoverMaxMinutes = config.HoldoverMaxMinutes > 0 ? config.HoldoverMaxMinutes : ShiftStaffingAutomationConfig.SuggestedHoldoverMinutes
			};
		}

		/// <summary>A setting never changed from its defaults: the page suggests protecting Unavailable and a 4 hour holdover (§13.4).</summary>
		public static bool IsUntouched(ShiftStaffingAutomationConfig config) =>
			config == null || (!config.Enabled && !config.SelectedShiftsOnly && (config.ShiftIds == null || !config.ShiftIds.Any())
				&& string.IsNullOrWhiteSpace(config.StartTarget) && string.IsNullOrWhiteSpace(config.EndTarget)
				&& config.StartLeadMinutes == 0 && config.EndLagMinutes == 0
				&& (config.ProtectedMeanings == null || !config.ProtectedMeanings.Any()) && config.HoldoverMaxMinutes == 0);

		public ShiftStaffingAutomationConfig ToConfig()
		{
			return new ShiftStaffingAutomationConfig
			{
				Enabled = Enabled,
				SelectedShiftsOnly = SelectedShiftsOnly,
				ShiftIds = (ShiftIds ?? new List<int>()).Where(x => x > 0).Distinct().ToList(),
				StartTarget = StartTarget?.Trim(),
				EndTarget = EndTarget?.Trim(),
				StartLeadMinutes = StartLeadMinutes,
				EndLagMinutes = EndLagMinutes,
				ProtectedMeanings = (ProtectedMeanings ?? new List<int>()).Distinct().ToList(),
				HoldoverMaxMinutes = HoldoverOn ? HoldoverMaxMinutes : 0
			}.Normalized();
		}
	}

	public class ShiftStaffingAutomationShiftOption
	{
		public int ShiftId { get; set; }
		public string Name { get; set; }
		public bool Selected { get; set; }
	}

	public class ShiftStaffingAutomationMeaningOption
	{
		public int Meaning { get; set; }
		public string Name { get; set; }
		public bool Selected { get; set; }
	}

	public class ShiftStaffingPreviewRow
	{
		public string Due { get; set; }
		public string Member { get; set; }
		public string Shift { get; set; }
		public bool IsStart { get; set; }
		public string Staffing { get; set; }
		public string Outcome { get; set; }
		public bool WillChange { get; set; }
	}

	public class ShiftStaffingHistoryRow
	{
		public string Window { get; set; }
		public string Member { get; set; }
		public string Shift { get; set; }
		public string StartOutcome { get; set; }
		public string StartAt { get; set; }
		public string EndOutcome { get; set; }
		public string EndAt { get; set; }
		public bool StartApplied { get; set; }
		public bool EndApplied { get; set; }
	}
}
