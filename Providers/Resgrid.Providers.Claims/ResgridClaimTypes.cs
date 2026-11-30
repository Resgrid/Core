namespace Resgrid.Providers.Claims
{
	public static class ResgridClaimTypes
	{
		public static class Actions
		{
			// Basic Actions
			public const string View = "View";
			public const string Create = "Create";
			public const string Update = "Update";
			public const string Delete = "Delete";

			// Records (RMS) lifecycle actions (Identifier Allocation Registry section 4.2). Each is paired
			// with a ResgridResources policy in BOTH Startup.cs files and both ClaimsAuthorizationHelper copies.
			public const string Review = "Review";
			public const string Approve = "Approve";
			public const string Finalize = "Finalize";
			public const string Submit = "Submit";
			public const string Amend = "Amend";
			public const string Void = "Void";
			public const string Export = "Export";
			public const string Publish = "Publish";
			public const string Share = "Share";
			public const string Reassign = "Reassign";
			/// <summary>RMS-5: administer prevention data (occupancies, inspections, hydrants, permits, CRR).</summary>
			public const string PreventionAdmin = "PreventionAdmin";
			/// <summary>Configure a feature's catalog/rules/settings (Phase D certification setup).</summary>
			public const string Setup = "Setup";
			/// <summary>Reconcile an external system's invoice / payment against local records (Cal OES MARS, Phase C-M3).</summary>
			public const string Reconcile = "Reconcile";
			/// <summary>Incident Back Office (registry §4C): place a resource order or agreement call.</summary>
			public const string Order = "Order";
			/// <summary>Incident Back Office (registry §4C): record a financial obligation.</summary>
			public const string Commit = "Commit";
			/// <summary>Incident Back Office (registry §4C): supervisor certification of time.</summary>
			public const string Certify = "Certify";
			/// <summary>Protocols P1/P2 (permission 130): assign and manage read-and-sign acknowledgments.</summary>
			public const string Assign = "Assign";
			/// <summary>Round 7B (permission 135, Training resource): record that members completed a training they took together.</summary>
			public const string RecordCompletions = "RecordCompletions";
		}

		public static class Memberships
		{
			// Memberships
			public const string Departments = "DepartmentMemberships";
			public const string Groups = "GroupMemberships";
		}

		public static class Data
		{
			// Memberships
			public const string TimeZone = "TimeZone";
			public const string DisplayName = "DisplayName";
			public const string UserId = "UserId";

			/// <summary>
			/// Claim added to service-account tokens (client_credentials, system API keys)
			/// so downstream controllers can identify them as non-user principals that bypass
			/// per-user authorization checks and support cross-department operation.
			/// </summary>
			public const string ServiceAccount = "ServiceAccount";

			/// <summary>
			/// Records (RMS): the purpose named by the system principal's configured Record grant
			/// (Identifier Allocation Registry section 4.4). Present only on system-principal tokens that
			/// carry a grant, so its presence is what marks a Record read as non-user; the value is written
			/// to the Record access audit. A user principal never carries this claim.
			/// </summary>
			public const string RecordGrantPurpose = "RecordGrantPurpose";
		}

		public static class Resources
		{
			public const string WorkOrder = "WorkOrder";
			public const string Invoicing = "Invoicing";
			public const string Certifications = "Certifications";
			public const string Deployments = "Deployments";
			public const string TimeReports = "TimeReports";
			public const string Bids = "Bids";
			public const string ServiceContracts = "ServiceContracts";
			/// <summary>Cal OES MARS cost recovery (Workforce & Business Operations plan, C-M3; permission 79).</summary>
			public const string MutualAidReimbursement = "MutualAidReimbursement";
			/// <summary>Department Import &amp; Migration workspace (permission 72, wizard plan section 5.1).</summary>
			public const string DepartmentImport = "DepartmentImport";
			/// <summary>Import third-party history into Records (permission 73; RMS owns enforcement).</summary>
			public const string RecordImports = "RecordImports";
			/// <summary>Workforce & Business Operations plan, Phase E (permissions 74-78): employer / establishments / workers / employments.</summary>
			public const string Workforce = "Workforce";
			public const string WorkforceCompensation = "WorkforceCompensation";
			public const string InternalCosts = "InternalCosts";
			public const string PayDataReporting = "PayDataReporting";
			public const string Checklist = "Checklist";
			public const string ChecklistResults = "ChecklistResults";
			/// <summary>Workforce Pro tasks (permission 139 Manage tasks, SM10): run the task board and manage others' tasks.</summary>
			public const string DepartmentTasks = "DepartmentTasks";
			// Incident Back Office (permissions 80-110 and 120-124, registry §4C). No IncidentRecord resource: records are RMS's.
			public const string IncidentBackOffice = "IncidentBackOffice";
			public const string IncidentPosition = "IncidentPosition";
			public const string IncidentParticipant = "IncidentParticipant";
			public const string IncidentParticipantSensitive = "IncidentParticipantSensitive";
			public const string IncidentRequest = "IncidentRequest";
			public const string IncidentFacility = "IncidentFacility";
			public const string IncidentLodging = "IncidentLodging";
			public const string IncidentLodgingDetail = "IncidentLodgingDetail";
			public const string IncidentFeeding = "IncidentFeeding";
			public const string IncidentService = "IncidentService";
			public const string IncidentGroundSupport = "IncidentGroundSupport";
			public const string IncidentComms = "IncidentComms";
			public const string Vendor = "Vendor";
			public const string VendorProtected = "VendorProtected";
			public const string IncidentProcurement = "IncidentProcurement";
			public const string IncidentBudget = "IncidentBudget";
			public const string IncidentTime = "IncidentTime";
			public const string IncidentCost = "IncidentCost";
			public const string IncidentClaim = "IncidentClaim";
			public const string IncidentClaimProtected = "IncidentClaimProtected";
			public const string IncidentIap = "IncidentIap";
			public const string CoordinationBoard = "CoordinationBoard";
			// Resources
			public const string Department = "Department";
			public const string Personnel = "Personnel";
			public const string Call = "Call";
			public const string Log = "Log";
			public const string Action = "Action";
			public const string Staffing = "Staffing";
			public const string Unit = "Unit";
			public const string Group = "Group";
			public const string UnitLog = "UnitLog";
			public const string Messages = "Messages";
			public const string Role = "Role";
			public const string Profile = "Profile";
			public const string Reports = "Reports";
			public const string GenericGroup = "GenericGroup";
			public const string Documents = "Documents";
			public const string Notes = "Notes";
			public const string Schedule = "Schedule";
			public const string Shift = "Shift";
			public const string Training = "Training";
			public const string PersonalInfo = "PII";
			public const string Inventory = "Inventory";
			public const string Command = "Command";
			public const string Connect = "Connect";
			public const string Protocols = "Protocols";
			public const string Forms = "Forms";
			public const string Voice = "Voice";
			public const string CustomStates = "CustomStates";
			public const string Contacts = "Contacts";
			public const string Workflow = "Workflow";
			public const string WorkflowCredential = "WorkflowCredential";
			public const string WorkflowRun = "WorkflowRun";
			public const string Sso = "Sso";
			public const string Scim = "Scim";
			public const string Udf = "Udf";
			public const string Route = "Route";
			public const string CommunicationTest = "CommunicationTest";
			public const string WeatherAlert = "WeatherAlert";

			// Records (RMS) resources (Identifier Allocation Registry section 4.2).
			public const string Record = "Record";
			public const string RecordLegacy = "RecordLegacy";
			public const string RecordRestricted = "RecordRestricted";
			public const string RecordDefinition = "RecordDefinition";
			public const string RecordReport = "RecordReport";
			public const string RecordDisclosure = "RecordDisclosure";
			public const string RecordLegalHold = "RecordLegalHold";
		}

		public static string CreateDepartmentClaimTypeString(int departmentId)
		{
			//return string.Format("{0}/{1}", Resources.Department, departmentId);
			return Resources.Department;
		}

		public static string CreateGroupClaimTypeString(int groupId)
		{
			return string.Format("{0}/{1}", Resources.Group, groupId);
		}
	}
}
