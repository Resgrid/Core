using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Core;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Web.Services.Controllers;

[Route(DispatcherVoiceRoutes.RoutePrefix)]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class PrivateVoiceConferenceController(IPrivateVoiceConferenceService conferences, IDispatcherQueueItemsRepository items,
	IDepartmentPhoneNumbersService numbers, HostedDispatchVoiceReplies replies, IDispatcherRoutingService routing) : ControllerBase
{
	[HttpPost(DispatcherVoiceRoutes.ConferenceCaller), ValidateRequest]
	public async Task<IActionResult> Caller(string itemId, string bridge)
	{
		var form = await AuthenticatedFormAsync();
		return form != null && bridge is { Length: 32 } &&
			await conferences.CanJoinCallerAsync(itemId, form["CallSid"], bridge, HttpContext.RequestAborted)
			? Twiml(PrivateVoiceConferenceTwiml.Join(itemId, bridge, caller: true))
			: Twiml(PrivateDeskVoiceTwiml.Unavailable());
	}

	[HttpPost(DispatcherVoiceRoutes.ConferenceCallerExit), ValidateRequest]
	public async Task<IActionResult> CallerExit(string itemId, string bridge)
	{
		var form = await AuthenticatedFormAsync();
		if (form == null || !Guid.TryParse(itemId, out _) || bridge is not { Length: 32 })
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		var item = await items.GetItemAsync(itemId);
		var state = State(item);
		if (item?.IsPrivateVoice != true || state?.Token != bridge || item.ExternalReference != form["CallSid"].ToString())
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		var active = await numbers.GetByNumberAsync(item.TargetAddress);
		var fallback = item.PrivateVoiceFallbackNumber;
		if (active?.DepartmentId != item.DepartmentId || active.Status != (int)DepartmentPhoneNumberStatuses.Active ||
			fallback == item.TargetAddress || fallback == NumberProviderConfig.TwilioResgridNumber || await numbers.GetByNumberAsync(fallback) != null)
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		if (item.PrivateVoiceCallbackRequestedOn.HasValue)
			return Twiml(PrivateDeskVoiceTwiml.CallbackSaved());

		try
		{
			if (!await conferences.TryBeginReporterFallbackAsync(itemId, bridge, item.ExternalReference, HttpContext.RequestAborted))
				return Twiml(PrivateDeskVoiceTwiml.Unavailable());
		}
		catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
		{
			Framework.Logging.LogStructuredError(error, "{Operation} could not record the fallback for private conference {ItemId}.", nameof(CallerExit), itemId);
		}

		// Allow callback recovery even when a guided report or call is already attached to the queue item.
		var overflowed = item.State == (int)DispatcherQueueItemStates.Overflowed;
		if (item.IsOpen())
		{
			try
			{
				var latest = await items.GetItemAsync(itemId);
				overflowed = latest != null && (latest.State == (int)DispatcherQueueItemStates.Overflowed ||
					await routing.TryMarkOverflowedAsync(latest, "The reporter was routed from the private conference to the staffed fallback.", HttpContext.RequestAborted));
			}
			catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
			{
				Framework.Logging.LogStructuredError(error, "{Operation} could not record overflow for private conference {ItemId}.", nameof(CallerExit), itemId);
			}
		}
		return Twiml(await PrivateDeskVoiceTwiml.DialSiteOrCentralAsync(item.ReadPrivateVoiceSite(), fallback, item.TargetAddress,
			numbers, overflowed || item.CallId.HasValue ? itemId : null));
	}

	[HttpPost(DispatcherVoiceRoutes.ConferenceEvent), ValidateRequest]
	public async Task<IActionResult> Event(string itemId, string bridge)
	{
		var form = await AuthenticatedFormAsync();
		if (form != null && Guid.TryParse(itemId, out _) && bridge is { Length: 32 } &&
			form["FriendlyName"].ToString() == "rgdesk-private-" + itemId)
		{
			var eventName = form["StatusCallbackEvent"].ToString();
			await conferences.ObserveAsync(itemId, bridge, form["ConferenceSid"], form["CallSid"], eventName, HttpContext.RequestAborted);
			var item = await items.GetItemAsync(itemId);
			if (State(item)?.Token == bridge)
				await replies.ObserveAsync(item, form["ConferenceSid"], form["CallSid"], eventName, form["AnnounceUrl"], HttpContext.RequestAborted);
		}
		return NoContent();
	}

	[HttpPost(DispatcherVoiceRoutes.HandoffInvite), ValidateRequest]
	public async Task<IActionResult> Invite(string itemId, string invitation)
	{
		var form = await AuthenticatedFormAsync();
		if (form == null || invitation is not { Length: 32 } ||
			PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskTransferInviteAudioUrl) is not { } audio ||
			!await conferences.CanJoinReplacementAsync(itemId, invitation, form["CallSid"], false, HttpContext.RequestAborted))
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		var response = new VoiceResponse();
		var gather = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, numDigits: 1, timeout: 6, method: "POST",
			action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.HandoffAccept, itemId) + "&invitation=" + invitation))
		{ ActionOnEmptyResult = true };
		gather.Play(audio);
		response.Append(gather);
		response.Hangup();
		return Twiml(response);
	}

	[HttpPost(DispatcherVoiceRoutes.HandoffAccept), ValidateRequest]
	public async Task<IActionResult> Accept(string itemId, string invitation)
	{
		var form = await AuthenticatedFormAsync();
		if (form == null || invitation is not { Length: 32 })
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		if (form["Digits"].ToString() != "1")
		{
			await conferences.CancelLegAsync(itemId, invitation, form["CallSid"], HttpContext.RequestAborted);
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());
		}
		if (!await conferences.CanJoinReplacementAsync(itemId, invitation, form["CallSid"], true, HttpContext.RequestAborted))
			return Twiml(PrivateDeskVoiceTwiml.Unavailable());

		var item = await items.GetItemAsync(itemId);
		var state = State(item);
		return item?.State == (int)DispatcherQueueItemStates.Accepted && state is { Ended: false } &&
			state.InviteToken == invitation && state.ReplacementLeg == form["CallSid"].ToString()
			? Twiml(PrivateVoiceConferenceTwiml.Join(itemId, state.Token, caller: false))
			: Twiml(PrivateDeskVoiceTwiml.Unavailable());
	}

	[HttpPost(DispatcherVoiceRoutes.HandoffEnded), ValidateRequest]
	public async Task<IActionResult> HandoffEnded(string itemId, string invitation)
	{
		var form = await AuthenticatedFormAsync();
		if (form != null && invitation is { Length: 32 })
			await conferences.CancelLegAsync(itemId, invitation, form["CallSid"], HttpContext.RequestAborted);
		return NoContent();
	}

	private async Task<IFormCollection> AuthenticatedFormAsync()
	{
		if (!Request.HasFormContentType)
			return null;
		var fields = await Request.ReadFormAsync(HttpContext.RequestAborted);
		return !string.IsNullOrWhiteSpace(NumberProviderConfig.TwilioAccountSid) &&
			fields["AccountSid"].ToString() == NumberProviderConfig.TwilioAccountSid ? fields : null;
	}

	private ContentResult Twiml(VoiceResponse response) => Content(PrivateDeskTwimlGuard.Enforce(response).ToString(), "application/xml");

	private static PrivateVoiceConference State(DispatcherQueueItem item) => item?.PrivateVoiceConferenceState == null ? null :
		System.Text.Json.JsonSerializer.Deserialize<PrivateVoiceConference>(item.PrivateVoiceConferenceState);
}
