namespace Resgrid.Model
{
	/// <summary>
	/// Well-known feature flag keys consumed by application code. Keys are matched case-insensitively by
	/// <see cref="Services.IFeatureToggleService"/>. When adding a key here, seed a matching flag row via a
	/// migration (see M0072) so the flag is immediately manageable from the admin UI/API.
	/// </summary>
	public static class FeatureFlagKeys
	{
		public const string AdminSetup = "Admin.Setup";
		public const string AdminAssist = "Admin.Assist";
		public const string AiAdminAssist = "Ai.AdminAssist";
		/// <summary>Enhanced AI operator rollout and kill switch for every model call (seeded off by M0237). The purchase is the PlanAddonTypes.EnhancedAi entitlement; the Admin Assist free allowance still needs this flag.</summary>
		public const string AiEnhanced = "Ai.Enhanced";
		/// <summary>Enhanced AI child: conversational LLM fallback and incident Q&amp;A. Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiAssistant = "Ai.Assistant";
		/// <summary>Enhanced AI child: incident report, after-action, ICS-201 and call-brief drafts. Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiNarratives = "Ai.Narratives";
		/// <summary>Enhanced AI child: department knowledge answers with citations. Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiKnowledge = "Ai.Knowledge";
		/// <summary>Enhanced AI child: hybrid semantic search beside Lucene (Phase 2, ai-dispatch card). Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiSearch = "Ai.Search";
		/// <summary>Enhanced AI child: dispatch audio and PTT transcription (Phase 2, ai-dispatch card). Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiVoice = "Ai.Voice";
		/// <summary>Enhanced AI child: analytics questions mapped to typed RecordsAnalyticsQuery contracts. Requires Ai.Enhanced. Seeded off by M0238.</summary>
		public const string AiAnalytics = "Ai.Analytics";
		/// <summary>AI dispatch (CallEmailTypes.AI). Requires Ai.Enhanced and the Enhanced AI add-on; Enrich mode only until the ai-dispatch GPU is in service. Seeded off by M0240.</summary>
		public const string AiDispatchTemplate = "Dispatch.AiTemplate";
		/// <summary>Enhanced AI child: destination advice from the call's nature, note and call notes, with change suggestions. Requires Ai.Enhanced. Seeded off by M0323.</summary>
		public const string AiDestinationAdvice = "Ai.DestinationAdvice";
		/// <summary>Enhanced AI child: intake messages (SMS, email, chat, webhook) saved as pending calls are filled in by the model. Requires Ai.Enhanced. Seeded off by M0323.</summary>
		public const string AiIntake = "Ai.Intake";
		/// <summary>Enhanced AI child: voice intake on the department's dedicated number. Requires Ai.Enhanced. Seeded off by M0323.</summary>
		public const string AiVoiceIntake = "Ai.VoiceIntake";
		/// <summary>Intake channels (SMS, email, chat, webhook → pending calls) operator rollout. Seeded off by M0323.</summary>
		public const string IntakeChannels = "Intake.Channels";
		/// <summary>Dedicated Number add-on card and checkout (PlanAddonTypes.DedicatedNumber). Seeded off by M0323.</summary>
		public const string IntakeDedicatedNumber = "Intake.DedicatedNumber";
		/// <summary>Free checklists rollout gate. Independent of paid plans and Maintenance.WorkOrders. Seeded off by M0189.</summary>
		public const string ChecklistsSystem = "Checklists.System";

		/// <summary>Maintenance and work orders rollout gate. Also requires a Readiness Pro entitlement. Seeded off by M0189.</summary>
		public const string MaintenanceWorkOrders = "Maintenance.WorkOrders";

		/// <summary>Fire protection (Industrial ERT G3: impairments and fire watches) rollout gate. Also requires Readiness Pro (Maintenance.WorkOrders and the add-on). Seeded off by M0424.</summary>
		public const string ReadinessFireWatch = "Readiness.FireWatch";

		/// <summary>Public conditions page (lifeguard use case G1) rollout and kill switch: staff screens, the anonymous page, embed and feed. Seeded off by M0435.</summary>
		public const string PublicConditions = "Public.Conditions";

		/// <summary>
		/// Routes inbound Twilio SMS through the new chatbot ingress pipeline. When off (globally or for a
		/// specific department) the original text-command handling in TwilioController is used instead.
		/// </summary>
		public const string ChatbotTwilioTextIntegration = "Chatbot.TwilioTextIntegration";

