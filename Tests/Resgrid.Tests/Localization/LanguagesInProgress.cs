using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Resgrid.Localization;

namespace Resgrid.Tests.Localization
{
	/// <summary>
	/// Languages people can pick while their translation is still being filled in, screen group by screen group. What is
	/// not translated yet shows in English. Tests that ask for a complete language use <see cref="CompleteCultures"/>;
	/// add each resource base to its language here when it is finished, and drop the language here and in
	/// <see cref="SupportedLocales"/> when all are.
	/// </summary>
	public static class LanguagesInProgress
	{
		/// <summary>Finished resource bases per language: every key translated but <see cref="IsMessage"/>, no English left.</summary>
		private static readonly Dictionary<string, string[]> Finished = new(StringComparer.Ordinal)
		{
			// Dutch, slice 1 (2026-12-23): sign-in, home, dashboard, calls, units, personnel, stations, map, messages, notes, shifts.
			["nl"] = new[]
			{
				"Common",
				"Account/Login",
				"Areas/User/TwoFactor/TwoFactor",
				"Areas/User/Account/ForcePasswordChange",
				"Areas/User/Home/HomeDashboard",
				"Areas/User/Home/DashboardWidgets",
				"Areas/User/Home/EditProfile",
				"Areas/User/Profile/Profile",
				"Areas/User/Search/Search",
				"Areas/User/Notifications/Notifications",
				"Areas/User/Dispatch/Call",
				"Areas/User/Dispatch/Dashboard",
				"Areas/User/Dispatch/IntakeConversation",
				"Areas/User/Dispatch/DestinationAdvice",
				"Areas/User/Dispatch/LocationHistory",
				"Areas/User/Dispatch/RecurringCalls",
				"Areas/User/CustomStatuses/CustomStatuses",
				"Areas/User/Units/Units",
				"Areas/User/Personnel/Person",
				"Areas/User/Groups/Groups",
				"Areas/User/DispatcherDesk/DispatcherDesk",
				"Areas/User/Mapping/Mapping",
				"Areas/User/Mapping/MapIconLegend",
				"Areas/User/Mapping/MapVisualizations",
				"Areas/User/Mapping/RoadClosures",
				"Areas/User/Mapping/TravelMode",
				"Areas/User/Mapping/VehicleSize",
				"Areas/User/Mapping/DestinationRules",
				"Areas/User/Messages/Messages",
				"Areas/User/Notes/Note",
				"Areas/User/Shifts/Shifts",
				"Areas/User/ShiftWorkspace/ShiftWorkspace",
				"Areas/User/ShiftCoverage/ShiftCoverage",
				"Areas/User/ScreenText/ScreenText",
				// Slice 2 (2026-12-23): administration.
				"Areas/User/Account/DeleteAccount",
				"Areas/User/Addons/Addons",
				"Areas/User/AiDispatch/AiDispatch",
				"Areas/User/Calendar/Calendar",
				"Areas/User/CallbackLists/CallbackLists",
				"Areas/User/CommunicationTest/CommunicationTest",
				"Areas/User/Contacts/Contacts",
				"Areas/User/CustomMaps/CustomMaps",
				"Areas/User/DataProtection/DataProtection",
				"Areas/User/Department/CadUpdates",
				"Areas/User/Department/DedicatedNumber",
				"Areas/User/Department/Department",
				"Areas/User/Department/DepartmentTypes",
				"Areas/User/Department/IntakeChannels",
				"Areas/User/DepartmentImport/DepartmentImport",
				"Areas/User/DispatchCaseReviews/DispatchCaseReviews",
				"Areas/User/Documents/Documents",
				"Areas/User/EnhancedAi/EnhancedAi",
				"Areas/User/Forms/Forms",
				"Areas/User/IndoorMaps/IndoorMaps",
				"Areas/User/LaborRules/LaborRules",
				"Areas/User/Links/Links",
				"Areas/User/Logs/Logs",
				"Areas/User/Mapping/EventLayers",
				"Areas/User/Moderation/Moderation",
				"Areas/User/Orders/Orders",
				"Areas/User/ProtectedWorkflows/ProtectedWorkflows",
				"Areas/User/ProtocolAi/ProtocolAi",
				"Areas/User/ProtocolSharing/ProtocolSharing",
				"Areas/User/Protocols/Protocols",
				"Areas/User/Reports/FlaggedReport",
				"Areas/User/Reports/OnShiftHours",
				"Areas/User/Reports/Reports",
				"Areas/User/ResponseObjectives/ResponseObjectives",
				"Areas/User/Routes/Routes",
				"Areas/User/ScheduleAssistant/ScheduleAssistant",
				"Areas/User/Security/Security",
				"Areas/User/ShiftAvailability/ShiftAvailability",
				"Areas/User/ShiftBids/ShiftBids",
				"Areas/User/ShiftCallbacks/ShiftCallbacks",
				"Areas/User/ShiftLogs/ShiftLogs",
				"Areas/User/ShiftNotifications/ShiftNotifications",
				"Areas/User/ShiftPacks/ShiftPacks",
				"Areas/User/ShiftRecall/ShiftRecall",
				"Areas/User/ShiftRotations/ShiftRotations",
				"Areas/User/ShiftSharing/ShiftSharing",
				"Areas/User/ShiftTimeOff/ShiftTimeOff",
				"Areas/User/ShiftTradeLedger/ShiftTradeLedger",
				"Areas/User/Shifts/ShiftStaffingAutomation",
				"Areas/User/Subscription/Subscription",
				"Areas/User/SystemMessages/SystemMessages",
				"Areas/User/Templates/Templates",
				"Areas/User/UserDefinedFields/UserDefinedFields",
				"Areas/User/Voice/Voice",
				"Areas/User/WeatherAlerts/WeatherAlerts",
				"Areas/User/Workflows/Workflows",
				// Slice 3 (2026-12-23): records, training, inventory, work orders, checklists, back office, pay and invoicing.
				"Areas/User/ActivityPoints/ActivityPoints",
				"Areas/User/Approvals/Approvals",
				"Areas/User/AssetLifecycle/AssetLifecycle",
				"Areas/User/CalOesMars/CalOesMars",
				"Areas/User/Certifications/Certifications",
				"Areas/User/Checklists/Checklists",
				"Areas/User/ContentSets/ContentSets",
				"Areas/User/ContractorBilling/ContractorBilling",
				"Areas/User/Courses/Courses",
				"Areas/User/Deployments/Deployments",
				"Areas/User/FireProtection/FireProtection",
				"Areas/User/IncidentBackOffice/IncidentBackOffice",
				"Areas/User/Inventory/Inventory",
				"Areas/User/Inventory/InventoryImport",
				"Areas/User/Invoicing/Invoicing",
				"Areas/User/Knowledge/AuthoringAids",
				"Areas/User/Knowledge/Knowledge",
				"Areas/User/LaborAnalytics/LaborAnalytics",
				"Areas/User/LmsClasses/LmsClasses",
				"Areas/User/LmsExports/LmsExports",
				"Areas/User/LmsExternalLearners/LmsExternalLearners",
				"Areas/User/LmsPrograms/LmsPrograms",
				"Areas/User/LmsSkills/LmsSkills",
				"Areas/User/LmsStandards/LmsStandards",
				"Areas/User/MarineConditions/MarineConditions",
				"Areas/User/PeopleCounts/PeopleCounts",
				"Areas/User/PublicConditions/PublicConditions",
				"Areas/User/Records/Records",
				"Areas/User/Records/ReportSources",
				"Areas/User/Reviews/Reviews",
				"Areas/User/Signatures/Signatures",
				"Areas/User/Tasks/Tasks",
				"Areas/User/TimePay/TimePay",
				"Areas/User/TimePay/TimePayReports",
				"Areas/User/TrainingReviews/TrainingReviews",
				"Areas/User/Trainings/Trainings",
				"Areas/User/Wellness/MemberHealth",
				"Areas/User/Wellness/Wellness",
				"Areas/User/WorkOrders/WorkOrders",
				"Areas/User/Workforce/Workforce",
				// Slice 4 (2026-12-23): Admin Assist help and the Academy. Its seeded content is checked by SeedContentLocalizationTests.
				"Areas/User/Academy/AcademyCourses",
				"Areas/User/Academy/AcademyGuidance",
				"Areas/User/AdminAssist/AdminAssist",
			}
		};

