namespace Resgrid.Model
{
	public enum PermissionTypes
	{
		AddPersonnel,
		RemovePersonnel,
		CreateCall,
		CreateTraining,
		CreateDocument,
		CreateCalendarEntry,
		CreateNote,
		CreateLog,
		CreateShift,
		ViewPersonalInfo,
		AdjustInventory,
		CanSeePersonnelLocations,
		CanSeeUnitLocations,
		CreateMessage,
		ViewGroupUsers,
		DeleteCall,
		CloseCall,
		AddCallData,
		ViewGroupUnits,
		ContactEdit,
		ContactView,
		ContactDelete,
		CreateWorkflow = 22,
		ManageWorkflowCredentials = 23,
		ViewWorkflowRuns = 24,
		ViewUdfFields = 25,
		ManageRoutes = 26,
		DeleteLog = 27,
		UseCalendarSync = 28,

		/// <summary>
		/// Who may sign in to the Dispatch app. Defaults to everyone in the department (no permission
		/// row = allowed, per IPermissionsService.IsUserAllowed), and can be narrowed to admins, group
		/// admins, or selected personnel roles. Dispatch surfaces private command, unit and responder
		/// traffic, so a department that isn't all-dispatchers should restrict this.
		/// </summary>
		DispatchAppLogin = 29,

		/// <summary>
		/// Who may run incident command: sign in to the IC app, establish (or reopen) command on a call, and
		/// work a command board where they hold incident capabilities (the commander and the member who
		/// established command hold all of them; ICS roles and command assist grant subsets). Defaults to
		/// everyone in the department (no permission row = allowed) and can be narrowed to admins, group
		/// admins, or selected personnel roles — the same ladder as <see cref="DispatchAppLogin"/>. Reading
		/// boards is <see cref="ViewCommandBoards"/>.
		/// </summary>
		CommandAppLogin = 30,

		/// <summary>
		/// Manage post-enrollment Advanced Data Protection settings: step-up window and egress policy.
		/// Deliberately NOT sufficient for enrollment, offboarding, or ADP billing commands — those are
		/// restricted server-side to Department.ManagingUserId (ADP plan decision 15).
		/// </summary>
		ManageDepartmentDataProtection = 31,

		/// <summary>Reveal protected call/dispatch fields (with a current Protected Data Grant).</summary>
		ViewProtectedCallData = 32,

		/// <summary>Edit protected call/dispatch fields (with a current Protected Data Grant).</summary>
		EditProtectedCallData = 33,

		/// <summary>Reveal protected personnel/member fields (with a current Protected Data Grant).</summary>
		ViewProtectedPersonnelData = 34,

		/// <summary>Reveal protected contact fields (with a current Protected Data Grant).</summary>
		ViewProtectedContactData = 35,

		/// <summary>Reveal protected operational data — logs, forms/UDF, IC content, documents (with a grant).</summary>
		ViewProtectedOperationalData = 36,

		/// <summary>Export data containing protected fields; every export is separately audited.</summary>
		ExportProtectedData = 37,

		/// <summary>Configure per-channel protected-data egress (push/SMS/email/voice modes, PIN release).</summary>
		ConfigureProtectedDataEgress = 38,

		/// <summary>
		/// Legacy stored permission identifier. Does not authorize staff support access; that flow
		/// is managed by BackOffice with customer consent, fresh MFA and independent approval.
		/// </summary>
		BreakGlassProtectedData = 39,

		// -- Records (RMS) block 50-67 -- Identifier Allocation Registry section 4.1 ------------------
		// Values 40-49 are reserved for other pending plans (Contacts 42-43, Certifications 44-46,
		// Inventory 47-49) and must not be taken here. A missing Permission row means ALLOWED under the
		// documented no-row default below (ClaimsLogic.AddRecordClaims), so every default equals the
		// current Logs behavior and activation changes nobody's access by accident.

		/// <summary>Author Records (Record_View + Record_Create). No-row default: everyone (matches CreateLog). No group lock is offered or evaluated.</summary>
		CreateRecord = 50,