		/// <summary>
		/// Gates the realtime chat system (channels, DMs, incident chat, chatbot conversation) across the
		/// API, web UI and mobile apps. Free for all plans; used for staged rollout only. Seeded by M0108.
		/// </summary>
		public const string ChatSystem = "Chat.System";

		/// <summary>
		/// Gates the run card dispatch system (run cards, station-based dispatching, closest unit
		/// response, move-up recommendations) across the web UI and API. Seeded by M0116.
		/// </summary>
		public const string DispatchRunCards = "Dispatch.RunCards";

		/// <summary>
		/// Gates conditional run cards (decision graphs, response packages, "any of" targets, response codes, outstanding
		/// requirements and the template gallery) on top of Dispatch.RunCards. Off means cards behave exactly as fixed
		/// cards did before. Seeded off by M0287.
		/// </summary>
		public const string DispatchRunCardConditions = "Dispatch.RunCardConditions";

		/// <summary>
		/// Global admission gate for Advanced Data Protection (ADP) enrollment. When true, any department
		/// with an active paid ADP addon may enroll via the Enrollment Wizard; when false, no new enrollment
		/// commits anywhere (operator platform-wide pause). This flag gates NEW enrollment only — it is never
		/// consulted for runtime encrypt/decrypt behavior, grant issuance, rotation, or opt-out of a
		/// department whose durable DepartmentDataProtectionPolicies.State is already active. Operator-managed,
		/// seeded off and permanent by M0126; ordinary department administrators cannot see or change it.
		/// </summary>
		public const string DepartmentProtectedDataEnrollment = "Security.DepartmentProtectedDataEnrollment";

		/// <summary>
		/// Gates the Records module (RMS), the feature-flagged successor to Logs. Flag off leaves the Logs
		/// module unchanged; flag on shows Records in the Logs sidebar position (never both). Department
		/// activation is a separate, append-only cutover fact on RmsDepartmentCutover; this flag alone never
		/// blocks a legacy Log write. Seeded off by M0152. RMS plan section 4.1.
		/// </summary>
		public const string RecordsSystem = "Records.System";

		/// <summary>Field Records surface in the Responder app. Depends on Records.System. Seeded off by M0152.</summary>
		public const string RecordsFieldResponder = "Records.Field.Responder";

		/// <summary>Field Records surface in the Unit app. Depends on Records.System. Seeded off by M0152.</summary>
		public const string RecordsFieldUnit = "Records.Field.Unit";

		/// <summary>Field Records surface in the IC app. Depends on Records.System. Seeded off by M0152.</summary>
		public const string RecordsFieldIncidentCommand = "Records.Field.IncidentCommand";

		/// <summary>Field Records surface in the Dispatch app. Depends on Records.System. Seeded off by M0152.</summary>
		public const string RecordsFieldDispatch = "Records.Field.Dispatch";

		/// <summary>RMS-5 occupancy/property master and the Contacts pre-plan crosswalk. Depends on Records.System. Seeded off by M0186.</summary>
		public const string RecordsPreventionOccupancy = "Records.Prevention.Occupancy";

		/// <summary>RMS-5 inspection programs, code sets, inspections and violations. Depends on Records.Prevention.Occupancy. Seeded off by M0186.</summary>
		public const string RecordsPreventionInspections = "Records.Prevention.Inspections";

		/// <summary>RMS-5 hydrants and water sources. Depends on Records.System. Seeded off by M0186.</summary>
		public const string RecordsPreventionHydrants = "Records.Prevention.Hydrants";

		/// <summary>RMS-5 permits and plan review. Depends on Records.Prevention.Occupancy. Seeded off by M0186.</summary>
		public const string RecordsPreventionPermits = "Records.Prevention.Permits";

		/// <summary>RMS-5 community risk reduction activities. Depends on Records.System. Seeded off by M0186.</summary>
		public const string RecordsPreventionCrr = "Records.Prevention.Crr";

		/// <summary>RMS-5 investigation cases (restricted, case-level authorization). Depends on Records.System. Seeded off by M0186.</summary>
		public const string RecordsInvestigations = "Records.Investigations";

		/// <summary>RMS-4 optional post-finalization quality review. Depends on Records.System. Seeded off by M0186.</summary>
		public const string RecordsQualityReview = "Records.QualityReview";

