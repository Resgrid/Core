using System;
using Sentry;

namespace Resgrid.Framework
{
	/// <summary>
	/// Removes expected internet-scanner noise from Sentry while retaining application 404s.
	/// </summary>
	public static class SentryTransactionFilter
	{
		private static readonly string[] ScannerPathPrefixes =
		{
			"/.git",
			"/.hg",
			"/.svn",
			"/actuator",
			"/boaform",
			"/cgi-bin",
			"/phpmyadmin",
			"/pma",
			"/server-status",
			"/vendor/phpunit",
			"/wordpress",
			"/wp-admin",
			"/wp-content",
			"/wp-includes",
			"/wp-json"
		};

		private static readonly string[] ScannerFileNames =
		{
			".env",
			"appsettings.json",
			"composer.json",
			"composer.lock",
			"web.config"
		};

		private static readonly string[] ScannerFileExtensions =
		{
			".asp",
			".aspx",
			".cfm",
			".cgi",
			".jsp",
			".jspx",
			".phar",
			".php",
			".php3",
			".php4",
			".php5",
			".php7",
			".php8",
			".phtml",
			".pl"
		};

		private static readonly string[] SensitivePathPrefixes =
		{
			"/api/Twilio/IncomingMessage",
			"/api/Twilio/InboundVoice",
			"/api/Twilio/InboundVoiceAction",
			"/api/Twilio/VoiceIntakeGate",
			"/api/Twilio/VoiceIntakeAnswer",
			"/api/Twilio/VoiceIntakeRecordingCallback",
			"/api/Twilio/PrivateGuidedReadbackAudio",
			"/api/Twilio/PrivateVoiceReplyAudio",
			"/api/Twilio/PrivateVoiceAssistanceConsent",
			"/api/Twilio/PrivateVoiceAssistanceContinue",
			"/api/Twilio/PrivateVoiceLanguage",
			"/api/Twilio/PrivateVoiceSite",
			"/api/Twilio/PrivateVoiceIngressFallback",
			"/api/Twilio/ReviewedSmsDelivery",
			"/api/SignalWire/Receive",
			"/api/DispatcherVoice",
			"/api/PrivateVoiceConference",
			"/ReporterLocation",
			"/api/v4/ReporterLocation",
			"/api/v4/HostedDispatchSms",
			"/api/v4/HostedVoiceCaptions",
			"/api/v4/HostedDispatchVoiceReplies",
			"/api/v4/HostedDispatchVoiceEvidence",
			"/User/HostedDispatchLanguage",
			"/User/PrivateDispatchSiteHandoff"
		};

		private static readonly string[] SensitiveQueryTokens =
		{
			"keyterm=",
			"ticket=",
			"challenge=",
			"capability=",
			"recovery=",
			"speechresult=",
			"body="
		};

		/// <summary>
		/// Returns <see langword="null"/> only for a confirmed 404 whose request path matches a
		/// technology or sensitive-file probe that cannot be served by Resgrid.
		/// </summary>
		public static SentryTransaction Filter(SentryTransaction transaction)
		{
			if (transaction == null)
				return null;

			if (transaction.Request != null)
				transaction.Request.Url = RedactSensitiveUrl(transaction.Request.Url);

			var target = GetRequestTargetFromTransactionName(transaction.Name);
			RedactSmsWebhookRequest(transaction.Request, target);
			((IEventLike)transaction).TransactionName = IsSensitivePath(target) || HasSensitiveQuery(transaction.Name)
				? WithoutQuery(RedactCapabilityPath(transaction.Name)) : RedactSensitiveUrl(transaction.Name);

			if (transaction.Status != SpanStatus.NotFound)
				return transaction;

			var requestTarget = transaction.Request?.Url;
			if (string.IsNullOrWhiteSpace(requestTarget))
				requestTarget = GetRequestTargetFromTransactionName(transaction.Name);

			return ShouldDrop(transaction.Status, requestTarget) ? null : transaction;
		}

		/// <summary>Scrubs sensitive intake/voice/translation URLs, query parameters, and request payloads from a Sentry event.</summary>
		public static void RedactEvent(SentryEvent @event, string requestTarget = null)
		{
			if (@event == null)
				return;

			if (@event.Request != null)
			{
				@event.Request.Url = RedactSensitiveUrl(@event.Request.Url);
				RedactSmsWebhookRequest(@event.Request, requestTarget);
				if (HasSensitiveQuery(@event.Request.QueryString))
					@event.Request.QueryString = null;
			}

			if (!string.IsNullOrWhiteSpace(@event.TransactionName))
			{
				// Transaction names carry an HTTP method prefix ("GET /api/..."); strip it before matching paths, as Filter does.
				var transactionTarget = GetRequestTargetFromTransactionName(@event.TransactionName);
				@event.TransactionName = IsSensitivePath(transactionTarget) || IsSensitivePath(requestTarget) || HasSensitiveQuery(@event.TransactionName)
					? WithoutQuery(RedactCapabilityPath(@event.TransactionName))
					: RedactSensitiveUrl(@event.TransactionName);
			}

			if (@event.Message?.Formatted != null && (HasSensitiveQuery(@event.Message.Formatted) ||
				@event.Message.Formatted.Contains("wss://", StringComparison.OrdinalIgnoreCase) ||
				@event.Message.Formatted.Contains("/api/v4/unit-trackers/c/", StringComparison.OrdinalIgnoreCase)))
			{
				@event.Message = new SentryMessage
				{
					Message = RedactTextUrls(@event.Message.Message ?? @event.Message.Formatted),
					Formatted = RedactTextUrls(@event.Message.Formatted)
				};
			}
		}

