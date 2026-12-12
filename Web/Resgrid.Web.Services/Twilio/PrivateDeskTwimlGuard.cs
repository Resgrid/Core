using System;
using System.Linq;
using System.Xml.Linq;
using Resgrid.Framework;
using Twilio.TwiML;

namespace Resgrid.Web.Services.Twilio
{
	/// <summary>
	/// Recursive outbound TwiML policy validator for private/industrial voice routes.
	/// Forbids Twilio-native AI/TTS verbs (&lt;Say&gt;, speech &lt;Gather&gt;, and &lt;Record transcribe="true"&gt; / transcribeCallback)
	/// anywhere in the XML tree, failing closed to reviewed unavailable audio + &lt;Hangup/&gt;.
	/// </summary>
	public static class PrivateDeskTwimlGuard
	{
		public static bool IsCompliant(VoiceResponse response)
		{
			if (response == null)
				return false;
			return IsCompliantXml(response.ToString());
		}

		public static bool IsCompliantXml(string twiml)
		{
			if (string.IsNullOrWhiteSpace(twiml))
				return false;

			try
			{
				var doc = XDocument.Parse(twiml);
				foreach (var element in doc.Descendants())
				{
					var name = element.Name.LocalName;
					if (string.Equals(name, "Say", StringComparison.OrdinalIgnoreCase))
						return false;

					if (string.Equals(name, "Gather", StringComparison.OrdinalIgnoreCase))
					{
						var input = element.Attributes()
							.FirstOrDefault(a => string.Equals(a.Name.LocalName, "input", StringComparison.OrdinalIgnoreCase))?.Value;
						if (!string.IsNullOrWhiteSpace(input) &&
							input.Contains("speech", StringComparison.OrdinalIgnoreCase))
							return false;
					}

					if (string.Equals(name, "Record", StringComparison.OrdinalIgnoreCase))
					{
						var transcribe = element.Attributes()
							.FirstOrDefault(a => string.Equals(a.Name.LocalName, "transcribe", StringComparison.OrdinalIgnoreCase))?.Value;
						var transcribeCallback = element.Attributes()
							.FirstOrDefault(a => string.Equals(a.Name.LocalName, "transcribeCallback", StringComparison.OrdinalIgnoreCase))?.Value;
						if (string.Equals(transcribe, "true", StringComparison.OrdinalIgnoreCase) ||
							!string.IsNullOrWhiteSpace(transcribeCallback))
							return false;
					}
				}
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "PrivateDeskTwimlGuard failed to parse outbound TwiML.");
				return false;
			}
		}

		public static VoiceResponse Enforce(VoiceResponse response)
		{
			if (IsCompliant(response))
				return response;

			Logging.LogError("[Twilio Policy] Blocked non-compliant TwiML verb (<Say>, speech <Gather>, or native <Record transcribe>) on private voice route.");
			return PrivateDeskVoiceTwiml.Unavailable();
		}
	}
}