		/// <summary>RMS-6 records analytics: response-performance, workload, executive, accreditation and community-risk dashboards over finalized Records. Depends on Records.System. Seeded off by M0187.</summary>
		public const string RecordsAnalytics = "Records.Analytics";

		/// <summary>Unified Search: cross-entity search over the global Lucene index plus the system-functionality command palette. Requires SearchConfig.Enabled in every process. Seeded off by M0208 (registry §4F).</summary>
		public const string SearchUnified = "Search.Unified";

		/// <summary>
		/// Operator-only, per-cluster availability switch for department-connected Stripe payment collection on
		/// invoices (Workforce &amp; Business Operations plan, Phase B2). Prerequisite of Invoicing.OnlinePayments.
		/// Only its global state counts — a department override never enables it — and ordinary department
		/// administrators cannot see or change it (the Security.DepartmentProtectedDataEnrollment pattern). On in the
		/// US cluster at launch, off in the EU cluster. Seeded off and permanent by M0212 (pending); until that
		/// migration lands the flag row does not exist and the switch evaluates off everywhere.
		/// </summary>
		public const string PaymentsStripeConnect = "Payments.StripeConnect";

		/// <summary>
		/// Operator master toggle for the paid Business Operations add-on surfaces (Workforce &amp; Business Operations
		/// plan, decision 11): the FeatureFlagPrerequisite of every paid flag below. Seeded off by M0211. The customer's
		/// purchase is the PlanAddonTypes.BusinessOperations entitlement; this flag is only the rollout/kill switch.
		/// </summary>
		public const string BusinessOperations = "Business.Operations";

		/// <summary>Phase B customer invoicing (billing profiles, rate cards, invoices, payments, aging). Child of Business.Operations. Seeded off by M0211.</summary>
		public const string CustomerInvoicing = "Invoicing.CustomerInvoicing";

		/// <summary>Phase B2 online payment collection through a department's own Stripe account. Child of Invoicing.CustomerInvoicing and Payments.StripeConnect. Seeded off by M0212.</summary>
		public const string OnlinePayments = "Invoicing.OnlinePayments";

		/// <summary>Phase C deployment core (deployments, roster, daily time reports, expenses, attachments, external-order link). Free: no Business.Operations prerequisite. Seeded off by M0219.</summary>
		public const string Deployments = "Operations.Deployments";

		/// <summary>Phase C contractor billing (rate schedules, contracts, bids, charge runs, invoice generation). Child of Business.Operations. Seeded off by M0219.</summary>
		public const string ContractorBilling = "Invoicing.ContractorBilling";

		/// <summary>Phase C Cal OES MARS cost recovery. Child of Business.Operations. Seeded off by M0219.</summary>
		public const string CalOesMars = "CostRecovery.CalOesMars";

		/// <summary>Workforce &amp; Business Operations plan Phase E: protected compensation, work entries, resource costing and field-cost runs. Child of Business.Operations. Seeded off by M0224.</summary>
		public const string WorkforceInternalCosting = "Workforce.InternalCosting";

		/// <summary>Workforce &amp; Business Operations plan Phase E: the California CRD pay data report wizard and demographic self-identification. Child of Business.Operations; also requires the department's Advanced Data Protection state to be Enabled. Seeded off by M0224.</summary>
		public const string CaliforniaPayDataReporting = "Compliance.CaliforniaPayDataReporting";
		/// <summary>Department Import &amp; Migration workspace master switch (wizard plan section 4.3). Seeded off by M0279.</summary>
		public const string OnboardingMigrationWizard = "Onboarding.MigrationWizard";

		/// <summary>Import wave 2B: operations configuration, geography, contacts and Records prevention data. Child of Onboarding.MigrationWizard. Seeded off by M0279.</summary>
		public const string OnboardingOperationsData = "Onboarding.OperationsData";

		/// <summary>Import wave 2C: inventory, checklists, maintenance plans, open work orders and Business Ops profiles. Child of Onboarding.MigrationWizard. Seeded off by M0279.</summary>
		public const string OnboardingReadinessData = "Onboarding.ReadinessData";

		/// <summary>Import Phase 3: closed calls and training/certification history. Child of Onboarding.MigrationWizard. Seeded off by M0279.</summary>
		public const string OnboardingOperationalHistory = "Onboarding.OperationalHistory";

