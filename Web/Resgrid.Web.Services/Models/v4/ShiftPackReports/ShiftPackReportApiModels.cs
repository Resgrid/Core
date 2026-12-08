using System.Collections.Generic;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Web.Services.Models.v4.ShiftPackReports
{
	// Shifts SM9 free packs (v4): Activity points (R15) and Response objectives (R19). Department-local dates are "yyyy-MM-dd" strings;
	// moments are UTC. Every route is 404 while the Shifts module or the pack's flag (Shifts.ActivityPoints / Shifts.ResponseObjectives) is off.
	// Refusals: 403 (no right), 400 { Code, Errors } (validation), 409 { Code } (revision conflict, already reversed, not pending). Every result
	// that carries program or objective numbers has a LegalNotice: the not-legal-advice notice with the preset's source, in the caller's
	// language. Response objectives results say how often an objective was met, never that the department complies.

	public class ShiftPackRefusal
	{
		public string Code { get; set; }
		public IReadOnlyList<string> Errors { get; set; }
	}

	// ---------------------------------------------------------------- activity points

	public class ActivityPointsContextData
	{
		public bool Enabled { get; set; }
		/// <summary>Manage Activity Points (154) or department admin: program, every member's credits, corrections queue, report.</summary>
		public bool CanManage { get; set; }
		/// <summary>The caller may see their own points and ask for corrections.</summary>
		public bool CanSeeOwn { get; set; }
		public int CurrentYear { get; set; }
		public string Today { get; set; }
		/// <summary>The program's settings revision (send it back with a save); 0 when there is no program.</summary>
		public int Revision { get; set; }
		public ActivityPointsProgram Program { get; set; }
		public List<string> Presets { get; set; } = new List<string>();
	}

	public class GetActivityPointsContextResult : StandardApiResponseV4Base
	{
		public ActivityPointsContextData Data { get; set; }
		public string LegalNotice { get; set; }
	}

	public class GetActivityPointsProgramResult : StandardApiResponseV4Base
	{
		public ActivityPointsProgram Data { get; set; }
		public string PresetSource { get; set; }
		public string LegalNotice { get; set; }
	}

	public class SaveActivityPointsProgramInput
	{
		public ActivityPointsProgram Program { get; set; }
		/// <summary>The revision read with the program (null for the first save).</summary>
		public int? Revision { get; set; }
	}

	public class ShiftPackRevisionResult : StandardApiResponseV4Base
	{
		public int Revision { get; set; }
	}

	public class ActivityPointsSyncApiResult : StandardApiResponseV4Base
	{
		public ActivityPointsSyncResult Data { get; set; }
	}

	public class GetActivityCreditsResult : StandardApiResponseV4Base
	{
		public ActivityCreditPage Data { get; set; }
	}

	public class ActivityCreditInput
	{
		public string UserId { get; set; }
		public string CategoryKey { get; set; }
		/// <summary>"yyyy-MM-dd", department-local, not after today.</summary>
		public string OccurredOn { get; set; }
		public decimal Quantity { get; set; }
		public string Label { get; set; }
	}

	public class ActivityCreditEntryResult : StandardApiResponseV4Base
	{
		public ActivityCreditEntry Data { get; set; }
	}

	public class ActivityCorrectionApiInput
	{
		/// <summary>The disputed credit (the caller's own), or null for a missing credit.</summary>
		public string EntryId { get; set; }
		public string CategoryKey { get; set; }
		/// <summary>"yyyy-MM-dd"; empty keeps the disputed credit's date.</summary>
		public string OccurredOn { get; set; }
		/// <summary>The right quantity (0 removes a disputed credit).</summary>
		public decimal Quantity { get; set; }
		/// <summary>Up to 500 characters.</summary>
		public string Reason { get; set; }
	}

	public class ActivityCorrectionResult : StandardApiResponseV4Base
	{
		public ActivityCreditCorrection Data { get; set; }
	}

	public class GetActivityCorrectionsResult : StandardApiResponseV4Base
	{
		public List<ActivityCorrectionView> Data { get; set; } = new List<ActivityCorrectionView>();
	}

	public class GetActivityPointsReportResult : StandardApiResponseV4Base
	{
		public ActivityPointsReport Data { get; set; }
		public string LegalNotice { get; set; }
	}

	// ---------------------------------------------------------------- response objectives

	public class ResponseObjectivesContextData
	{
		public bool Enabled { get; set; }
		public string Today { get; set; }
		public int Revision { get; set; }
		public ResponseObjectiveSet Set { get; set; }
		public List<string> Presets { get; set; } = new List<string>();
	}

	public class GetResponseObjectivesContextResult : StandardApiResponseV4Base
	{
		public ResponseObjectivesContextData Data { get; set; }
		public string LegalNotice { get; set; }
	}

	public class GetResponseObjectiveSetResult : StandardApiResponseV4Base
	{
		public ResponseObjectiveSet Data { get; set; }
		public string PresetSource { get; set; }
		public string LegalNotice { get; set; }
	}

	public class SaveResponseObjectivesInput
	{
		public ResponseObjectiveSet Set { get; set; }
		public int? Revision { get; set; }
	}

	public class ResponseObjectiveResultData
	{
		public ResponseObjectiveResult Result { get; set; }
		public string MetricName { get; set; }
		/// <summary>"Met the objective X% of the time (target Y%)." in the caller's language.</summary>
		public string Summary { get; set; }
	}

	public class GetResponseObjectivesReportResult : StandardApiResponseV4Base
	{
		public ResponseObjectivesReport Data { get; set; }
		public List<ResponseObjectiveResultData> Results { get; set; } = new List<ResponseObjectiveResultData>();
		public string LegalNotice { get; set; }
	}
}
