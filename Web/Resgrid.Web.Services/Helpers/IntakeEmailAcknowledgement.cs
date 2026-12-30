using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Helpers
{
	/// <summary>
	/// The receipt reply to an email an intake channel took, whichever way the email arrived (Postmark or the SMTP relay): from
	/// do-not-reply and marked auto-replied (RFC 3834), never to automated senders or in answer to an automatic message, so two
	/// systems can never bounce acknowledgements back and forth.
	/// </summary>
	public static class IntakeEmailAcknowledgement
	{
		/// <summary>Fixed: the incoming subject may carry incident or patient detail, and the reply never repeats message content.</summary>
		public const string Subject = "Received: your request";

		/// <summary>Sends the reply when it may be sent. Never throws: the call already exists.</summary>
		public static async Task SendAsync(IEmailSender sender, IDepartmentAbuseLimiter limiter, string to, string text, int departmentId,
			string autoSubmitted, string precedence, CancellationToken cancellationToken)
		{
			try
			{
				to = to?.Trim();
				if (string.IsNullOrWhiteSpace(to) || !StringHelpers.ValidateEmail(to) || IsAutomatedSender(to))
					return;
				if (!string.IsNullOrWhiteSpace(autoSubmitted) && !string.Equals(autoSubmitted.Trim(), "no", StringComparison.OrdinalIgnoreCase))
					return;
				if (!string.IsNullOrWhiteSpace(precedence) && Regex.IsMatch(precedence, "bulk|junk|list|auto_reply", RegexOptions.IgnoreCase))
					return;

				// The reply goes to the From address, which a sender can forge: the department's daily acknowledgement cap
				// (AbuseProtectionConfig) bounds how much mail a forger can bounce off it. The call is still created past it.
				if (!await limiter.TryAcquireIntakeAcknowledgementAsync(departmentId, cancellationToken))
					return;

				using var mail = new System.Net.Mail.MailMessage();
				mail.To.Add(to);
				mail.From = new System.Net.Mail.MailAddress("do-not-reply@resgrid.com", "Resgrid");
				mail.Subject = Subject;
				mail.Body = text;
				mail.IsBodyHtml = false;
				mail.Headers.Add("Auto-Submitted", "auto-replied");
				await sender.SendEmail(mail);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Intake email acknowledgement failed.");
			}
		}

		private static bool IsAutomatedSender(string address)
		{
			var local = address.Split('@')[0].ToLowerInvariant();
			return local.Contains("noreply") || local.Contains("no-reply") || local.Contains("donotreply") || local.Contains("do-not-reply") ||
				local == "mailer-daemon" || local == "postmaster" || local.Contains("bounce");
		}
	}
}
