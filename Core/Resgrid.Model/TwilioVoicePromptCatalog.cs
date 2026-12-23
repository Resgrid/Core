using System.Collections.Generic;

namespace Resgrid.Model
{
	public static class TwilioVoicePromptCatalog
	{
		public const string CallClosed = "This call has been closed. Goodbye.";
		public const string RespondingToScene = "You have been marked responding to the scene. Goodbye.";
		public const string InvalidSelection = "Sorry, that was not a valid selection.";
		public const string VerificationGreeting = "Hello, this is Resgrid calling with your verification code.";
		public const string VerificationClosing = "That was your Resgrid verification code. Goodbye.";
		public const string InboundVoiceUnavailable = "Thank you for calling the Resgrid automated personnel system. The number you called is not tied to an active department, or the department doesn't have this feature enabled. Goodbye.";
		public const string VoiceVerificationFailure = "We couldn't complete your verification call. Please request a new code and try again. Goodbye.";
		public const string MainMenuSelectionIntro = "Please select from the following options.";
		public const string MainMenuActiveCalls = "To list current active calls, press 1.";
		public const string MainMenuUserStatuses = "To list current user statuses, press 2.";
		public const string MainMenuUnitStatuses = "To list current unit statuses, press 3.";
		public const string MainMenuCalendarEvents = "To list upcoming calendar events, press 4.";
		public const string MainMenuShifts = "To list upcoming shifts, press 5.";
		public const string MainMenuSetStatus = "To set your current status, press 6.";
		public const string MainMenuPublicReport = "To make a report or speak to a dispatcher, press 8.";
		public const string MainMenuSetStaffing = "To set your current staffing level, press 7.";
		public const string RepeatAndRespondToScene = "Press 0 to repeat. Press 1 to respond to the scene.";
		public const string OutboundDispatchMenu = "To hear the dispatch again, press 1. To hear response options, press 2.";
		public const string OutboundResponseSelectionIntro = "To choose a response option, enter the option number, then press pound.";
		public const string RepeatDispatchWithPound = "To hear the dispatch again, enter 0 and press pound.";
		public const string GoBackToMainMenu = "Press 0 to go back to the main menu.";
		public const string GoBackToMainMenuWithPound = "To go back to the main menu, enter 0 and press pound.";
		public const string StatusSelectionIntro = "To set your current status, enter the number of your selection, then press pound.";
		public const string StaffingSelectionIntro = "To set your current staffing, enter the number of your selection, then press pound.";
		public const string InvalidStatusSelection = "Invalid status selection. Returning to the main menu.";
		public const string NoStatusSelection = "No status selection made. Returning to the main menu.";
		public const string InvalidStaffingSelection = "Invalid staffing selection. Returning to the main menu.";
		public const string NoStaffingSelection = "No staffing selection made. Returning to the main menu.";
		public const string UnverifiedNumberCannotSet = "The number you are calling from is not verified. To set your status or staffing by phone, verify it in your Resgrid profile.";
		public const string CommunicationTestRecorded = "Thank you. Your response has been recorded.";
		public const string CommunicationTestGreeting = "This is a Resgrid communication test. This is only a test. There is no emergency.";
		public const string CommunicationTestPressOne = "Press 1 to confirm you received this call.";
		public const string CommunicationTestNoResponse = "No confirmation was received. Goodbye.";

		public const string PleaseWaitForDispatch = "Please wait while we prepare your dispatch information.";

		public const string PleaseWaitForInformation = "Please wait while we gather that information.";

