using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using NUnit.Framework;

namespace Resgrid.Tests.Localization
{
	/// <summary>
	/// Guards the resource areas that are fully translated so they stay that way.
	/// <para>
	/// The wider project carries a large translation debt (see Documentation/translation-audit.md):
	/// most areas still hold English text under translated key names, and 22 areas were never
	/// populated at all. That backlog is deliberately NOT asserted here — a test that fails from
	/// day one gets muted, and a muted test guards nothing. Instead this pins the areas that are
	/// currently complete, so new work cannot quietly add English placeholders to them.
	/// </para>
	/// <para>
	/// When an area is brought up to full translation, add it to <see cref="GuardedAreas"/>.
	/// </para>
	/// </summary>
	[TestFixture]
	public class TranslationCompletenessTests
	{
		private static readonly string[] Languages = { "de", "es", "fr", "it", "pl", "sv", "uk", "el", "ar" };

		private static readonly string[] GuardedAreas =
		{
			"Areas/User/CommunicationTest/CommunicationTest",
			"Areas/User/SystemMessages/SystemMessages",
			// ADP screens (enrollment wizard, protection status, emergency contacts) shipped fully
			// translated; guarding them stops English placeholders creeping back in.
			"Areas/User/DataProtection/DataProtection",
			// Records (RMS) shipped fully translated in RMS-1; keep it that way.
			"Areas/User/Records/Records",
			// ADP Protected Workflows (release panel, list, disclosure log, department toggle) shipped fully translated.
			"Areas/User/ProtectedWorkflows/ProtectedWorkflows",
			// Report editors' call data lookup, refresh from call and run-report prefill (2026-10-04) shipped fully translated.
			"Areas/User/Records/ReportSources",
			// Import & Migration (Department Onboarding wizard, 2026-10-12) shipped fully translated.
			"Areas/User/DepartmentImport/DepartmentImport",
			// Map Icon Legend and the status / priority map icon pages (2026-10-24) shipped fully translated.
			"Areas/User/Mapping/MapIconLegend",
			// On-Shift Hours report (2026-10-30) shipped fully translated.
			"Areas/User/Reports/OnShiftHours",
			// Home dashboard chrome and widgets (2026-10-31) shipped fully translated.
			"Areas/User/Home/HomeDashboard",
			"Areas/User/Home/DashboardWidgets",
			// Destination Rules and the call form's suggested destinations (2026-11-16) shipped fully translated.
			"Areas/User/Mapping/DestinationRules",
			// Recurring Calls and the scheduled calls calendar (2026-11-17) shipped fully translated.
			"Areas/User/Dispatch/RecurringCalls",
			// Enhanced AI destination advice on View Call / Update Call (2026-11-19) shipped fully translated.
			"Areas/User/Dispatch/DestinationAdvice",
			// Department -> Dedicated Number and its add-on billing notes (2026-11-19) shipped fully translated.
			"Areas/User/Department/DedicatedNumber",
			// Department -> Intake Channels, the webhook page and the "via {channel}" call source (2026-11-19) shipped fully translated.
			"Areas/User/Department/IntakeChannels",
			// Public Conditions (lifeguard use case G1, 2026-12-02): staff screens, settings and the public page shipped fully translated.
			"Areas/User/PublicConditions/PublicConditions",
			// Marine conditions (lifeguard use case G5, 2026-12-03): the conditions page, NOAA sources and the record form's fill bar shipped fully translated.
			"Areas/User/MarineConditions/MarineConditions",
			// People Counts (lifeguard use case G2b, generic for venues and events, 2026-12-03): live page, areas and report shipped fully translated.
			"Areas/User/PeopleCounts/PeopleCounts",
			"Areas/User/Announcements/Announcements",
			// Intake SMS conversation panel on View Call / Update Call (2026-11-20) shipped fully translated.
			"Areas/User/Dispatch/IntakeConversation",
			// Dispatcher desk on the web (M0324, 2026-11-19): shift "Dispatchers on duty", desk board, break planner, desk
			// settings and activity report shipped fully translated.
			"Areas/User/DispatcherDesk/DispatcherDesk",
			// Inventory -> Import (opening counts, catalog seeding and the export to edit; 2026-11-23) shipped fully translated.
			"Areas/User/Inventory/InventoryImport",
			// Protocols library, detail, editor and the call forms' protocol panel (Protocols P0, 2026-11-24) shipped fully translated.
			"Areas/User/Protocols/Protocols",
			// The shared signature panel and signatures list (S0, 2026-11-24) shipped fully translated.
			"Areas/User/Signatures/Signatures",
			// Member wellness WL0: My exposures, the entry form, the officer report, post-call flags and settings (2026-11-25).
			"Areas/User/Wellness/Wellness",
			// Member wellness WL1: health records, exposure cases, injuries, medical clearance and the OSHA export (2026-11-25).
			"Areas/User/Wellness/MemberHealth",
			// Courses (catalog, player, assessments, builder, grading; T2, 2026-11-25) shipped fully translated.
			"Areas/User/Courses/Courses",
			// Resgrid Academy lesson titles, knowledge-check questions and role paths (A1, 2026-11-25) shipped fully translated.
			"Areas/User/Academy/AcademyCourses",
			// Approval chains (e-Signature S4: My approvals, a request's page, chains, delegates, mutual-aid agreements; 2026-11-25).
			"Areas/User/Approvals/Approvals",
			// Trainings → Skills: skill sheets, evaluator mode, task books and skill notice settings (T4 part 2, 2026-11-25) shipped fully translated.
			"Areas/User/LmsSkills/LmsSkills",
			// Protocols P5 QA: dispatch case review (queue, sampling, the review page, My case reviews, reports, rubrics; 2026-11-25).
			"Areas/User/DispatchCaseReviews/DispatchCaseReviews",
			// Trainings → Programs → Data export and CE reporting (T5 data exit, CAPCE and state CE files; 2026-11-25) shipped fully translated.
			"Areas/User/LmsExports/LmsExports",
			// Training reviews: members' training hours submissions, the reviewer inbox, review settings and the member and reviewer
			// notices (round 9B, 2026-11-25) shipped fully translated.
			"Areas/User/TrainingReviews/TrainingReviews",
			// Round 9C translation sweep (2026-11-25): every remaining Protocols + Training/LMS area, machine translated as a first pass
			// (each non-English value carries the resx comment "machine-translated" until a human review removes it).
			"Areas/User/Academy/AcademyGuidance",
			"Areas/User/Knowledge/Knowledge",
			"Areas/User/Knowledge/AuthoringAids",
			"Areas/User/LmsClasses/LmsClasses",
			"Areas/User/LmsExternalLearners/LmsExternalLearners",
			"Areas/User/LmsPrograms/LmsPrograms",
			"Areas/User/LmsStandards/LmsStandards",
			"Areas/User/ProtocolAi/ProtocolAi",
			// Round 10 A3 (2026-11-26): protocol and course sets over Department Links, LMS sponsorship and their notices, machine translated.
			"Areas/User/ContentSets/ContentSets",
			"Areas/User/ProtocolSharing/ProtocolSharing",
			"Areas/User/Trainings/Trainings",
			"Areas/User/Addons/Addons",
			// Outbound e-mail, push and SMS text of the Protocols + Training/LMS work, in the recipient's language (round 9C).
			"Areas/User/ContentNotices/ContentNotices",
			// Industrial ERT G3 (2026-11-28): fire protection impairments, fire watches and checkpoint labels; G6 equipment service.
			"Areas/User/FireProtection/FireProtection",
			"Areas/User/AssetLifecycle/AssetLifecycle",
			// Workforce Pro SM10a Tasks (2026-11-28): My tasks, the board, the task page, categories and the task notifications.
			"Areas/User/Tasks/Tasks",
			// Workforce Pro SM11 Supervisor review (2026-11-28): the My reviews inbox, the review panel and the review policy.
			"Areas/User/Reviews/Reviews",
			// Workforce Pro SM12 Shift log and handover (2026-11-28): logs, the log page, handover and log schedules.
			"Areas/User/ShiftLogs/ShiftLogs",
			// Shift-driven staffing (shifts plan §13, 2026-12-06): Shifts → Staffing Automation, the shift checkbox and the settings link.
			"Areas/User/Shifts/ShiftStaffingAutomation",
			// Shifts SM4 time off (2026-12-06): my time off, the request wizard, approvals, employees off, types and policies.
			"Areas/User/ShiftTimeOff/ShiftTimeOff",
			// Workforce Pro SM7 time and pay (2026-12-06): timecards, the board, time clock, balances, members' pay, pay setup, payroll export, labor cost.
			"Areas/User/TimePay/TimePay",
			// Workforce Pro SM8 bids and seniority (2026-12-08): my bids, my turn, rounds, the live board, round setup, the seniority list and ranks.
			"Areas/User/ShiftBids/ShiftBids",
			// Shifts SM4 trade ledger (2026-12-07): my ledger, a member's ledger, the department ledger with adjustments and the trade rules.
			"Areas/User/ShiftTradeLedger/ShiftTradeLedger",
			// Shifts SM3 rotations (2026-12-07): patterns and presets, a shift's rotation, exceptions, relief days, positions and role coverage.
			"Areas/User/ShiftRotations/ShiftRotations",
			// Shifts SM4 availability (2026-12-07): my availability and stand-by, the team view, labor classes, conversion and shift-day segments.
			"Areas/User/ShiftAvailability/ShiftAvailability",
			// Shifts SM4 coverage look-ahead (2026-12-07): the shortfalls ahead, the open alerts and the menu link.
			"Areas/User/ShiftCoverage/ShiftCoverage",
			// Shifts SM4 labor rules (2026-12-07): the safety packs, rule kinds and limits, rule sets, preview, opt-outs, overrides and the labor rule check.
			"Areas/User/LaborRules/LaborRules",
			// Shifts SM5 outreach (2026-12-07): what vacancy offers, recalls and deployment polls say by push, text, voice and email, and the replies.
			"Areas/User/ShiftOutreach/ShiftOutreach",
			// Shifts SM5 recall (2026-12-07): the emergency recall and its console, the deployment poll, the member's answer and deployment holds.
			"Areas/User/ShiftRecall/ShiftRecall",
			// Shifts SM5 callbacks (2026-12-07): vacancies, the callback preview and start, the offer log and its chain check, fill by hand, my offers,
			// the delivery settings, metrics, the refusals and the admin notices.
			"Areas/User/ShiftCallbacks/ShiftCallbacks",
			// Workforce Pro SM6 Hiring Assistant (2026-12-08): ranking lists, the list page and policy editor, the ledger and corrections, replay,
			// ranked and posting starts, batches, forced hire, escalation and the member's lists and offer history.
			"Areas/User/CallbackLists/CallbackLists",
			// Shifts SM1 notices (2026-12-07): the department notification settings (setting 158) and My shift notifications.
			"Areas/User/ShiftNotifications/ShiftNotifications",
			// Shifts SM1/SM2 sharing (2026-12-07): the shift calendar feeds, live roster links, station displays, the day roster printout, the
			// Department Links roster share and the anonymous roster and display pages.
			"Areas/User/ShiftSharing/ShiftSharing",
			// Shifts SM2 workspace (2026-12-07): the workspace tabs, settings hub, board, day view, shift editor, static crews and templates (W1),
			// and the calendar, sign-up board, My schedule and approvals (W2).
			"Areas/User/ShiftWorkspace/ShiftWorkspace",
			// Workforce Pro SM7 labor reports (2026-12-07): labor hours by member and pay period, the working time average (EU WTD / UK WTR),
			// its method and notice, and the scheduled report names.
			"Areas/User/TimePay/TimePayReports",
			// Shifts SM9 segment packs, analytics and AI (2026-12-08): the packs hub and the ECC, EMS demand, EOC and deployment alert packs,
			// activity points, response objectives, Workforce Pro labor analytics and the AI schedule assistant.
			"Areas/User/ShiftPacks/ShiftPacks",
			"Areas/User/ActivityPoints/ActivityPoints",
			"Areas/User/ResponseObjectives/ResponseObjectives",
			"Areas/User/LaborAnalytics/LaborAnalytics",
			"Areas/User/ScheduleAssistant/ScheduleAssistant",
		};