		/// <summary>Void a finalized Record or cancel a non-finalized one (Record_Void). No-row default: everyone. That is what AddDeleteLogClaims grants today when no DeleteLog row exists, so parity requires it even though the registry table says "department admins". A configured DeleteLog row is copied verbatim at activation.</summary>
		DeleteRecord = 51,

		/// <summary>Review a Record submitted for review (Record_Review). No-row default: department and group admins. No group lock is offered or evaluated; ViewGroupRecords scopes what a reviewer can see.</summary>
		ReviewRecords = 52,

		/// <summary>Approve step of the Approval/Acknowledgement preset (Record_Approve). No-row default: department admins.</summary>
		ApproveRecords = 53,

		/// <summary>Finalize a Record (Record_Finalize). No-row default: everyone. A legacy Log is created already-final (Quick Entry parity).</summary>
		FinalizeRecords = 54,

		/// <summary>Open and finalize an amendment to a finalized Record (Record_Amend). No-row default: department and group admins.</summary>
		AmendRecords = 55,

		/// <summary>Submit a finalized revision to a reporting destination such as NERIS (Record_Submit). No-row default: department admins. LockToGroup is not meaningful (department-scoped).</summary>
		SubmitRecords = 56,

		/// <summary>Print/export Records (Record_Export). No-row default: everyone (per-record print/export is Logs parity). Bulk export honors the viewer's group scope regardless.</summary>
		ExportRecords = 57,

		/// <summary>Share one Record to another group or externally (Record_Share). No-row default: department admins. Not on the Permissions screen: the claim is issued but no endpoint uses it yet.</summary>
		ShareRecordsExternally = 58,

		/// <summary>Read restricted sections: Coroner, casualty/exposure, investigation (RecordRestricted_View). No-row default: department admins. Never widened by group scope.</summary>
		ViewRestrictedRecords = 59,

		/// <summary>Read pre-cutover legacy Log/UnitLog history (RecordLegacy_View). No-row default: everyone (everyone holds Log:View today). Not on the Permissions screen: the claim is issued but no endpoint uses it yet.</summary>
		ViewLegacyRecords = 60,

		/// <summary>Cross-group Record visibility control, mirroring ViewGroupUsers/ViewGroupUnits. Issues no claim; evaluated per Record at the service layer (AuthorizationService.CanUserViewRecordAsync). No-row default: everyone, not locked (department-wide, matching Logs today). RMS plan section 5.7.1.</summary>
		ViewGroupRecords = 61,

		/// <summary>Author department Record definitions (RecordDefinition_Update). No-row default: department admins. RMS-1B.</summary>
		ManageRecordDefinitions = 62,

		/// <summary>Publish/retire Record definition versions (RecordDefinition_Publish). No-row default: department admins. RMS-1B.</summary>
		PublishRecordDefinitions = 63,

		/// <summary>Manage saved Record reports (RecordReport_Update). No-row default: department admins. Report results still honor the runner's group scope. RMS-1B.</summary>
		ManageRecordReports = 64,

		/// <summary>Public-records / access-to-information disclosure workflow (RecordDisclosure_Update). No-row default: department admins, grantable onward to selected roles. RMS-3.</summary>
		ManageRecordDisclosures = 65,

		/// <summary>Place and release legal holds (RecordLegalHold_Update). No-row default: department admins, grantable onward. RMS-3.</summary>
		ManageRecordLegalHold = 66,

		/// <summary>Reassign an unfinalized draft to another author (Record_Reassign). No-row default: department and group admins.</summary>
		ReassignRecordDrafts = 67,

		/// <summary>
		/// Manage prevention data: occupancies, inspection programs and code sets, hydrants, permits and CRR
		/// (Record_PreventionAdmin). No-row default: department admins. RMS-5, registry value 69 (from the pool
		/// released on 2026-08-27; 68 is Unified Search's ManageSearchIndex). Reading prevention data needs only
		/// Record_View; investigations use ViewRestrictedRecords (59) plus case membership, never this value.
		/// </summary>
		RecordsPreventionAdmin = 69,

