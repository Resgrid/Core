using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ganss.Xss;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Newtonsoft.Json;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.Workflow.Executors
{
	public class SmtpEmailExecutor : IWorkflowActionExecutor
	{
		public WorkflowActionType ActionType => WorkflowActionType.SendEmail;

		public async Task<WorkflowActionResult> ExecuteAsync(WorkflowActionContext context, CancellationToken cancellationToken)
		{
			try
			{
				var config = JsonConvert.DeserializeObject<SmtpActionConfig>(context.ActionConfigJson ?? "{}") ?? new SmtpActionConfig();

				if (string.IsNullOrWhiteSpace(context.DecryptedCredentialJson))
					return WorkflowActionResult.Failed("SMTP send failed.", "No SMTP credential is attached to this workflow step. Please assign an SMTP credential.");

				var cred = JsonConvert.DeserializeObject<SmtpCredential>(context.DecryptedCredentialJson) ?? new SmtpCredential();

				if (string.IsNullOrWhiteSpace(cred.FromAddress))
					return WorkflowActionResult.Failed("SMTP send failed.", "SMTP credential is missing a 'FromAddress'. Please update the credential with a valid sender email address.");

				if (string.IsNullOrWhiteSpace(cred.Host))
					return WorkflowActionResult.Failed("SMTP send failed.", "SMTP credential is missing a 'Host'. Please update the credential with a valid SMTP server hostname.");

				var port = cred.Port > 0 ? cred.Port : 587;
				var serverError = ServerPolicyError(cred, port, context.IsFreePlanDepartment);
				if (serverError != null)
					return WorkflowActionResult.Failed("SMTP send blocked.", serverError);

				if (string.IsNullOrWhiteSpace(config.To))
					return WorkflowActionResult.Failed("SMTP send failed.", "No recipient address configured in the workflow step action config. Please set the 'To' field.");

				// ── Recipient cap enforcement ────────────────────────────────────────
				var toAddresses = config.To
					.Split(',', StringSplitOptions.RemoveEmptyEntries)
					.Select(a => a.Trim())
					.Where(a => !string.IsNullOrWhiteSpace(a))
					.ToList();

				var ccAddresses = (config.Cc ?? string.Empty)
					.Split(',', StringSplitOptions.RemoveEmptyEntries)
					.Select(a => a.Trim())
					.Where(a => !string.IsNullOrWhiteSpace(a))
					.ToList();

				if (context.IsFreePlanDepartment)
				{
					// Free plan: exactly 1 To recipient, no Cc allowed
					if (toAddresses.Count > 1)
						toAddresses = toAddresses.Take(1).ToList();
					ccAddresses.Clear();
				}
				else
				{
					// Paid plan: cap total recipients at configured maximum
					var maxRecipients = WorkflowConfig.MaxEmailRecipients;
					if (toAddresses.Count + ccAddresses.Count > maxRecipients)
					{
						// Trim to fit within cap, prioritising To over Cc
						var remainingForCc = Math.Max(0, maxRecipients - toAddresses.Count);
						toAddresses = toAddresses.Take(maxRecipients).ToList();
						ccAddresses = ccAddresses.Take(remainingForCc).ToList();
					}
				}
				// ── End recipient cap ────────────────────────────────────────────────

				var message = new MimeMessage();
				message.From.Add(MailboxAddress.Parse(cred.FromAddress));
				foreach (var to in toAddresses)
					message.To.Add(MailboxAddress.Parse(to));
				foreach (var cc in ccAddresses)
					message.Cc.Add(MailboxAddress.Parse(cc));
				message.Subject = config.Subject ?? string.Empty;

				// ── HTML sanitization ────────────────────────────────────────────────
				// If the rendered content contains block-level HTML, treat it as HTML and
				// sanitise directly. Otherwise treat it as plain text and convert newlines
				// to <br> tags so that line breaks entered in the template editor are
				// preserved in the delivered email.
				var rawContent    = context.RenderedContent ?? string.Empty;
				var looksLikeHtml = System.Text.RegularExpressions.Regex.IsMatch(
					rawContent, @"<(p|div|br|h[1-6]|ul|ol|table|html|body)\b",
					System.Text.RegularExpressions.RegexOptions.IgnoreCase);

				string htmlContent;
				if (looksLikeHtml)
				{
					htmlContent = rawContent;
				}
				else
				{
					// Plain-text: HTML-encode then replace newlines with <br> so that
					// the formatting entered in the template editor is visible in email.
					var encoded = System.Net.WebUtility.HtmlEncode(rawContent);
					htmlContent = "<div style=\"white-space: pre-wrap; font-family: sans-serif;\">"
					              + encoded.Replace("\r\n", "<br>").Replace("\n", "<br>").Replace("\r", "<br>")
					              + "</div>";
				}

				var sanitizer = new HtmlSanitizer();
				sanitizer.AllowedAttributes.Add("style");
				var sanitizedHtml = sanitizer.Sanitize(htmlContent);
				// ── End HTML sanitization ────────────────────────────────────────────

				var bodyBuilder = new BodyBuilder
				{
					HtmlBody = sanitizedHtml,
					// Provide an explicit plain-text body so that MimeKit creates a proper
					// text/plain MIME part with \n line endings, rather than auto-generating
					// one by stripping HTML (which can lose <br> → newline conversions).
					TextBody = rawContent
				};
				// A Records report export rides as a real attachment (RMS plan section 5.6).
				if (context.Attachment?.Data != null)
				{
					var attachmentType = MimeKit.ContentType.TryParse(context.Attachment.ContentType ?? string.Empty, out var parsedType)
						? parsedType
						: new MimeKit.ContentType("application", "octet-stream");
					bodyBuilder.Attachments.Add(context.Attachment.FileName ?? "export.dat", context.Attachment.Data, attachmentType);
				}
				message.Body = bodyBuilder.ToMessageBody();

				using var smtp = new SmtpClient { Timeout = (int)TimeSpan.FromSeconds(30).TotalMilliseconds };
				var secureOption = cred.UseSsl ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
				// The connection is opened by the SSRF guard to an address it checked (no private, loopback or metadata address,
				// and no second DNS lookup that could answer differently); MailKit then runs SMTP and TLS over it.
				var socket = await SsrfGuard.ConnectAsync(cred.Host, port, cancellationToken);
				// The name check in ServerPolicyError misses an address literal, or another name, that reaches the same server.
				if (await IsOwnMailServerAddressAsync((socket.RemoteEndPoint as IPEndPoint)?.Address, ResolveHostAsync, cancellationToken))
				{
					socket.Dispose();
					return WorkflowActionResult.Failed("SMTP send blocked.", OwnMailServerError);
				}
				await smtp.ConnectAsync(socket, cred.Host, port, secureOption, cancellationToken);
				if (!string.IsNullOrWhiteSpace(cred.Username))
					await smtp.AuthenticateAsync(cred.Username, cred.Password, cancellationToken);
				await smtp.SendAsync(message, cancellationToken);
				await smtp.DisconnectAsync(true, cancellationToken);

				return WorkflowActionResult.Succeeded($"Email sent to {string.Join(", ", toAddresses)}");
			}
			catch (Resgrid.Framework.PublicNetworkBlockedException ex)
			{
				return WorkflowActionResult.Failed("SMTP send blocked.", ex.Message);
			}
			catch (Exception ex)
			{
				return WorkflowActionResult.Failed("SMTP send failed.", ex.Message);
			}
		}

		/// <summary>
		/// Which SMTP servers a workflow may use. Never Resgrid's own outbound server (it may accept mail from Resgrid's
		/// addresses without a login). A free-plan department must sign in to its server and may not use port 25: without a
		/// login, port 25 reaches any domain's inbound mail server directly, which would deliver mail from Resgrid's addresses
		/// as if Resgrid were a mail server.
		/// </summary>
		internal static string ServerPolicyError(SmtpCredential cred, int port, bool isFreePlan)
		{
			if (port <= 0 || port > 65535)
				return $"Port {port} is not a valid SMTP port.";

			var host = cred.Host?.Trim().TrimEnd('.');
			if (!string.IsNullOrWhiteSpace(OutboundEmailServerConfig.Host) &&
			    string.Equals(host, OutboundEmailServerConfig.Host.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
				return OwnMailServerError;

			if (isFreePlan)
			{
				if (port == 25)
					return "Free plan workflows cannot use SMTP port 25. Use your mail provider's submission port (587 or 465).";
				if (string.IsNullOrWhiteSpace(cred.Username) || string.IsNullOrEmpty(cred.Password))
					return "Free plan workflows must sign in to their SMTP server. Add the username and password to the credential.";
			}

			return null;
		}

		internal const string OwnMailServerError = "Workflows cannot send through Resgrid's own mail server. Use your organization's SMTP server.";

		/// <summary>
		/// Whether <paramref name="connected"/>, the address the guarded connection actually reached, is one of Resgrid's own outbound
		/// mail server's (OutboundEmailServerConfig.Host, a name or an address literal). Compared by address, so neither an IP literal
		/// nor another DNS name for the same server gets past the name check. A name that cannot be resolved compares as no match:
		/// the name check still applies.
		/// </summary>
		internal static async Task<bool> IsOwnMailServerAddressAsync(IPAddress connected,
			Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken cancellationToken)
		{
			var ownHost = OutboundEmailServerConfig.Host?.Trim().TrimEnd('.');
			if (connected == null || string.IsNullOrWhiteSpace(ownHost))
				return false;
			if (ownHost.StartsWith("[", StringComparison.Ordinal) && ownHost.EndsWith("]", StringComparison.Ordinal))
				ownHost = ownHost.Substring(1, ownHost.Length - 2);

			IPAddress[] own;
			if (IPAddress.TryParse(ownHost, out var literal))
			{
				own = new[] { literal };
			}
			else
			{
				try
				{
					own = await resolve(ownHost, cancellationToken);
				}
				catch (Exception ex) when (ex is SocketException || ex is ArgumentException)
				{
					return false;
				}
			}

			var target = Canonical(connected);
			return own != null && own.Any(a => a != null && Canonical(a).Equals(target));
		}

		private static Task<IPAddress[]> ResolveHostAsync(string host, CancellationToken cancellationToken) =>
			Dns.GetHostAddressesAsync(host, cancellationToken);

		private static IPAddress Canonical(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
	}

	public class SmtpActionConfig
	{
		public string To { get; set; }
		public string Cc { get; set; }
		public string Subject { get; set; }
	}

	public class SmtpCredential
	{
		[JsonProperty("host")]
		public string Host { get; set; }

		[JsonProperty("port")]
		public int Port { get; set; } = 587;

		[JsonProperty("username")]
		public string Username { get; set; }

		[JsonProperty("password")]
		public string Password { get; set; }

		[JsonProperty("useSsl")]
		public bool UseSsl { get; set; } = true;

		[JsonProperty("fromAddress")]
		public string FromAddress { get; set; }
	}
}