		private static string LocalizationRoot()
		{
			// Walk up from the test bin directory to the repository root.
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return Path.Combine(directory!.FullName, "Core", "Resgrid.Localization");
		}

		private static Dictionary<string, string> Load(string path)
		{
			return XDocument.Load(path)
				.Root!
				.Elements("data")
				.ToDictionary(
					x => (string)x.Attribute("name")!,
					x => (string)x.Element("value") ?? string.Empty);
		}

		/// <summary>
		/// Key/language pairs whose translation is genuinely the same word as English — "Status" in
		/// German, "Description" in French, "min" as the abbreviation for minutes. Listed explicitly
		/// rather than guessed at by a length or casing heuristic: a heuristic loose enough to cover
		/// "Description" would also wave through a real missed translation of the same length.
		/// Every entry here was checked by reading the two values side by side.
		/// </summary>
		/// <summary>
		/// "Area|Key" pairs identical in every language: product and add-on names (Incident Back Office, Push-To-Talk, Cal OES
		/// MARS), abbreviations (IC, UTC, SMS, XS–XL) and format-only strings ("{0}/{1}"). Checked side by side.
		/// </summary>
		private static readonly HashSet<string> KnownIdenticalEverywhere = new HashSet<string>(StringComparer.Ordinal)
		{
			// Shifts SM3 rotations (2026-12-07): schedule names written as numbers (24/48) and the "{0}: {1}" shift-and-day heading.
			"ShiftRotations|Preset.24-48.Name", "ShiftRotations|Preset.24-72.Name", "ShiftRotations|Preset.48-96.Name", "ShiftRotations|DayHeading",
			// Shifts SM4 availability (2026-12-07): the "{0} – {1}" time range and "{0} ({1})" member-and-group label are format only.
			"ShiftAvailability|RangeFormat", "ShiftAvailability|SlotFormat",
			"HomeDashboard|Category.IncidentBackOffice", "HomeDashboard|Dash.DepartmentIdMeta", "HomeDashboard|Dash.Size.l", "HomeDashboard|Dash.Size.m", "HomeDashboard|Dash.Size.s",
			"HomeDashboard|Dash.Size.xl", "HomeDashboard|Dash.Size.xs", "DashboardWidgets|W.admin.plan.Addon.ADP",
			"DashboardWidgets|W.admin.plan.Addon.EnhancedAi", "DashboardWidgets|W.admin.plan.Addon.IncidentBackOffice",
			"DashboardWidgets|W.admin.plan.Addon.PTT", "DashboardWidgets|W.admin.plan.Addon.ReadinessPro", "DashboardWidgets|W.admin.plan.CostPer",
			"DashboardWidgets|W.calls.active.IncidentCommand", "DashboardWidgets|W.chat.moderation.CountCapped",
			"DashboardWidgets|W.checklists.compliance.RateOf", "DashboardWidgets|W.costRecovery.queue.RecordType.F42",
			"DashboardWidgets|W.costRecovery.queue.Title", "DashboardWidgets|W.general.clock.Utc",
			"DashboardWidgets|W.incidentCommand.active.Commander", "DashboardWidgets|W.inventory.alerts.TimesCount",
			"DashboardWidgets|W.personnel.staffingSummary.GroupAvailable", "DashboardWidgets|W.records.legalHolds.Period",
			"DashboardWidgets|W.shifts.coverage.Changes", "DashboardWidgets|W.voice.ptt.Title",
			// e-Signature S1/S2 (2026-11-25): the "PDF" button and the "{0} · {1}" signer/time join are the same in every language.
			"Signatures|ProtocolPdfButton", "Signatures|SignedByNote",
			// Intake channels (2026-11-19): chat platform product names and the Enhanced AI add-on name.
			"IntakeChannels|ModeEnhancedAi", "IntakeChannels|Type.WhatsApp", "IntakeChannels|Type.Slack", "IntakeChannels|Type.Teams",
			"IntakeChannels|Type.Telegram", "IntakeChannels|Type.Discord", "IntakeChannels|Type.GoogleChat",
			// The Private Inbound Dispatch Number add-on name (renamed from Dedicated Number 2026-11-20), kept in English like the other add-ons.
			"DashboardWidgets|W.admin.plan.Addon.DedicatedNumber", "DedicatedNumber|PageTitle",
			// Business Ops (renamed from Workforce & Business Operations 2026-11-22): the module and add-on name, kept in English like the other add-ons.
			"HomeDashboard|Category.Business", "DashboardWidgets|W.admin.plan.Addon.BusinessOperations",
			// Dispatcher desk (2026-11-19): a break bar's tooltip is "type · state · time", format only.
			"DispatcherDesk|BreakTooltipFormat",
			// Approval chains (2026-11-25): the step order column header is "#" in every language.
			"Approvals|StepOrderColumn",
			// Round 9C, checked side by side: file formats (CSV, PDF, HTML), e-learning standards (SCORM, cmi5, xAPI), the LMS and add-on
			// product names kept in English like the other add-ons, and the "-" placeholder.
			"LmsPrograms|ExportCsv", "LmsPrograms|ExportPdf", "LmsPrograms|UndoReason.0", "LmsStandards|Std.Standard.Cmi5",
			"LmsStandards|Std.Standard.Scorm12", "LmsStandards|Std.Standard.Scorm2004", "LmsStandards|Std.Tab.Xapi", "ProtocolSharing|CsvButton",
			"ProtocolSharing|ExportHtmlButton", "Trainings|Prg.Tier.Lms", "Addons|AdpTitle", "Addons|BusinessOpsTitle", "Addons|DedicatedNumberTitle",
			"Addons|EnhancedAiTitle", "Addons|IncidentBackOfficeTitle", "Addons|LmsTitle", "Addons|PttTitle", "Addons|ReadinessProTitle",
			// Workforce Pro (2026-11-26): the add-on name, kept in English like the other add-ons.
			"Addons|WorkforceProTitle", "DashboardWidgets|W.admin.plan.Addon.WorkforcePro",
			// Industrial ERT G3 (2026-11-28): the round method "GPS" is the same abbreviation in every language.
			"FireProtection|RoundMethodGps",
			// Shifts SM4 time off (2026-12-06): date and time ranges, "name: count" and the rostered day line are format only.
			"ShiftTimeOff|DateRange", "ShiftTimeOff|TimeRange", "ShiftTimeOff|PartialDates", "ShiftTimeOff|PlacesLeftValue",
			"ShiftTimeOff|RosteredDayFormat",
			// Shifts SM2 workspace (2026-12-07): screen-reader announcements and need / certification lines are format only.
			"ShiftWorkspace|Board.AnnounceCell", "ShiftWorkspace|Board.AnnounceMember", "ShiftWorkspace|Board.NeedLine", "ShiftWorkspace|Day.CertLine",
			// Shifts SM9 (2026-12-08): the add-on names a leave rate came from (kept in English like the add-ons) and the "#" rank column.
			"LaborAnalytics|RateSourceBusinessOps", "LaborAnalytics|RateSourceWorkforcePro", "ScheduleAssistant|Col.Rank",
			// Release notes (2026-12-12): the "Relay" product name is identical in every language.
			"AcademyGuidance|ProductRelay",
		};