		/// <summary>Keeps SMS bodies, voice/translation webhook payloads, and sensitive query payloads out of captured requests.</summary>
		public static void RedactSmsWebhookRequest(SentryRequest request, string requestTarget = null)
		{
			if (request == null)
				return;

			var sensitive = IsSensitivePath(request.Url) || IsSensitivePath(requestTarget) ||
				HasSensitiveQuery(request.Url) || HasSensitiveQuery(request.QueryString);
			if (!sensitive)
				return;

			request.Url = WithoutQuery(RedactCapabilityPath(request.Url));
			request.QueryString = null;
			request.Data = null;
		}

		public static string RedactSensitiveUrl(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return value;

			var redacted = RedactCapabilityPath(value);
			if (redacted.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) ||
				redacted.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
				IsSensitivePath(redacted) || HasSensitiveQuery(redacted))
			{
				return WithoutQuery(redacted);
			}

			return redacted;
		}

		private static string RedactTextUrls(string text)
		{
			if (string.IsNullOrWhiteSpace(text))
				return text;

			return System.Text.RegularExpressions.Regex.Replace(
				text,
				@"(?:https?|wss?)://[^\s""'<>]+",
				match => RedactSensitiveUrl(match.Value),
				System.Text.RegularExpressions.RegexOptions.IgnoreCase,
				TimeSpan.FromMilliseconds(200));
		}

		private static bool HasSensitiveQuery(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return false;

			foreach (var token in SensitiveQueryTokens)
			{
				if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		private static bool IsSensitivePath(string target)
		{
			var path = GetPath(target)?.TrimEnd('/');
			if (string.IsNullOrWhiteSpace(path))
				return false;

			foreach (var prefix in SensitivePathPrefixes)
			{
				if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
					path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		private static string WithoutQuery(string target)
		{
			var separator = target?.IndexOf('?') ?? -1;
			return separator < 0 ? target : target.Substring(0, separator);
		}

		public static string RedactCapabilityPath(string value)
		{
			const string prefix = "/api/v4/unit-trackers/c/";
			if (string.IsNullOrWhiteSpace(value))
				return value;

			var start = value.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
			if (start < 0)
				return value;

			var tokenStart = start + prefix.Length;
			var tokenEnd = value.IndexOfAny(new[] { '?', '#', '/' }, tokenStart);
			if (tokenEnd < 0)
				tokenEnd = value.Length;

			return value.Substring(0, tokenStart) +
			       "[REDACTED]" +
			       value.Substring(tokenEnd);
		}

		public static bool ShouldDrop(SpanStatus? status, string requestTarget)
		{
			return status == SpanStatus.NotFound && IsKnownScannerPath(requestTarget);
		}

		public static bool IsKnownScannerPath(string requestTarget)
		{
			var path = GetPath(requestTarget);
			if (string.IsNullOrWhiteSpace(path))
				return false;

			foreach (var prefix in ScannerPathPrefixes)
			{
				if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
					path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
			foreach (var segment in segments)
			{
				foreach (var fileName in ScannerFileNames)
				{
					if (segment.Equals(fileName, StringComparison.OrdinalIgnoreCase))
						return true;
				}

				foreach (var extension in ScannerFileExtensions)
				{
					if (segment.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
						return true;
				}
			}

			return false;
		}

		private static string GetRequestTargetFromTransactionName(string transactionName)
		{
			if (string.IsNullOrWhiteSpace(transactionName))
				return null;

			var separatorIndex = transactionName.IndexOf(' ');
			return separatorIndex >= 0 && separatorIndex < transactionName.Length - 1
				? transactionName.Substring(separatorIndex + 1)
				: transactionName;
		}

		private static string GetPath(string requestTarget)
		{
			if (string.IsNullOrWhiteSpace(requestTarget))
				return null;

			var value = requestTarget.Trim();
			if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
				(uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
				 uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
			{
				value = uri.AbsolutePath;
			}
			else
			{
				var suffixIndex = value.IndexOfAny(new[] { '?', '#' });
				if (suffixIndex >= 0)
					value = value.Substring(0, suffixIndex);
			}

			try
			{
				value = Uri.UnescapeDataString(value);
			}
			catch (UriFormatException)
			{
				// Keep the original path when a scanner sends malformed escaping.
			}

			value = value.Replace('\\', '/');
			return value.StartsWith('/') ? value : "/" + value;
		}
	}
}
