using Resgrid.Web.Services.Models.v4.CallProtocols;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;
using System;
using System.Collections.Generic;

using Newtonsoft.Json;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Web.Services.Models.v4.Calls
{
	/// <summary>
	/// Depicts a call in the Resgrid system.
	/// </summary>
	public class CallResult: StandardApiResponseV4Base
	{
		/// <summary>
		/// Response Data
		/// </summary>
		public CallResultData Data { get; set; }
	}

	/// <summary>
	/// Depicts a call in the Resgrid system.
	/// </summary>
	public class CallResultData
	{
		/// <summary>
		/// Id of the call
		/// </summary>
		public string CallId { get; set; }

		/// <summary>
		/// ADP: true when this call belongs to a protection-enforced department (clients render the
		/// protected-field shield). Values in this DTO are then broker-decrypted plaintext or the
		/// exact "REDACTED" placeholder — never ciphertext.
		/// </summary>
		public bool IsProtected { get; set; }

		/// <summary>ADP: stable catalog field ids ("calls.natureofcall") whose values are REDACTED.</summary>
		public List<string> RedactedFields { get; set; } = new List<string>();

		/// <summary>
		/// ADP: machine-readable reason when fields are redacted — step_up_required, grant_expired,
		/// grant_revoked, protected_access_denied, or broker_unavailable. Clients map
		/// step_up_required/grant_expired onto the step-up (VerifyStepUp) flow. Null when nothing is
		/// redacted.
		/// </summary>
		public string ProtectedReason { get; set; }

		//public string Unm { get; set; }

		/// <summary>
		/// Priority of the call (Low		= 0, Medium = 1, High	= 2, Emergency = 3)
		/// </summary>
		public int Priority { get; set; }

		/// <summary>
		/// Name of the Call
		/// </summary>
		public string Name { get; set; }

		/// <summary>
		/// Nature of the Call
		/// </summary>
		public string Nature { get; set; }

		/// <summary>
		/// High level note for the Call
		/// </summary>
		public string Note { get; set; }

		/// <summary>
		/// Call Address
		/// </summary>
		public string Address { get; set; }

		/// <summary>
		/// Destination POI id if the call has a destination.
		/// </summary>
		public int? DestinationPoiId { get; set; }

		/// <summary>
		/// Destination display name.
		/// </summary>
		public string DestinationName { get; set; }

		/// <summary>
		/// Destination address.
		/// </summary>
		public string DestinationAddress { get; set; }

		/// <summary>
		/// Localized display label for the destination type (e.g. "POI", "Station"). Not suitable
		/// for programmatic branching; use <see cref="DestinationPoiTypeId"/> as the
		/// machine-readable POI type identifier instead.
		/// </summary>
		public string DestinationTypeName { get; set; }

		/// <summary>
		/// Destination POI type id.
		/// </summary>
		public int? DestinationPoiTypeId { get; set; }

		/// <summary>
		/// Destination latitude.
		/// </summary>
		public double? DestinationLatitude { get; set; }

		/// <summary>
		/// Destination longitude.
		/// </summary>
		public double? DestinationLongitude { get; set; }

		/// <summary>
		/// Free destination point "lat,lon" when the destination is not a POI (M0322); DestinationAddress / DestinationLatitude /
		/// DestinationLongitude are filled from the free destination too, with DestinationPoiId and DestinationName null.
		/// </summary>
		public string DestinationGeolocation { get; set; }

		/// <summary>
		/// Free destination what3words address (M0322).
		/// </summary>
		public string DestinationWhat3Words { get; set; }

		/// <summary>
		/// The indoor map zone (room or region on a custom/indoor map) picked as the call location; null when none.
		/// </summary>
		public string IndoorMapZoneId { get; set; }

		/// <summary>
		/// The floor / custom map layer the indoor zone is on; null when none.
		/// </summary>
		public string IndoorMapFloorId { get; set; }

		/// <summary>
		/// The POI the call location was picked from (M0322); null when none.
		/// </summary>
		public int? LocationPoiId { get; set; }

		/// <summary>
		/// The location POI's display name, when it was looked up (M0322).
		/// </summary>
		public string LocationPoiName { get; set; }

		/// <summary>
		/// The pre-defined route the call follows (M0322); null when none.
		/// </summary>
		public string RoutePlanId { get; set; }

		/// <summary>
		/// The route plan's name, when it was looked up (GetCall, GetActiveCalls and the pending/scheduled lists).
		/// </summary>
		public string RoutePlanName { get; set; }

		/// <summary>
		/// Geo location Coordinates
		/// </summary>
		public string Geolocation { get; set; }

		/// <summary>
		/// When was the call Logged On
		/// </summary>
		public DateTime LoggedOn { get; set; }

		/// <summary>
		/// State of the call (Active = 0, Closed = 1, Cancelled = 2, Unfounded = 3, Founded = 4, Minor = 5, Transferred = 6,
		/// False Alarm = 7, Pending = 8). Pending calls are saved but not yet dispatched.
		/// </summary>
		public int State { get; set; }

		/// <summary>
		/// Call Number, will be the 2 digit year (i.e. 15 for 2015) and an auto incrementing number for the call in the year. So 15-43 is the 43'rd call in 2015.
		/// </summary>
		public string Number { get; set; }

		/// <summary>
		/// The amount of notes the call has
		/// </summary>
		public int NotesCount { get; set; }

		/// <summary>
		/// The amount of audio the call has
		/// </summary>
		public int AudioCount { get; set; }

		/// <summary>
		/// The amount of images the call has
		/// </summary>
		public int ImgagesCount { get; set; }

		/// <summary>
		/// The amount of files the call has
		/// </summary>
		public int FileCount { get; set; }

		/// <summary>
		/// What 3 Words Address
		/// </summary>
		public string What3Words { get; set; }

		/// <summary>
		/// Reporter Name
		/// </summary>
		public string ContactName { get; set; }

		/// <summary>
		/// Reporter Contact Info
		/// </summary>
		public string ContactInfo { get; set; }

		/// <summary>
		/// Reference Id
		/// </summary>
		public string ReferenceId { get; set; }

		/// <summary>
		/// The map book page for the call's location, blank when none was entered.
		/// </summary>
		public string MapPage { get; set; }

		/// <summary>
		/// External Id
		/// </summary>
		public string ExternalId { get; set; }

		/// <summary>
		/// External subject and record identifiers (protected). Null when there are none, or when they are withheld
		/// (RedactedFields then lists calls.subjectidentifiers).
		/// </summary>
		public Dictionary<string, string> SubjectIdentifiers { get; set; }

		/// <summary>42 CFR Part 2 consent (or another Part 2 basis) is on file for this call.</summary>
		public bool Part2ConsentOnFile { get; set; }

		/// <summary>
		/// INcident Id
		/// </summary>
		public string IncidentId { get; set; }

		/// <summary>
		/// Audio File Id
		/// </summary>
		public string AudioFileId { get; set; }

		/// <summary>
		/// Call Type
		/// </summary>
		public string Type { get; set; }

		/// <summary>
		/// Absolute URL of the department's uploaded icon for the call's type (a 128 px square PNG, anonymous GET,
		/// immutable); null when the type has no uploaded icon
		/// </summary>
		public string TypeIconUrl { get; set; }

		/// <summary>
		/// Built-in icon name the call's type picked (e.g. "fire", same names as map marker ImagePath); null when none
		/// </summary>
		public string TypeMapIcon { get; set; }

		/// <summary>
		/// The id of the department's call type the call was logged with (matches CallTypes/GetAllCallTypes), which survives
		/// a rename of the type; null when the call's type matches none of the department's types.
		/// </summary>
		public string TypeId { get; set; }

		/// <summary>
		/// Current alarm level (1-based). Only moves above 1 when the call has been escalated through
		/// a run card ("Strike Next Alarm"); clients show it so a dispatcher can see the call is
		/// already running at a higher level before striking again.
		/// </summary>
		public int AlarmLevel { get; set; }

		/// <summary>
		/// The run card driving this call's dispatch, or null when no card matched. Clients use it to
		/// decide whether escalation is available at all.
		/// </summary>
		public int? ActiveRunCardId { get; set; }

		/// <summary>
		/// When was the call Logged On in UTC time. Temporarily serialised WITHOUT the "Z" so app
		/// builds in the field keep showing correct call times; see LegacyZonelessUtcDateTimeConverter
		/// for when to switch this back to UtcDateTimeConverter.
		/// </summary>
		[JsonConverter(typeof(LegacyZonelessUtcDateTimeConverter))]
		public DateTime LoggedOnUtc { get; set; }

		/// <summary>
		/// The user who logged the call; null for a call with no reporting user (an email or API import). EditCall,
		/// UpdateScheduledDispatchTime and DispatchCallNow allow a department admin or this user
		/// (AuthorizationService.CanUserEditCallAsync), so clients offer edit and dispatch actions on that rule.
		/// </summary>
		public string ReportingUserId { get; set; }

		/// <summary>
		/// Dispatch On
		/// </summary>
		public DateTime? DispatchedOn { get; set; }

		/// <summary>
		/// Dispatch On
		/// </summary>
		[JsonConverter(typeof(UtcDateTimeConverter))]
		public DateTime? DispatchedOnUtc { get; set; }

		/// <summary>When the call was closed, in the response's local time zone.</summary>
		public DateTime? ClosedOn { get; set; }

		/// <summary>When the call was closed in UTC, or null if no closure time was recorded.</summary>
		[JsonConverter(typeof(UtcDateTimeConverter))]
		public DateTime? ClosedOnUtc { get; set; }

		/// <summary>Id of the user who closed the call; null when the call has not been closed.</summary>
		public string ClosedByUserId { get; set; }

		/// <summary>
		/// Geolocation (Latitude)
		/// </summary>
		public string Latitude { get; set; }

		/// <summary>
		/// Geolocation (Longitude)
		/// </summary>
		public string Longitude { get; set; }

		/// <summary>
		/// Active Protocols for this call
		/// </summary>
		public List<CallProtocolResultData> Protocols { get; set; }

		/// <summary>
		/// User Defined Field values for this call
		/// </summary>
		public List<UdfFieldValueResultData> UdfValues { get; set; }

		/// <summary>
		/// Whether check-in timers are enabled for this call
		/// </summary>
		public bool CheckInTimersEnabled { get; set; }

		/// <summary>
		/// The recurring call schedule that created this call (RecurringCalls/GetRecurringCall), or null. It is only the link to the
		/// schedule: a pending call with one may be waiting for a dispatcher (an occurrence created by hand once due) or held because
		/// nobody chosen was available, which its NoResources alert says (RecurringCalls/GetRecurringCallAlerts).
		/// </summary>
		public int? RecurringCallId { get; set; }

		/// <summary>
		/// Where the call came from (CallSources): 1 User, 2 EmailImport, 3 AudioImport, 4 Chatbot, 5 Imported, 6 Intake (an SMS,
		/// email, chat or webhook intake channel; saved pending), 7 VoiceIntake (Enhanced AI voice intake; saved pending).
		/// </summary>
		public int CallSource { get; set; }

		/// <summary>
		/// The intake channel's name for calls with CallSource 6 or 7 (GetCall, GetActiveCalls, GetPendingCalls and GetCalls fill
		/// it); otherwise null. Null too when the channel has no name or was deleted.
		/// </summary>
		public string IntakeChannelName { get; set; }

		/// <summary>
		/// The intake channel's type (IntakeChannelTypes: 1 Sms, 2 Email, 3 WhatsApp, 4 Slack, 5 Teams, 6 Telegram, 7 Discord,
		/// 8 GoogleChat, 9 Webhook, 10 Voice) for calls with CallSource 6 or 7, filled with <see cref="IntakeChannelName"/>; else null.
		/// </summary>
		public int? IntakeChannelType { get; set; }

		/// <summary>
		/// Why the intake call is badged and kept out of the dispatcher desk's offers (IntakeScreenings: 1 LikelyNotIncident, Enhanced AI
		/// read it as reporting no incident; 2 RepeatSender, the sender is over the hourly limit; 3 DismissedAsSpam), filled with
		/// <see cref="IntakeChannelName"/>; null when not screened or not an intake call.
		/// </summary>
		public int? IntakeScreening { get; set; }

		/// <summary>
		/// Contacts linked to this call (primary first) with pre-plan / alert / hazard indicators.
		/// Populated by GetCall and GetActiveCalls; empty on other list endpoints. Use
		/// GetCallSiteInfo for the full site knowledge. Contacts plan Phase A, decision 3a.
		/// </summary>
		public List<CallContactResultData> Contacts { get; set; } = new List<CallContactResultData>();
	}
}
