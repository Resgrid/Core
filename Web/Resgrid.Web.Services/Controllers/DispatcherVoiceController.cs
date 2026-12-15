using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Core;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Web.Services.Controllers
{
	/// <summary>
	/// Twilio webhooks of the dispatcher desk voice flow (plan D8). An unknown caller to a department number is held in the item's
	/// own queue (<see cref="Hold"/>) until a dispatcher taps Answer; the desk rings the dispatcher's phone
	/// (<see cref="DispatcherConnect"/>), asks them to press 1, and bridges them to the caller with <c>&lt;Dial&gt;&lt;Queue&gt;</c>.
	/// A caller nobody can take leaves for the overflow handling (voicemail, which becomes a pending call); a caller who hangs up
	/// stays on the desk for Call back (<see cref="CallBack"/>). Paths: <see cref="DispatcherVoiceRoutes"/>.
	/// </summary>
	[ApiController]
	[Route(DispatcherVoiceRoutes.RoutePrefix)]
	[Produces("application/xml")]
	[ApiExplorerSettings(IgnoreApi = true)]
	public class DispatcherVoiceController : ControllerBase
	{
		/// <summary>Seconds of hold between re-checks of the held caller's item (Twilio re-requests the wait URL when it ends).</summary>
		public const int HoldPauseSeconds = 10;

		/// <summary>The longest a caller holds while an offer is out or a dispatcher is being rung, whatever the hold setting.</summary>
		public const int MaxHoldSeconds = 600;

		/// <summary>Voicemail length; Twilio transcribes recordings of up to two minutes.</summary>
		public const int VoicemailMaxSeconds = 120;

		/// <summary>Seconds the dispatcher has to press 1.</summary>
		public const int DispatcherGatherSeconds = 8;

		/// <summary>Seconds a call back rings the caller.</summary>
		public const int CallBackRingSeconds = 30;

		/// <summary>How often a transcription that arrived before its voicemail call was linked re-reads the item (within Twilio's 15 s).</summary>
		public const int TranscriptionLinkChecks = 4;

		private static readonly TimeSpan TtsPromptBudget = TimeSpan.FromSeconds(6);

		/// <summary>The pause between those re-reads (tests set zero).</summary>
		public TimeSpan TranscriptionLinkCheckInterval { get; set; } = TimeSpan.FromSeconds(1);

		private readonly IDispatcherQueueItemsRepository _dispatcherQueueItemsRepository;
		private readonly IDispatcherRoutingService _dispatcherRoutingService;
		private readonly IDispatcherVoiceService _dispatcherVoiceService;
		private readonly IDispatcherDeskConfigService _dispatcherDeskConfigService;
		private readonly IDispatcherDeskPendingCalls _pendingCalls;
		private readonly ICallsService _callsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly ITwilioVoiceResponseService _twilioVoiceResponseService;
		private readonly IDispatcherPresenceService _presence;
		private readonly IDepartmentPhoneNumbersService _phoneNumbers;
		private readonly IPrivateVoiceConferenceService _conferences;
		private readonly IEncryptionService _callbackEncryption;
		private readonly IVoiceIntakeService _privateVoiceIntake;
		private readonly HostedDispatchVoiceCallFlow _hostedVoice;

		private Dictionary<string, string> _fields;
		private CancellationTokenSource _ttsBudgetCts;

		public DispatcherVoiceController(IDispatcherQueueItemsRepository dispatcherQueueItemsRepository, IDispatcherRoutingService dispatcherRoutingService,
			IDispatcherVoiceService dispatcherVoiceService, IDispatcherDeskConfigService dispatcherDeskConfigService, IDispatcherDeskPendingCalls pendingCalls,
			ICallsService callsService, IDepartmentsService departmentsService, IDepartmentSettingsService departmentSettingsService,
			ITwilioVoiceResponseService twilioVoiceResponseService, IDispatcherPresenceService presence, IDepartmentPhoneNumbersService phoneNumbers,
			IPrivateVoiceConferenceService conferences, IEncryptionService callbackEncryption = null, IVoiceIntakeService privateVoiceIntake = null,
			HostedDispatchVoiceCallFlow hostedVoice = null)
		{
			_dispatcherQueueItemsRepository = dispatcherQueueItemsRepository;
			_dispatcherRoutingService = dispatcherRoutingService;
			_dispatcherVoiceService = dispatcherVoiceService;
			_dispatcherDeskConfigService = dispatcherDeskConfigService;
			_pendingCalls = pendingCalls;
			_callsService = callsService;
			_departmentsService = departmentsService;
			_departmentSettingsService = departmentSettingsService;
			_twilioVoiceResponseService = twilioVoiceResponseService;
			_presence = presence;
			_phoneNumbers = phoneNumbers;
			_conferences = conferences;
			_callbackEncryption = callbackEncryption;
			_privateVoiceIntake = privateVoiceIntake;
			_hostedVoice = hostedVoice;
		}

		#region The held caller

		/// <summary>
		/// The held caller's wait URL, re-requested by Twilio each time its TwiML ends: a hold prompt and a pause, or
		/// <c>&lt;Leave/&gt;</c> when the item overflowed, was closed, or has waited past the department's hold time with nobody
		/// taking it (then the item is marked overflowed). Leaving runs <see cref="EnqueueAction"/>, which plays the overflow.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.Hold)]
		[HttpPost(DispatcherVoiceRoutes.Hold)]
		[ValidateRequest]
		public async Task<ActionResult> Hold([FromQuery] string itemId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await CallerItemAsync(itemId);

			if (item == null || item.PrivateVoiceCallbackRequestedOn.HasValue || await LeaveHoldAsync(item))
			{
				response.Leave();
				return Twiml(response);
			}

			var queueTime = ParseInt(Field("QueueTime")) ?? 0;
			if (item.IsPrivateVoice)
			{
				if (PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskHoldAudioUrl) is { } hold)
					response.Play(hold);
			}
			else
				await AppendPromptAsync(response, queueTime < HoldPauseSeconds ? DispatcherDeskVoicePrompts.HoldGreeting : DispatcherDeskVoicePrompts.HoldContinue,
					item.DepartmentId);
			response.Pause(HoldPauseSeconds);

			return Twiml(response);
		}

		/// <summary>
		/// How the held caller left the queue (Twilio's QueueResult): hung up (the item stays open for Call back), bridged to a
		/// dispatcher and now done, or left / failed (the overflow handling plays).
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.EnqueueAction)]
		[HttpPost(DispatcherVoiceRoutes.EnqueueAction)]
		[ValidateRequest]
		public async Task<ActionResult> EnqueueAction([FromQuery] string itemId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await CallerItemAsync(itemId);
			var queueResult = (Field("QueueResult") ?? string.Empty).Trim().ToLowerInvariant();

			// Each held caller has a queue of their own, now empty: Twilio keeps queues until deleted.
			await _dispatcherVoiceService.ReleaseQueueAsync(Field("QueueSid"));
			if (item?.PrivateVoiceCallbackRequestedOn != null)
				return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());

			switch (queueResult)
			{
				case "hangup":
					await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null, "Caller hung up while holding");
					return Twiml(response);

				case "bridged":
					await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null, "Call ended");
					response.Hangup();
					return Twiml(response);

				case "bridging-in-process":
				case "redirected":
					// The bridge or the redirect target owns the call now.
					return Twiml(response);

				default:
					// leave, queue-full, error, system-error: never drop a caller, take a message.
					if (item == null)
						return await NoDispatcherAvailableAsync(null);

					var completedHold = queueResult == "leave" && item.State == (int)DispatcherQueueItemStates.Overflowed;
					await MarkOverflowedAsync(item, item.IsPrivateVoice ? "Caller sent to the staffed alternate route." :
						queueResult == "leave" ? "No dispatcher could take the call: voicemail" : $"Hold failed ({queueResult}): voicemail");
					return await OverflowTwimlAsync(item, completedHold);
			}
		}

		/// <summary>
		/// The overflow handling for a caller no dispatcher can take: the voicemail (Enhanced AI voice intake is not in this build,
		/// so that setting takes a message too). Reached by a redirect from the inbound call or the voice service.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.Overflow)]
		[HttpPost(DispatcherVoiceRoutes.Overflow)]
		[ValidateRequest]
		public async Task<ActionResult> Overflow([FromQuery] string itemId)
		{
			await LoadFieldsAsync();

			var item = await CallerItemAsync(itemId);
			if (item == null)
				return await NoDispatcherAvailableAsync(null);
			if (item.PrivateVoiceCallbackRequestedOn.HasValue)
				return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());

			var completedHold = item.State == (int)DispatcherQueueItemStates.Overflowed;
			await MarkOverflowedAsync(item, item.IsPrivateVoice ? "Caller sent to the staffed alternate route." : "No dispatcher free: voicemail");
			return await OverflowTwimlAsync(item, completedHold);
		}

		[HttpPost(DispatcherVoiceRoutes.PrivateFallbackComplete)]
		[ValidateRequest]
		public async Task<ActionResult> PrivateFallbackComplete([FromQuery] string itemId, [FromQuery] string recovery = null,
			[FromQuery] bool tryCentral = false)
		{
			await LoadFieldsAsync();
			var status = Field("DialCallStatus")?.ToLowerInvariant();
			var answered = status is "completed" or "answered" || string.Equals(Field("DialBridged"), "true", StringComparison.OrdinalIgnoreCase);
			var didNotConnect = !answered && status is ("busy" or "no-answer" or "failed" or "canceled");
			var item = await CallerItemAsync(itemId);
			if (item?.IsPrivateVoice == true)
			{
				if (item.PrivateVoiceCallbackRequestedOn.HasValue)
					return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());

				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null,
					answered ? "Alternate route answered and the call ended." : "Alternate route did not connect.");
			}

			if (didNotConnect && tryCentral)
			{
				if (item?.ReadPrivateVoiceSite()?.StaffedNumber is { } alternate && alternate != item.PrivateVoiceFallbackNumber &&
					(item.State == (int)DispatcherQueueItemStates.Overflowed || item.OverflowedOn.HasValue) &&
					await IsActivePrivateVoiceCallerAsync(item) &&
					await PrivateDeskVoiceTwiml.CanDialStaffedNumberAsync(item.PrivateVoiceFallbackNumber, item.TargetAddress, _phoneNumbers))
					return Twiml(PrivateDeskVoiceTwiml.DialFallback(item.PrivateVoiceFallbackNumber, item.TargetAddress, item.DispatcherQueueItemId));

				if (item == null && string.IsNullOrEmpty(itemId))
				{
					try
					{
						var ticket = await VerifiedCallbackTicketAsync(recovery, confirmedDialFailure: false);
						if (ticket?.Site?.StaffedNumber is { } prior && prior != ticket.Fallback &&
							await PrivateDeskVoiceTwiml.CanDialStaffedNumberAsync(ticket.Fallback, ticket.To, _phoneNumbers))
							return Twiml(PrivateDeskVoiceTwiml.DialFallback(ticket.Fallback, ticket.To, recovery: recovery));
					}
					catch (Exception error)
					{
						Logging.LogException(error, "The central private voice alternate could not be verified.");
					}
				}
			}

			if (didNotConnect &&
				PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskRequestCallbackAudioUrl) is { } prompt &&
				PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskCallbackSavedAudioUrl) != null)
			{
				var choiceToken = item == null && string.IsNullOrEmpty(itemId) ? await IssueRecoveredCallbackChoiceAsync(recovery) : null;
				if (choiceToken == null && !await CanRequestPrivateCallbackAsync(item))
					return Twiml(PrivateDeskVoiceTwiml.Unavailable());

				var choice = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, action:
					PrivateDeskVoiceTwiml.CallbackUrl(DispatcherVoiceRoutes.PrivateFallbackCallback, itemId, choiceToken), method: "POST", timeout: 6, numDigits: 1)
				{ ActionOnEmptyResult = true };
				choice.Play(prompt);
				var response = new VoiceResponse();
				response.Append(choice);
				if (PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskUnavailableAudioUrl) is { } unavailable)
					response.Play(unavailable);
				response.Hangup();
				return Twiml(response);
			}

			if (!answered)
				return Twiml(PrivateDeskVoiceTwiml.Unavailable());

			var done = new VoiceResponse();
			done.Hangup();
			return Twiml(done);
		}

		[HttpPost(DispatcherVoiceRoutes.PrivateFallbackCallback)]
		[ValidateRequest]
		public async Task<ActionResult> PrivateFallbackCallback([FromQuery] string itemId, [FromQuery] string recovery = null)
		{
			await LoadFieldsAsync();
			if (Field("Digits") != "1")
				return Twiml(PrivateDeskVoiceTwiml.Unavailable());

			try
			{
				var item = await CallerItemAsync(itemId);
				if (await CanRequestPrivateCallbackAsync(item) && await _dispatcherRoutingService.QueuePrivateVoiceCallbackAsync(item, CancellationToken.None))
					return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());
				if (item == null && string.IsNullOrEmpty(itemId) && await RecoverPrivateCallbackAsync(recovery))
					return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());
			}
			catch (Exception error)
			{
				Logging.LogException(error, "A caller's private dispatch callback request could not be verified.");
			}

			return Twiml(PrivateDeskVoiceTwiml.Unavailable());
		}

		private async Task<string> IssueRecoveredCallbackChoiceAsync(string recovery)
		{
			try
			{
				var ticket = await VerifiedCallbackTicketAsync(recovery, confirmedDialFailure: false);
				return ticket?.Seal(_callbackEncryption, confirmedDialFailure: true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The alternate call could not offer a callback.");
				return null;
			}
		}

		private async Task<bool> RecoverPrivateCallbackAsync(string recovery)
		{
			var ticket = await VerifiedCallbackTicketAsync(recovery, confirmedDialFailure: true);
			if (ticket == null)
				return false;

			DispatcherQueueItem item;
			try
			{
				var result = await _dispatcherRoutingService.EnqueueAsync(new DispatcherEnqueueRequest
				{
					DepartmentId = ticket.DepartmentId, ExternalReference = ticket.CallSid, Kind = DispatcherQueueItemKinds.Voice,
					SourceAddress = ticket.From, TargetAddress = ticket.To, ReporterLanguage = ticket.Language,
					PrivateVoiceFallbackNumber = ticket.Fallback, PrivateVoiceCallbackRequested = true, Subject = "Phone callback requested",
					PrivateVoiceSite = ticket.Site,
					Body = "The caller requested a callback after the staffed alternate did not connect."
				}, CancellationToken.None);
				item = result?.Item;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The private callback notification may have failed after saving.");
				item = await _dispatcherRoutingService.GetItemByExternalReferenceAsync(ticket.CallSid);
			}
			if (item?.IsPrivateVoice != true || item.DepartmentId != ticket.DepartmentId || item.ExternalReference != ticket.CallSid ||
				item.TargetAddress != ticket.To || item.SourceAddress != ticket.From)
				return false;

			return item.PrivateVoiceCallbackRequestedOn.HasValue ||
				await CanRequestPrivateCallbackAsync(item) && await _dispatcherRoutingService.QueuePrivateVoiceCallbackAsync(item, CancellationToken.None);
		}

		private async Task<PrivateDeskCallbackTicket> VerifiedCallbackTicketAsync(string recovery, bool confirmedDialFailure)
		{
			if (!IntakeConfig.PrivateDeskVoiceEnabled || _privateVoiceIntake == null)
				return null;
			var ticket = PrivateDeskCallbackTicket.Read(recovery, _callbackEncryption, confirmedDialFailure,
				Field("AccountSid"), Field("CallSid"), Field("From"), Field("To"), DateTimeOffset.UtcNow);
			if (ticket == null)
				return null;

			var active = await _phoneNumbers.GetByNumberAsync(ticket.To);
			if (active?.DepartmentId != ticket.DepartmentId || active.DepartmentPhoneNumberId != ticket.NumberId ||
				active.Status != (int)DepartmentPhoneNumberStatuses.Active || !active.VoiceCapable)
				return null;
			// Public check: the ticket came from a public report, which a member can file by pressing 8 on the member IVR.
			var route = await _privateVoiceIntake.CheckPublicVoiceEntryAsync(active, ticket.From, DateTime.UtcNow);
			var config = await _dispatcherDeskConfigService.GetConfigAsync(ticket.DepartmentId, bypassCache: true);
			return route?.Route == VoiceIntakeRoutes.PublicVoice && config?.RoutePrivateNumberVoice == true &&
				config.Routes(DispatcherQueueItemKinds.Voice) && config.GetPrivateNumberVoiceFallback() == ticket.Fallback ? ticket : null;
		}

		private Task<bool> CanRequestPrivateCallbackAsync(DispatcherQueueItem item) =>
			item != null && (item.PrivateVoiceCallbackRequestedOn.HasValue || item.State == (int)DispatcherQueueItemStates.Overflowed)
				? IsActivePrivateVoiceCallerAsync(item) : System.Threading.Tasks.Task.FromResult(false);

		private async Task<bool> IsActivePrivateVoiceCallerAsync(DispatcherQueueItem item)
		{
			if (item?.IsPrivateVoice != true ||
				string.IsNullOrWhiteSpace(item.SourceAddress) || item.SourceAddress != IntakeChannelAddresses.PhoneNumber(Field("From")) ||
				string.IsNullOrWhiteSpace(item.TargetAddress) || item.TargetAddress != IntakeChannelAddresses.PhoneNumber(Field("To")))
				return false;

			try
			{
				var active = await _phoneNumbers.GetByNumberAsync(item.TargetAddress);
				return active?.DepartmentId == item.DepartmentId && active.Status == (int)DepartmentPhoneNumberStatuses.Active && active.VoiceCapable;
			}
			catch (Exception error)
			{
				Logging.LogException(error, "The private number could not be verified for alternate routing or callback intake.");
				return false;
			}
		}

		/// <summary>
		/// The voicemail's record action: the message becomes a pending call (recording in its notes) and the overflowed voice item
		/// becomes that call, waiting in the queue again for a dispatcher (Call back works from it). A repeat does nothing more. The
		/// caller hears that the message was passed on only once it is held as a pending call; otherwise they are asked to call back,
		/// and the recording is kept in the item's history for the dispatchers.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.Voicemail)]
		[HttpPost(DispatcherVoiceRoutes.Voicemail)]
		[ValidateRequest]
		public async Task<ActionResult> Voicemail([FromQuery] string itemId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await CallerItemAsync(itemId);
			var recordingUrl = Field("RecordingUrl");

			// An item that already is its voicemail call (a repeat of this request) has nothing more to save.
			var durable = item?.CallId != null;
			DispatcherVoicemailOutcomes? outcome = null;
			if (item != null && !item.CallId.HasValue && !string.IsNullOrWhiteSpace(recordingUrl))
			{
				try
				{
					// The caller is done with the line: the reopened item must not read as a caller still waiting.
					await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null, "Caller left a voicemail");
					var result = await _pendingCalls.FromVoicemailAsync(item, item.SourceAddress ?? DeskPhoneNumbers.ToE164(Field("From")), recordingUrl,
						ParseInt(Field("RecordingDuration")), Field("RecordingSid"));
					durable = result != null && result.Durable;
					outcome = result?.Outcome;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Dispatcher desk: the voicemail for item {itemId} could not be made a pending call.");
				}

				if (!durable)
					await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null, outcome switch
					{
						DispatcherVoicemailOutcomes.InProgress => $"The voicemail was still being saved by another request. Recording: {recordingUrl}",
						DispatcherVoicemailOutcomes.Unconfirmed => $"The voicemail's call may have been saved; that could not be confirmed. Recording: {recordingUrl}",
						_ => $"The voicemail could not be saved as a call. Recording: {recordingUrl}"
					});
			}
			else if (item == null && !string.IsNullOrWhiteSpace(recordingUrl))
			{
				Logging.LogError($"[Dispatcher desk] Voicemail for unknown item {itemId} could not be kept: {recordingUrl}");
			}

			await AppendPromptAsync(response, durable ? DispatcherDeskVoicePrompts.VoicemailThanks : DispatcherDeskVoicePrompts.VoicemailNotSaved, item?.DepartmentId);
			response.Hangup();

			return Twiml(response);
		}

		/// <summary>Twilio's transcription of the voicemail: added to the pending call as a note.</summary>
		[HttpGet(DispatcherVoiceRoutes.VoicemailTranscription)]
		[HttpPost(DispatcherVoiceRoutes.VoicemailTranscription)]
		[ValidateRequest]
		public async Task<ActionResult> VoicemailTranscription([FromQuery] string itemId)
		{
			await LoadFieldsAsync();

			var item = await CallerItemAsync(itemId);
			var text = Field("TranscriptionText");
			var status = Field("TranscriptionStatus");

			if (item == null || string.IsNullOrWhiteSpace(text) ||
				(!string.IsNullOrWhiteSpace(status) && !status.Equals("completed", StringComparison.OrdinalIgnoreCase)))
				return Twiml(new VoiceResponse());

			// Twilio does not order this callback after the record action: give the voicemail's save a moment to link its call.
			for (var wait = 0; !item.CallId.HasValue && wait < TranscriptionLinkChecks; wait++)
			{
				if (TranscriptionLinkCheckInterval > TimeSpan.Zero)
					await System.Threading.Tasks.Task.Delay(TranscriptionLinkCheckInterval);

				item = await AnyItemAsync(item.DispatcherQueueItemId) ?? item;
			}

			var transcript = $"Voicemail transcription (automatic): {text.Trim()}";

			if (!item.CallId.HasValue)
			{
				// Still no call (its save failed, or it could not be linked): the transcript stays with the item's history rather than
				// being dropped, in as many entries as its length needs. Acknowledged only once every entry is stored.
				if (await RecordStoredTranscriptAsync(item, text.Trim()))
				{
					Logging.LogInfo($"[Dispatcher desk] Voicemail transcription for item {itemId} arrived before its pending call was linked; kept on the item.");
					return Twiml(new VoiceResponse());
				}

				Logging.LogError($"[Dispatcher desk] Voicemail transcription for item {itemId} could not be stored (no call linked, history write failed).");
				return StatusCode(StatusCodes.Status500InternalServerError);
			}

			try
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(item.DepartmentId);
				await _callsService.SaveCallNoteAsync(new CallNote
				{
					CallId = item.CallId.Value,
					UserId = department?.ManagingUserId,
					Note = transcript,
					Timestamp = DateTime.UtcNow
				}, CancellationToken.None);

				return Twiml(new VoiceResponse());
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Dispatcher desk: the voicemail transcription for call {item.CallId} could not be saved.");
			}

			// The call note failed: the item's history keeps the whole transcript instead, or the request is not acknowledged.
			if (await RecordStoredTranscriptAsync(item, text.Trim()))
				return Twiml(new VoiceResponse());

			return StatusCode(StatusCodes.Status500InternalServerError);
		}

		/// <summary>
		/// The <c>&lt;Queue url&gt;</c> of the dispatcher's dial, fetched on the held caller's leg the moment they are bridged: the
		/// connection is recorded and the caller hears that a dispatcher is on the line.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.Bridge)]
		[HttpPost(DispatcherVoiceRoutes.Bridge)]
		[ValidateRequest]
		public async Task<ActionResult> Bridge([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await VoiceItemAsync(itemId);

			if (item != null)
			{
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceConnected, userId, "Dispatcher connected to the caller");
				if (!item.IsPrivateVoice)
					await AppendPromptAsync(response, DispatcherDeskVoicePrompts.ConnectingCaller, item.DepartmentId);
			}

			return Twiml(response);
		}

		#endregion The held caller

		#region The dispatcher's leg

		/// <summary>
		/// The dispatcher's phone answered for Answer: "Resgrid dispatch call from …. Press 1 to connect." No key (their voicemail,
		/// or they hung up) goes to the action as a decline.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.DispatcherConnect)]
		[HttpPost(DispatcherVoiceRoutes.DispatcherConnect)]
		[ValidateRequest]
		public async Task<ActionResult> DispatcherConnect([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await VoiceItemAsync(itemId);

			if (item == null || !item.IsOpen() || string.IsNullOrWhiteSpace(userId) || !CanTake(item, userId))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NotWaitingForYou, item?.DepartmentId);

			if (!await IsCallerWaitingAsync(item))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.CallerGone, item.DepartmentId);

			var gather = new Gather(numDigits: 1, action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.DispatcherConnectAction, itemId, userId)),
				method: "POST", timeout: DispatcherGatherSeconds)
			{
				ActionOnEmptyResult = true
			};

			if (item.IsPrivateVoice)
			{
				if (PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskConnectAudioUrl) is { } audio)
					gather.Play(audio);
			}
			else
			{
				var prompt = DispatcherDeskVoicePrompts.DispatcherConnect(DispatcherDeskVoicePrompts.CallerFor(item.SourceName, item.SourceAddress));
				await AppendPromptAsync(gather, prompt, item.DepartmentId);
				gather.Pause(1);
				await AppendPromptAsync(gather, prompt, item.DepartmentId);
			}
			response.Append(gather);

			// Only reached if Twilio falls through the gather: treated as no key.
			response.Redirect(new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.DispatcherConnectAction, itemId, userId)), "POST");

			return Twiml(response);
		}

		/// <summary>
		/// The dispatcher's key: 1 takes the item (if it was only offered) and dials the caller's queue; anything else returns the
		/// item to the queue for another dispatcher.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.DispatcherConnectAction)]
		[HttpPost(DispatcherVoiceRoutes.DispatcherConnectAction)]
		[ValidateRequest]
		public async Task<ActionResult> DispatcherConnectAction([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await VoiceItemAsync(itemId);

			if (item == null || !item.IsOpen() || string.IsNullOrWhiteSpace(userId) || !CanTake(item, userId))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NotWaitingForYou, item?.DepartmentId);

			if (!string.Equals((Field("Digits") ?? string.Empty).Trim(), "1", StringComparison.Ordinal))
			{
				await ReleaseAsync(item, userId, "Dispatcher did not press 1");
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.ReturnedToQueue, item.DepartmentId);
			}

			if (!await IsCallerWaitingAsync(item))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.CallerGone, item.DepartmentId);

			if (item.IsPrivateVoice && !await _presence.CanTakePrivateVoiceAsync(item, userId, DateTime.UtcNow))
			{
				await ReleaseIfHeldAsync(item, userId, "Dispatcher is no longer eligible to answer.");
				return Twiml(PrivateDeskVoiceTwiml.Unavailable());
			}
			if (!item.IsPrivateVoice && await _presence.IsExternallyVoiceBusyAsync(item.DepartmentId, userId, DateTime.UtcNow))
			{
				await ReleaseIfHeldAsync(item, userId, "Dispatcher is on another phone call.");
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.ReturnedToQueue, item.DepartmentId);
			}

			if (item.State != (int)DispatcherQueueItemStates.Accepted)
			{
				// Answering an offer (or the shared queue) from the phone takes the item.
				var accepted = await _dispatcherRoutingService.AcceptAsync(item.DepartmentId, item.DispatcherQueueItemId, userId, CancellationToken.None);
				if (accepted == null || !accepted.Success)
					return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NotWaitingForYou, item.DepartmentId);

				item = accepted.Value ?? item;
			}

			if (item.IsPrivateVoice && IntakeConfig.PrivateDeskConferenceEnabled && Field("AccountSid") == NumberProviderConfig.TwilioAccountSid)
			{
				if (await _conferences.StartAsync(item, userId, Field("CallSid"), HttpContext.RequestAborted) is { } conference)
					return Twiml(PrivateVoiceConferenceTwiml.Join(itemId, conference.Token, caller: false));

				if ((await VoiceItemAsync(itemId))?.PrivateVoiceConferenceState != null)
					return Twiml(PrivateDeskVoiceTwiml.Unavailable());
			}

			var dial = new Dial();
			dial.Queue(_dispatcherVoiceService.QueueNameFor(item),
				url: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.Bridge, itemId, userId)), method: "POST");
			response.Append(dial);
			response.Hangup();

			return Twiml(response);
		}

		/// <summary>The dispatcher's phone answered for Call back: "Resgrid dispatch call back to …. Press 1 to call them now."</summary>
		[HttpGet(DispatcherVoiceRoutes.CallBack)]
		[HttpPost(DispatcherVoiceRoutes.CallBack)]
		[ValidateRequest]
		public async Task<ActionResult> CallBack([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await AnyItemAsync(itemId);

			if (item == null || !item.IsOpen() || string.IsNullOrWhiteSpace(userId) || !CanTake(item, userId))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NotWaitingForYou, item?.DepartmentId);

			if (string.IsNullOrWhiteSpace(DeskPhoneNumbers.DigitsOnly(item.SourceAddress)))
				return await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NoCallBackNumber, item.DepartmentId);

			var gather = new Gather(numDigits: 1, action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.CallBackAction, itemId, userId)),
				method: "POST", timeout: DispatcherGatherSeconds)
			{
				ActionOnEmptyResult = true
			};

			if (item.IsPrivateVoice)
			{
				if (PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskConnectAudioUrl) is { } audio)
					gather.Play(audio);
			}
			else
			{
				var prompt = DispatcherDeskVoicePrompts.CallBack(DispatcherDeskVoicePrompts.CallerFor(item.SourceName, item.SourceAddress));
				await AppendPromptAsync(gather, prompt, item.DepartmentId);
				gather.Pause(1);
				await AppendPromptAsync(gather, prompt, item.DepartmentId);
			}
			response.Append(gather);
			response.Redirect(new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.CallBackAction, itemId, userId)), "POST");

			return Twiml(response, item.IsPrivateVoice || HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(item.DepartmentId));
		}

		/// <summary>
		/// The dispatcher's key for Call back: 1 dials the caller from the number they called (the department's number), anything
		/// else cancels. The item stays with the dispatcher either way.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.CallBackAction)]
		[HttpPost(DispatcherVoiceRoutes.CallBackAction)]
		[ValidateRequest]
		public async Task<ActionResult> CallBackAction([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var response = new VoiceResponse();
			var item = await AnyItemAsync(itemId);

			if (item == null || !item.IsOpen() || string.IsNullOrWhiteSpace(userId) || !CanTake(item, userId))
				return item?.IsPrivateVoice == true ? Twiml(PrivateDeskVoiceTwiml.Unavailable()) : await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NotWaitingForYou, item?.DepartmentId);

			if (!string.Equals((Field("Digits") ?? string.Empty).Trim(), "1", StringComparison.Ordinal))
			{
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId, "Call back cancelled");
				return item.IsPrivateVoice ? Twiml(PrivateDeskVoiceTwiml.Unavailable()) : await HangUpWithAsync(response, DispatcherDeskVoicePrompts.CallBackCancelled, item.DepartmentId);
			}

			var callee = DeskPhoneNumbers.ToE164(item.SourceAddress);
			if (string.IsNullOrWhiteSpace(DeskPhoneNumbers.DigitsOnly(callee)))
				return item.IsPrivateVoice ? Twiml(PrivateDeskVoiceTwiml.Unavailable()) : await HangUpWithAsync(response, DispatcherDeskVoicePrompts.NoCallBackNumber, item.DepartmentId);
			if (await _presence.IsExternallyVoiceBusyAsync(item.DepartmentId, userId, DateTime.UtcNow))
				return item.IsPrivateVoice ? Twiml(PrivateDeskVoiceTwiml.Unavailable()) : await HangUpWithAsync(response, DispatcherDeskVoicePrompts.CallBackCancelled, item.DepartmentId);

			await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceConnecting, userId, "Calling the caller back");

			var dial = new Dial(action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.CallBackEnded, itemId, userId)), method: "POST",
				timeout: CallBackRingSeconds, callerId: await DepartmentNumberAsync(item));
			dial.Number(callee);
			response.Append(dial);

			return Twiml(response);
		}

		/// <summary>How the call back to the caller ended (Twilio's DialCallStatus).</summary>
		[HttpGet(DispatcherVoiceRoutes.CallBackEnded)]
		[HttpPost(DispatcherVoiceRoutes.CallBackEnded)]
		[ValidateRequest]
		public async Task<ActionResult> CallBackEnded([FromQuery] string itemId, [FromQuery] string userId)
		{
			await LoadFieldsAsync();

			var item = await AnyItemAsync(itemId);
			var status = (Field("DialCallStatus") ?? string.Empty).Trim().ToLowerInvariant();

			if (status == "completed" || status == "answered")
			{
				var seconds = ParseInt(Field("DialCallDuration"));
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceConnected, userId,
					seconds.HasValue ? $"Call back answered ({seconds.Value} seconds)" : "Call back answered");
			}
			else
			{
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId,
					$"Call back not answered ({(string.IsNullOrWhiteSpace(status) ? "unknown" : status)})");
			}

			var response = new VoiceResponse();
			response.Hangup();
			return Twiml(response);
		}

		/// <summary>
		/// Status callback of a leg the desk placed (<see cref="DispatcherVoiceRoutes.Legs"/>; the voice service sends
		/// <c>leg=dispatcher</c> for both). A dispatcher's phone that was busy, did not answer or failed, or that hung up before
		/// connecting, returns the item to the queue only while a held caller is still waiting for it (Answer); a call back leg
		/// (an abandoned caller, or a text item) only records what happened and the dispatcher keeps the item. <paramref name="attempt"/>
		/// (UTC ticks the voice service took before placing the leg) ties the callback to its ring: a late status of an earlier ring,
		/// once the dispatcher has been rung again, only records what happened, so it cannot return the item while the newer leg rings.
		/// </summary>
		[HttpGet(DispatcherVoiceRoutes.Status)]
		[HttpPost(DispatcherVoiceRoutes.Status)]
		[ValidateRequest]
		public async Task<ActionResult> Status([FromQuery] string itemId, [FromQuery] string userId, [FromQuery] string leg, [FromQuery] long? attempt = null)
		{
			await LoadFieldsAsync();

			var item = await AnyItemAsync(itemId);
			var status = (Field("CallStatus") ?? string.Empty).Trim().ToLowerInvariant();

			if (item == null || string.IsNullOrWhiteSpace(userId))
				return Twiml(new VoiceResponse());

			var unanswered = status == "busy" || status == "no-answer" || status == "failed" || status == "canceled";
			if (!unanswered && status != "completed")
				return Twiml(new VoiceResponse());

			// An Answer leg is one for a voice item whose held caller is still on the line; anything else is a call back.
			var events = item.Kind == (int)DispatcherQueueItemKinds.Voice && !string.IsNullOrWhiteSpace(item.ExternalReference) &&
						 !string.Equals(leg, DispatcherVoiceRoutes.Legs.CallBack, StringComparison.OrdinalIgnoreCase)
				? (await _dispatcherRoutingService.GetItemDetailAsync(item.DepartmentId, item.DispatcherQueueItemId))?.Events
				: null;
			var attemptStartedOn = AttemptStartedOn(attempt);
			var superseded = events != null && attemptStartedOn.HasValue && NewerAttemptStarted(events, userId, attemptStartedOn.Value);
			var answerLeg = item.PrivateVoiceConferenceState == null && !item.PrivateVoiceCallbackRequestedOn.HasValue && events != null && CallerWaiting(events) && !superseded;

			if (unanswered)
			{
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId,
					superseded ? $"Dispatcher's phone: {status} (an earlier ring)" : $"Dispatcher's phone: {status}");

				if (answerLeg)
					await ReleaseIfStillThisRingAsync(item, userId, null, attemptStartedOn);
			}
			else if (answerLeg && !ConnectedSinceLastAttempt(events, userId))
			{
				// Answered, then hung up without connecting (pressing 1 records the bridge; another key already released it).
				await ReleaseIfStillThisRingAsync(item, userId, "Dispatcher hung up before connecting", attemptStartedOn);
			}
			else
			{
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId, "Dispatcher's phone call ended");
			}

			return Twiml(new VoiceResponse());
		}

		#endregion The dispatcher's leg

		#region Helpers

		/// <summary>The decision of <see cref="Hold"/>: whether the held caller must leave the queue for the overflow handling now.</summary>
		private async Task<bool> LeaveHoldAsync(DispatcherQueueItem item, bool recheck = true)
		{
			if (item.State == (int)DispatcherQueueItemStates.Overflowed)
				return true;

			// Closed without the caller being connected: take a message rather than hang up on them.
			if (!item.IsOpen())
				return true;

			// A guided report may have existed for several minutes before the caller entered the live queue.
			var queueTime = ParseInt(Field("QueueTime"));
			var heldSeconds = item.IsPrivateVoice && queueTime is >= 0 ? queueTime.Value :
				item.CreatedOn > DateTime.MinValue ? (DateTime.UtcNow - item.CreatedOn).TotalSeconds : queueTime ?? 0;

			int limit = MaxHoldSeconds;
			if (item.State == (int)DispatcherQueueItemStates.Queued)
			{
				// Nobody has it: the department's hold time (0 = overflow at once when nobody is free).
				var config = await _dispatcherDeskConfigService.GetConfigAsync(item.DepartmentId);
				limit = Math.Min(config?.EffectiveVoiceHoldSeconds() ?? 0, MaxHoldSeconds);
			}

			if (heldSeconds < limit)
				return false;

			// The limit belongs to the state read above. A dispatcher who took the caller (or was offered them) while the settings
			// loaded changes the item; its own limit decides then, so a caller being answered is not sent to voicemail.
			if (recheck)
			{
				var current = await _dispatcherQueueItemsRepository.GetItemAsync(item.DispatcherQueueItemId);
				if (current != null && (current.Version != item.Version || current.State != item.State))
					return await LeaveHoldAsync(current, recheck: false);
			}

			var note = item.IsPrivateVoice ? "Wait limit reached. Caller sent to the staffed alternate route." :
				item.State == (int)DispatcherQueueItemStates.Queued
				? $"No dispatcher free after {(int)heldSeconds} seconds on hold: voicemail"
				: $"Not connected after {(int)heldSeconds} seconds on hold: voicemail";

			// The overflow is written only for the version the limit was measured against. A dispatcher who takes the caller between
			// the re-read above and this write makes it fail; the caller then stays on hold and the next hold poll decides on the item
			// as it is by then (a closed item still leaves for the message).
			if (await TryMarkOverflowedAsync(item, note))
				return true;

			var latest = await _dispatcherQueueItemsRepository.GetItemAsync(item.DispatcherQueueItemId);
			return latest == null || !latest.IsOpen();
		}

		private async Task<ActionResult> OverflowTwimlAsync(DispatcherQueueItem item, bool completedHold)
		{
			if (item.IsPrivateVoice)
			{
				if (completedHold && _hostedVoice != null &&
					await _hostedVoice.OfferOverflowAsync(item, Field("To"), Field("From"), Field("AccountSid"), HttpContext.RequestAborted) is { } intake)
					return Twiml(intake);

				return Twiml(await PrivateDeskVoiceTwiml.DialSiteOrCentralAsync(item.ReadPrivateVoiceSite(), item.PrivateVoiceFallbackNumber,
					item.TargetAddress, _phoneNumbers, item.DispatcherQueueItemId));
			}

			var response = new VoiceResponse();

			var privatePolicy = HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(item.DepartmentId);
			// DispatcherVoiceOverflowModes.EnhancedAiIntake falls back to the voicemail until voice intake is in this codebase.
			await AppendPromptAsync(response, DispatcherDeskVoicePrompts.VoicemailIntro, item.DepartmentId);
			var record = new Record(
				action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.Voicemail, item.DispatcherQueueItemId)),
				method: "POST",
				timeout: 5,
				finishOnKey: "#",
				maxLength: VoicemailMaxSeconds,
				playBeep: true);
			if (!privatePolicy)
			{
				record.Transcribe = true;
				record.TranscribeCallback = new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.VoicemailTranscription, item.DispatcherQueueItemId));
			}
			response.Record(record);

			// Twilio continues here when nothing was recorded.
			await AppendPromptAsync(response, DispatcherDeskVoicePrompts.VoicemailNotReceived, item.DepartmentId);
			response.Hangup();

			return Twiml(response, privatePolicy);
		}

		private async Task<ActionResult> NoDispatcherAvailableAsync(int? departmentId)
		{
			return await HangUpWithAsync(new VoiceResponse(), DispatcherDeskVoicePrompts.NoDispatcherAvailable, departmentId);
		}

		private async System.Threading.Tasks.Task<ActionResult> HangUpWithAsync(VoiceResponse response, string prompt, int? departmentId)
		{
			var privatePolicy = departmentId.HasValue && HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(departmentId.Value);
			await AppendPromptAsync(response, prompt, departmentId);
			response.Hangup();
			return Twiml(response, privatePolicy);
		}

		/// <summary>The held caller's voice item; null when it is not one, or the request is for another call.</summary>
		private async Task<DispatcherQueueItem> CallerItemAsync(string itemId)
		{
			var item = await VoiceItemAsync(itemId);
			if (item == null)
				return null;

			var callSid = Field("CallSid");
			if (item.IsPrivateVoice && string.IsNullOrWhiteSpace(callSid))
				return null;
			if (!string.IsNullOrWhiteSpace(item.ExternalReference) && !string.IsNullOrWhiteSpace(callSid) &&
				!string.Equals(item.ExternalReference, callSid, StringComparison.OrdinalIgnoreCase))
			{
				Logging.LogInfo($"[Dispatcher desk] Voice webhook for item {itemId} came from another call; ignored.");
				return null;
			}

			return item;
		}

		private async Task<DispatcherQueueItem> VoiceItemAsync(string itemId)
		{
			var item = await AnyItemAsync(itemId);
			return item != null && item.Kind == (int)DispatcherQueueItemKinds.Voice ? item : null;
		}

		/// <summary>Any desk item: Call back works for every item with a phone number (a voice caller who hung up, a text).</summary>
		private async Task<DispatcherQueueItem> AnyItemAsync(string itemId)
		{
			if (string.IsNullOrWhiteSpace(itemId))
				return null;

			return await _dispatcherQueueItemsRepository.GetItemAsync(itemId);
		}

		/// <summary>The dispatcher holds the item, it is offered to them, or it waits in the shared queue for anyone.</summary>
		private static bool CanTake(DispatcherQueueItem item, string userId)
		{
			if (item.IsPrivateVoice)
				return item.State == (int)DispatcherQueueItemStates.Accepted &&
					string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase);

			if (item.State == (int)DispatcherQueueItemStates.Queued)
				return true;

			return string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase);
		}

		private async Task<bool> IsCallerWaitingAsync(DispatcherQueueItem item)
		{
			if (item.PrivateVoiceCallbackRequestedOn.HasValue || string.IsNullOrWhiteSpace(item.ExternalReference))
				return false;

			var detail = await _dispatcherRoutingService.GetItemDetailAsync(item.DepartmentId, item.DispatcherQueueItemId);
			return CallerWaiting(detail?.Events);
		}

		/// <summary>No VoiceEnded on the caller's own leg (the convention: caller-leg events carry no user).</summary>
		public static bool CallerWaiting(IEnumerable<DispatcherQueueEvent> events)
		{
			return !(events ?? Enumerable.Empty<DispatcherQueueEvent>())
				.Any(x => x.EventType == (int)DispatcherQueueEventTypes.VoiceEnded && string.IsNullOrWhiteSpace(x.UserId));
		}

		/// <summary>The dispatcher was bridged to the caller after the desk last rang them.</summary>
		public static bool ConnectedSinceLastAttempt(IEnumerable<DispatcherQueueEvent> events, string userId)
		{
			var mine = (events ?? Enumerable.Empty<DispatcherQueueEvent>())
				.Where(x => string.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.OccurredOn).ToList();
			var lastAttempt = mine.LastOrDefault(x => x.EventType == (int)DispatcherQueueEventTypes.VoiceConnecting);

			return mine.Any(x => x.EventType == (int)DispatcherQueueEventTypes.VoiceConnected && (lastAttempt == null || x.OccurredOn >= lastAttempt.OccurredOn));
		}

		/// <summary>The ring attempt's start from the status callback's <c>attempt</c> (UTC ticks); null for a leg placed without one.</summary>
		public static DateTime? AttemptStartedOn(long? ticks) =>
			ticks.HasValue && ticks.Value > 0 && ticks.Value <= DateTime.MaxValue.Ticks ? new DateTime(ticks.Value, DateTimeKind.Utc) : (DateTime?)null;

		/// <summary>
		/// The dispatcher was rung again after the attempt that started at <paramref name="attemptStartedOn"/>: every placed leg records
		/// one VoiceConnecting for its dispatcher after it is placed, so a second one since then belongs to a later ring.
		/// </summary>
		public static bool NewerAttemptStarted(IEnumerable<DispatcherQueueEvent> events, string userId, DateTime attemptStartedOn)
		{
			return (events ?? Enumerable.Empty<DispatcherQueueEvent>())
				.Count(x => x.EventType == (int)DispatcherQueueEventTypes.VoiceConnecting && string.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
							x.OccurredOn >= attemptStartedOn) > 1;
		}

		private async System.Threading.Tasks.Task ReleaseAsync(DispatcherQueueItem item, string userId, string detail)
		{
			try
			{
				if (item.State == (int)DispatcherQueueItemStates.Accepted && string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase))
					await _dispatcherRoutingService.ReleaseAsync(item.DepartmentId, item.DispatcherQueueItemId, userId, CancellationToken.None);
				else if (item.State == (int)DispatcherQueueItemStates.Offered && string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase))
					await _dispatcherRoutingService.DeclineAsync(item.DepartmentId, item.DispatcherQueueItemId, userId, detail, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			if (!string.IsNullOrWhiteSpace(detail))
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId, detail);
		}

		private async System.Threading.Tasks.Task ReleaseIfHeldAsync(DispatcherQueueItem item, string userId, string detail)
		{
			var fresh = await _dispatcherQueueItemsRepository.GetItemAsync(item.DispatcherQueueItemId) ?? item;
			if (fresh.IsOpen())
				await ReleaseAsync(fresh, userId, detail);
		}

		/// <summary>
		/// <see cref="ReleaseIfHeldAsync"/> for a status callback of the ring that started at <paramref name="attemptStartedOn"/>. The
		/// item row and then its history are read just before the release, and the release is fenced on that row's Version: a ring of the
		/// same dispatcher whose VoiceConnecting was recorded before the read is seen in the history, and one recorded after it (the
		/// entry touches the item) makes the release fail, so the newer ring keeps the item instead of losing it to the earlier ring's
		/// status. A release that lost to another write is judged again on the row as it is then.
		/// </summary>
		private async System.Threading.Tasks.Task ReleaseIfStillThisRingAsync(DispatcherQueueItem item, string userId, string detail, DateTime? attemptStartedOn)
		{
			if (!attemptStartedOn.HasValue)
			{
				await ReleaseIfHeldAsync(item, userId, detail);
				return;
			}

			for (var attempt = 0; attempt < DispatcherDeskPendingCalls.WriteAttempts; attempt++)
			{
				try
				{
					// One read: the row first, then its history (GetItemDetailAsync reads them in that order).
					var detailRead = await _dispatcherRoutingService.GetItemDetailAsync(item.DepartmentId, item.DispatcherQueueItemId);
					var row = detailRead?.Item;
					if (row == null || !row.IsOpen())
						break;

					if (NewerAttemptStarted(detailRead.Events, userId, attemptStartedOn.Value))
					{
						Logging.LogInfo($"[Dispatcher desk] Status of an earlier ring for item {item.DispatcherQueueItemId}; the newer ring keeps it.");
						return;
					}

					if (!string.Equals(row.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase) ||
						(row.State != (int)DispatcherQueueItemStates.Accepted && row.State != (int)DispatcherQueueItemStates.Offered))
						break;

					var released = await _dispatcherRoutingService.ReleaseObservedAsync(row, CancellationToken.None);
					if (released == null || released.Success || released.Error != DispatcherDeskErrors.ItemNotAvailable)
						break;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Dispatcher desk: item {item.DispatcherQueueItemId} could not be returned after its ring ended (attempt {attempt + 1}).");
				}
			}

			if (!string.IsNullOrWhiteSpace(detail))
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, userId, detail);
		}

		/// <summary>
		/// Overflows a held caller's item for the voicemail, never over a voicemail claim: each write is fenced on the row as read, and
		/// an item that is claimed for its voicemail (or no longer open) is left as it is. An unfenced write here could replace the
		/// claim note of a voicemail still being saved, and a repeat of that voicemail would then save a second call.
		/// </summary>
		private async System.Threading.Tasks.Task MarkOverflowedAsync(DispatcherQueueItem item, string note)
		{
			for (var attempt = 0; attempt < DispatcherDeskPendingCalls.WriteAttempts; attempt++)
			{
				if (item == null || !item.IsOpen() || (DispatcherDeskPendingCalls.IsClaimed(item) && !item.CallId.HasValue))
					return;

				// TryMarkOverflowedAsync refreshes the item from the stored row when the fence fails, so the next pass judges that row.
				if (await TryMarkOverflowedAsync(item, note))
					return;
			}

			Logging.LogInfo($"[Dispatcher desk] Voice item {item?.DispatcherQueueItemId} kept changing; not marked overflowed.");
		}

		/// <summary>
		/// <see cref="MarkOverflowedAsync"/> only while the item still has the version and state the caller read: false when another
		/// write (a dispatcher accepting the caller) got there first. A failed write is logged and counts as overflowed, as before, so
		/// a caller is never left on hold because the desk store is unreachable.
		/// </summary>
		private async Task<bool> TryMarkOverflowedAsync(DispatcherQueueItem item, string note)
		{
			if (item == null || !item.IsOpen())
				return true;

			try
			{
				return await _dispatcherRoutingService.TryMarkOverflowedAsync(item, note, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return true;
			}
		}

		/// <summary>The longest detail an item history entry stores (DispatcherQueueEvents.Detail).</summary>
		public const int HistoryDetailLength = 500;

		/// <summary>The transcript text each history entry carries when it needs more than one (its part label fits in the rest).</summary>
		public const int TranscriptPartLength = 440;

		/// <summary>
		/// The history entries that keep a voicemail transcript whole: one entry when it fits, else numbered parts that each fit the
		/// history's detail length (never split inside a surrogate pair), so no part of what the caller said is cut off.
		/// </summary>
		public static List<string> TranscriptEntries(string text)
		{
			text = text?.Trim() ?? string.Empty;
			var single = $"Voicemail transcription (automatic): {text}";
			if (single.Length <= HistoryDetailLength)
				return new List<string> { single };

			var parts = new List<string>();
			for (var start = 0; start < text.Length;)
			{
				var length = Math.Min(TranscriptPartLength, text.Length - start);
				if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
					length--;

				parts.Add(text.Substring(start, length));
				start += length;
			}

			return parts.Select((part, i) => $"Voicemail transcription (automatic, part {i + 1} of {parts.Count}): {part}").ToList();
		}

		/// <summary>
		/// Keeps the whole transcript in the item's history (<see cref="TranscriptEntries"/>, caller-leg VoiceEnded entries) and reports
		/// whether every entry is stored, read back (the routing service's history write logs and swallows its own failures). Entries a
		/// previous delivery already stored are not added again.
		/// </summary>
		private async Task<bool> RecordStoredTranscriptAsync(DispatcherQueueItem item, string text)
		{
			var entries = TranscriptEntries(text);

			HashSet<string> before;
			try
			{
				before = await StoredVoiceEndedDetailsAsync(item);
			}
			catch (Exception ex)
			{
				// Written in full then: a repeated entry is better than a missing one.
				Logging.LogException(ex, $"Dispatcher desk: the history of item {item.DispatcherQueueItemId} could not be read before the transcript was kept.");
				before = new HashSet<string>(StringComparer.Ordinal);
			}

			foreach (var entry in entries.Where(x => !before.Contains(x)))
				await RecordVoiceEventAsync(item, DispatcherQueueEventTypes.VoiceEnded, null, entry);

			try
			{
				var stored = await StoredVoiceEndedDetailsAsync(item);
				return entries.All(stored.Contains);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Dispatcher desk: the history of item {item.DispatcherQueueItemId} could not be read back.");
				return false;
			}
		}

		private async Task<HashSet<string>> StoredVoiceEndedDetailsAsync(DispatcherQueueItem item)
		{
			var events = (await _dispatcherRoutingService.GetItemDetailAsync(item.DepartmentId, item.DispatcherQueueItemId))?.Events;
			return new HashSet<string>((events ?? new List<DispatcherQueueEvent>())
				.Where(x => x != null && x.EventType == (int)DispatcherQueueEventTypes.VoiceEnded && string.IsNullOrWhiteSpace(x.UserId) && x.Detail != null)
				.Select(x => x.Detail), StringComparer.Ordinal);
		}

		private async System.Threading.Tasks.Task RecordVoiceEventAsync(DispatcherQueueItem item, DispatcherQueueEventTypes eventType, string userId, string detail)
		{
			if (item == null)
				return;

			try
			{
				await _dispatcherRoutingService.RecordVoiceEventAsync(item, eventType, string.IsNullOrWhiteSpace(userId) ? null : userId, detail,
					CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		/// <summary>The caller id for a call back: the number the caller called, else the department's number, else the master number.</summary>
		private async Task<string> DepartmentNumberAsync(DispatcherQueueItem item)
		{
			if (!string.IsNullOrWhiteSpace(DeskPhoneNumbers.DigitsOnly(item.TargetAddress)))
				return DeskPhoneNumbers.ToE164(item.TargetAddress);

			var departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(item.DepartmentId);
			if (!string.IsNullOrWhiteSpace(DeskPhoneNumbers.DigitsOnly(departmentNumber)))
				return DeskPhoneNumbers.ToE164(departmentNumber);

			return Config.NumberProviderConfig.TwilioResgridNumber;
		}

		private async System.Threading.Tasks.Task AppendPromptAsync(VoiceResponse response, string text, int? departmentId)
		{
			var language = await TtsLanguageAsync(departmentId);
			var allowSay = !departmentId.HasValue || !HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(departmentId.Value);
			try
			{
				if (allowSay)
					await _twilioVoiceResponseService.AppendPromptAsync(response, text, TtsBudgetToken(), language);
				else
					await _twilioVoiceResponseService.AppendPromptWithoutSayFallbackAsync(response, text, TtsBudgetToken(), language);
			}
			catch (OperationCanceledException) when (TtsBudgetExpired)
			{
				if (allowSay)
					_twilioVoiceResponseService.AppendSayFallback(response, text);
			}
		}

		private async System.Threading.Tasks.Task AppendPromptAsync(Gather gather, string text, int? departmentId)
		{
			var language = await TtsLanguageAsync(departmentId);
			var allowSay = !departmentId.HasValue || !HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(departmentId.Value);
			try
			{
				if (allowSay)
					await _twilioVoiceResponseService.AppendPromptAsync(gather, text, TtsBudgetToken(), language);
				else
					await _twilioVoiceResponseService.AppendPromptWithoutSayFallbackAsync(gather, text, TtsBudgetToken(), language);
			}
			catch (OperationCanceledException) when (TtsBudgetExpired)
			{
				if (allowSay)
					_twilioVoiceResponseService.AppendSayFallback(gather, text);
			}
		}

		private string _ttsLanguage;
		private int? _ttsLanguageDepartmentId;

		private async Task<string> TtsLanguageAsync(int? departmentId)
		{
			if (!departmentId.HasValue || departmentId.Value <= 0)
				return null;

			if (_ttsLanguageDepartmentId != departmentId)
			{
				_ttsLanguage = await _departmentSettingsService.GetTtsLanguageForDepartmentAsync(departmentId.Value);
				_ttsLanguageDepartmentId = departmentId;
			}

			return _ttsLanguage;
		}

		// One TTS time budget for every prompt in a request (as TwilioController): a hung TTS service must not outlast Twilio's
		// 15 second webhook limit; once it expires the remaining prompts fall back to <Say> (when that fallback is enabled).
		private CancellationToken TtsBudgetToken()
		{
			if (_ttsBudgetCts == null)
			{
				_ttsBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext?.RequestAborted ?? CancellationToken.None);
				_ttsBudgetCts.CancelAfter(TtsPromptBudget);
				HttpContext?.Response.RegisterForDispose(_ttsBudgetCts);
			}

			return _ttsBudgetCts.Token;
		}

		private bool TtsBudgetExpired =>
			_ttsBudgetCts != null && _ttsBudgetCts.IsCancellationRequested && !(HttpContext?.RequestAborted.IsCancellationRequested ?? false);

		/// <summary>Twilio posts its parameters as a form (or, for GET webhooks, in the query string).</summary>
		private async System.Threading.Tasks.Task LoadFieldsAsync()
		{
			_fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (Request == null)
				return;

			foreach (var pair in Request.Query)
				_fields[pair.Key] = pair.Value.ToString();

			if (Request.HasFormContentType)
			{
				var form = await Request.ReadFormAsync();
				foreach (var pair in form)
					_fields[pair.Key] = pair.Value.ToString();
			}
		}

		private string Field(string name) => _fields != null && _fields.TryGetValue(name, out var value) ? value : null;

		private static int? ParseInt(string value) =>
			int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null;

		private static ContentResult Twiml(VoiceResponse response, bool enforcePrivatePolicy = false)
		{
			if (enforcePrivatePolicy)
				response = PrivateDeskTwimlGuard.Enforce(response);
			return new ContentResult { Content = response.ToString(), ContentType = "application/xml", StatusCode = StatusCodes.Status200OK };
		}

		#endregion Helpers
	}
}