		private static readonly HashSet<string> KnownIdentical = new HashSet<string>(StringComparer.Ordinal)
		{
			// Destination Rules (2026-11-16), checked side by side: "{0} km" / "{0} min" are the same unit abbreviations, and
			// "Destination" is the word the French and Swedish call form already uses for the field.
			"DestinationRules|de|KilometersShort", "DestinationRules|es|KilometersShort", "DestinationRules|fr|KilometersShort",
			"DestinationRules|it|KilometersShort", "DestinationRules|pl|KilometersShort", "DestinationRules|sv|KilometersShort",
			"DestinationRules|es|MinutesShort", "DestinationRules|fr|MinutesShort", "DestinationRules|it|MinutesShort",
			"DestinationRules|pl|MinutesShort", "DestinationRules|sv|MinutesShort", "DestinationRules|fr|Destination", "DestinationRules|sv|Destination",
			// Dispatcher desk (2026-11-19), checked side by side: "{0} min" is the same minutes abbreviation in these languages.
			"DispatcherDesk|es|MinutesShortFormat", "DispatcherDesk|fr|MinutesShortFormat", "DispatcherDesk|it|MinutesShortFormat",
			// These voice intake, location and caption labels use the same spelling in French.
			"DedicatedNumber|fr|VoiceProfile.Question", "DedicatedNumber|fr|VoiceProfile.Site", "DedicatedNumber|fr|ReporterLocation.Latitude",
			"DedicatedNumber|fr|ReporterLocation.Longitude", "DedicatedNumber|fr|CaptionArchive.Corrections",
			"DispatcherDesk|pl|MinutesShortFormat", "DispatcherDesk|sv|MinutesShortFormat",
			// Training reviews (round 9B), checked side by side: "{0} h" is the same hours abbreviation, and "Actions" the same French word.
			"TrainingReviews|es|Hours.Value", "TrainingReviews|fr|Hours.Value", "TrainingReviews|it|Hours.Value", "TrainingReviews|fr|Col.Actions",
			// Shifts SM4 trade ledger (2026-12-07), checked side by side: "Actions" is the same French word (as in Training reviews).
			"ShiftTradeLedger|fr|Col.Actions",
			// Shifts SM3 rotations (2026-12-07), checked side by side: the same word in that language (Rotation, Code, Name, Minimum, Position,
			// Optional; French Rotations, Active, Description, Note; Italian Preset; Swedish "{0}: rotation").
			"ShiftRotations|de|OpenRotation", "ShiftRotations|de|ShiftRotationButton", "ShiftRotations|de|Col.Code", "ShiftRotations|de|ShiftCodeLabel",
			"ShiftRotations|de|Col.Name", "ShiftRotations|de|PatternNameLabel", "ShiftRotations|de|Col.Minimum", "ShiftRotations|de|Col.Position",
			"ShiftRotations|de|Optional", "ShiftRotations|fr|ModuleTitle", "ShiftRotations|fr|MenuLink", "ShiftRotations|fr|Active",
			"ShiftRotations|fr|OpenRotation", "ShiftRotations|fr|ShiftRotationButton", "ShiftRotations|fr|Col.Code", "ShiftRotations|fr|ShiftCodeLabel",
			"ShiftRotations|fr|Col.Description", "ShiftRotations|fr|Col.Note", "ShiftRotations|fr|Col.Minimum", "ShiftRotations|it|Col.Preset",
			"ShiftRotations|pl|Col.Minimum", "ShiftRotations|sv|OpenRotation", "ShiftRotations|sv|ShiftRotationButton", "ShiftRotations|sv|Col.Minimum",
			"ShiftRotations|sv|Col.Position", "ShiftRotations|sv|ShiftRotationHeading",
			// Home dashboard (2026-10-31), checked side by side: the same word in that language (Status, Budget, Personnel,
			// Normal, Chat, Spam, compass letters), the module's own wording (Messages it "Inbox", sv "Poll"), or a proper name
			// (Cal OES Attachment A). Product names, sizes and format-only strings are in KnownIdenticalEverywhere.
			"HomeDashboard|fr|Actions", "HomeDashboard|it|BoardHome", "HomeDashboard|de|Category.Administration",
			"HomeDashboard|fr|Category.Administration", "HomeDashboard|sv|Category.Administration", "HomeDashboard|fr|Category.Communications",
			"HomeDashboard|fr|Category.Personnel", "HomeDashboard|de|Dash.Boards", "HomeDashboard|de|Dash.DepartmentCodeMeta",
			"HomeDashboard|fr|Dash.DepartmentCodeMeta", "HomeDashboard|de|Dash.Live", "HomeDashboard|it|Dash.Live", "HomeDashboard|sv|Dash.Live",
			"HomeDashboard|fr|Dash.Message", "HomeDashboard|fr|Dash.TemplateDescription", "HomeDashboard|de|TemplateName",
			"HomeDashboard|de|TemplateWidgets", "HomeDashboard|es|TemplateWidgets", "HomeDashboard|fr|TemplateWidgets",
			"DashboardWidgets|de|W.admin.dataProtection.Migration", "DashboardWidgets|fr|W.admin.dataProtection.Migration",
			"DashboardWidgets|de|W.admin.dataProtection.MigrationKind", "DashboardWidgets|de|W.admin.import.Title",
			"DashboardWidgets|de|W.admin.plan.Addons", "DashboardWidgets|fr|W.admin.plan.Personnel", "DashboardWidgets|de|W.admin.security.Mfa",
			"DashboardWidgets|de|W.admin.security.Passkeys", "DashboardWidgets|it|W.admin.security.Sso", "DashboardWidgets|fr|W.ai.assistant.Title",
			"DashboardWidgets|fr|W.aiDispatch.triage.Total", "DashboardWidgets|de|W.calendar.agenda.Optional",
			"DashboardWidgets|sv|W.calls.volume.Setting.days", "DashboardWidgets|fr|W.certifications.expiry.UnknownType",
			"DashboardWidgets|fr|W.certifications.mine.Unnamed", "DashboardWidgets|de|W.chat.moderation.Reason.spam",
			"DashboardWidgets|es|W.chat.moderation.Reason.spam", "DashboardWidgets|it|W.chat.moderation.Reason.spam",
			"DashboardWidgets|el|W.chat.moderation.Reason.spam", "DashboardWidgets|de|W.chat.unread.Title",
			"DashboardWidgets|es|W.chat.unread.Title", "DashboardWidgets|it|W.chat.unread.Title", "DashboardWidgets|el|W.comms.tests.Channel.email",
			"DashboardWidgets|de|W.comms.tests.Channel.push", "DashboardWidgets|es|W.comms.tests.Channel.push",
			"DashboardWidgets|fr|W.comms.tests.Channel.push", "DashboardWidgets|it|W.comms.tests.Channel.push",
			"DashboardWidgets|pl|W.comms.tests.Channel.push", "DashboardWidgets|sv|W.comms.tests.Channel.push",
			"DashboardWidgets|uk|W.comms.tests.Channel.push", "DashboardWidgets|el|W.comms.tests.Channel.push",
			"DashboardWidgets|de|W.comms.tests.Channel.sms", "DashboardWidgets|es|W.comms.tests.Channel.sms",
			"DashboardWidgets|fr|W.comms.tests.Channel.sms", "DashboardWidgets|it|W.comms.tests.Channel.sms",
			"DashboardWidgets|pl|W.comms.tests.Channel.sms", "DashboardWidgets|sv|W.comms.tests.Channel.sms",
			"DashboardWidgets|uk|W.comms.tests.Channel.sms", "DashboardWidgets|el|W.comms.tests.Channel.sms",
			"DashboardWidgets|fr|W.costRecovery.queue.RecordType.AttachmentA", "DashboardWidgets|fr|W.general.stickyNote.Setting.text",
			"DashboardWidgets|fr|W.ibo.Kind.Incident", "DashboardWidgets|fr|W.ibo.ResourceKind.Personnel",
			"DashboardWidgets|fr|W.ibo.ResourceKind.Service", "DashboardWidgets|de|W.ibo.ResourceKind.Team",
			"DashboardWidgets|sv|W.ibo.ResourceKind.Team", "DashboardWidgets|fr|W.ibo.SupportStatus.EnRoute",
			"DashboardWidgets|sv|W.ibo.activations.Period", "DashboardWidgets|fr|W.ibo.checkIn.Setting.activation",
			"DashboardWidgets|fr|W.ibo.desk.Setting.activation", "DashboardWidgets|de|W.ibo.desk.Setting.desk",
			"DashboardWidgets|de|W.ibo.desk.Value.finance.budget", "DashboardWidgets|fr|W.ibo.desk.Value.finance.budget",
			"DashboardWidgets|it|W.ibo.desk.Value.finance.budget", "DashboardWidgets|sv|W.ibo.desk.Value.finance.budget",
			"DashboardWidgets|fr|W.ibo.desk.Value.participants.total", "DashboardWidgets|de|W.ibo.finance.Budget",
			"DashboardWidgets|fr|W.ibo.finance.Budget", "DashboardWidgets|it|W.ibo.finance.Budget", "DashboardWidgets|sv|W.ibo.finance.Budget",
			"DashboardWidgets|fr|W.ibo.finance.Setting.activation", "DashboardWidgets|fr|W.ibo.resources.Personnel",
			"DashboardWidgets|fr|W.ibo.resources.Setting.activation", "DashboardWidgets|fr|W.links.quick.Shares.personnel",
			"DashboardWidgets|fr|W.map.operations.Layer.personnel", "DashboardWidgets|sv|W.messages.inbox.Poll",
			"DashboardWidgets|de|W.messages.inbox.System", "DashboardWidgets|pl|W.messages.inbox.System",
			"DashboardWidgets|sv|W.messages.inbox.System", "DashboardWidgets|it|W.messages.inbox.Title",
			"DashboardWidgets|de|W.personnel.board.ColName", "DashboardWidgets|es|W.personnel.board.ColRoles",
			"DashboardWidgets|de|W.personnel.board.ColStatus", "DashboardWidgets|pl|W.personnel.board.ColStatus",
			"DashboardWidgets|sv|W.personnel.board.ColStatus", "DashboardWidgets|de|W.personnel.board.Option.name",
			"DashboardWidgets|de|W.personnel.board.Option.status", "DashboardWidgets|pl|W.personnel.board.Option.status",
			"DashboardWidgets|sv|W.personnel.board.Option.status", "DashboardWidgets|de|W.records.crr.Co", "DashboardWidgets|es|W.records.crr.Co",
			"DashboardWidgets|fr|W.records.crr.Co", "DashboardWidgets|it|W.records.crr.Co", "DashboardWidgets|pl|W.records.crr.Co",
			"DashboardWidgets|uk|W.records.crr.Co", "DashboardWidgets|el|W.records.crr.Co", "DashboardWidgets|ar|W.records.crr.Co",
			"DashboardWidgets|fr|W.records.deployments.Incident", "DashboardWidgets|fr|W.records.investigations.State2",
			"DashboardWidgets|fr|W.records.prevention.Inspections", "DashboardWidgets|de|W.shifts.today.GroupCount",
			"DashboardWidgets|es|W.shifts.today.GroupCount", "DashboardWidgets|it|W.shifts.today.GroupCount",
			"DashboardWidgets|pl|W.shifts.today.GroupCount", "DashboardWidgets|sv|W.shifts.today.GroupCount",
			"DashboardWidgets|uk|W.shifts.today.GroupCount", "DashboardWidgets|el|W.shifts.today.GroupCount",
			"DashboardWidgets|ar|W.shifts.today.GroupCount", "DashboardWidgets|fr|W.units.alerts.NoteLabel",
			"DashboardWidgets|de|W.units.routes.Kilometres", "DashboardWidgets|es|W.units.routes.Kilometres",
			"DashboardWidgets|it|W.units.routes.Kilometres", "DashboardWidgets|pl|W.units.routes.Kilometres",
			"DashboardWidgets|sv|W.units.routes.Kilometres", "DashboardWidgets|de|W.units.routes.Metres",
			"DashboardWidgets|es|W.units.routes.Metres", "DashboardWidgets|it|W.units.routes.Metres", "DashboardWidgets|pl|W.units.routes.Metres",
			"DashboardWidgets|sv|W.units.routes.Metres", "DashboardWidgets|de|W.units.routes.Route",
			"DashboardWidgets|fr|W.units.status.ColDestination", "DashboardWidgets|sv|W.units.status.ColDestination",
			"DashboardWidgets|fr|W.units.status.ColNote", "DashboardWidgets|sv|W.units.status.ColStation",
			"DashboardWidgets|de|W.units.status.ColStatus", "DashboardWidgets|pl|W.units.status.ColStatus",
			"DashboardWidgets|sv|W.units.status.ColStatus", "DashboardWidgets|sv|W.units.status.Option.station",
			"DashboardWidgets|sv|W.units.status.Setting.station", "DashboardWidgets|es|W.weather.current.Compass.E",
			"DashboardWidgets|fr|W.weather.current.Compass.E", "DashboardWidgets|it|W.weather.current.Compass.E",
			"DashboardWidgets|pl|W.weather.current.Compass.E", "DashboardWidgets|de|W.weather.current.Compass.N",
			"DashboardWidgets|es|W.weather.current.Compass.N", "DashboardWidgets|fr|W.weather.current.Compass.N",
			"DashboardWidgets|it|W.weather.current.Compass.N", "DashboardWidgets|pl|W.weather.current.Compass.N",
			"DashboardWidgets|sv|W.weather.current.Compass.N", "DashboardWidgets|es|W.weather.current.Compass.NE",
			"DashboardWidgets|fr|W.weather.current.Compass.NE", "DashboardWidgets|it|W.weather.current.Compass.NE",
			"DashboardWidgets|pl|W.weather.current.Compass.NE", "DashboardWidgets|de|W.weather.current.Compass.NW",
			"DashboardWidgets|pl|W.weather.current.Compass.NW", "DashboardWidgets|de|W.weather.current.Compass.S",
			"DashboardWidgets|es|W.weather.current.Compass.S", "DashboardWidgets|fr|W.weather.current.Compass.S",
			"DashboardWidgets|it|W.weather.current.Compass.S", "DashboardWidgets|pl|W.weather.current.Compass.S",
			"DashboardWidgets|sv|W.weather.current.Compass.S", "DashboardWidgets|es|W.weather.current.Compass.SE",
			"DashboardWidgets|fr|W.weather.current.Compass.SE", "DashboardWidgets|it|W.weather.current.Compass.SE",
			"DashboardWidgets|pl|W.weather.current.Compass.SE", "DashboardWidgets|de|W.weather.current.Compass.SW",
			"DashboardWidgets|pl|W.weather.current.Compass.SW", "DashboardWidgets|de|W.weather.current.Compass.W",
			"DashboardWidgets|pl|W.weather.current.Compass.W", "DashboardWidgets|de|W.weather.current.Option.imperial",
			"DashboardWidgets|es|W.weather.current.Option.imperial", "DashboardWidgets|de|W.weather.current.Wind",
			"DashboardWidgets|de|W.workOrders.mine.Priority1", "DashboardWidgets|es|W.workOrders.mine.Priority1",
			"DashboardWidgets|sv|W.workOrders.mine.Priority1", "DashboardWidgets|de|W.workOrders.stats.Priority1",
			"DashboardWidgets|es|W.workOrders.stats.Priority1", "DashboardWidgets|sv|W.workOrders.stats.Priority1",
			// On-Shift Hours report (2026-10-30): "ID" is the column abbreviation in these languages (the Reports area uses it
			// too), "Name" is German, "Total" Spanish and French, "Type" and "Personnel" French.
			"OnShiftHours|de|IdHeader", "OnShiftHours|es|IdHeader", "OnShiftHours|fr|IdHeader", "OnShiftHours|it|IdHeader",
			"OnShiftHours|pl|IdHeader", "OnShiftHours|sv|IdHeader", "OnShiftHours|uk|IdHeader",
			"OnShiftHours|de|NameHeader",
			"OnShiftHours|es|TotalHoursHeader", "OnShiftHours|fr|TotalHoursHeader",
			"OnShiftHours|fr|TypeHeader", "OnShiftHours|fr|PersonnelHeader",
			// Map Icon Legend (2026-10-24): the same word in the target language, checked side by side.
			"MapIconLegend|de|StatusColumn", "MapIconLegend|pl|StatusColumn", "MapIconLegend|sv|StatusColumn", // "Status"
			"MapIconLegend|de|Hydrant", "MapIconLegend|pl|Hydrant",  // "Hydrant"
			"MapIconLegend|sv|Station", "MapIconLegend|sv|StationColumn", // "Station"
			"MapIconLegend|fr|Type",                                 // "Type"
			"MapIconLegend|fr|PersonnelHeader",                      // "Personnel"
			// Report sources (2026-10-04): "Personnel" is the French word too.
			"ReportSources|fr|TabPersonnel",
			"ReportSources|fr|FilterPersonnel",
			"ReportSources|fr|KindPersonnelStatus",
			// ADP screens: these five genuinely are the same word in the target language, checked
			// by reading the pair side by side rather than inferred from length or casing.
			"DataProtection|de|ContactNameLabel",   // "Name" is the German word too.
			"DataProtection|fr|NotesLabel",         // "Notes" is French as well.
			"DataProtection|it|BreadcrumbHome",     // Italian UIs use the English "Home".
			"DataProtection|it|EmailLabel",         // "Email" is standard Italian usage.
			"DataProtection|el|EmailLabel",         // Greek UIs use the Latin-script "Email".
			"DataProtection|de|AddonStatusLabel",   // "Status" is the German word too.
			"DataProtection|pl|AddonStatusLabel",   // Polish uses "Status" as well.
			"DataProtection|sv|AddonStatusLabel",   // So does Swedish.
			// Lifeguard G6 (2026-12-03): "Median" is the German and Swedish statistics term too.
			"Records|de|BeachTimeMedianShort", "Records|sv|BeachTimeMedianShort",
			// Records report exports (2026-09-05): "Format", "Bytes" and "Description" are the target-language words.
			"Records|de|ExportFormat",
			"Records|de|ExportRunSize",
			"Records|es|ExportRunSize",
			"Records|fr|ExportFormat",
			"Records|fr|ExportTemplateDescription",
			"Records|pl|ExportFormat",
			"Records|sv|ExportFormat",
			// Records definitions/deployments (2026-09-06): single words that are the same in the target language.
			"Records|de|DefinitionName",        // "Name"
			"Records|de|DefinitionVersion",     // "Version"
			"Records|de|DefinitionSchema",      // "Schema (JSON)"
			"Records|de|DeploymentStatus",      // "Status"
			"Records|de|DeploymentPosition",    // "Position"
			"Records|es|No",
			"Records|it|No",
			"Records|it|DefinitionSchema",      // "Schema (JSON)"
			"Records|fr|TemplateSources",       // "Sources"
			"Records|fr|TemplateSections",      // "Sections"
			"Records|fr|DefinitionDescription", // "Description"
			"Records|fr|DefinitionVersion",     // "Version"
			"Records|fr|DefinitionClassification",
			"Records|fr|FieldClassification",
			"Records|fr|DeploymentIncident",    // "Incident"
			"Records|fr|DeploymentSource",      // "Source"
			"Records|pl|DeploymentStatus",      // "Status"
			"Records|sv|DefinitionVersion",     // "Version"
			"Records|sv|DefinitionSchema",      // "Schema (JSON)"
			"Records|sv|DeploymentStatus",      // "Status"

			// Brand and protocol names carry across every language.
			"CommunicationTest|de|Push", "CommunicationTest|de|SMS",
			"CommunicationTest|es|Push", "CommunicationTest|es|SMS",
			"CommunicationTest|fr|Push", "CommunicationTest|fr|SMS",
			"CommunicationTest|it|Push", "CommunicationTest|it|SMS",
			"CommunicationTest|pl|Push", "CommunicationTest|pl|SMS",
			"CommunicationTest|sv|Push", "CommunicationTest|sv|SMS",
			"CommunicationTest|uk|Push", "CommunicationTest|uk|SMS",
			"CommunicationTest|el|Push", "CommunicationTest|el|SMS",
			"CommunicationTest|ar|Push",

			// Words that happen to be spelled the same in that language.
			"CommunicationTest|de|Status",        // Status
			"CommunicationTest|de|TestName",      // Name
			"CommunicationTest|pl|Status",        // Status
			"CommunicationTest|sv|Status",        // Status
			"CommunicationTest|es|Roles",         // Roles
			"CommunicationTest|fr|Contact",       // Contact
			"CommunicationTest|fr|TestDescription", // Description
			"CommunicationTest|it|Email", "CommunicationTest|el|Email",
			"CommunicationTest|it|Home",          // Home
			"SystemMessages|fr|NotificationEmailSubject", // Notification

			// "min" is the standard abbreviation for minutes in these languages.
			"CommunicationTest|es|MinutesShort", "CommunicationTest|fr|MinutesShort",
			"CommunicationTest|it|MinutesShort", "CommunicationTest|pl|MinutesShort",
			"CommunicationTest|sv|MinutesShort",

			// Records (RMS): words that are the same in the target language, checked side by side.
			"Records|de|Definition", "Records|de|Revision",
			"Records|fr|Type", "Records|fr|Actions", "Records|fr|Cause", "Records|fr|Destination",
			"Records|fr|Participants", "Records|fr|Transition", "Records|fr|Section", "Records|fr|Provenance",
			"Records|fr|Enroute",                 // "En route" is French to begin with.
			"Records|it|Checksum",                // Italian keeps the technical term.
			"Records|sv|Definition", "Records|sv|Destination", "Records|sv|Revision", "Records|sv|Start",
			"Records|de|SearchOnline", "Records|de|SearchOffline",   // "Online"/"Offline" are the German words too.

			// RMS-3 screens: same word in the target language, checked side by side.
			"Records|de|DefinitionKey",          // "Definition" is the German word too.
			"Records|sv|DefinitionKey",          // So is the Swedish one.
			"Records|de|RequesterOrganization",  // "Organisation" is German as well.
			"Records|sv|RequesterOrganization",  // And Swedish.
			"Records|es|Error",                  // "Error" is the Spanish word.
			"Records|es|LayoutVisible",          // "Visible" is the Spanish word.
			"Records|de|RolloutVersion",         // "Version" is the German word too.
			"Records|sv|RolloutVersion",         // Swedish uses "Version" as well.
			"Records|fr|RolloutVersion",         // "Version" is French as well.
			"Records|fr|RolloutMinimumVersion",  // "minimum" is the French word too.
			"Records|pl|RolloutMinimumVersion",  // Polish uses "minimum" as well.
			// The Responder app is a product name; it is not translated in any locale.
			"Records|de|AppResponder",
			"Records|es|AppResponder",
			"Records|fr|AppResponder",
			"Records|it|AppResponder",
			"Records|pl|AppResponder",
			"Records|sv|AppResponder",
			"Records|uk|AppResponder",
			"Records|el|AppResponder",
			"Records|ar|AppResponder",
			"Records|fr|LayoutVisible",          // "Visible" is the French word too.
			"Records|fr|ProjectionKind",         // "Projection" is French as well.
			"Records|fr|Projectionqualifications", // "Qualifications" is French as well.
			"Records|fr|EvidenceSource",         // "Source" is French to begin with.
			"Records|pl|Model",                  // Polish spells it "Model" as well.
			"Records|pl|SearchOnline", "Records|pl|SearchOffline",   // Polish uses them verbatim.
			"Records|sv|SearchOnline", "Records|sv|SearchOffline",   // So does Swedish.

			// RMS-4/RMS-5 prevention, investigation, quality and health pages (2026-09-07): same word in the target language.
			"Records|de|PitotPressure", "Records|es|PitotPressure", "Records|fr|PitotPressure", "Records|it|PitotPressure",
			"Records|pl|PitotPressure", "Records|sv|PitotPressure", "Records|el|PitotPressure", // "Pitot (psi)" is a proper name plus a unit.
			"Records|de|ScanState",             // "Scan"
			"Records|de|Trends",                // "Trends"
			"Records|es|Inspector",             // "Inspector"
			"Records|es|ResidualPressure",      // "Residual (psi)"
			"Records|fr|Conditions",            // "Conditions"
			"Records|fr|CriterionScore",        // "Score (0-4)"
			"Records|fr|InspectionNotes",       // "Notes"
			"Records|fr|Inspections",           // "Inspections"
			"Records|fr|ItemNote",              // "Note"
			"Records|fr|OccupancyStructure",    // "Structure"
			"Records|fr|PermitCode",            // "Code"
			"Records|fr|ReviewCycle",           // "Cycle"
			"Records|fr|SectionNumber",         // "Section"
			"Records|it|FileName",              // "File"
			// Records analytics (2026-09-08): the target-language word is the English one.
			"Records|fr|AnalyticsMax",          // "Maximum"
			"Records|es|AnalyticsTotal",        // "Total"
			"Records|fr|AnalyticsTotal",        // "Total"
			"Records|fr|AnalyticsIncidents",    // "Incidents"

			// Protected Workflows: a symbol and a protocol name in every locale, then words that are the same in the
			// target language (checked side by side): the IT loanwords Workflow and Host, Status, Bytes, and French
			// Destination/Actions/Type/Active (feminine, agreeing with "autorisation") and the noun "test".
			"ProtectedWorkflows|de|ColSequence", "ProtectedWorkflows|es|ColSequence", "ProtectedWorkflows|fr|ColSequence",
			"ProtectedWorkflows|it|ColSequence", "ProtectedWorkflows|pl|ColSequence", "ProtectedWorkflows|sv|ColSequence",
			"ProtectedWorkflows|uk|ColSequence", "ProtectedWorkflows|el|ColSequence", "ProtectedWorkflows|ar|ColSequence",
			// Protected Workflows for EHR integration: a regulation name and an HTTP header name, the same in every language.
			"ProtectedWorkflows|de|SensitivityPart2", "ProtectedWorkflows|es|SensitivityPart2", "ProtectedWorkflows|fr|SensitivityPart2",
			"ProtectedWorkflows|it|SensitivityPart2", "ProtectedWorkflows|pl|SensitivityPart2", "ProtectedWorkflows|sv|SensitivityPart2",
			"ProtectedWorkflows|uk|SensitivityPart2", "ProtectedWorkflows|el|SensitivityPart2", "ProtectedWorkflows|ar|SensitivityPart2",
			"ProtectedWorkflows|de|StepIfNoneExist", "ProtectedWorkflows|es|StepIfNoneExist", "ProtectedWorkflows|fr|StepIfNoneExist",
			"ProtectedWorkflows|it|StepIfNoneExist", "ProtectedWorkflows|pl|StepIfNoneExist", "ProtectedWorkflows|sv|StepIfNoneExist",
			"ProtectedWorkflows|uk|StepIfNoneExist", "ProtectedWorkflows|el|StepIfNoneExist", "ProtectedWorkflows|ar|StepIfNoneExist",
			"ProtectedWorkflows|de|ColHttp", "ProtectedWorkflows|es|ColHttp", "ProtectedWorkflows|fr|ColHttp",
			"ProtectedWorkflows|it|ColHttp", "ProtectedWorkflows|pl|ColHttp", "ProtectedWorkflows|sv|ColHttp",
			"ProtectedWorkflows|uk|ColHttp", "ProtectedWorkflows|el|ColHttp", "ProtectedWorkflows|ar|ColHttp",
			"ProtectedWorkflows|de|WorkflowsBreadcrumb", "ProtectedWorkflows|de|ColWorkflow", "ProtectedWorkflows|de|FilterWorkflow",
			"ProtectedWorkflows|de|StatusLabel", "ProtectedWorkflows|de|ColStatus", "ProtectedWorkflows|de|ColHost", "ProtectedWorkflows|de|ColBytes",
			"ProtectedWorkflows|es|ColHost", "ProtectedWorkflows|es|ColBytes",
			"ProtectedWorkflows|fr|WorkflowsBreadcrumb", "ProtectedWorkflows|fr|ColWorkflow", "ProtectedWorkflows|fr|FilterWorkflow",
			"ProtectedWorkflows|fr|State_Active", "ProtectedWorkflows|fr|DestinationHeader", "ProtectedWorkflows|fr|ColActions",
			"ProtectedWorkflows|fr|ColType", "ProtectedWorkflows|fr|TestBadge",
			"ProtectedWorkflows|it|ColHost",
			"ProtectedWorkflows|pl|StatusLabel", "ProtectedWorkflows|pl|ColStatus", "ProtectedWorkflows|pl|ColHost", "ProtectedWorkflows|pl|TestBadge",
			"ProtectedWorkflows|sv|StatusLabel", "ProtectedWorkflows|sv|ColStatus", "ProtectedWorkflows|sv|TestBadge",

			// Import & Migration: field and status words that are the same in the target language (Name, Status, Station,
			// Import, Type, Description, Destination, Latitude…), "Email" kept in Latin script, and the module name in German.
			"DepartmentImport|de|Field.emergency-contacts.person", "DepartmentImport|de|ModuleName", "DepartmentImport|de|WorkspaceName", "DepartmentImport|de|Status", "DepartmentImport|de|RunKind.Commit", "DepartmentImport|de|Step.Import", "DepartmentImport|de|Type.text", "DepartmentImport|de|Field.certification-types.name", "DepartmentImport|de|Field.groups.name", "DepartmentImport|de|Choice.station", "DepartmentImport|de|Field.roles.name", "DepartmentImport|de|Field.personnel-certifications.person", "DepartmentImport|de|Field.unit-types.name", "DepartmentImport|de|Field.units.name", "DepartmentImport|de|Field.units.station", "DepartmentImport|de|Choice.optional", "DepartmentImport|de|Field.call-types.name", "DepartmentImport|de|Field.call-priorities.name", "DepartmentImport|de|Field.poi-types.name", "DepartmentImport|de|Field.pois.name",
			"DepartmentImport|es|Choice.industrial", "DepartmentImport|es|Entity.roles", "DepartmentImport|es|Field.personnel.roles", "DepartmentImport|es|Field.units.vin", "DepartmentImport|es|SameValueNo",
			"DepartmentImport|fr|Field.emergency-contacts.notes", "DepartmentImport|fr|Field.unit-certifications.notes", "DepartmentImport|fr|Notify.Run.Code", "DepartmentImport|fr|Destination", "DepartmentImport|fr|Invitations", "DepartmentImport|fr|Messages", "DepartmentImport|fr|Message", "DepartmentImport|fr|RunKind.Commit", "DepartmentImport|fr|RunKind.Extract", "DepartmentImport|fr|RunKind.Activation", "DepartmentImport|fr|Type.date", "DepartmentImport|fr|Type.latitude", "DepartmentImport|fr|Type.longitude", "DepartmentImport|fr|Field.certification-types.code", "DepartmentImport|fr|Field.certification-types.description", "DepartmentImport|fr|Field.groups.type", "DepartmentImport|fr|Choice.station", "DepartmentImport|fr|Field.groups.latitude", "DepartmentImport|fr|Field.groups.longitude", "DepartmentImport|fr|Field.roles.description", "DepartmentImport|fr|Field.personnel.notes", "DepartmentImport|fr|Field.units.type", "DepartmentImport|fr|Field.units.station", "DepartmentImport|fr|Choice.personnel", "DepartmentImport|fr|Field.custom-statuses.note", "DepartmentImport|fr|Field.custom-statuses.destination", "DepartmentImport|fr|Choice.stations", "DepartmentImport|fr|Field.poi-types.is_destination", "DepartmentImport|fr|Field.pois.type", "DepartmentImport|fr|Field.pois.latitude", "DepartmentImport|fr|Field.pois.longitude", "DepartmentImport|fr|Field.pois.note",
			"DepartmentImport|it|ChooseFile", "DepartmentImport|it|FileName", "DepartmentImport|it|Email", "DepartmentImport|it|Type.email", "DepartmentImport|it|Field.personnel.email", "DepartmentImport|it|Field.personnel-certifications.area", "DepartmentImport|it|SameValueNo",
			"DepartmentImport|pl|Status", "DepartmentImport|pl|RunKind.Commit", "DepartmentImport|pl|Step.Import",
			"DepartmentImport|sv|Field.emergency-contacts.person", "DepartmentImport|sv|Status", "DepartmentImport|sv|TabSupport", "DepartmentImport|sv|RunKind.Commit", "DepartmentImport|sv|Type.text", "DepartmentImport|sv|Choice.station", "DepartmentImport|sv|Field.personnel-certifications.person", "DepartmentImport|sv|Field.units.station", "DepartmentImport|sv|Field.custom-statuses.destination", "DepartmentImport|sv|Field.poi-types.is_destination",
			"DepartmentImport|el|Email", "DepartmentImport|el|Type.email", "DepartmentImport|el|Field.personnel.email",
			// Base types (2026-10-16), taken from DepartmentTypes: Alarm (de, pl), Ambulance (fr), Patrol (pl).
			"DepartmentImport|de|Choice.alarm", "DepartmentImport|pl|Choice.alarm", "DepartmentImport|fr|Choice.ambulance", "DepartmentImport|pl|Choice.patrol",
			// Configure step (2026-10-16): the same word in the target language (fr Documents/Notes/Latitude/Longitude/Modules/
			// Configuration/Description/Incidents/Missions/Actions, es Roles, es/it No) and the Business Operations product name.
			"DepartmentImport|fr|ConfigModule.Documents", "DepartmentImport|fr|ConfigModule.Notes", "DepartmentImport|fr|ConfigLatitude", "DepartmentImport|fr|ConfigLongitude", "DepartmentImport|fr|ConfigGroup.modules", "DepartmentImport|fr|ReviewConfigurationHeader", "DepartmentImport|fr|ConfigEntity", "DepartmentImport|fr|Config.branding.description", "DepartmentImport|fr|Preset.Term.security.calls", "DepartmentImport|fr|Preset.Term.industrial.calls", "DepartmentImport|fr|Preset.Term.sar.calls", "DepartmentImport|fr|Preset.Term.lifeguard.calls", "DepartmentImport|fr|Actions", "DepartmentImport|es|ConfigNo", "DepartmentImport|it|ConfigNo", "DepartmentImport|es|ConfigRoles", "DepartmentImport|de|ConfigModule.BusinessOperations", "DepartmentImport|fr|ConfigModule.BusinessOperations", "DepartmentImport|es|ConfigModule.BusinessOperations", "DepartmentImport|it|ConfigModule.BusinessOperations", "DepartmentImport|pl|ConfigModule.BusinessOperations", "DepartmentImport|sv|ConfigModule.BusinessOperations", "DepartmentImport|uk|ConfigModule.BusinessOperations", "DepartmentImport|el|ConfigModule.BusinessOperations", "DepartmentImport|ar|ConfigModule.BusinessOperations",
			// Module names that read the same as English in these languages (the menu uses the same words).
			"DepartmentImport|fr|ConfigModule.Contacts", "DepartmentImport|fr|ConfigModule.Certifications", "DepartmentImport|de|ConfigModule.Chat", "DepartmentImport|es|ConfigModule.Chat", "DepartmentImport|it|ConfigModule.Chat",
			"DepartmentImport|de|GlossaryProductColumn", "DepartmentImport|de|GlossaryResgridColumn", "DepartmentImport|it|GlossaryProductColumn", "DepartmentImport|it|GlossaryResgridColumn", "DepartmentImport|fr|ConfigKind.inspection", "DepartmentImport|sv|ConfigField.prefix",

			// Protocols (2026-11-24), checked side by side: N/A everywhere it is written that way; Status, Code and Details in German;
			// Status in Polish and Swedish; French Type, Description, Question(s) and Score, and "{0} questions".
			// Protocols P4: "No" is the same word in Spanish and Italian.
			"Protocols|es|GraphLabelNo", "Protocols|it|GraphLabelNo",
			// Lifeguard USLA statistics (2026-12-02): "Total" is the same word in Spanish.
			"Records|es|UslaTotal",
			// Beach attendance and activity (2026-12-02): "Cause" is the same French word (the rescue report form's own label), "Period" the same Swedish word.
			"Records|fr|BeachRescueCause", "Records|sv|BeachPeriod",
			// Marine conditions (2026-12-03): Station (de/fr/sv), German "Wind", French "Sources", Italian "Home" (the Italian resx's own word).
			"MarineConditions|de|Station", "MarineConditions|fr|Station", "MarineConditions|sv|Station", "MarineConditions|de|Wind", "MarineConditions|fr|Sources", "MarineConditions|it|Home",
			// People Counts (2026-12-03), checked side by side: "Normal" (de/es/fr level), Code (de/fr), Status (de/pl/sv), German "Name",
			// French "Active" and "Date", Swedish "Period", Italian "Home", "Report" and "Area" (the Italian resx's own words).
			"PeopleCounts|de|Level.Normal", "PeopleCounts|es|Level.Normal", "PeopleCounts|fr|Level.Normal", "PeopleCounts|de|Code", "PeopleCounts|fr|Code",
			"PeopleCounts|de|Status", "PeopleCounts|pl|Status", "PeopleCounts|sv|Status", "PeopleCounts|de|Name", "PeopleCounts|fr|Active", "PeopleCounts|fr|Date",
			"Announcements|nl|Audience.Shift",
			"PeopleCounts|sv|Period", "PeopleCounts|it|Home", "PeopleCounts|it|Report", "PeopleCounts|it|Area",
			// Public Conditions (2026-12-02): Link (de/it/pl), Station (de/fr/sv), Information (de/fr/sv), French Intro and "Conditions", Polish "Alert".
			"PublicConditions|de|Link", "PublicConditions|de|Station", "PublicConditions|de|Severity.Information", "PublicConditions|fr|Intro", "PublicConditions|fr|Station", "PublicConditions|fr|PublicPageTitle", "PublicConditions|fr|Severity.Information", "PublicConditions|it|Link", "PublicConditions|pl|Link", "PublicConditions|pl|WeatherSeverity.Unknown", "PublicConditions|sv|Station", "PublicConditions|sv|Severity.Information",
			"Protocols|de|NotApplicableLabel", "Protocols|es|NotApplicableLabel", "Protocols|fr|NotApplicableLabel", "Protocols|it|NotApplicableLabel", "Protocols|sv|NotApplicableLabel",
			"Protocols|de|StatusLabel", "Protocols|pl|StatusLabel", "Protocols|sv|StatusLabel", "Protocols|de|CodeLabel", "Protocols|de|DetailsHeader",
			"Protocols|fr|DescriptionLabel", "Protocols|fr|TriggerTypeColumn", "Protocols|fr|QuestionsLabel", "Protocols|fr|QuestionColumn", "Protocols|fr|QuestionsTab",
			"Protocols|fr|QuestionsCount", "Protocols|fr|ScoreLabel",
			// Protocols P1 and the signing layer (2026-11-24), checked side by side: the SOP / SOG acronyms kept in ar, de, el, sv and uk;
			// "AI" as el, pl and sv already write it; Version in German and Swedish; Policy in Swedish; French Certification,
			// Message, Question, Section, Signatures, Type, Version(s) and Attestation; "Passkey" as German and Italian write it.
			"Protocols|ar|KindSog", "Protocols|de|KindSog", "Protocols|de|VersionColumn", "Protocols|de|VersionLabel", "Protocols|el|AiLabel", "Protocols|el|KindSog",
			"Protocols|fr|AudienceCertificationLabel", "Protocols|fr|MessageLabel", "Protocols|fr|QuestionOption", "Protocols|fr|SectionLabel",
			"Protocols|fr|SignatureSettingsHeader", "Protocols|fr|SignaturesTab", "Protocols|fr|SuggestKindLabel", "Protocols|fr|VersionColumn", "Protocols|fr|VersionLabel",
			"Protocols|fr|VersionsTab", "Protocols|pl|AiLabel", "Protocols|sv|AiLabel", "Protocols|sv|KindPolicy", "Protocols|sv|KindSog", "Protocols|sv|VersionColumn",
			"Protocols|sv|VersionLabel", "Protocols|uk|KindSog", "Signatures|de|MethodPasskey", "Signatures|fr|IntentAttest", "Signatures|it|MethodPasskey",
			// e-Signature S1/S2 (2026-11-25), checked side by side: Status in German, Polish and Swedish; Format in German, French, Polish and
			// Swedish; Details in German; No in Spanish and Italian; Signatures as French writes it.
			"Signatures|de|StatusLabel", "Signatures|pl|StatusLabel", "Signatures|sv|StatusLabel", "Signatures|de|VerifyFormatColumn", "Signatures|fr|VerifyFormatColumn",
			"Signatures|pl|VerifyFormatColumn", "Signatures|sv|VerifyFormatColumn", "Signatures|de|ViewRequestLink", "Signatures|es|No", "Signatures|it|No",
			// Dispatch case review (P5 QA, 2026-11-25), checked side by side: No in Spanish and Italian.
			"DispatchCaseReviews|es|No", "DispatchCaseReviews|it|No",
			"Signatures|fr|SignaturePageTitle", "Signatures|fr|SignaturesHeading", "Signatures|fr|SignaturesModuleTitle",
			// Courses and the Academy (2026-11-25), checked side by side: Name, Option, Version and Videos in German; French
			// Discrimination (D), Version and "pts"; Italian File; Swedish Version; Administrator in German and Polish.
			"Courses|de|NameLine", "Courses|de|OptionNumberFormat", "Courses|de|VersionLabelFormat", "Courses|de|VideosTile",
			"Courses|fr|DiscriminationColumn", "Courses|fr|PointsShort", "Courses|fr|VersionColumn", "Courses|fr|VersionLabelFormat",
			"Courses|it|FileColumn", "Courses|sv|VersionLabelFormat", "AcademyCourses|de|Path.administrator", "AcademyCourses|pl|Path.administrator",

			// Counted phrases whose wording matches English.
			"CommunicationTest|es|ScopeRoles",    // {0} roles
			"CommunicationTest|sv|ScopePerson",   // 1 person
			// Member wellness WL0 (2026-11-25), checked side by side: the same words in these languages.
			"Wellness|fr|PersonnelLink", "Wellness|it|HomeLink", "Wellness|fr|DateColumn", "Wellness|fr|Doc.Date", "Wellness|fr|ActionsColumn",
			"Wellness|fr|SuggestionsColumn", "Wellness|it|FollowUpColumn", "Wellness|it|Basis.check_in",
			"Wellness|de|StatusColumn", "Wellness|pl|StatusColumn", "Wellness|sv|StatusColumn", "Wellness|de|Doc.Status", "Wellness|pl|Doc.Status", "Wellness|sv|Doc.Status",
			// Member wellness WL1 (2026-11-25): the same words in these languages.
			"MemberHealth|fr|DateColumn", "MemberHealth|fr|ActionsColumn", "MemberHealth|es|Osha.No", "MemberHealth|it|Osha.No",
			// Approval chains (2026-11-25), checked side by side: Actions in French; Status in German, Polish and Swedish.
			"Approvals|fr|ActionsColumn", "Approvals|de|StatusLabel", "Approvals|pl|StatusLabel", "Approvals|sv|StatusLabel",
			// Round 9C areas, checked side by side: the same word in that language (Status, Version, Details, Name, Plan, Code, Index, Quiz,
			// Import, Start, Folder, Tag; French Actions, Description, Question(s), Notes, Date, Sources, Licence, Total, Absent, Latitude,
			// Longitude, Certification, Cycle, National, Local, Score; Spanish Instructor, Virtual, Total, Manual, Individual, Local, No),
			// "E-mail"/"Password" as French, Italian and Polish write them, "{0} min" / "{0} h", the Resgrid Academy name, and the ISO FSRS,
			// NREMT NCCP and OSHA programme names.
			"AcademyGuidance|es|LessonMinutes", "AcademyGuidance|fr|LessonMinutes", "AcademyGuidance|it|LessonMinutes", "AcademyGuidance|pl|LessonMinutes",
			"AcademyGuidance|sv|LessonMinutes", "AcademyGuidance|fr|OpenDocs",
			// Release notes (2026-12-12): genuine cognates ("Hotfix" in German, "Maintenance" in French, "Build {0}" in de/fr/it,
			// and the "Resgrid web" product label in el/es/fr/it/pl).
			"AcademyGuidance|de|ReleaseKindHotfix", "AcademyGuidance|de|CoreBuildLabel",
			"AcademyGuidance|fr|ReleaseKindMaintenance", "AcademyGuidance|fr|CoreBuildLabel", "AcademyGuidance|it|CoreBuildLabel",
			"AcademyGuidance|el|ProductCore", "AcademyGuidance|es|ProductCore", "AcademyGuidance|fr|ProductCore",
			"AcademyGuidance|it|ProductCore", "AcademyGuidance|pl|ProductCore",
			"Knowledge|fr|ColumnActions", "Knowledge|fr|ColumnQuestion",
			"Knowledge|fr|CorpusHeader", "Knowledge|de|IndexHeader", "Knowledge|fr|IndexHeader", "Knowledge|sv|IndexHeader", "Knowledge|de|KindAcademy",
			"Knowledge|es|KindAcademy", "Knowledge|fr|KindAcademy", "Knowledge|it|KindAcademy", "Knowledge|pl|KindAcademy", "Knowledge|sv|KindAcademy",
			"Knowledge|uk|KindAcademy", "Knowledge|el|KindAcademy", "Knowledge|fr|KindDocument", "Knowledge|fr|NoteLabel",
			"Knowledge|it|PracticeScenarioLabel", "Knowledge|sv|PracticeScenarioLabel", "Knowledge|fr|SourcesLabel", "Knowledge|de|StatusFilterLabel",
			"Knowledge|pl|StatusFilterLabel", "Knowledge|sv|StatusFilterLabel", "Knowledge|fr|SurfaceAssistant", "Knowledge|fr|VersionLabel",
			"Knowledge|sv|VersionLabel", "AuthoringAids|fr|ModuleNumber", "AuthoringAids|fr|QuestionCountOption", "AuthoringAids|fr|QuestionNumber",
			"LmsClasses|fr|Actions", "LmsClasses|fr|Attendance.Absent", "LmsClasses|fr|Col.Date", "LmsClasses|es|Col.Instructor",
			"LmsClasses|fr|Col.Qualifications", "LmsClasses|fr|Col.Sessions", "LmsClasses|de|Col.Status", "LmsClasses|pl|Col.Status",
			"LmsClasses|sv|Col.Status", "LmsClasses|es|Cost.Instructor", "LmsClasses|fr|Field.Description", "LmsClasses|fr|Field.Latitude",
			"LmsClasses|fr|Field.Longitude", "LmsClasses|fr|Field.Notes", "LmsClasses|es|MinutesFormat", "LmsClasses|fr|MinutesFormat",
			"LmsClasses|it|MinutesFormat", "LmsClasses|pl|MinutesFormat", "LmsClasses|sv|MinutesFormat", "LmsClasses|de|Section.Details",
			"LmsClasses|pl|TagFilter", "LmsClasses|es|Total", "LmsClasses|fr|Total", "LmsClasses|de|VersionLabel", "LmsClasses|fr|VersionLabel",
			"LmsClasses|sv|VersionLabel", "LmsClasses|fr|VersionsHeader", "LmsClasses|es|Virtual", "LmsClasses|fr|WaitlistPositionFormat",
			"LmsExternalLearners|fr|Actions", "LmsExternalLearners|fr|Attendance.Absent", "LmsExternalLearners|fr|Csv.Email",
			"LmsExternalLearners|it|Csv.Email", "LmsExternalLearners|pl|Csv.Email", "LmsExternalLearners|fr|Email", "LmsExternalLearners|it|Email",
			"LmsExternalLearners|pl|Email", "LmsExternalLearners|de|Name", "LmsExternalLearners|it|Portal.Password", "LmsExternalLearners|de|Status",
			"LmsExternalLearners|pl|Status", "LmsExternalLearners|sv|Status", "LmsPrograms|de|AcademyPrefix", "LmsPrograms|es|AcademyPrefix",
			"LmsPrograms|it|AcademyPrefix", "LmsPrograms|pl|AcademyPrefix", "LmsPrograms|sv|AcademyPrefix", "LmsPrograms|fr|ActionsColumn",
			"LmsStandards|fr|Std.Col.Actions", "LmsStandards|de|Std.Col.Items", "LmsStandards|de|Std.Col.Name", "LmsStandards|de|Std.Col.Standard",
			"LmsStandards|it|Std.Col.Standard", "LmsStandards|pl|Std.Col.Standard", "LmsStandards|sv|Std.Col.Standard", "LmsStandards|de|Std.Col.Statement",
			"LmsStandards|de|Std.Col.Status", "LmsStandards|sv|Std.Col.Status", "LmsStandards|es|Std.No", "LmsStandards|it|Std.No",
			"ProtocolAi|fr|ActionsColumn", "ProtocolAi|fr|FrontColumn", "ProtocolAi|fr|QuestionsHeaderFormat", "ProtocolAi|fr|SourceColumn",
			"ProtocolAi|de|StatusColumn", "ProtocolAi|pl|StatusColumn", "ProtocolAi|sv|StatusColumn", "ProtocolAi|de|VersionFormat",
			"ProtocolAi|fr|VersionFormat", "ProtocolAi|sv|VersionFormat", "ProtocolSharing|fr|ColumnActions", "ProtocolSharing|fr|ColumnLicense",
			"ProtocolSharing|de|ColumnStatus", "ProtocolSharing|pl|ColumnStatus", "ProtocolSharing|sv|ColumnStatus", "ProtocolSharing|pl|ImportHeader",
			"ProtocolSharing|fr|LicenseLabel", "ProtocolSharing|de|ListingVersion", "ProtocolSharing|fr|ListingVersion", "ProtocolSharing|sv|ListingVersion",
			"ProtocolSharing|es|MinutesValue", "ProtocolSharing|fr|MinutesValue", "ProtocolSharing|it|MinutesValue", "ProtocolSharing|pl|MinutesValue",
			"ProtocolSharing|sv|MinutesValue", "ProtocolSharing|de|PublicVersion", "ProtocolSharing|fr|PublicVersion", "ProtocolSharing|sv|PublicVersion",
			"Trainings|de|AcademyTab", "Trainings|es|AcademyTab", "Trainings|fr|AcademyTab", "Trainings|it|AcademyTab", "Trainings|pl|AcademyTab",
			"Trainings|sv|AcademyTab", "Trainings|fr|ActionColumn", "Trainings|es|CategoryKind.IsoFsrs", "Trainings|fr|CategoryKind.IsoFsrs",
			"Trainings|it|CategoryKind.IsoFsrs", "Trainings|pl|CategoryKind.IsoFsrs", "Trainings|sv|CategoryKind.IsoFsrs",
			"Trainings|uk|CategoryKind.IsoFsrs", "Trainings|el|CategoryKind.IsoFsrs", "Trainings|ar|CategoryKind.IsoFsrs", "Trainings|es|CategoryKind.Nccp",
			"Trainings|fr|CategoryKind.Nccp", "Trainings|it|CategoryKind.Nccp", "Trainings|pl|CategoryKind.Nccp", "Trainings|sv|CategoryKind.Nccp",
			"Trainings|uk|CategoryKind.Nccp", "Trainings|el|CategoryKind.Nccp", "Trainings|ar|CategoryKind.Nccp", "Trainings|es|CategoryKind.Osha",
			"Trainings|fr|CategoryKind.Osha", "Trainings|it|CategoryKind.Osha", "Trainings|pl|CategoryKind.Osha", "Trainings|sv|CategoryKind.Osha",
			"Trainings|uk|CategoryKind.Osha", "Trainings|el|CategoryKind.Osha", "Trainings|ar|CategoryKind.Osha", "Trainings|fr|CertificationColumn",
			"Trainings|fr|DescriptionColumn", "Trainings|fr|DescriptionLabel", "Trainings|de|DetailsHeader", "Trainings|fr|Doc.Code",
			"Trainings|fr|Doc.Cycle", "Trainings|fr|Doc.Date", "Trainings|es|Doc.Individual", "Trainings|es|Doc.Local", "Trainings|fr|Doc.Local",
			"Trainings|de|Doc.National", "Trainings|fr|Doc.National", "Trainings|sv|Doc.Period", "Trainings|sv|Doc.Status", "Trainings|pl|HistoryReasonReset",
			"Trainings|it|HomeLink", "Trainings|es|HoursValue", "Trainings|fr|HoursValue", "Trainings|it|HoursValue", "Trainings|fr|LeaveNoteLabel",
			"Trainings|de|NameColumn", "Trainings|fr|Prg.Actions", "Trainings|fr|Prg.Col.Certification", "Trainings|de|Prg.Col.Code",
			"Trainings|fr|Prg.Col.Code", "Trainings|fr|Prg.Col.Date", "Trainings|es|Prg.Col.NccpIndividual", "Trainings|es|Prg.Col.NccpLocal",
			"Trainings|fr|Prg.Col.NccpLocal", "Trainings|de|Prg.Col.NccpNational", "Trainings|fr|Prg.Col.NccpNational", "Trainings|de|Prg.Col.Status",
			"Trainings|pl|Prg.Col.Status", "Trainings|sv|Prg.Col.Status", "Trainings|fr|Prg.Description", "Trainings|pl|Prg.Folder", "Trainings|de|Prg.Name",
			"Trainings|fr|Prg.Notes", "Trainings|fr|Prg.Notify.CertTitle", "Trainings|sv|Prg.Parent", "Trainings|sv|Prg.Period", "Trainings|de|Prg.Plan",
			"Trainings|es|Prg.Plan", "Trainings|fr|Prg.Plan", "Trainings|pl|Prg.Plan", "Trainings|sv|Prg.Plan", "Trainings|fr|Prg.Source",
			"Trainings|fr|Prg.Subject.CertificationType", "Trainings|fr|QuestionColumn", "Trainings|fr|QuestionCountValue",
			"Trainings|fr|QuestionNumberLabel", "Trainings|fr|QuestionTab", "Trainings|fr|QuestionsLabel", "Trainings|de|QuizSection",
			"Trainings|fr|QuizSection", "Trainings|it|QuizSection", "Trainings|pl|QuizSection", "Trainings|sv|QuizSection", "Trainings|fr|Rec.DatesColumn",
			"Trainings|de|Rec.ImportTab", "Trainings|pl|Rec.ImportTab", "Trainings|es|Rec.ManualCreditLabel", "Trainings|fr|Rec.NotesLabel",
			"Trainings|fr|Rec.RoundingMinutesValue", "Trainings|es|Rec.TargetValue", "Trainings|fr|Rec.TargetValue", "Trainings|it|Rec.TargetValue",
			"Trainings|de|Rec.TemplateBodyLabel", "Trainings|de|RecordCompletions.NoteOptional", "Trainings|fr|ScoreColumn", "Trainings|de|StartTab",
			"Trainings|pl|StartTab", "Trainings|sv|StartTab", "Trainings|de|StatusLabel", "Trainings|pl|StatusLabel", "Trainings|sv|StatusLabel",
			"Trainings|de|Std.Tab.Standards", "Trainings|de|Verify.Member", "Trainings|sv|Verify.Status", "Addons|de|AddonsHeader", "Addons|de|BillingLinks",
			"ContentNotices|fr|Requirement.Enforced.Certification",
			// 2026-11-26 certification sweep notices: "Certification" is the French word too (the notice title).
			"ContentNotices|fr|Certification.Title",
			// Round 9A certification requirements, checked side by side: "Certification" and "Type" are the French words too.
			"Trainings|fr|CertReq.Col.Certification", "Trainings|fr|CertReq.ItemKind",
			// Industrial ERT G3 (2026-11-28), checked side by side: "{0} h" and "{0} min" are the same abbreviations, "No" the same word.
			"FireProtection|es|HoursValue", "FireProtection|fr|HoursValue", "FireProtection|es|MinutesValue", "FireProtection|fr|MinutesValue",
			"FireProtection|pl|MinutesValue", "FireProtection|sv|MinutesValue", "FireProtection|es|No", "FireProtection|it|No",
			// Workforce Pro Tasks (2026-11-28), checked side by side: "Normal" (priority) in German, Spanish and Swedish, "Roles" in Spanish,
			// "Actions" and "Description" in French, and "Escalation" as Italian uses it, are the same words.
			"Tasks|de|Priority2", "Tasks|es|Priority2", "Tasks|sv|Priority2", "Tasks|es|Roles", "Tasks|fr|ColActions", "Tasks|fr|Description", "Tasks|it|Escalation",
			// SM10b (2026-11-28), checked side by side: "Signature" is the French word too, and "Total" the Spanish and French one.
			"Tasks|fr|Signature", "Tasks|fr|SignatureLevel1", "Tasks|es|ReportTotal", "Tasks|fr|ReportTotal",
			// Workforce Pro SM11 reviews (2026-11-28), checked side by side: "System" is the product name (Resgrid) and ReviewerKind3 is the
			// member's name alone ("{0}") in every language; "Roles" in Spanish, "Actions" and "Référence de signature" spelling in French,
			// and the Italian checklist fallback are the same words.
			"Reviews|ar|System", "Reviews|de|System", "Reviews|el|System", "Reviews|es|System", "Reviews|fr|System", "Reviews|it|System",
			"Reviews|pl|System", "Reviews|sv|System", "Reviews|uk|System",
			"Reviews|ar|ReviewerKind3", "Reviews|de|ReviewerKind3", "Reviews|el|ReviewerKind3", "Reviews|es|ReviewerKind3", "Reviews|fr|ReviewerKind3",
			"Reviews|it|ReviewerKind3", "Reviews|pl|ReviewerKind3", "Reviews|sv|ReviewerKind3", "Reviews|uk|ReviewerKind3",
			"Reviews|es|ReviewerRoles", "Reviews|fr|ColActions", "Reviews|fr|SignatureReference", "Reviews|it|NotifyChecklistFallback",
			// Shifts SM4 time off (2026-12-06), checked side by side: "{0} KB" is the same file-size abbreviation in German and Greek.
			"ShiftTimeOff|de|FileSizeKb", "ShiftTimeOff|el|FileSizeKb",
			// Shifts SM4 availability (2026-12-07), checked side by side: "{0} min" and "{0} h" are the same abbreviations, "No" the same word.
			"ShiftAvailability|es|MinutesFormat", "ShiftAvailability|fr|MinutesFormat", "ShiftAvailability|it|MinutesFormat",
			"ShiftAvailability|pl|MinutesFormat", "ShiftAvailability|sv|MinutesFormat", "ShiftAvailability|es|HoursFormat",
			"ShiftAvailability|fr|HoursFormat", "ShiftAvailability|es|No", "ShiftAvailability|it|No",
			// Private inbound dispatch numbers (2026-12-29): "Status" is the same column word in German and Swedish, "Description" in French.
			"DedicatedNumber|de|Status", "DedicatedNumber|sv|Status", "IntakeChannels|fr|Description",
			// Shifts SM5 callbacks (2026-12-07), checked side by side: "Status" is the same column word in German, Polish and Swedish.
			"ShiftCallbacks|de|Col.Status", "ShiftCallbacks|pl|Col.Status", "ShiftCallbacks|sv|Col.Status",
			// Workforce Pro SM6 hiring assistant (2026-12-08), checked side by side: the same word in these languages (Status, Name, Version, Hash,
			// System; French Active, Spanish Roles and Manual, Spanish and Italian No) and the same "{0} h" and "{0} min" abbreviations.
			"CallbackLists|fr|Active", "CallbackLists|de|Col.Hash", "CallbackLists|es|Col.Hash", "CallbackLists|it|Col.Hash", "CallbackLists|sv|Col.Hash",
			"CallbackLists|de|Col.Name", "CallbackLists|de|Field.Name", "CallbackLists|de|Col.Status", "CallbackLists|pl|Col.Status", "CallbackLists|sv|Col.Status",
			"CallbackLists|de|Col.Version", "CallbackLists|fr|Col.Version", "CallbackLists|sv|Col.Version", "CallbackLists|de|VersionValue",
			"CallbackLists|fr|VersionValue", "CallbackLists|sv|VersionValue", "CallbackLists|es|Field.RoleIds", "CallbackLists|es|Purpose.Manual",
			"CallbackLists|es|ResetReason.Manual", "CallbackLists|es|No", "CallbackLists|it|No", "CallbackLists|pl|SystemActor",
			"CallbackLists|es|HoursValue", "CallbackLists|fr|HoursValue", "CallbackLists|it|HoursValue", "CallbackLists|sv|HoursValue",
			"CallbackLists|es|MinutesValue", "CallbackLists|fr|MinutesValue", "CallbackLists|it|MinutesValue", "CallbackLists|pl|MinutesValue",
			"CallbackLists|sv|MinutesValue",
			// Shifts SM2 workspace (2026-12-07), checked side by side: the same word in these languages (Status, Name, Code, Minimum, Date,
			// Type, Mode, Actions, Rotations, Notifications, Certification; Spanish Color).
			"ShiftWorkspace|de|Board.ColStatus", "ShiftWorkspace|pl|Board.ColStatus", "ShiftWorkspace|sv|Board.ColStatus",
			"ShiftWorkspace|fr|Board.CertWarning", "ShiftWorkspace|fr|Board.ColDate", "ShiftWorkspace|fr|Board.Date",
			"ShiftWorkspace|de|Editor.Code", "ShiftWorkspace|fr|Editor.Code", "ShiftWorkspace|es|Editor.Color", "ShiftWorkspace|de|Editor.Name",
			"ShiftWorkspace|de|Editor.SeatMinimum", "ShiftWorkspace|fr|Editor.SeatMinimum", "ShiftWorkspace|pl|Editor.SeatMinimum",
			"ShiftWorkspace|sv|Editor.SeatMinimum", "ShiftWorkspace|fr|Editor.Type", "ShiftWorkspace|de|Ws.Crews.Name", "ShiftWorkspace|fr|Ws.Shifts.Actions",
			"ShiftWorkspace|fr|Ws.Tab.Notifications", "ShiftWorkspace|fr|Ws.Tab.Rotations", "ShiftWorkspace|fr|Ws.Templates.Mode", "ShiftWorkspace|de|Ws.Templates.Name",
			// Workforce Pro SM7 labor reports (2026-12-07), checked side by side: "No" (not opted out) is the same word in Spanish and Italian.
			"TimePayReports|es|OptOutNone", "TimePayReports|it|OptOutNone",
			// Workforce Pro SM7 time clock geofence (2026-12-07), checked side by side: "Station" is the same word in Swedish.
			"TimePay|sv|Station",
			// Workforce Pro SM8 bids and seniority (2026-12-08), checked side by side: the same word in these languages.
			"ShiftBids|de|KindPosition", "ShiftBids|de|Name", "ShiftBids|de|Status", "ShiftBids|de|TieBreakName", "ShiftBids|fr|Code",
			"ShiftBids|fr|MinutesN", "ShiftBids|fr|Places", "ShiftBids|pl|Status", "ShiftBids|sv|Full", "ShiftBids|sv|KindPosition",
			"ShiftBids|sv|Period", "ShiftBids|sv|Status",
			// Shifts SM9 packs, activity points, response objectives and labor analytics (2026-12-08), checked side by side: the same word in
			// the language ("optional", "Position", "Name", "Budget" in German; "No" in Spanish and Italian; "Points", "Date", "Total", "Absence",
			// "Note" in French; "Program" in Polish and Swedish; "Period", "Start", "Station" in Swedish; "Dashboard" as Italian uses it).
			"ShiftPacks|de|Ecc.Optional", "ShiftPacks|de|Calc.PositionName", "ShiftPacks|de|Eoc.TemplateName", "ShiftPacks|es|No", "ShiftPacks|it|No",
			"ShiftPacks|fr|Tab.Hub", "ActivityPoints|es|No", "ActivityPoints|it|No", "ActivityPoints|fr|PacksBreadcrumb", "ActivityPoints|fr|Points",
			"ActivityPoints|fr|PointsPerUnit", "ActivityPoints|fr|Date", "ActivityPoints|pl|Tab.Setup", "ActivityPoints|sv|Tab.Setup",
			"ResponseObjectives|fr|PacksBreadcrumb", "LaborAnalytics|de|Budget", "LaborAnalytics|de|Budgets", "LaborAnalytics|de|Name",
			"LaborAnalytics|de|PositionNumber", "LaborAnalytics|de|Dim_position", "LaborAnalytics|es|No", "LaborAnalytics|es|Total",
			"LaborAnalytics|fr|Budget", "LaborAnalytics|fr|Budgets", "LaborAnalytics|fr|CauseAbsence", "LaborAnalytics|fr|Note", "LaborAnalytics|fr|Total",
			"LaborAnalytics|it|Budget", "LaborAnalytics|it|Dashboard", "LaborAnalytics|it|No", "LaborAnalytics|sv|Budget", "LaborAnalytics|sv|Period",
			"LaborAnalytics|sv|PeriodStart", "LaborAnalytics|sv|PositionNumber", "LaborAnalytics|sv|Dim_position", "LaborAnalytics|sv|Dim_station",
		};