		// -- Department Import (registry section 4A, 72-73) --------------------------------------------------

		/// <summary>
		/// Department Import &amp; Migration workspace (registry 72; renamed from the reserved ManageDepartmentMigration):
		/// upload, map, fix, approve, commit, roll back, activate, invite and grant support access. Department
		/// administrators only and deliberately not expandable by role: the wizard writes across nearly every module,
		/// so it is not offered on the Security screen (wizard plan section 5.1).
		/// </summary>
		ManageDepartmentImport = 72,

		/// <summary>
		/// Import third-party history into Records as ImportedHistorical and delete an import batch (registry 73). RMS owns
		/// enforcement once wizard Phase 3R proceeds (decision D9); until then it is declared, issued to department
		/// administrators and not offered on the Security screen. Separate from 72 so a configuration migration never
		/// implies authority to write history into Records.
		/// </summary>
		ManageRecordImports = 73,

		ManageChecklists = 112,
ViewChecklistResults = 113,
		ManageWorkOrders = 114,
		ViewAllWorkOrders = 115,

		/// <summary>Transfer inventory between department locations. Defaults to the inventory adjustment permission.</summary>
		TransferInventory = 47,
		/// <summary>Issue and return department equipment. Defaults to the inventory adjustment permission.</summary>
		IssueInventory = 48,
		/// <summary>Record controlled-substance inventory transactions. Defaults to department administrators.</summary>
		ManageControlledSubstances = 49,

		/// <summary>Workforce &amp; Business Operations plan Phase B (registry 40): create/edit/send/void invoices, record payments, rate cards, billing profiles. Defaults to department administrators.</summary>
		ManageInvoicing = 40,
		/// <summary>Workforce &amp; Business Operations plan Phase B (registry 41): view invoices, aging and PDFs. Defaults to department administrators.</summary>
		ViewInvoicing = 41,

		/// <summary>Workforce &amp; Business Operations plan Phase D (registry 42): create/edit/delete/status/verify others' certification records and credits, and unit certification records. Defaults to department administrators.</summary>
		ManageCertifications = 42,
		/// <summary>Workforce &amp; Business Operations plan Phase D (registry 43): view others' certification records and the expiry dashboard; own records are always visible. Defaults to department administrators.</summary>
		ViewCertifications = 43,
		/// <summary>Workforce &amp; Business Operations plan Phase D (registry 44): certification types, role requirements and department certification settings. Defaults to department administrators.</summary>
		ManageCertificationSetup = 44,

		// -- Workforce & Business Operations Phase C (registry 116-119 + 79) ---------------------------------
		// 118-119 are wired (catalog, claims, policies, Security page) by the deployment core milestone; 116, 117
		// and 79 are declared so the values stay locked and gain their chain with the contractor-billing and
		// Cal OES MARS milestones.

		/// <summary>Phase C contractor billing (registry 116): create/edit/send/accept bids. Defaults to department administrators. Chain wired by the contractor milestone.</summary>
		ManageBids = 116,
		/// <summary>Phase C contractor billing (registry 117): service contracts, document requirements and compliance documents. Defaults to department administrators. Chain wired by the contractor milestone.</summary>
		ManageContracts = 117,
		/// <summary>Phase C deployment core (registry 118): create/edit deployments, roster, equipment, expenses, attachments and status transitions; view every deployment. Defaults to department administrators. Rostered members always see their own deployments and file time entries without it.</summary>
		ManageDeployments = 118,
		/// <summary>Phase C deployment core (registry 119): approve and void submitted daily time reports (TimeReports_Approve). Defaults to department administrators.</summary>
		ApproveTimeReports = 119,
		/// <summary>Phase C Cal OES MARS (registry 79): agency/rate/agreement management, portal handoff, external status observation and MARS invoice reconciliation. Defaults to department administrators. Chain wired by C-M3 (2026-09-19).</summary>
		ManageMutualAidReimbursement = 79,

