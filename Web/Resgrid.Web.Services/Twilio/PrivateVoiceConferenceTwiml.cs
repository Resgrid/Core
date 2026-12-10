using System;
using Resgrid.Config;
using Resgrid.Model;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Web.Services.Twilio;

internal static class PrivateVoiceConferenceTwiml
{
	internal static VoiceResponse Join(string itemId, string bridge, bool caller)
	{
		var response = new VoiceResponse();
		var dial = new Dial(action: caller ? new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.ConferenceCallerExit, itemId)
			+ "&bridge=" + bridge) : null, method: "POST");
		dial.Append(new Conference("rgdesk-private-" + itemId, beep: Conference.BeepEnum.Onenter, startConferenceOnEnter: !caller,
			endConferenceOnExit: caller, maxParticipants: 3, waitUrl: PrivateDeskVoiceTwiml.ReviewedAudio(IntakeConfig.PrivateDeskHoldAudioUrl),
			waitMethod: global::Twilio.Http.HttpMethod.Get, statusCallback: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.ConferenceEvent, itemId) + "&bridge=" + bridge),
			statusCallbackMethod: global::Twilio.Http.HttpMethod.Post, statusCallbackEvent: [Conference.EventEnum.Join, Conference.EventEnum.Leave, Conference.EventEnum.End, Conference.EventEnum.Announcement]));
		response.Append(dial);
		response.Hangup();
		return response;
	}
}