		[Test]
		public void guarded_areas_should_have_a_resource_file_for_every_supported_language()
		{
			var root = LocalizationRoot();

			foreach (var area in GuardedAreas)
			{
				foreach (var language in Languages)
				{
					var path = Path.Combine(root, $"{area}.{language}.resx".Replace('/', Path.DirectorySeparatorChar));
					File.Exists(path).Should().BeTrue($"{area} should ship a {language} resource file");
				}
			}
		}

		[Test]
		public void guarded_areas_should_have_every_english_key_in_every_language()
		{
			var root = LocalizationRoot();

			foreach (var area in GuardedAreas)
			{
				var english = Load(Path.Combine(root, $"{area}.en.resx".Replace('/', Path.DirectorySeparatorChar)));

				foreach (var language in Languages)
				{
					var translated = Load(Path.Combine(root, $"{area}.{language}.resx".Replace('/', Path.DirectorySeparatorChar)));
					var missing = english.Keys.Where(k => !translated.ContainsKey(k)).ToList();

					missing.Should().BeEmpty($"{area}.{language} is missing keys present in English");
				}
			}
		}

		[Test]
		public void guarded_areas_should_not_contain_english_placeholders()
		{
			var root = LocalizationRoot();

			foreach (var area in GuardedAreas)
			{
				var english = Load(Path.Combine(root, $"{area}.en.resx".Replace('/', Path.DirectorySeparatorChar)));

				var areaName = area.Substring(area.LastIndexOf('/') + 1);

				foreach (var language in Languages)
				{
					var translated = Load(Path.Combine(root, $"{area}.{language}.resx".Replace('/', Path.DirectorySeparatorChar)));

					var untranslated = english
						.Where(pair => translated.TryGetValue(pair.Key, out var value)
							&& value == pair.Value
							&& !KnownIdentical.Contains($"{areaName}|{language}|{pair.Key}")
							&& !KnownIdenticalEverywhere.Contains($"{areaName}|{pair.Key}"))
						.Select(pair => pair.Key)
						.ToList();

					untranslated.Should().BeEmpty(
						$"{area}.{language} still holds the English text for these keys — a member reading " +
						"this locale would be shown English");
				}
			}
		}

		[Test]
		public void guarded_areas_should_never_be_left_as_the_visual_studio_starter_template()
		{
			var root = LocalizationRoot();

			foreach (var area in GuardedAreas)
			{
				foreach (var language in Languages)
				{
					var translated = Load(Path.Combine(root, $"{area}.{language}.resx".Replace('/', Path.DirectorySeparatorChar)));

					// An unpopulated resx keeps the template's sample entries. 22 areas in this repo
					// are in exactly that state, which is how the debt went unnoticed for so long.
					translated.ContainsKey("Name1").Should().BeFalse($"{area}.{language} was never populated");
					translated.ContainsKey("Bitmap1").Should().BeFalse($"{area}.{language} was never populated");
				}
			}
		}
	}
}
