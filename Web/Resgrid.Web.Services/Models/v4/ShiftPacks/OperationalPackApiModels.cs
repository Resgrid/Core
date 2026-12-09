using System.Collections.Generic;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Web.Services.Models.v4.ShiftPacks
{
	/// <summary>A pack refusal: the service's code (PackDisabled, InvalidSettings, Conflict, ShiftNotFound...) and the validation codes.</summary>
	public class OperationalPackRefusal
	{
		public string Code { get; set; }
		public IReadOnlyList<string> Errors { get; set; }
	}

	public class OperationalPackRevisionResult : StandardApiResponseV4Base
	{
		public int Revision { get; set; }
	}

	// ---------------------------------------------------------------- access

	/// <summary>Which pack pages the caller may open (operational packs: department admins with the pack on).</summary>
	public class ShiftPackAccessData
	{
		public bool ShiftsEnabled { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		public bool ActivityPoints { get; set; }
		public bool CanManageActivityPoints { get; set; }
		public bool ResponseObjectives { get; set; }
		public bool Ecc { get; set; }
		public bool EmsDemand { get; set; }
		public bool Eoc { get; set; }
		public bool DeploymentAlerts { get; set; }
		public bool CanConfigure { get; set; }
	}

	public class GetShiftPackAccessResult : StandardApiResponseV4Base
	{
		public ShiftPackAccessData Data { get; set; }
	}

	// ---------------------------------------------------------------- ECC

	public class GetEccPackResult : StandardApiResponseV4Base
	{
		public EccPackView Data { get; set; }
		/// <summary>Not legal advice: the calculator's figures are the department's to confirm (RETAINS source).</summary>
		public string LegalNotice { get; set; }
	}

	public class SaveEccPackInput
	{
		/// <summary>The revision read (null: no conflict check).</summary>
		public int? Revision { get; set; }
		public EccPackSettings Settings { get; set; }
	}

	public class CalculateNetAvailableHoursResult : StandardApiResponseV4Base
	{
		public NetAvailableHoursResult Data { get; set; }
		public string LegalNotice { get; set; }
	}

	public class AddEccConsolePositionsInput
	{
		public int ShiftId { get; set; }
		public List<string> PresetKeys { get; set; } = new List<string>();
	}

	public class AddEccConsolePositionsResult : StandardApiResponseV4Base
	{
		public EccPositionsResult Data { get; set; }
	}

	public class GetEccPairingFindingsResult : StandardApiResponseV4Base
	{
		public EccPairingView Data { get; set; }
	}

	// ---------------------------------------------------------------- EMS demand

	public class GetEmsDemandSettingsResult : StandardApiResponseV4Base
	{
		public EmsDemandView Data { get; set; }
		public string LegalNotice { get; set; }
	}

	public class SaveEmsDemandSettingsInput
	{
		public int? Revision { get; set; }
		public EmsDemandSettings Settings { get; set; }
	}

	public class GetEmsDemandCurveResult : StandardApiResponseV4Base
	{
		public EmsDemandCurveView Data { get; set; }
		public string LegalNotice { get; set; }
	}

	// ---------------------------------------------------------------- EOC

	public class GetEocPackResult : StandardApiResponseV4Base
	{
		public EocPackView Data { get; set; }
		/// <summary>Not legal advice, with the NIMS source of the starting structure.</summary>
		public string LegalNotice { get; set; }
	}

	public class SaveEocPackInput
	{
		public int? Revision { get; set; }
		public EocPackSettings Settings { get; set; }
	}

	public class GetEocPlanResult : StandardApiResponseV4Base
	{
		public EocActivationPlan Data { get; set; }
		public string LegalNotice { get; set; }
	}

	// ---------------------------------------------------------------- deployment alerts

	public class DeploymentAlertSettingsData
	{
		public DeploymentAlertSettings Settings { get; set; }
		/// <summary>0 when never saved (nothing is sent until saved; <see cref="Settings"/> is then the NWCG suggestion).</summary>
		public int Revision { get; set; }
		public string Source { get; set; }
		public IReadOnlyList<string> Presets { get; set; }
	}

	public class GetDeploymentAlertSettingsResult : StandardApiResponseV4Base
	{
		public DeploymentAlertSettingsData Data { get; set; }
		/// <summary>Not legal advice, with the NWCG PMS 902 source of the suggested days.</summary>
		public string LegalNotice { get; set; }
	}

	public class SaveDeploymentAlertSettingsInput
	{
		public int? Revision { get; set; }
		public DeploymentAlertSettings Settings { get; set; }
	}

	public class DeploymentDayCountsData
	{
		/// <summary>Today in the department's time ("yyyy-MM-dd").</summary>
		public string Today { get; set; }
		/// <summary>Active or Demobilizing deployments.</summary>
		public int Deployments { get; set; }
		public List<DeploymentDayCount> Members { get; set; } = new List<DeploymentDayCount>();
	}

	public class GetDeploymentDayCountsResult : StandardApiResponseV4Base
	{
		public DeploymentDayCountsData Data { get; set; }
		public string LegalNotice { get; set; }
	}
}