		/// <summary>Import Phase 3R: third-party incident history into Records. Child of Onboarding.MigrationWizard and Records.System. Seeded off by M0279.</summary>
		public const string OnboardingHistoricalRecords = "Onboarding.HistoricalRecords";

		/// <summary>Import Phase 3B: sample-validated vendor packs. Child of Onboarding.MigrationWizard. Seeded off by M0279.</summary>
		public const string OnboardingVendorPacks = "Onboarding.VendorPacks";

		/// <summary>Import Phase 4: the Resgrid department package and cluster moves. Child of Onboarding.MigrationWizard. Seeded off by M0279.</summary>
		public const string OnboardingDepartmentPackage = "Onboarding.DepartmentPackage";

		/// <summary>
		/// Operator-only, never globally on: set per department by BackOffice when a managed-migration engagement is agreed.
		/// Gates the Operate support grant level and the "request managed migration" support-request category (wizard
		/// plan section 17.2). Child of Onboarding.MigrationWizard. Seeded off and permanent by M0277.
		/// </summary>
		public const string OnboardingManagedMigration = "Onboarding.ManagedMigration";

		/// <summary>
		/// Operator master toggle for the paid Incident Back Office add-on (large-incident-logistics-finance-plan.md LI-A and LI-B).
		/// Prerequisite of Incident.Business and Incident.Coordination; the purchase itself is PlanAddonTypes.IncidentBackOffice.
		/// Seeded off and permanent by M0291.
		/// </summary>
		public const string IncidentBackOffice = "Incident.BackOffice";

		/// <summary>Incident Back Office LI-C business (procurement, budget, time, cost, claims, recovery, intake, closeout). Child of Incident.BackOffice. Seeded off by M0291.</summary>
		public const string IncidentBusiness = "Incident.Business";

		/// <summary>Incident Back Office LI-D coordination boards. Child of Incident.BackOffice. Seeded off by M0291.</summary>
		public const string IncidentCoordination = "Incident.Coordination";

		/// <summary>
		/// The widget-based home dashboard (home-dashboard-redesign-plan.md, D10). Off: every member keeps the classic
		/// dashboard. On: the new dashboard, unless the member chose classic. Seeded off by M0307.
		/// </summary>
		public const string DashboardModern = "Dashboard.Modern";

		/// <summary>
		/// Unit in-app turn-by-turn navigation and the live ETA it shares with Dispatch and Big Board
		/// (maplibre-mapping-routing-navigation-plan.md §9). Also needs a Valhalla or Mapbox routing provider. Seeded off by M0308.
		/// </summary>
		public const string NavigationInApp = "Navigation.InApp";

		/// <summary>The web application's maps on MapLibre GL instead of Leaflet raster tiles (plan §7). Seeded off by M0308.</summary>
		public const string MapsMapLibreWeb = "Maps.MapLibreWeb";

		/// <summary>Offline map packs for the apps (plan §19). Seeded off by M0308.</summary>
		public const string MapsOffline = "Maps.Offline";

		/// <summary>
		/// LMS add-on operator rollout and kill switch (protocols-training-knowledge-plan §17.3). The LMS features built in wave 2
		/// (formal ISO FSRS and NREMT NCCP reports, certificate verification code, QR and public verify page, custom certificate
		/// templates) stay invisible and their routes 404 while it is off. The purchase is PlanAddonTypes.Lms. Seeded off by M0346.
		/// </summary>
		public const string TrainingLms = "Training.Lms";

		/// <summary>
		/// Workforce Pro add-on operator rollout and kill switch (shifts-scheduling-modernization-plan.md §7.4). Off: member wellness and
		/// workplace exposure (the exposure log, exposure cases, injuries and medical clearances, their notices and sweeps) are hidden and
		/// their routes return 404; the data is kept. The purchase is PlanAddonTypes.WorkforcePro. Seeded off by the Workforce Pro migration.
		/// </summary>
		public const string WorkforcePro = "Workforce.Pro";

		/// <summary>
		/// Workforce Pro SM10 Tasks rollout (child of <see cref="WorkforcePro"/>, shifts plan §11.8): off hides the Tasks module, its widgets,
		/// v4 routes and sweep; the data is kept. Both this flag and Workforce.Pro must be on. Seeded off by the tasks migration.
		/// </summary>
		public const string WorkforceTasks = "Workforce.Tasks";