		// -- Workforce & Business Operations Phase E (registry 74-78) ----------------------------------------
		// Protected workforce pay data, field costing and California pay data reporting (2026-09-19). All fall
		// back to department administrators; a member always sees and answers their own demographic response
		// and files their own resource usage without any of them.

		/// <summary>Phase E (registry 74): aggregate internal field-cost summaries and margins for bids, calls and deployments — categories and totals, never a line, rate or person. Defaults to department administrators.</summary>
		ViewInternalCosts = 74,
		/// <summary>Phase E (registry 75): employer identity, establishments, workers, employment periods, job assignments, compensation profiles, pay / employer-cost components and annual pay fact imports. Defaults to department administrators.</summary>
		ManageWorkforceCompensation = 75,
		/// <summary>Phase E (registry 76): read compensation profiles, work entries and cost-run lines (values still require a current Protected Data Grant). Defaults to department administrators.</summary>
		ViewWorkforceCompensation = 76,
		/// <summary>Phase E (registry 77): the California CRD report wizard — runs, employee snapshots, overrides, aggregation, validation, remarks, certification observation, corrections and the compliance officer's demographic records. Defaults to department administrators.</summary>
		ManagePayDataReporting = 77,
		/// <summary>Phase E (registry 78): freeze a validated run and download its export artifacts and portal worksheet. Defaults to department administrators.</summary>
		ExportPayDataReporting = 78,

		// -- Incident Back Office (registry section 4C; large-incident-logistics-finance-plan.md §15.1) --------------
		// Ledger, catalog, dashboard and board operations only: incident record authorization is RMS 50-67. Every value
		// is behind the Incident Back Office add-on (PlanAddonTypes 6), its flags and module switches, so the permissive
		// no-row defaults below are unreachable for a department that has not bought it.