		// Enhanced AI voice intake on a department's dedicated number (call-intake-and-ai-destinations-plan.md D2). Department-neutral on
		// purpose: the same audio is cached for every department. The emergency number comes from IntakeConfig.EmergencyNumber (a
		// deployment setting, the same for every department), so the prompts that name it are properties, not constants.
		public static string VoiceIntakeGreeting => $"Thank you for calling. This automated line records your request, and a dispatcher will review it. If this is a life-threatening emergency, hang up and dial {EmergencyNumber.Current}.";
		public const string VoiceIntakeAskNature = "Please tell us the emergency or request, then pause.";
		public const string VoiceIntakeAskLocation = "Please say the address or location, including the city.";
		public const string VoiceIntakeAskCallerName = "Please say your name.";
		public const string VoiceIntakeAskCallback = "Please say or key in the best number to call you back on, then press pound. To use the number you are calling from, press star.";
		public const string VoiceIntakeNotHeard = "Sorry, we did not catch that.";
		public const string VoiceIntakeCompleted = "Thank you. Your request has been recorded and a dispatcher will review it. Goodbye.";
		public static string VoiceIntakeFailed => $"Sorry, we could not record your request. Please text this number or call back. For emergencies, dial {EmergencyNumber.Current}. Goodbye.";
		public static string VoiceIntakeNothingHeard => $"We did not hear a request. Please call back or text this number. For emergencies, dial {EmergencyNumber.Current}. Goodbye.";
		public static string VoiceIntakeTextOnly => $"This line takes text messages. Please text this number. For emergencies, dial {EmergencyNumber.Current}. Goodbye.";
		public static string VoiceIntakeNumberInactive => $"This number is no longer in service for the department. For emergencies, dial {EmergencyNumber.Current}. Goodbye.";
		public const string VoiceIntakeGate = "Thank you for calling. To leave a request for the dispatcher, press 1 now.";
		public static string VoiceIntakeUnavailable => $"This line cannot take your call. For emergencies, dial {EmergencyNumber.Current}. Goodbye.";

		/// <summary>
		/// The voice intake gate when the number records calls (M0332): the caller's 1 is the consent to the recording, which only starts after
		/// it. Names the department, so the audio is cached per department.
		/// </summary>
		public static string VoiceIntakeRecordedGate(string departmentName) =>
			$"This is an emergency dispatch number for {(string.IsNullOrWhiteSpace(departmentName) ? "the department" : departmentName.Trim())}, and this conversation will be recorded. To accept and proceed, press 1 now.";

		public static string CallClosedByNumber(string callNumber) => $"This call, ID {callNumber}, has been closed. Goodbye.";

		public static string RespondingToStation(string stationName) => $"You have been marked responding to {stationName}. Goodbye.";

		public static string RespondToStationOption(int digit, string stationName) => $"To respond to {stationName}, enter {digit} and press pound.";

		public static string RespondToSceneOption(int digit) => $"To respond to the scene, enter {digit} and press pound.";

		public static string VerificationCode(string spokenCode) => $"Your verification code is: {spokenCode}.";

		public static string MainMenuGreeting(string firstName, string departmentName) => $"Hello {firstName}. This is the Resgrid automated voice system for {departmentName}.";

		public static string StatusOption(int digit, string buttonText) => $"For {buttonText}, enter {digit} and press pound.";

		public static string StaffingOption(int digit, string buttonText) => $"For {buttonText}, enter {digit} and press pound.";

		public static string StatusMarked(string buttonText) => $"You have been marked as {buttonText}. Goodbye.";

		public static string StaffingMarked(string buttonText) => $"You have been marked as {buttonText}. Goodbye.";

		public static IReadOnlyCollection<string> GetStaticPrompts()
		{
			return new[]
			{
				CallClosed,
				RespondingToScene,
				InvalidSelection,
				VerificationGreeting,
				VerificationClosing,
				InboundVoiceUnavailable,
				VoiceVerificationFailure,
				MainMenuSelectionIntro,
				MainMenuActiveCalls,
				MainMenuUserStatuses,
				MainMenuUnitStatuses,
				MainMenuCalendarEvents,
				MainMenuShifts,
				MainMenuSetStatus,
				MainMenuSetStaffing,
				MainMenuPublicReport,
				RepeatAndRespondToScene,
				OutboundDispatchMenu,
				OutboundResponseSelectionIntro,
				RepeatDispatchWithPound,
				GoBackToMainMenu,
				GoBackToMainMenuWithPound,
				StatusSelectionIntro,
				StaffingSelectionIntro,
				InvalidStatusSelection,
				NoStatusSelection,
				InvalidStaffingSelection,
				NoStaffingSelection,
				UnverifiedNumberCannotSet,
				CommunicationTestRecorded,
				CommunicationTestGreeting,
				CommunicationTestPressOne,
				CommunicationTestNoResponse,
				PleaseWaitForDispatch,
				PleaseWaitForInformation,
				VoiceIntakeGreeting,
				VoiceIntakeAskNature,
				VoiceIntakeAskLocation,
				VoiceIntakeAskCallerName,
				VoiceIntakeAskCallback,
				VoiceIntakeNotHeard,
				VoiceIntakeCompleted,
				VoiceIntakeFailed,
				VoiceIntakeNothingHeard,
				VoiceIntakeTextOnly,
				VoiceIntakeNumberInactive,
				VoiceIntakeGate,
				VoiceIntakeUnavailable
			};
		}
	}
}