		/// <summary>
		/// Workforce Pro SM11 Supervisor review rollout (child of <see cref="WorkforcePro"/>, shifts plan §11.8): off hides review policies,
		/// the review panel and the "My reviews" inbox; nothing new is requested. Seeded off by the review migration.
		/// </summary>
		public const string WorkforceReviews = "Workforce.Reviews";

		/// <summary>
		/// Workforce Pro SM12 Shift log and handover rollout (child of <see cref="WorkforcePro"/>, shifts plan §11.8): off hides the shift log
		/// pages, v4 routes and anchors, and the sweep opens nothing; the logs (Records records) are kept. Seeded off by the shift log migration.
		/// </summary>
		public const string WorkforceShiftLog = "Workforce.ShiftLog";

		/// <summary>
		/// Shifts SM4 time off rollout (free tier, shifts plan §4.7): off hides the time-off pages, v4 routes and the sweep; approved time off
		/// already written to the leave record stays. Seeded on by the time-off migration.
		/// </summary>
		public const string ShiftsTimeOff = "Shifts.TimeOff";

		/// <summary>
		/// Shifts SM4 trade ledger rollout (free tier, shifts plan §4.9): off hides the ledger pages and v4 routes, completed trades record
		/// nothing, the department's trade rules are not applied and the ledger sweep is skipped; recorded rows stay. Workforce Pro timecards
		/// still read trades from the roster. Seeded on by the trade ledger migration (M0444).
		/// </summary>
		public const string ShiftsTradeLedger = "Shifts.TradeLedger";

		/// <summary>
		/// Shifts SM3 rotations and positions rollout (free tier D28, shifts plan SM3): off hides the rotation, position and role coverage pages
		/// and v4 routes and skips the rotation generation worker; shift days and relief days already generated stay. Seeded on by M0447.
		/// </summary>
		public const string ShiftsRotations = "Shifts.Rotations";

		/// <summary>
		/// Shifts SM4 availability rollout (free tier, shifts plan §4.6, SF-35): off hides the availability, labor class and segment adjustment
		/// pages and v4 routes, stops applying availability staffing levels, and the roster ignores segment adjustments; rows stay. Seeded on
		/// by M0449.
		/// </summary>
		public const string ShiftsAvailability = "Shifts.Availability";

		/// <summary>
		/// Shifts SM4 labor rules rollout (free safety packs, shifts plan §4.12): off hides the labor rules pages and v4 routes and no rule is
		/// evaluated at sign-up, assignment or trade; rule sets, overrides and opt-outs stay. Seeded on by M0450.
		/// </summary>
		public const string ShiftsLaborRules = "Shifts.LaborRules";

		/// <summary>
		/// Shifts SM4 coverage look-ahead rollout (free tier, SF-11, VS17, VS18): off hides the coverage page and v4 routes and the analyzer
		/// worker skips the department; alerts stay. Seeded on by M0451.
		/// </summary>
		public const string ShiftsCoverage = "Shifts.Coverage";

		/// <summary>
		/// Shifts SM5 open shifts rollout (free tier, shifts plan §4.10): off hides the vacancy and callback pages and v4 routes, the worker
		/// sends no waves for the department and no vacancy opens automatically; vacancies, campaigns and the offer log stay. Seeded on by M0452.
		/// </summary>
		public const string ShiftsVacancies = "Shifts.Vacancies";

		/// <summary>
		/// Shifts SM5 emergency recall and deployment backfill rollout (free tier, VS26, VS28, VS45): off hides the recall console, deployment
		/// poll and v4 routes, and deployment holds stop syncing (holds already written stay). Seeded on by M0453.
		/// </summary>
		public const string ShiftsRecall = "Shifts.Recall";

		/// <summary>
		/// Shifts SM2 workspace staged rollout (free tier, shifts plan SM2): off hides the workspace tabs (board, calendar, sign-up board, My
		/// schedule, approvals, templates, bulk changes, sharing, station displays) and their v4 routes; data already written stays, live roster
		/// links and station displays stop opening. Not a classic fallback: the old Shifts pages are not kept alongside. Seeded on by M0455.
		/// </summary>
		public const string ShiftsWorkspace = "Shifts.Workspace";

		/// <summary>
		/// Workforce Pro SM7 time and pay rollout (child of <see cref="WorkforcePro"/>, shifts plan §4.12-§4.17): off hides pay setup, timecards,
		/// the labor cost report, their v4 routes and the pay sweep; the data is kept. Seeded off by the time and pay migration (M0443).
		/// </summary>
		public const string WorkforceTimecards = "Workforce.Timecards";