		/// <summary>LI-A (registry 80): open the Incident Back Office desks. No-row default everyone.</summary>
		ViewIncidentBackOffice = 80,
		/// <summary>LI-A (registry 81): activate, team-activate, complex membership, close, seal and reopen. Department administrators only.</summary>
		ManageIncidentActivation = 81,
		/// <summary>LI-A (registry 82): operational periods and plan versions. Department and group administrators.</summary>
		ManageIncidentPeriods = 82,
		/// <summary>LI-A (registry 83): position catalog, assignments and standing team rosters. Department and group administrators.</summary>
		ManageIncidentPositions = 83,
		/// <summary>LI-A (registry 84): participants, enrollment and participant links. Department and group administrators.</summary>
		ManageIncidentParticipants = 84,
		/// <summary>LI-A (registry 85): protected participant detail (emergency contact, accommodation, dietary). Department administrators only.</summary>
		ViewParticipantSensitive = 85,
		/// <summary>LI-B (registry 86): create and view resource requests. Department and group administrators.</summary>
		CreateIncidentRequest = 86,
		/// <summary>LI-B (registry 87): approve resource requests. Department administrators.</summary>
		ApproveIncidentRequest = 87,
		/// <summary>LI-B (registry 88): place an order (mutual aid, vendor, external). Department administrators.</summary>
		OrderIncidentRequest = 88,
		/// <summary>LI-B (registry 89): receive, check in and record receipts. Department and group administrators.</summary>
		ReceiveIncidentRequest = 89,
		/// <summary>LI-B (registry 90): facilities, capacities and services. Department and group administrators.</summary>
		ManageIncidentFacilities = 90,
		/// <summary>LI-B (registry 91): lodging properties, blocks, beds and assignments. Department administrators.</summary>
		ManageIncidentLodging = 91,
		/// <summary>LI-B (registry 92): room numbers and accommodation restrictions. Department administrators only.</summary>
		ViewLodgingAssignmentDetail = 92,
		/// <summary>LI-B (registry 93): meal and potable-water planning. Department and group administrators.</summary>
		ManageIncidentFeeding = 93,
		/// <summary>LI-B (registry 94): support-service queues. Everyone with back-office view.</summary>
		ManageIncidentServices = 94,
		/// <summary>LI-B (registry 95): ground support, transport, travel and fuel. Department and group administrators.</summary>
		ManageIncidentGroundSupport = 95,
		/// <summary>LI-B (registry 96): communications assignment ledger. Department and group administrators.</summary>
		ManageIncidentComms = 96,
		/// <summary>LI-B (registry 97): department vendor catalog and support plan. Department and group administrators.</summary>
		ManageVendorCatalog = 97,
		/// <summary>LI-B (registry 98): vendor tax, remittance and bank references. Department administrators only.</summary>
		ViewVendorProtected = 98,
		/// <summary>LI-B (registry 99): engage vendors, holds and vendor links. Department administrators.</summary>
		EngageVendor = 99,
		/// <summary>LI-C (registry 100): requisitions, receipts and invoices. Department administrators.</summary>
		ManageIncidentProcurement = 100,
		/// <summary>LI-C (registry 101): record a financial obligation — the warranted-purchaser control. Department administrators only.</summary>
		CommitIncidentPurchase = 101,
		/// <summary>LI-C (registry 102): accept a vendor invoice. Department administrators.</summary>
		AcceptVendorInvoice = 102,
		/// <summary>LI-C (registry 103): budgets, lines, funding codes and cost groups. Department administrators.</summary>
		ManageIncidentBudget = 103,
		/// <summary>LI-C (registry 104): authorize and delegate funding. Department administrators only.</summary>
		AuthorizeIncidentFunding = 104,
		/// <summary>LI-C (registry 105): enter time, equipment use and expenses. Department and group administrators.</summary>
		EnterIncidentTime = 105,
		/// <summary>LI-C (registry 106): supervisor certification of time. Department and group administrators.</summary>
		CertifyIncidentTime = 106,
		/// <summary>LI-C (registry 107): finance approval of time. Department administrators only.</summary>
		ApproveIncidentTime = 107,
		/// <summary>LI-C (registry 108): view incident cost. Department administrators only.</summary>
		ViewIncidentCost = 108,
		/// <summary>LI-C (registry 109): cost runs, projections, cost share, export and disaster cost recovery. Department administrators only.</summary>
		ManageIncidentCost = 109,
		/// <summary>LI-C (registry 110): claim case ledger and closeout. Department administrators.</summary>
		ManageIncidentClaims = 110,
		/// <summary>LI-C (registry 120): claim financials and case notes. Department administrators only.</summary>
		ViewClaimProtected = 120,
		/// <summary>LI-C (registry 121): IAP assembly manifest, page order, distribution and print job (approval is RMS). Department administrators.</summary>
		AssembleIncidentIap = 121,
		/// <summary>LI-D (registry 122): view coordination boards. Everyone.</summary>
		ViewCoordinationBoards = 122,
		/// <summary>LI-D (registry 123): boards, lanes and the situation entities. Department and group administrators.</summary>
		ManageCoordinationBoards = 123,
		/// <summary>LI-D (registry 124): interagency board share grants. Department administrators only.</summary>
		ShareCoordinationBoards = 124,

		/// <summary>
		/// Who may read incident command boards (the board, its log, reports and the department's list of commands).
		/// No-row default: the <see cref="CommandAppLogin"/> row, which gated board reads before this value existed, so a
		/// department that narrowed command keeps the same readers; with neither row, everyone. Can be narrowed to admins,
		/// group admins, or selected personnel roles. Members on an incident — command staff, lane leads, members dispatched
		/// to the call directly or through their group, role or a unit they crew, and resources placed on the board — always
		/// read that incident's board whatever this says.
		/// </summary>
		ViewCommandBoards = 125,

