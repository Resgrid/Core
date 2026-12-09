using System;
using System.Collections.Generic;
using System.Globalization;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Web.Areas.User.Models.ShiftPacks
{
	/// <summary>Numbers the pack forms post back.</summary>
	public static class ShiftPackFormat
	{
		/// <summary>
		/// An editable decimal as the invariant culture writes it, every stored digit kept (no exponent, no trailing zeros), so a save that does
		/// not touch the field posts the stored value back unchanged.
		/// </summary>
		public static string Exact(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
	}

	/// <summary>The flash message and error the pack pages show once after a redirect.</summary>
	public sealed class ShiftPacksShellView
	{
		public string Message { get; set; }
		public string Error { get; set; }
		public List<string> ErrorDetails { get; set; } = new List<string>();
		/// <summary>The second-strip sections the caller may open (ECC, EMS demand, EOC, deployment alerts).</summary>
		public ShiftPackAccess Access { get; set; }
	}

	public sealed class PackCardView
	{
		public string Key { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		public string Icon { get; set; }
		public string Controller { get; set; }
		public string Action { get; set; }
		/// <summary>A source note under the description (NFPA, NIMS, NWCG, RETAINS...).</summary>
		public string Note { get; set; }
	}

	public sealed class PacksHubView
	{
		public List<PackCardView> Cards { get; set; } = new List<PackCardView>();
		public bool IsDepartmentAdmin { get; set; }
	}

	public sealed class OptionView
	{
		public OptionView() { }
		public OptionView(int id, string name) { Id = id; Name = name; }
		public int Id { get; set; }
		public string Name { get; set; }
	}

	public sealed class EccPageView
	{
		public EccPackView Pack { get; set; }
		public List<OptionView> Shifts { get; set; } = new List<OptionView>();
		public List<OptionView> Roles { get; set; } = new List<OptionView>();
		/// <summary>The last console position request's outcome (after a redirect).</summary>
		public EccPositionsResult LastPositions { get; set; }
	}

	public sealed class EccPairingInput
	{
		public int Revision { get; set; }
		public bool PairingEnabled { get; set; }
		public List<int> TraineeRoleIds { get; set; } = new List<int>();
		public List<int> CtoRoleIds { get; set; } = new List<int>();
		public bool SamePosition { get; set; }
		public List<int> ShiftIds { get; set; } = new List<int>();
	}

	public sealed class EccCalculatorView
	{
		public int Revision { get; set; }
		public NetAvailableHoursInput Input { get; set; }
		public NetAvailableHoursResult Result { get; set; }
		/// <summary>The result shown is from unsaved figures.</summary>
		public bool Unsaved { get; set; }
		public string Source { get; set; }
	}

	/// <summary>
	/// The calculator form. Numbers bind as text and are read with the invariant culture: a browser posts number inputs as "2080.5" whatever the
	/// page language, and MVC would read form decimals in the request culture (2080.5 → 20805 under de-DE).
	/// </summary>
	public sealed class EccCalculatorInput
	{
		public int Revision { get; set; }
		/// <summary>"calculate" (show only) or "save".</summary>
		public string Command { get; set; }
		public string ScheduledHoursPerYear { get; set; }
		public string WeeksPerYear { get; set; }
		public string TurnoverPercent { get; set; }
		public List<DeductionInput> Deductions { get; set; } = new List<DeductionInput>();
		public List<CoveragePositionInput> Positions { get; set; } = new List<CoveragePositionInput>();
	}

	public sealed class DeductionInput
	{
		public string Name { get; set; }
		public string Hours { get; set; }
	}

	public sealed class CoveragePositionInput
	{
		public string Name { get; set; }
		public string HoursPerDay { get; set; }
		public string DaysPerWeek { get; set; }
		public int Staff { get; set; }
	}

	public sealed class EccPairingPageView
	{
		public EccPairingView Pairing { get; set; }
		/// <summary>The roster could not be read: no range was checked, and the page shows neither the range nor "no findings".</summary>
		public bool RosterUnavailable { get; set; }
		public List<int> DayOptions { get; set; } = new List<int>();
		public Dictionary<int, string> Roles { get; set; } = new Dictionary<int, string>();
		public EccPackSettings Settings { get; set; }
	}

	public sealed class EmsDemandPageView
	{
		public EmsDemandCurveView Curve { get; set; }
		public List<string> DayNames { get; set; } = new List<string>();
		/// <summary>Chart labels per hour of the week ("Sun 00").</summary>
		public List<string> Labels { get; set; } = new List<string>();
		/// <summary>The peak hour by average calls (null without calls).</summary>
		public DemandHour PeakHour { get; set; }
		public int HoursOverHighWater { get; set; }
	}

	public sealed class EmsDemandSettingsView
	{
		public EmsDemandView Pack { get; set; }
		public List<string> DayNames { get; set; } = new List<string>();
		/// <summary>The grid's values (168, Sunday 00:00 first); null cells blank.</summary>
		public List<int?> Grid { get; set; } = new List<int?>();
		public decimal UhuHighWaterPercent { get; set; }
		/// <summary>The grid was filled from the quick-fill and is not saved yet.</summary>
		public bool Filled { get; set; }
		public int FillUnits { get; set; } = 2;
		public int FillPeakUnits { get; set; } = 3;
		public int FillPeakStart { get; set; } = 8;
		public int FillPeakEnd { get; set; } = 20;
	}

	public sealed class EmsDemandSettingsInput
	{
		public int Revision { get; set; }
		/// <summary>"save" or "fill".</summary>
		public string Command { get; set; }
		public int Weeks { get; set; }
		public List<string> CallTypes { get; set; } = new List<string>();
		public List<string> UnitTypes { get; set; } = new List<string>();
		/// <summary>Text read with the invariant culture (see <see cref="EccCalculatorInput"/>).</summary>
		public string UhuHighWaterPercent { get; set; }
		/// <summary>168 cells; blank is null.</summary>
		public List<int?> PlannedUnits { get; set; } = new List<int?>();
		public int FillUnits { get; set; }
		public int FillPeakUnits { get; set; }
		public int FillPeakStart { get; set; }
		public int FillPeakEnd { get; set; }
	}

	public sealed class EocPlannerView
	{
		public EocPackView Pack { get; set; }
		public int? Level { get; set; }
		public string TemplateKey { get; set; }
		public string StartDay { get; set; }
		public int Periods { get; set; } = 4;
		public EocActivationPlan Plan { get; set; }
	}

	public sealed class EocSettingsView
	{
		public EocPackView Pack { get; set; }
		public EocSettingsInput Input { get; set; }
	}

	public sealed class EocSettingsInput
	{
		public int Revision { get; set; }
		public List<EocLevelInput> Levels { get; set; } = new List<EocLevelInput>();
		public List<EocTemplateInput> Templates { get; set; } = new List<EocTemplateInput>();
	}

	public sealed class EocLevelInput
	{
		public int Level { get; set; }
		public string Name { get; set; }
		public List<EocPositionInput> Positions { get; set; } = new List<EocPositionInput>();
	}

	public sealed class EocPositionInput
	{
		public string Name { get; set; }
		public int? RoleId { get; set; }
		public int Count { get; set; } = 1;
		public int DepthTarget { get; set; } = 3;
	}

	public sealed class EocTemplateInput
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int Hours { get; set; } = 12;
		/// <summary>"HH:mm" department local.</summary>
		public string Start { get; set; } = "07:00";
	}

	public sealed class DeploymentAlertsPageView
	{
		public DeploymentAlertsView Pack { get; set; }
		public string AlertDaysText { get; set; }
		public string TodayText { get; set; }
	}

	public sealed class DeploymentAlertsInput
	{
		public int Revision { get; set; }
		public string PresetKey { get; set; }
		/// <summary>Custom days, comma or space separated ("14, 21").</summary>
		public string AlertDays { get; set; }
		public bool NotifyMember { get; set; }
		public bool NotifyManagers { get; set; }
	}
}