		/// <summary>Workforce Pro SM7 web time clock (child of <see cref="WorkforceTimecards"/>): off hides and refuses punches. Seeded off.</summary>
		public const string WorkforceTimeClock = "Workforce.TimeClock";

		/// <summary>Workforce Pro SM7 leave and comp-time banks (child of <see cref="WorkforceTimecards"/>): off hides balances and skips grants. Seeded off.</summary>
		public const string WorkforceAccruals = "Workforce.Accruals";

		/// <summary>Workforce Pro SM7 payroll export (child of <see cref="WorkforceTimecards"/>): off hides and refuses export profiles and batches. Seeded off.</summary>
		public const string WorkforcePayrollExport = "Workforce.PayrollExport";

		/// <summary>
		/// Workforce Pro SM8 bids and seniority (child of <see cref="WorkforcePro"/>): off hides the seniority list, bid rounds and their v4
		/// routes and skips the round timers; the data is kept, and seats members won keep seating. Seeded off.
		/// </summary>
		public const string WorkforceBids = "Workforce.Bids";

		/// <summary>
		/// Shifts SM9 volunteer activity points and the annual service-credit report (free tier, R15, D5): off hides the points pages, the v4
		/// routes and the scheduled service-credit report; programs, ledger entries and corrections stay. Seeded on by M0461.
		/// </summary>
		public const string ShiftsActivityPoints = "Shifts.ActivityPoints";

		/// <summary>
		/// Shifts SM9 response-objective reports (free tier, R19): NFPA 1710- and 1720-style objectives with editable preset values. Off hides
		/// the page, the v4 routes and the scheduled report; saved objectives stay. Seeded on by M0461.
		/// </summary>
		public const string ShiftsResponseObjectives = "Shifts.ResponseObjectives";

		/// <summary>Shifts SM9 ECC pack (free tier, R18): console position presets, CTO/trainee pairing, net-available-hours/FTE calculator. Seeded on by M0461.</summary>
		public const string ShiftsEccPack = "Shifts.EccPack";

		/// <summary>Shifts SM9 EMS demand pack (free tier, R18): hourly demand curves, planned units and unit hour utilization. Seeded on by M0461.</summary>
		public const string ShiftsEmsDemand = "Shifts.EmsDemand";

		/// <summary>Shifts SM9 EOC pack (free tier, R22): activation levels, required positions, depth targets, operational periods. Seeded on by M0461.</summary>
		public const string ShiftsEocPack = "Shifts.EocPack";

		/// <summary>
		/// Shifts SM9 SAR/WL deployment rotation alerts (free tier, R20): day-count alerts on open deployments at days the department sets (NWCG
		/// presets). Off hides the page and v4 routes and the sweep sends nothing; alerts already sent stay. Seeded on by M0461.
		/// </summary>
		public const string ShiftsDeploymentAlerts = "Shifts.DeploymentAlerts";

		/// <summary>
		/// Workforce Pro SM9 labor analytics (child of <see cref="WorkforcePro"/>, shifts plan §7.1, §7.3): overtime spend and forecast against a
		/// budget, leave liability, leave and vacancy forecasts, equalization by rank, funding-source tags, saved reports and exports. Off hides
		/// the pages and v4 routes; budgets, tags and saved reports are kept. Seeded off by M0462.
		/// </summary>
		public const string WorkforceLaborAnalytics = "Workforce.LaborAnalytics";

		/// <summary>
		/// Enhanced AI child (shifts plan SM9, VS29): the callback and schedule assistant that drafts proposals a person confirms (advisory only,
		/// never commits). Requires Ai.Enhanced and the Enhanced AI add-on. Seeded off by M0462.
		/// </summary>
		public const string AiScheduleAssistant = "Ai.ScheduleAssistant";

		/// <summary>
		/// Workforce Pro SM6 hiring assistant (child of <see cref="WorkforcePro"/>, shifts plan §4.11): ranking lists, their charge ledger, ranked
		/// and posting callbacks, forced hire and holdover order. Off hides the list pages and v4 routes and vacancies use first-come callbacks; the
		/// lists and ledger are kept. Seeded off by M0463.
		/// </summary>
		public const string WorkforceHiringAssistant = "Workforce.HiringAssistant";
	}
}