		/// <summary>
		/// Training T0 (registry 126): assign trainings and read their reports (assignees, audiences, due dates, extensions,
		/// exemptions, resets, attempt history). Create Training keeps authoring. No-row default: the Create Training row; a
		/// group admin is scoped to the trainings assigned only to their own group, and under Everyone a member to their own.
		/// </summary>
		AssignTraining = 126,

		/// <summary>Training T0 (registry 127): archive, restore and delete trainings. No-row default: the Create Training row.</summary>
		DeleteTraining = 127,

		/// <summary>
		/// Protocols P1 (registry 128): author protocols: create them, edit their library fields, triggers and questions, and write
		/// and submit drafts. No-row default: department admins only (who keep every protocol right).
		/// </summary>
		AuthorProtocols = 128,

		/// <summary>
		/// Protocols P1 (registry 129): approve and publish protocol versions (an L2 signature per approval), schedule them,
		/// record "reviewed, no change", retire and delete protocols. No-row default: department admins only.
		/// </summary>
		ApproveProtocols = 129,

		/// <summary>
		/// Protocols P2 (registry 130, added with P1): manage read-and-sign acknowledgments (assign, exempt, report). No-row
		/// default: department admins only.
		/// </summary>
		ManageProtocolAcknowledgments = 130,

		/// <summary>
		/// Training T2 (registry 132): author, publish and retire LMS courses and question banks, assign them and read their
		/// reports. Needs the LMS add-on to act (§17.3). No-row default: department admins only.
		/// </summary>
		ManageCourses = 132,

		/// <summary>
		/// Training T2 (registry 133): the manual grading queue for short answers, per-question answers of attempts and item
		/// analysis (R-T12: the training-supervisor right). No-row default: department admins only.
		/// </summary>
		GradeAssessments = 133,

		/// <summary>
		/// Protocols P5 QA (registry 134): sample calls for dispatch case review, score the recorded case against a dispatch case rubric, send
		/// the review to the dispatcher and read the compliance report. Records QA rights (Review Records 52) cannot express it: they are
		/// Records-module rights over Records, while this reviews calls. Nobody reviews their own calls. No-row default: department admins only.
		/// </summary>
		ReviewDispatchCases = 134,

		/// <summary>
		/// Round 7B (registry 135, product-owner decision 2026-11-25): record that members completed a training they took together: from a
		/// class roster (the session's LMS course or baseline training) or from a course's enrolment list and a training's assignee list (with a
		/// note). The completion is written to each member's record as "recorded by instructor", with the attestation the recorder accepted, and
		/// can be voided with a reason. Group admins (Department and group admins) record only for their own group's members. No-row default:
		/// department admins only.
		/// </summary>
		RecordTrainingCompletions = 135,

		/// <summary>
		/// Round 10 A3 (Protocols P5 regional publisher/subscriber, Training T5 shared course sets and sponsored seats): publish protocol and
		/// course sets to linked departments and answer their proposals, sponsor a linked department's LMS seats, and on the subscribing side
		/// subscribe to a linked department's sets, decide the pending-update inbox (accept, defer, decline) and customize the blocks the
		/// publisher left open. Any member who can read a set copy may propose a change upstream. No-row default: department admins only.
		/// </summary>
		ManageContentSets = 136,

		/// <summary>
		/// Industrial ERT G3 (Readiness Pro): manage fire protection: create and run impairments (authorize, start, suspend, restore, record
		/// notifications and measures), manage watch types and checkpoint labels, start, assign, close and cancel any fire watch. Watchers
		/// record rounds, hand over and close their own watch without it; every member reads the board. No-row default: department admins only.
		/// </summary>
		ManageFireProtection = 137,

		/// <summary>
		/// Industrial ERT G5 M4 (ERT-D8, core Inventory): record usage: post a consumption (a Consume line that reverses nothing) from a location
		/// the member can reach, for consumables used on a call, a drill or a check, from the web or Omni. Adjust inventory still covers it.
		/// Controlled substances keep their own permission and witness. No-row default: everyone (ERT-D8: open to every member).
		/// </summary>
		RecordInventoryUsage = 138,