		/// <summary>
		/// Text that leaves the screen: mail, SMS, push and voice to members, what moderation stores in a message, and texts someone
		/// has to approve. It stays English in an unfinished language until a speaker has checked it, so its files leave these keys out.
		/// </summary>
		private static readonly Dictionary<string, string> Messages = new(StringComparer.Ordinal)
		{
			["Areas/User/ShiftOutreach/ShiftOutreach"] = "",
			["Areas/User/SystemMessages/SystemMessages"] = "^(?!(AdpPin(Title|Instructions|Label|Mfa|Save|Saved)|AdpReleaseSettings|AdpSmsMode|AdpVoiceMode|AdpGeneric|AdpAfterPin|AdpAllowed|AdpSupportConsent|AdpEgressWarning)$)",
			["Areas/User/CommunicationTest/CommunicationTest"] = "^Message(Email|Push|Sms|Voice)",
			["Areas/User/DepartmentImport/DepartmentImport"] = "^Notify\\.",
			["Areas/User/Department/DedicatedNumber"] = "^(LanguageDisclosure\\.|VoiceReply\\.OperatorNotice$|VoiceCaptions\\.OperatorNotice$)",
			["Areas/User/Moderation/Moderation"] = "^(Completion(ContentRemoved|NoContentRemoved|AdminNoteHtml|Subject|Body)|SystemSenderName|Moderated\\w+)$",
			["Areas/User/ProtectedWorkflows/ProtectedWorkflows"] = "^Notice(Expiry|Expiring|Expired|Failure)(Title|Body)$",
			["Areas/User/ShiftCallbacks/ShiftCallbacks"] = "^Notice\\.",
			["Areas/User/ShiftPacks/ShiftPacks"] = "^Alert\\.",
			["Areas/User/ShiftRecall/ShiftRecall"] = "^Notice\\.",
			["Areas/User/Checklists/Checklists"] = "^Reminder(Title|Message)$",
			["Areas/User/ContentNotices/ContentNotices"] = "",
			["Areas/User/ContentSets/ContentSets"] = "^Notice\\.",
			["Areas/User/Courses/Courses"] = "^Notify\\.",
			["Areas/User/FireProtection/FireProtection"] = "^Alert(Impairment|Watch|RoundMissed)",
			["Areas/User/IncidentBackOffice/IncidentBackOffice"] = "^Notice\\.(ClaimDeadline|ExercisePrefix|FillArrived|PositionAssigned\\.\\w+|SelfServiceCode|Title)$",
			["Areas/User/Inventory/Inventory"] = "^M5AlertNotification",
			["Areas/User/LmsClasses/LmsClasses"] = "^Notice\\.",
			["Areas/User/LmsExternalLearners/LmsExternalLearners"] = "^Mail\\.",
			["Areas/User/Reviews/Reviews"] = "^Notify(\\w+Title|ChecklistFallback)$",
			["Areas/User/Tasks/Tasks"] = "^Notify\\w+Title$",
			["Areas/User/TrainingReviews/TrainingReviews"] = "^Notice\\.",
			["Areas/User/Trainings/Trainings"] = "^(Prg|CertReq)\\.Notify\\.",
			["Areas/User/WorkOrders/WorkOrders"] = "^Notification(Title|Message)$",
		};

		public static bool IsMessage(string resourceBase, string key) => Messages.TryGetValue(resourceBase, out var pattern) && Regex.IsMatch(key, pattern);

		/// <summary>A message key an unfinished language leaves out on purpose.</summary>
		public static bool IsHeld(string language, string resourceBase, string key) => IsInProgress(language) && IsMessage(resourceBase, key);

		public static IEnumerable<string> All => Finished.Keys;

		public static bool IsInProgress(string language) => !SupportedLocales.IsComplete(language);

		public static IReadOnlyList<string> FinishedBases(string language) => Finished[language];

		public static bool IsFinished(string language, string resourceBase) => Finished[language].Contains(resourceBase, StringComparer.Ordinal);

		/// <summary>The cultures one resource base is complete in: the complete languages, and any other language that has finished this base.</summary>
		public static string[] CulturesFor(string resourceBase) => SupportedLocales.GetSupportedCultures()
			.Where(c => SupportedLocales.IsComplete(c) || IsFinished(c, resourceBase)).ToArray();

		/// <summary>The supported cultures whose translation is complete, English included.</summary>
		public static string[] CompleteCultures() => SupportedLocales.GetSupportedCultures().Where(SupportedLocales.IsComplete).ToArray();
	}
}
