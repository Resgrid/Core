using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.Identity;

namespace Resgrid.Web.Areas.User.Models.Departments.CallSettings
{
	public class CallSettingsView : BaseUserModel
	{
		public string Message { get; set; }
		public Department Department { get; set; }
		public IdentityUser User { get; set; }
		public List<CallType> CallTypes { get; set; }
		public DepartmentCallEmail EmailSettings { get; set; }
		public string NewCallType { get; set; }
		public int CallType { get; set; }
		public bool PruneEmailCalls { get; set; }
		public int MinutesTillPrune { get; set; }
		public bool EnableTextToCall { get; set; }
		public string DepartmentTextToCallNumber { get; set; }
		public bool CanProvisionNumber { get; set; }
		public int TextCallType { get; set; }
		public string DepartmentTextToCallSourceNumbers { get; set; }
		public string InternalDispatchEmail { get; set; }

		// Email calls page units (setting 154, email-call-unit-dispatch-plan.md).
		/// <summary>An <see cref="EmailCallUnitDispatchModes"/> value.</summary>
		public int EmailCallUnitDispatchMode { get; set; }
		/// <summary>The chosen units, for <see cref="EmailCallUnitDispatchModes.SelectedUnits"/>.</summary>
		public List<int> EmailCallUnitDispatchUnitIds { get; set; } = new List<int>();
		/// <summary>The department's units, for the unit picker.</summary>
		public List<Unit> Units { get; set; } = new List<Unit>();

		// Call numbering (setting 115). The next-number row is the sequence a call logged now falls in.
		public string CallNumberPattern { get; set; }
		public int CallNumberSequenceWidth { get; set; }
		public bool CallNumberApplyFloorToProposedScope { get; set; }
		public string CallNumberSettingsRevision { get; set; }
		public string CallNumberScopeKey { get; set; }
		public string CallNumberNextNumber { get; set; }
		public int CallNumberCurrentNextSequence { get; set; }
		public CallNumberResetPeriod CallNumberResetPeriod { get; set; }
		public int? CallNumberNextSequence { get; set; }
		/// <summary>Department-local now, for the pattern preview.</summary>
		public System.DateTime CallNumberPreviewDate { get; set; }
		/// <summary>The day the numbering year starts (January 1 unless the department numbers calls by a fiscal year) and which year names it.</summary>
		public int CallNumberYearStartMonth { get; set; }
		public int CallNumberYearStartDay { get; set; }
		public int CallNumberYearLabel { get; set; }
		/// <summary>The year a call logged now falls in, for the renumber button and the hints beside the next number. Shown only, never posted back.</summary>
		public CallNumberYearStatus CallNumberYear { get; set; } = new CallNumberYearStatus();
		public string ErrorMessage { get; set; }
	}
}