		/// <summary>
		/// Workforce Pro SM10 (shifts-scheduling-modernization-plan.md §11.3, §12.4): manage tasks: create tasks for others, reassign, cancel
		/// others' tasks, verify, reopen, run the task board and recurrences. The acting member also needs a Workforce Pro seat (D33). Any
		/// member creates tasks for themselves (D35) and claims, starts and completes tasks given to them without it. No-row default:
		/// department and group admins (lock to group meaningful).
		/// </summary>
		ManageTasks = 139,

		/// <summary>
		/// Lifeguard use case G1: update public conditions: set a location's level (flag), hazards and public note on the public conditions page
		/// and publish or remove its notices. Setting up the page (on/off, locations, link, embedding) stays with department admins. No-row
		/// default: department and group admins, locked to group (a group admin updates their own station's location).
		/// </summary>
		UpdatePublicConditions = 140,

		/// <summary>
		/// People Counts: enter head counts (people in an area now) on the People Counts page. Areas, capacities and API keys stay with
		/// department admins; counting systems send counts with a department API key. No-row default: department and group admins, locked
		/// to group (a group admin counts their own station's or venue's areas).
		/// </summary>
		RecordPeopleCounts = 141,

		/// <summary>
		/// Shifts SM4 time off (shifts plan §12.4): approve or deny any member's time off outside the approver chain (the backup approver an
		/// unanswered request escalates to, and the admin override), see the employees-off view with time-off types, and record time off for a
		/// member. Self-approval is refused except for department admins, and every decision outside the chain is audited. No-row default:
		/// department admins only; offered Department admins, Department and group admins, Select roles; lock to group supported.
		/// </summary>
		ApproveTimeOff = 142,

		/// <summary>
		/// Workforce Pro SM7 time and pay (shifts plan §12.4): set up pay codes, pay calendars, pay and compliance rules, leave banks and
		/// payroll export profiles, and members' pay setup and rates (the shared compensation store Business Ops reads). Managing others also
		/// needs the acting member's Workforce Pro seat. No-row default: department admins only; offered Department admins, Department and
		/// group admins, Select roles.
		/// </summary>
		ManagePaySetup = 143,

		/// <summary>
		/// Workforce Pro SM7: approve or return submitted timecards, add and correct lines and punches, override findings with a reason and
		/// adjust leave balances. Never one's own card (department admins excepted, audited). No-row default: department and group admins,
		/// locked to group (a group admin approves their own group's cards); offered Department admins, Department and group admins,
		/// Select roles.
		/// </summary>
		ApproveTimecards = 144,

		/// <summary>
		/// Workforce Pro SM7: lock pay periods, reopen locked cards and create and download payroll export batches. No-row default:
		/// department admins only; offered Department admins, Department and group admins, Select roles.
		/// </summary>
		ExportPayroll = 145,

		/// <summary>
		/// Shifts SM4 trade ledger (free tier, shifts plan §4.9, §12.4): see every member's trade balances and ledger history, record an
		/// adjustment with a reason code and forgive hours owed on a member's behalf (both audited as ShiftTradeLedgerAdjusted). Members always
		/// see their own ledger and forgive what they are owed without it; the department trade rules stay with department admins. No-row
		/// default: department and group admins, locked to group (a group admin works only with trades involving a member of their own group);
		/// offered Department admins, Department and group admins, Select roles; lock to group supported.
		/// </summary>
		ManageShiftTradeLedger = 146,

		/// <summary>
		/// Shifts SM3 rotations and positions (free tier D28, shifts plan SM3): rotation patterns, crew bindings, exceptions, relief (Kelly)
		/// rules and days, positions and the role coverage hierarchy. No-row default: department admins; offered Department admins, Department
		/// and group admins, Select roles; lock to group supported (a locked holder manages only shifts with one of their groups; patterns and
		/// the coverage hierarchy stay department-wide).
		/// </summary>
		ManageRotations = 147,

