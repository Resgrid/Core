using System;
using System.Linq;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Threading.Tasks;
using EmailModule;
using PostmarkDotNet;
using PostmarkDotNet.Exceptions;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.EmailProvider
{
	public class PostmarkEmailSender : IEmailSender
	{
		/// <summary>
		/// Only the synchronous Send honours SmtpClient.Timeout (SendMailAsync waits forever on a server that stops answering),
		/// so it runs on a pool thread.
		/// </summary>
		private static Task SendBoundedAsync(SmtpClient client, MailMessage mail)
		{
			client.Timeout = (int)DispatchDeliveryConfig.EmailTimeout.TotalMilliseconds;
			return Task.Run(() => client.Send(mail));
		}

		public async Task<bool> SendEmail(MailMessage email)
		{
			try
			{
				var to = new StringBuilder();
				foreach (var t in email.To)
				{
					if (to.Length == 0)
						to.Append(t.Address);
					else
						to.Append("," + t.Address);
				}

				var message = new PostmarkMessage(email.From.Address, to.ToString(), email.Subject, StringHelpers.StripHtmlTagsCharArray(email.Body), email.Body);

				var newClient = new PostmarkClient(Config.OutboundEmailServerConfig.PostmarkApiKey);

				var response = await newClient.SendMessageAsync(message).WaitAsync(DispatchDeliveryConfig.EmailTimeout);
				Resgrid.Model.AdminAssist.DispatchTraceTelemetry.ProviderResult(
					Resgrid.Model.AdminAssist.DispatchTraceProvider.Postmark, Resgrid.Model.AdminAssist.DispatchTraceChannel.Email,
					response.MessageID.ToString(), response.ErrorCode == 0);

				if (response.ErrorCode != 200 && response.ErrorCode != 406 && response.Message != "OK" &&
				    !response.Message.Contains("You tried to send to a recipient that has been marked as inactive"))
				{
					Logging.LogError(string.Format(
						"Error from PostmarkEmailSender->SendEmail: {3} {0} FromEmail:{1} ToEmail:{2}",
						response.Message, email.From.Address, email.To.First().Address, response.ErrorCode));

					return false;
				}

				return true;
			}
			catch (PostmarkValidationException) { }
			catch// (Exception ex)
			{
				//if (!ex.ToString().Contains("You tried to send to a recipient that has been marked as inactive."))
				//	Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> Send(Email email)
		{
			var mail = CreateMailMessageFromEmail(email);

			try
			{
				if (SystemBehaviorConfig.OutboundEmailType == OutboundEmailTypes.Postmark)
				{
					if (mail.From != null && !String.IsNullOrWhiteSpace(mail.From.Address))
					{
						var to = new StringBuilder();
						foreach (var t in email.To)
						{
							if (to.Length == 0)
								to.Append(t);
							else
								to.Append("," + t);
						}

						// A composed plain text body reads properly; tag-stripping the HTML template is
						// the fallback for callers that never built one and leaves the recipient with
						// the chrome and the raw button markup flattened into prose.
						var textBody = !String.IsNullOrWhiteSpace(email.TextBody)
							? email.TextBody
							: StringHelpers.StripHtmlTagsCharArray(email.HtmlBody);

						var message = new PostmarkMessage(email.From, to.ToString(), email.Subject, textBody, email.HtmlBody);
						var newClient = new PostmarkClient(Config.OutboundEmailServerConfig.PostmarkApiKey);

						if (!String.IsNullOrWhiteSpace(email.AttachmentName) && email.AttachmentData.Length > 0)
						{
							message.AddAttachment(email.AttachmentData, email.AttachmentName, email.AttachmentContentType);
						}

						var response = await newClient.SendMessageAsync(message).WaitAsync(DispatchDeliveryConfig.EmailTimeout);
						Resgrid.Model.AdminAssist.DispatchTraceTelemetry.ProviderResult(
							Resgrid.Model.AdminAssist.DispatchTraceProvider.Postmark, Resgrid.Model.AdminAssist.DispatchTraceChannel.Email,
							response.MessageID.ToString(), response.ErrorCode == 0);

						if (response.ErrorCode != 200 && response.ErrorCode != 406 && response.Message != "OK" &&
						    !response.Message.Contains(
							    "You tried to send to a recipient that has been marked as inactive"))
						{
							Logging.LogError(string.Format(
								"Error from PostmarkEmailSender->Send: {3} {0} FromEmail:{1} ToEmail:{2}",
								response.Message, mail.From.Address, mail.To.First().Address, response.ErrorCode));

							return false;
						}

						return true;
					}
					else
					{
						try
						{
							using (var smtpClient = new SmtpClient
							{
								DeliveryMethod = SmtpDeliveryMethod.Network,
								Host = Config.OutboundEmailServerConfig.Host
							})
							{
								if (!String.IsNullOrWhiteSpace(OutboundEmailServerConfig.UserName) && !String.IsNullOrWhiteSpace(OutboundEmailServerConfig.Password))
								{
									smtpClient.Credentials = new System.Net.NetworkCredential(OutboundEmailServerConfig.UserName, OutboundEmailServerConfig.Password);
								}

								await SendBoundedAsync(smtpClient, mail);
								return true;
							}
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
						}
					}
				}
				else
				{
					try
					{
						using (var smtpClient = new SmtpClient
						{
							DeliveryMethod = SmtpDeliveryMethod.Network,
							Host = OutboundEmailServerConfig.Host
						})
						{
							if (!String.IsNullOrWhiteSpace(OutboundEmailServerConfig.UserName) && !String.IsNullOrWhiteSpace(OutboundEmailServerConfig.Password))
							{
								smtpClient.Credentials = new System.Net.NetworkCredential(OutboundEmailServerConfig.UserName, OutboundEmailServerConfig.Password);
							}

							await SendBoundedAsync(smtpClient, mail);
							return true;
						}
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}
			catch (PostmarkValidationException) { }
			catch (Exception)
			{
				try
				{
					using (var smtpClient = new SmtpClient
					{
						DeliveryMethod = SmtpDeliveryMethod.Network,
						Host = Config.OutboundEmailServerConfig.Host
					})
					{
						smtpClient.Credentials = new System.Net.NetworkCredential(Config.OutboundEmailServerConfig.UserName, Config.OutboundEmailServerConfig.Password);
						await SendBoundedAsync(smtpClient, mail);
						return true;
					}
				}
				catch (Exception ex)
				{
					if (!ex.ToString().Contains("You tried to send to a recipient that has been marked as inactive."))
						Logging.LogException(ex);
				}
			}

			return false;
		}

		public MailMessage CreateMailMessageFromEmail(Email email)
		{
			var message = new MailMessage { From = new MailAddress(email.From), Subject = email.Subject };

			if (!string.IsNullOrEmpty(email.Sender))
			{
				message.Sender = new MailAddress(email.Sender);
			}

			email.To.Each(to => message.To.Add(to));
			email.ReplyTo.Each(to => message.ReplyToList.Add(to));
			email.CC.Each(cc => message.CC.Add(cc));
			email.Bcc.Each(bcc => message.Bcc.Add(bcc));
			email.Headers.Each(pair => message.Headers[pair.Key] = pair.Value);

			if (!string.IsNullOrEmpty(email.HtmlBody) && !string.IsNullOrEmpty(email.TextBody))
			{
				// Order carries meaning in multipart/alternative: clients render the last part they
				// understand, so plain text goes first and HTML last. Reversing these two lines
				// shows every HTML-capable client the plain text version instead.
				message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(email.TextBody, new ContentType(ContentTypes.Text)));
				message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(email.HtmlBody, new ContentType(ContentTypes.Html)));
			}
			else if (!string.IsNullOrEmpty(email.HtmlBody))
			{
				message.Body = email.HtmlBody;
				message.IsBodyHtml = true;
			}
			else if (!string.IsNullOrEmpty(email.TextBody))
			{
				message.Body = email.TextBody;
				message.IsBodyHtml = false;
			}

			// The Postmark branch attaches from the Email itself; the SMTP branches send this message, so without this an
			// SMTP-configured install silently dropped every attachment (invoice PDFs, report files, RSVP .ics files).
			if (!string.IsNullOrWhiteSpace(email.AttachmentName) && email.AttachmentData != null && email.AttachmentData.Length > 0)
			{
				message.Attachments.Add(new System.Net.Mail.Attachment(new System.IO.MemoryStream(email.AttachmentData), email.AttachmentName,
					string.IsNullOrWhiteSpace(email.AttachmentContentType) ? "application/octet-stream" : email.AttachmentContentType));
			}

			return message;
		}
	}
}
