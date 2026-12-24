namespace Resgrid.Model
{
	public enum DepartmentSettingTypes
	{
		BigBoardMapZoomLevel = 1,
		BigBoardPageRefresh = 2,
		BigBoardMapCenterAddress = 3,
		BigBoardHideUnavailable = 4,
		BigBoardMapCenterGpsCoordinates = 5,
		RssFeedKeyForActiveCalls = 6,
		StripeCustomerId = 7,
		TestEnabled = 8,
		DisabledAutoAvailable = 9,
		TextToCallNumber = 10,
		TextToCallImportFormat = 11,
		TextToCallSourceNumbers = 12,
		EnableTextToCall = 13,
		EnableTextCommand = 14,
		InternalDispatchEmail = 15,
		UpdateTimestamp = 16,
		BrainTreeCustomerId = 17,
		PersonnelSortOrder = 18,
		UnitsSortOrder = 19,
		CallsSortOrder = 20,
		PersonnelListStatusSortOrder = 21,
		DispatchShiftInsteadOfGroup = 22,
		AutoSetStatusForShiftDispatchPersonnel = 23,
		ShiftCallDispatchPersonnelStatusToSet = 24,
		ShiftCallReleasePersonnelStatusToSet = 25,
		AllowSignupsForMultipleShiftGroups = 26,
		StaffingSuppressStaffingLevels = 27,
		MappingPersonnelLocationTTL = 28,
		MappingUnitLocationTTL = 29,
		MappingPersonnelAllowStatusWithNoLocationToOverwrite = 30,
		MappingUnitAllowStatusWithNoLocationToOverwrite = 31,
		ModuleSettings = 32,
		UnitDispatchAlsoDispatchToAssignedPersonnel = 33,
		UnitDispatchAlsoDispatchToGroup = 34,
		PersonnelOnUnitSetUnitStatus = 35,
		Require2FAForAdmins = 36,
		PaddleCustomerId = 37,
		CheckInTimersAutoEnableForNewCalls = 38,
		WeatherAlertsEnabled = 39,
		WeatherAlertMinimumSeverity = 40,
		WeatherAlertAutoMessageSeverity = 41,
		WeatherAlertCallIntegration = 42,
		WeatherAlertCacheMinutes = 43,
		WeatherAlertAutoMessageSchedule = 44,
		WeatherAlertExcludedEvents = 45,
		MappingUseMapboxOverride = 46,
		MappingMapboxStyleUrl = 47,
		MappingMapboxAccessToken = 48,
		TtsLanguage = 49,
		UnitCallDispatchStatusToSet = 50,
		UnitCallReleaseStatusToSet = 51,
		UnitCallStatusOverridesByUnitType = 52,
		/// <summary>RETIRED: modern notification sounds are on for every department and user. Nothing reads or writes it; the value stays so existing rows remain identifiable.</summary>
		EnableModernNotifications = 53,
		ForceChatbotSecurityPin = 54,
		HardwareTrackingStaleAfterSeconds = 55,
		HardwareTrackingMobileFallbackEnabled = 56,
		HardwareTrackingLocationRetentionDays = 57,
		DispatchRecommendationMode = 58,
		DispatchRecommendationAutoDispatch = 59,
		DispatchRecommendationConfig = 60,

		/// <summary>
		/// ProtoBuf-serialized <see cref="NewCallFieldPolicy"/>: which built-in new-call fields a
		/// department shows, and which it requires before a call can be created.
		/// </summary>
		NewCallFieldPolicy = 61,

		/// <summary>
		/// ProtoBuf-serialized <see cref="UnitStatusThresholds"/>: how long a unit may sit in a status
		/// before the board highlights it.
		/// </summary>
		UnitStatusThresholds = 62,

		/// <summary>
		/// When enabled, department and group administrators cannot choose a member's new password.
		/// Their reset action sends the member the hardened, single-use password recovery link instead.
		/// </summary>
		RequirePasswordResetViaEmail = 63,

		/// <summary>
		/// ProtoBuf-serialized <see cref="Onboarding.DepartmentImportConfig"/>: the department's Import &amp; Migration policy
		/// (retention, second approver, default write mode, support-grant length). Registry section 4A; 84 is reserved for
		/// Phase 4 connector configuration. Missing = the plan defaults.
		/// </summary>
		DepartmentImportConfig = 83,

		// -- Records (RMS) block 70-77 -- Identifier Allocation Registry section 3.4. 64-69 is the
		// cross-plan buffer and must not be taken here. All are edited from the Records Settings screen
		// (RMS plan section 4.9); RecordsActivatedOn is deliberately NOT a setting (RmsDepartmentCutover).

		/// <summary>Cached scalar: default <see cref="RmsLifecyclePreset"/> for new department-owned definitions (locked definitions keep their own).</summary>
		RecordsDefaultLifecyclePreset = 70,

		/// <summary>Cached scalar: review-due target in hours; a per-definition override wins.</summary>
		RecordsReviewDueHours = 71,

		/// <summary>ProtoBuf-serialized <see cref="RecordsNumberingConfig"/>: department-wide numbering defaults applied when a definition declares none.</summary>
		RecordsNumberingConfig = 72,

		/// <summary>ProtoBuf-serialized <see cref="RecordsSearchConfig"/>: index scope and the protected degrade mode.</summary>
		RecordsSearchConfig = 73,

		/// <summary>ProtoBuf-serialized <see cref="RecordsRetentionPolicy"/>: department default years plus per-definition overrides (0 = permanent).</summary>
		RecordsRetentionPolicy = 74,

		/// <summary>Cached scalar <see cref="RecordsGroupVisibilityMode"/>: DepartmentWide (0, default) or GroupScoped (1). v1 is on/off only.</summary>
		RecordsGroupVisibilityMode = 75,

		/// <summary>ProtoBuf: RESERVED, unused in v1. Becomes the per-anchor group-scope toggle later without a new value.</summary>
		RecordsGroupScopeConfig = 76,

		/// <summary>ProtoBuf-serialized <see cref="RecordsDisclosureConfig"/>: public-records statutory clock, default redaction profile, release approver. RMS-3.</summary>
		RecordsDisclosureConfig = 77,

		/// <summary>
		/// ProtoBuf-serialized <see cref="GroupDispatchScopeConfig"/>: whether dispatch views are scoped to the
		/// user's group subtree, and which personnel roles stay department-wide while it is on.
		/// </summary>
		GroupDispatchScopeConfig = 78,

		/// <summary>Declared, reviewed administrative operating profile; registry section 4G.</summary>
		DepartmentOperatingProfile = 110,

		/// <summary>
		/// Cached scalar, Records Settings screen: "false" turns off this department's NERIS workflows (guided NERIS
		/// sections, NERIS validation, submission and the NERIS setup screens). A missing row means on. The rest of
		/// Records is untouched, and the NERIS profile, crosswalks and submission history are kept for re-enabling.
		/// </summary>
		RecordsNerisWorkflowsEnabled = 111,

		/// <summary>
		/// Cached scalar <see cref="MapStyleTypes"/>: the Mapbox base map every map surface (website and all
		/// apps) shows in a light theme. Missing = Automatic (Streets). Edited on the Mapping Settings screen.
		/// </summary>
		MappingMapStyle = 112,

		/// <summary>
		/// Cached scalar <see cref="MapStyleTypes"/>: the base map the apps show in a dark theme. Missing =
		/// Automatic, which pairs with <see cref="MappingMapStyle"/> (see <see cref="MapStylePresets.ResolveNightStyle"/>).
		/// </summary>
		MappingMapStyleNight = 113,

		/// <summary>
		/// Cached scalar, Dispatch Settings screen: "true" makes the Unit and Responder apps set a status with a
		/// two-second press and hold instead of a tap followed by Next/Submit. Missing = false (tap).
		/// </summary>
		StatusHoldToConfirm = 114,

		/// <summary>
		/// ProtoBuf-serialized <see cref="CallNumberingConfig"/>: the department's call number pattern and sequence digits,
		/// edited on the Call Settings screen. Missing = the legacy "26-153" numbers. The sequences themselves are counted
		/// in CallNumberSequences.
		/// </summary>
		CallNumberingConfig = 115,

		/// <summary>
		/// Cached scalar, Dispatch Settings screen: "true" closes an active call when the last unit dispatched to it reports
		/// back in service or out of service (status base type of the Available or Unavailable class). Only units count; a
		/// call with no unit dispatched, a call under an active incident command, or a unit that has not reported since its
		/// dispatch keeps the call open. Missing = false (dispatchers close calls).
		/// </summary>
		CloseCallWhenUnitsClear = 116,

		/// <summary>
		/// ProtoBuf-serialized <see cref="DocumentNumberingConfig"/>: the department's own number patterns for work orders,
		/// invoices, bids and daily time reports, and the day their numbering year starts (Department -> Document Numbering).
		/// Missing = the built-in numbers. Custom sequences are counted in DocumentNumberSequences.
		/// </summary>
		DocumentNumberingConfig = 117,

		/// <summary>
		/// ProtoBuf-serialized <see cref="DepartmentTerminologyConfig"/>: the department's own names for modules and built-in
		/// record types (Department -> Terminology), e.g. "Incident" for Run. Missing = the shipped names. Labels only.
		/// </summary>
		DepartmentTerminology = 118,

		/// <summary>
		/// ProtoBuf-serialized <see cref="DispatchResponseCodesConfig"/>: the department's optional response code catalog
		/// (a category per proposed resource, e.g. "Code 3") and whether crews see the codes (Dispatch Settings). Missing =
		/// no codes; the feature is invisible.
		/// </summary>
		DispatchResponseCodes = 119,

		// -- Incident Back Office (registry section 4C; plan §16) -- 85-87 LI-A, 88-95 LI-B, 96-102 LI-C (unnamed values
		// stay reserved), and LI-D at 120 because 114-119 were taken by other work. Each holds a JSON policy object read
		// through IIncidentBackOfficeSettingsService; missing = the documented defaults.

		/// <summary>LI-A: <see cref="IncidentLogistics.IncidentBackOfficeDefaults"/> — staleness window, default currency and measurement, exercise defaults.</summary>
		IncidentBackOfficeDefaults = 85,
		/// <summary>LI-A: <see cref="IncidentLogistics.IncidentEnrollmentPolicy"/> — Off / Suggest / AutoDraft and the unregistered forecast band.</summary>
		IncidentEnrollmentPolicy = 86,
		/// <summary>LI-A: <see cref="IncidentLogistics.IncidentNotificationRoutingPolicy"/> — default position codes per notice 35-44 and 49.</summary>
		IncidentNotificationRouting = 87,
		/// <summary>LI-B: <see cref="IncidentLogistics.IncidentForecastPolicy"/> — contingency, coefficients, predicted-timeout policy, replacement lead time.</summary>
		IncidentForecastPolicy = 88,
		/// <summary>LI-B: <see cref="IncidentLogistics.IncidentAssignmentRulePolicy"/> — maximum time allowance and work/rest rule pack.</summary>
		IncidentAssignmentRulePolicy = 89,
		/// <summary>LI-B: <see cref="IncidentLogistics.IncidentVendorPolicy"/> — verification interval and capacity-hold expiry window.</summary>
		IncidentVendorPolicy = 90,
		/// <summary>LI-B: <see cref="IncidentLogistics.IncidentSelfServicePolicy"/> — link lifetime and the one-time-code rule.</summary>
		IncidentSelfServicePolicy = 91,
		/// <summary>LI-C: <see cref="IncidentLogistics.IncidentFinancePolicy"/> — intake sender policy, single-person operation, cost thresholds.</summary>
		IncidentFinancePolicy = 96,
		/// <summary>LI-C: <see cref="IncidentLogistics.IncidentRetentionPolicy"/> — retention windows per entity class (plan §18).</summary>
		IncidentRetentionPolicy = 97,
		/// <summary>LI-D (registry 120; 114 was taken): <see cref="IncidentLogistics.CoordinationBoardDefaults"/> — default lane staleness and alarm policy.</summary>
		CoordinationBoardDefaults = 120,
		/// <summary><see cref="ShiftTradeApproverSettings"/> — who may pick the applicant for (and approve) a shift trade request.</summary>
		ShiftTradeApprovers = 121,

		/// <summary>
		/// ProtoBuf-serialized <see cref="MappingNavigationConfig"/>: in-app navigation defaults (voice, units, arrival radius,
		/// On Scene prompt, avoid options) and the route deviation threshold (Mapping settings). Missing = the documented defaults.
		/// </summary>
		MappingNavigationConfig = 122,

		/// <summary>
		/// ProtoBuf-serialized <see cref="OfflineMapPacksConfig"/>: the maximum response area the apps download at full detail
		/// (size-limited on save), included data, download policy, incident and route-corridor packs, refresh (Mapping
		/// settings). Missing = the defaults and the fallback area.
		/// </summary>
		OfflineMapPacksConfig = 123,

		/// <summary>
		/// ProtoBuf-serialized <see cref="Model.DispatchRenotifyConfig"/>: re-notify dispatched personnel and units until they acknowledge
		/// the call by setting any status (Dispatch Settings). Missing = off. Interval and retries are locked at 5 minutes and 3
		/// while <c>DispatchConfig.RenotifyTimingLocked</c> is on.
		/// </summary>
		DispatchRenotifyConfig = 124,

		/// <summary>
		/// ProtoBuf-serialized <see cref="Model.MappingProviderOverrides"/>: the department's own routing, live traffic and
		/// geocoding accounts, used before the system defaults (Mapping Settings). Keys are encrypted per department. Missing =
		/// system defaults.
		/// </summary>
		MappingProviderOverrides = 125,

		/// <summary>
		/// Cached scalar, Dispatch Settings screen: "true" turns on transport destination checks (<see cref="TransportDestinationRules"/>).
		/// When a unit reports a Transporting or At Hospital status to a destination POI other than its call's assigned
		/// destination, the apps require a reason (the status note) and Resgrid adds a call note recording the change. Missing =
		/// false (the apps still pre-select the call's destination and show the difference, nothing is required or recorded).
		/// </summary>
		TransportDestinationChecks = 126,

		/// <summary>
		/// ProtoBuf <see cref="DestinationSuggestionConfig"/>, Mapping → Destination Rules: whether the call form and the apps
		/// suggest (and optionally fill in) the best destination from the department's <see cref="DestinationRule"/>s, and the
		/// near-tie window for preferred capabilities. Missing = off.
		/// </summary>
		DestinationSuggestions = 127,

		/// <summary>
		/// ProtoBuf <see cref="DispatcherDeskConfig"/>, Shifts → Dispatcher Desk Settings: routing pending/scheduled calls and
		/// inbound texts, phone calls, emails and chats to on-duty dispatchers in the Dispatch app, overflow handling, what an
		/// emailed dispatch becomes (dispatched / pending / Enhanced AI), break reminders and auto return. Missing = desk off and
		/// emailed calls dispatch at once. Read through <c>IDispatcherDeskConfigService</c> (its own cache key).
		/// </summary>
		DispatcherDeskConfig = 128,

		/// <summary>
		/// Bool, Shifts → Shift Settings: members may sign themselves up for a shift group even when every slot its roles
		/// offer (Required + Optional) is taken. They still need one of the group's roles. Missing = false (sign-ups stop at
		/// the group's slots). See <see cref="ShiftSignupEligibility"/>.
		/// </summary>
		AllowShiftOverSignup = 129,

		/// <summary>
		/// ProtoBuf <see cref="EmailCallUpdateConfig"/>, Department → Call Settings ("Updates from your CAD"): an inbound dispatch email
		/// carrying the CAD call ID of a call Resgrid already has updates, closes or cancels that call instead of creating a new one,
		/// with per-field policies and a re-page rule. Missing = off, except the formats with a built-in preset
		/// (<see cref="EmailCallUpdatePresets"/>). Read through <c>IDepartmentSettingsService.GetEmailCallUpdateConfigAsync</c>.
		/// </summary>
		EmailCallUpdates = 130,

		/// <summary>
		/// ProtoBuf <see cref="EmailLabeledFieldsConfig"/>, Department → Call Settings: the labels the department's CAD writes in front
		/// of each value, for the <see cref="CallEmailTypes.LabeledFields"/> email format. Missing = no labels.
		/// </summary>
		EmailLabeledFields = 131,

		/// <summary>
		/// ProtoBuf <see cref="ProtocolLibrarySettings"/>, Protocols → Settings (P1): signature levels raised above the floors (passkey for
		/// approvals, step-up for read-and-sign), the default review interval, and per-kind retention and a department-wide legal hold for
		/// superseded and retired versions. Missing = the floors, no default interval, keep every version.
		/// </summary>
		ProtocolLibrarySettings = 134,

		/// <summary>
		/// ProtoBuf <see cref="TrainingRecordSettings"/>, Trainings → Records settings (Training T1): rounding of calendar
		/// check-in/out hours, whether members may submit outside certificates, and the default record retention. Missing = no
		/// rounding, submissions on, no minimum retention. Read through <c>IDepartmentSettingsService.GetTrainingRecordSettingsAsync</c>.
		/// </summary>
		TrainingRecordSettings = 135,

		/// <summary>
		/// ProtoBuf <see cref="KnowledgeSettings"/>, Knowledge → Settings (K1): whether the Documents module joins the department's knowledge
		/// corpus (opt-in) and the department's dosing tool link for answers that quote a dose. Missing = Documents not indexed, no dosing link.
		/// Read through <c>IAiKnowledgeService.GetSettingsAsync</c>.
		/// </summary>
		KnowledgeSettings = 139,

		/// <summary>
		/// ProtoBuf <see cref="WellnessSettings"/>, Personnel → Wellness settings (§13b WL0): the wellness officer role, the peer
		/// support team's certification type and the exposure retention in years (never below 30). Missing = no officer, no team,
		/// 30 years. Read through <c>IDepartmentSettingsService.GetWellnessSettingsAsync</c>.
		/// </summary>
		WellnessSettings = 141,

		/// <summary>
		/// ProtoBuf <see cref="LearningRequirementSettings"/>, Trainings → Programs → Settings (T3, LMS): training-backed enforcement on or
		/// off (off by default; each requirement still opts in), the blast-radius share a sweep may remove of a role's holders (R-L11,
		/// default 20%) and the default at-risk window. Missing = off, 20%, 14 days. Read through <c>ILmsRequirementService.GetSettingsAsync</c>.
		/// </summary>
		LearningRequirementSettings = 143,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Lms.LmsProgramSettings"/>, Trainings → Programs → Settings (LMS, T3 round 4C): training request approval
		/// steps and currency, and building-familiarization credit from Records. Missing = supervisor and training officer approve, USD, no
		/// familiarization credit. Read through <c>ILmsProgramSettingsService.GetAsync</c>.
		/// </summary>
		LmsProgramSettings = 144,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Lms.LmsSkillSettings"/>, Trainings → Skills → Settings (LMS, T4 round 5C): how skill evaluation and
		/// task book notices are delivered (immediately, or as a daily or weekly digest at a department-local hour) and who receives them.
		/// Missing = immediate notices to the evaluated members and the department admins. Read through <c>ILmsSkillSettingsService.GetAsync</c>.
		/// </summary>
		LmsSkillSettings = 146,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Lms.LmsStandardsSettings"/>, Trainings → Standards → xAPI (LMS, T5 round 6C): whether xAPI statements
		/// go to an external LRS, its endpoint and basic-auth key, the secret (encrypted for the department) and whether the actor may be the
		/// member's e-mail address. Missing = off. Read through <c>ILmsXapiService.GetSettingsAsync</c>.
		/// </summary>
		LmsStandardsSettings = 147,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Lms.LmsCeReportingSettings"/>, Trainings → Programs → CE reporting (LMS, T5 round 6D): the department's
		/// CAPCE provider number and name, the certification types that hold the state license, NREMT registration and National EMS ID, the CE
		/// Broker provider number, and per-exporter column maps. Missing = no CAPCE file, empty identifier columns, default columns. Read
		/// through <c>ILmsCeExportService.GetSettingsAsync</c>.
		/// </summary>
		LmsCeReportingSettings = 148,

		/// <summary>
		/// JSON <see cref="Resgrid.Model.ContentSetSettings"/>, Protocols → Sets (Protocols P5 / Training T5, round 10 A3): the local time of
		/// day accepted protocol and course set updates go into force (default 07:00, so nothing changes mid-shift by surprise) and whether the
		/// department's set managers are told when an update arrives. Missing = 07:00, notify. Read through
		/// <c>IContentSetService.GetSettingsAsync</c>.
		/// </summary>
		ContentSetSettings = 151,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Security.DepartmentStepUpPolicy"/>, Security → Step-up verification (owner decision 2026-11-26):
		/// per area (signatures, read-and-sign, approvals, protected data) whether step-up is optional and whether SSO or password re-entry
		/// is allowed besides a second factor. Missing or unreadable = today's behaviour (required where it was, second factor only). Read
		/// through <c>IStepUpPolicyService.GetRulesAsync</c>; never cached, so a tightening applies at once.
		/// </summary>
		StepUpPolicy = 153,

		/// <summary>
		/// ProtoBuf <see cref="EmailCallUnitDispatchConfig"/>, Department → Call Settings (email-call-unit-dispatch-plan.md): whether a call
		/// created from a dispatch email (department address, group address, mailbox importer) that has no unit after its format and run
		/// cards also pages units — all the address covers, or chosen ones — skipping units out of service or on another call. Missing or
		/// unreadable = Off (today). Read through <c>IDepartmentSettingsService.GetEmailCallUnitDispatchConfigAsync</c>.
		/// </summary>
		EmailCallUnitDispatch = 154,

		/// <summary>
		/// ProtoBuf <see cref="ShiftStaffingAutomationConfig"/>, Shifts → Staffing Automation (shifts plan §13, slice SA): set a member's
		/// staffing when a shift day they are rostered on starts and again when it ends — all shifts or chosen ones, start and end
		/// targets as meanings or options, lead and lag minutes, protected meanings and a holdover while on a call. Missing or
		/// unreadable = off. Read through <c>IDepartmentSettingsService.GetShiftStaffingAutomationConfigAsync</c>.
		/// </summary>
		ShiftStaffingAutomation = 155,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.Roster.ShiftRosterPolicy"/>, Shifts → Roster Settings (shifts plan §4.3, SM1): whether static
		/// (unit) shift crews count as on duty (D6), the seat qualification mode (Warn by default, D10) and whether day views check
		/// overlaps. Missing or unreadable = defaults (static crews on duty, D6 decided 2026-12-07; Warn; overlaps checked). Read through
		/// <c>IDepartmentSettingsService.GetShiftRosterPolicyAsync</c>.
		/// </summary>
		ShiftRosterPolicy = 156,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.VacancyDeliveryPolicy"/>, Shifts → Callbacks → Delivery (shifts plan §4.10, SM5): default channels,
		/// whether SMS and voice are allowed, wave size and minutes, offer minutes, quiet hours, per-campaign and monthly SMS/voice caps
		/// (counts; D2 bills at the existing message rates), automatic vacancies from time off, the analyzer and deployments, and the
		/// unfilled alert lead. Missing or unreadable = defaults (push only). Read through
		/// <c>IDepartmentSettingsService.GetVacancyDeliveryPolicyAsync</c>.
		/// </summary>
		VacancyDeliveryPolicy = 157,

		/// <summary>
		/// ProtoBuf <see cref="Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy"/>, Shifts → Notification Settings (shifts plan SM1,
		/// SF-19): whether members may take a daily digest and when it goes, department quiet hours for shift notices, approver roles, the
		/// reminder lead before a shift day starts and whether shift notices skip the staffing-level suppression. Missing or unreadable =
		/// defaults (digest allowed at 18:00, no quiet hours, reminders 60 minutes ahead). Read through
		/// <c>IDepartmentSettingsService.GetShiftNotificationPolicyAsync</c>.
		/// </summary>
		ShiftNotificationPolicy = 158,

		/// <summary>
		/// Present (value "1") while a department made through sign up waits for the member who registered it to verify their email
		/// address (VerificationConfig.RequireVerifiedEmailToActivateNewDepartments); removed when it is activated. Missing = active,
		/// which is every department made before this existed. Read through <c>IDepartmentActivationService</c>, never directly.
		/// </summary>
		PendingEmailActivation = 159,

		/// <summary>
		/// ProtoBuf-serialized <see cref="CallMapLayersConfig"/>, Mapping → Layers → Layers on call maps: which map layers, and
		/// whether hydrants, the call maps start with. Missing = as on the other maps. Read through
		/// <c>IDepartmentSettingsService.GetCallMapLayersAsync</c>.
		/// </summary>
		CallMapLayers = 160,

		/// <summary>
		/// "true"/"false", Dispatch Settings → Page external resources: whether units and people in external groups
		/// (<see cref="DepartmentGroup.IsExternal"/>) are paged about calls like everyone else. Missing = false: they are recorded
		/// and shown on the call, and dispatchers contact their organization themselves. Read through
		/// <c>IDepartmentSettingsService.GetPageExternalResourcesAsync</c>; who it holds back is worked out by
		/// <c>IExternalResourcePagingService</c>.
		/// </summary>
		PageExternalResources = 161,
	}
}