		/// <summary>
		/// Shifts SM4 labor rules (free safety packs, shifts plan §4.12, §12.4): add, edit, activate and retire labor rule sets and their
		/// rules, and record or withdraw members' working-time opt-outs. No-row default: department admins; offered Department admins and
		/// Select roles; no group lock (rule sets are department-wide).
		/// </summary>
		ManageLaborRules = 148,

		/// <summary>
		/// Shifts SM4 labor rules (§12.4): go ahead with an assignment, sign-up or trade a Block rule refuses (with a reason, recorded as a
		/// LaborRuleOverride). RequireReason findings need only a reason, not this permission. No-row default: department admins; offered
		/// Department admins, Department and group admins, Select roles; lock to group supported (a locked holder overrides only for members
		/// of their own group).
		/// </summary>
		OverrideLaborRules = 149,

		/// <summary>
		/// Shifts SM5 open shifts (free, shifts plan §4.10, §12.4): open, cancel and fill vacancies by hand, and start and stop callback
		/// campaigns. No-row default: department and group admins; offered Department admins, Department and group admins, Select roles;
		/// lock to group supported (a locked holder works vacancies of their own group only).
		/// </summary>
		ManageVacancies = 150,

		/// <summary>
		/// Shifts SM5 emergency recall (free, §12.4): start and close an emergency recall or a deployment availability poll. No-row default:
		/// department admins; offered Department admins and Select roles; no group lock.
		/// </summary>
		StartRecall = 151,

		/// <summary>
		/// Shifts SM2 sharing (free, shifts plan VS7, §12.4): create and revoke live roster links, department calendar feeds and station
		/// displays, and add a "Roster" share to Department Links. No-row default: department admins; offered Department admins, Department
		/// and group admins, Everyone, Select roles; lock to group supported (a locked holder shares their own group's rosters only).
		/// </summary>
		ShareShiftRosters = 152,

		/// <summary>
		/// Workforce Pro SM8 bids and seniority (shifts plan §4.16, §12.4): edit the seniority list, ranks and tie-breaks; create, open, pause,
		/// close and cancel bid rounds; skip a bidder, extend a turn, pick for a bidder and void a pick. Members in a round bid on their own turn
		/// without it. No-row default: department admins; offered Department admins and Select roles; no group lock. The acting member also
		/// needs a Workforce Pro seat (D33).
		/// </summary>
		ManageShiftBids = 153,

		/// <summary>
		/// Shifts SM9 activity points (free, R15): set up the points program, post manual credits (offices held, other activities) and decide
		/// members' correction requests. No-row default: department admins; offered Department admins, Department and group admins, Select roles;
		/// no group lock. Members always read their own points.
		/// </summary>
		ManageActivityPoints = 154,

		/// <summary>
		/// Workforce Pro SM9 labor analytics (§12.4 "View labor analytics (money)"): read overtime spend, budgets, forecasts and leave liability
		/// in money, enter budgets and funding sources, and save shared labor reports. No-row default: department admins; offered Department
		/// admins and Select roles; no group lock. SM7's labor cost readers (Manage pay setup, Export payroll, Approve timecards within its group
		/// lock) read the views over the members they already see pay for.
		/// </summary>
		ViewLaborAnalytics = 155,

		/// <summary>
		/// Workforce Pro SM6 hiring assistant (shifts plan §4.11, §12.4): create and edit ranking lists, set tiers and exemptions, move members,
		/// reset a list, correct a charge (never one's own) and forced hire. Composes with the Workforce Pro gate (licensed, the acting member's
		/// seat, D33). No-row default: department admins; offered Department admins, Department and group admins, Select roles; no group lock
		/// (lists are department-wide).
		/// </summary>
		ManageCallbackLists = 156,

		/// <summary>
		/// Department announcements (M0511, free): publish, edit and withdraw announcements the apps show full screen, and see who has closed
		/// them. No-row default: department admins; offered Department admins, Department and group admins, Select roles; no group lock.
		/// </summary>
		PublishAnnouncements = 157
	}

}
