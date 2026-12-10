using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Resgrid.Providers.EmailProvider
{
	public class PostmarkTemplateProvider : IEmailProvider
	{
		private readonly IEmailSender _emailSender;

		private static string FROM_EMAIL = OutboundEmailServerConfig.FromMail;
		private static string DONOTREPLY_EMAIL = OutboundEmailServerConfig.FromMail;
		private static string LOGIN_URL => GetAppUrl("Account/LogOn");
		private static string LIVECHAT_URL = $"https://resgrid.com/contact";
		private static string HELP_URL = "https://resgrid.zohodesk.com/portal/en/home";
		private static string UPDATEBILLINGINFO_URL => GetAppUrl("User/Subscription/UpdateBillingInfo");

		public PostmarkTemplateProvider(IEmailSender emailSender)
		{
			_emailSender = emailSender;
		}

		public void Configure(object sender, string fromAddress)
		{
		}

		public void SendAffiliateRegister(string email, string affiliateCode)
		{
			throw new NotImplementedException();
		}

		public void SendAffiliateRejection(string email, string rejectionReason)
		{
			throw new NotImplementedException();
		}

		public void SendAffiliateWelcomeMail(string name, string email)
		{
			throw new NotImplementedException();
		}


		public async Task<bool> SendDeleteDepartmentEmail(string requesterName, string departmentName, DateTime localCompletedOn, string sendingToPersonName, string email)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "requester_name", requesterName },
				{ "department_name", departmentName },
				{ "local_deletion_date", localCompletedOn.ToString("F") },
				{ "name", sendingToPersonName },
				{ "login_url", GetAppUrl("Account/LogOn") },
				{ "support_url", GetAppUrl("Home/Contact") },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("DeleteDepartment.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid Department Deletion Request";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}


		public async Task<bool> SendCallMail(string email, string subject, string title, string priority, string natureOfCall, string mapPage, string address,
			string dispatchedOn, int callId, string userId, string coordinates, string shortenedAudioUrl, DepartmentEmailBranding branding)
		{
			string callQuery = String.Empty;

			try
			{
				callQuery = Convert.ToBase64String(
					Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(callId.ToString(), Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));
			}
			catch
			{
			}

			var templateModel = new Dictionary<string, object>
			{
				{ "subject", title },
				{ "date", dispatchedOn },
				{ "nature", HtmlToTextHelper.ConvertHtml(natureOfCall) },
				{ "priority", priority },
				{ "address", address },
				{ "map_page", mapPage },
				{ "action_url", GetAppUrl($"User/Dispatch/CallExportEx?query={Uri.EscapeDataString(callQuery)}") },
				{ "coordinates", coordinates },
				{
					"call_audio", String.IsNullOrWhiteSpace(shortenedAudioUrl)
						? Array.Empty<Dictionary<string, object>>()
						: new[]
						{
							new Dictionary<string, object>
							{
								{ "url", System.Net.WebUtility.HtmlEncode(shortenedAudioUrl) }
							}
						}
				}
			};

			AddDepartmentBranding(templateModel, branding);


			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Call.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "New Call: " + subject;
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendTroubleAlertMail(string email, string unitName, string gpsLocation, string personnel, string callAddress, string unitAddress,
			string dispatchedOn, string callName)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "unit_name", unitName },
					{ "date", dispatchedOn },
					{ "active_call", callName },
					{ "call_address", callAddress },
					{ "address", unitAddress },
					{ "gps_location", gpsLocation },
					{ "personnel_names", personnel }
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("TroubleAlert.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid Trouble Alert";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendCancellationReciept(string name, string email, string endDate, string departmentName)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "greeting", String.IsNullOrWhiteSpace(name) ? "Hello," : $"Hi {System.Net.WebUtility.HtmlEncode(name)}," },
				{ "department_name", System.Net.WebUtility.HtmlEncode(departmentName) },
				{ "end_date", System.Net.WebUtility.HtmlEncode(endDate) },
				{ "action_url", GetAppUrl("User/Subscription") },
				{ "subscriptions_url", GetAppUrl("User/Subscription") },
				{ "help_url", HELP_URL },
				{ "plans_url", $"https://resgrid.com/pricing" },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Cancelled.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid Subscription Canceled";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendChargeFailed(string name, string email, string endDate, string departmentName, string planName)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "greeting", String.IsNullOrWhiteSpace(name) ? "Hello," : $"Hi {System.Net.WebUtility.HtmlEncode(name)}," },
				{ "department_name", System.Net.WebUtility.HtmlEncode(departmentName) },
				{ "end_date", System.Net.WebUtility.HtmlEncode(endDate) },
				{ "plan_name", System.Net.WebUtility.HtmlEncode(planName) },
				{ "action_url", UPDATEBILLINGINFO_URL },
				{ "subscriptions_url", GetAppUrl("User/Subscription") },
				{ "help_url", HELP_URL },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("ChargeFailed.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid Subscription Payment Failed";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendInviteMail(string code, string departmentName, string email, string senderName, string senderEmail)
		{
			if (String.IsNullOrWhiteSpace(code))
				return false;

			var templateModel = new Dictionary<string, object>
			{
				{ "invite_sender_name", senderName },
				{ "department_name", departmentName },
				{ "action_url", GetAppUrl($"Account/CompleteInvite?inviteCode={Uri.EscapeDataString(code)}") },
				{ "support_email", FROM_EMAIL },
				{ "live_chat_url", LIVECHAT_URL },
				{ "help_url", HELP_URL },
				{ "sender_email", senderEmail },
				{ "invite_sender_organization_name", departmentName },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Invitation.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = $"You're invited to Join {departmentName} in Resgrid";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendMessageMail(string email, string subject, string messageSubject, string messageBody, string senderEmail, string senderName, string sentOn,
			int messageId, DepartmentEmailBranding branding)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "sender_name", senderName },
				{ "title", messageSubject },
				{ "body", HtmlToTextHelper.ConvertHtml(messageBody) },
				{ "action_url", GetAppUrl($"User/Messages/ViewMessage?messageId={messageId}") },
				{ "timestamp", sentOn },
			};

			AddDepartmentBranding(templateModel, branding);

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Message.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = subject;
				newEmail.To.Add(email);
				if (!String.IsNullOrWhiteSpace(senderEmail))
					newEmail.ReplyTo.Add(senderEmail);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendPasswordRecoveryMail(string name, string email,
			string departmentName, string resetUrl, string ipAddress, string userAgent, string requestedOn,
			bool isSsoManaged, string userName, string linkLifetime, string linkExpiresOn)
		{
			if (!isSsoManaged && String.IsNullOrWhiteSpace(resetUrl))
				return false;

			// Every link email says how long it has: a recipient who finds it later must know whether it still works.
			var lifetimeSentence = String.IsNullOrWhiteSpace(linkLifetime)
				? "This link can only be used once and stops working after a short time."
				: $"This link can only be used once and expires in {linkLifetime}.";

			var templateModel = new Dictionary<string, object>
			{
				{ "name", name },
				{ "department_name", departmentName },
				{ "support_url", LIVECHAT_URL },
				{ "ip_address", ipAddress },
				{ "user_agent", userAgent },
				{ "requested_on", requestedOn },
				// Mustachio resolves fields in an each block against the current item, so the
				// URL must live in that item instead of beside a boolean section flag.
				{
					"reset_link", isSsoManaged
						? Array.Empty<Dictionary<string, object>>()
						: new[]
						{
							new Dictionary<string, object>
							{
								{ "url", resetUrl },
								{ "lifetime_sentence", lifetimeSentence },
								{
									"expires_on", String.IsNullOrWhiteSpace(linkExpiresOn)
										? Array.Empty<Dictionary<string, object>>()
										: new[] { new Dictionary<string, object> { { "value", linkExpiresOn } } }
								},
								{
									"user_name", String.IsNullOrWhiteSpace(userName)
										? Array.Empty<Dictionary<string, object>>()
										: new[] { new Dictionary<string, object> { { "value", userName } } }
								}
							}
						}
				},
				{ "is_sso_managed", isSsoManaged },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("PasswordRecovery.html"));
				var content = template(templateModel);
				var textContent = new StringBuilder();
				textContent.AppendLine("Password reset requested");
				textContent.AppendLine();
				textContent.AppendLine($"Hi {name},");
				textContent.AppendLine();
				textContent.AppendLine(
					$"You or an administrator requested a password reset for your Resgrid account in {departmentName}.");
				textContent.AppendLine();

				if (isSsoManaged)
				{
					textContent.AppendLine(
						"This account is linked via SSO and cannot change its password via the Resgrid system. Contact your administrator.");
				}
				else
				{
					textContent.AppendLine("Choose a new password using this link:");
					textContent.AppendLine(resetUrl);
					textContent.AppendLine();
					textContent.AppendLine(lifetimeSentence);
					if (!String.IsNullOrWhiteSpace(linkExpiresOn))
						textContent.AppendLine($"It stops working at {linkExpiresOn} (UTC).");
					textContent.AppendLine("If it has expired, request a new one from the sign-in page.");
					if (!String.IsNullOrWhiteSpace(userName))
					{
						textContent.AppendLine();
						textContent.AppendLine($"Your username is {userName}. You sign in with it and your new password.");
					}
					textContent.AppendLine();
					textContent.AppendLine(
						"Changing your password will immediately sign you out of every Resgrid web, mobile, dispatch, and big-board session and revoke all existing access and refresh tokens.");
				}

				textContent.AppendLine();
				textContent.AppendLine("Request details");
				textContent.AppendLine($"Time (UTC): {requestedOn}");
				textContent.AppendLine($"IP address: {ipAddress}");
				textContent.AppendLine($"Browser/device: {userAgent}");
				textContent.AppendLine();
				textContent.AppendLine(
					$"If you did not expect this request, no password has been changed. Contact your administrator or Resgrid support at {LIVECHAT_URL} if you are concerned.");

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.TextBody = textContent.ToString();
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid password reset request";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendPasswordChangedByAdministratorMail(string name, string userName,
			string email, string departmentName)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "name", System.Net.WebUtility.HtmlEncode(name) },
				{ "department_name", System.Net.WebUtility.HtmlEncode(departmentName) },
				{ "username", System.Net.WebUtility.HtmlEncode(userName) },
				{ "login_url", LOGIN_URL },
				{ "support_url", LIVECHAT_URL }
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("PasswordChangedByAdministrator.html"));
				var content = template(templateModel);
				var textContent = new StringBuilder();
				textContent.AppendLine("Your Resgrid password was changed");
				textContent.AppendLine();
				textContent.AppendLine($"Hi {name},");
				textContent.AppendLine();
				textContent.AppendLine(
					$"An administrator in {departmentName} changed the password for your Resgrid account {userName}.");
				textContent.AppendLine(
					"All existing Resgrid sessions were signed out. Use the new password supplied by your administrator.");
				textContent.AppendLine();
				textContent.AppendLine($"Log in: {LOGIN_URL}");
				textContent.AppendLine();
				textContent.AppendLine(
					$"If you did not expect this change, contact your department administrator or Resgrid support at {LIVECHAT_URL}.");
				var newEmail = new Email
				{
					HtmlBody = content,
					TextBody = textContent.ToString(),
					Sender = FROM_EMAIL,
					From = FROM_EMAIL,
					Subject = "Your Resgrid password was changed"
				};
				newEmail.To.Add(email);
				return await _emailSender.Send(newEmail);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> SendPaymentReciept(string departmentName, string name, string processDate, string amount, string email, string processor, string transactionId,
			string planName, string effectiveDates, string nextBillingDate, int paymentId)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "purchase_date", processDate },
				{ "name", name },
				{ "department_name", departmentName },
				{ "next_billing_date", nextBillingDate },
				{ "processor", processor },
				{ "billing_url", UPDATEBILLINGINFO_URL },
				{ "uservoice_url", LIVECHAT_URL },
				{ "receipt_id", transactionId },
				{ "date", effectiveDates },
				{
					"receipt_details", new[]
					{
						new Dictionary<string, object>
						{
							{ "description", planName },
							{ "amount", amount }
						}
					}
				},
				{ "total", amount },
				{ "support_url", HELP_URL },
				{ "action_url", GetAppUrl($"User/Subscription/ViewInvoice?paymentId={paymentId}") },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Receipt.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = FROM_EMAIL;
				newEmail.From = FROM_EMAIL;
				newEmail.Subject = "Resgrid Receipt";
				newEmail.To.Add(email);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendRefundReciept(string name, string email, string departmentName, string processDate, string amount, string processor, string transactionId,
			string originalPaymentId)
		{
			throw new NotImplementedException();
		}

		public async Task<bool> SendSignupMail(string name, string departmentName, string email)
		{
			throw new NotImplementedException();
		}

		public async Task<bool> SendUpgradePaymentReciept(string departmentName, string processDate, string amount, string email, string processor, string transactionId,
			string planName, string newPlanName, string effectiveDates, string nextBillingDate)
		{
			throw new NotImplementedException();
		}

		public async Task<bool> SendWelcomeMail(string name, string departmentName, string userName, string email, int departmentId)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "name", name },
				{ "login_url", GetAppUrl("Account/LogOn") },
				{ "department_id", departmentId },
				{ "department_name", departmentName },
				{ "username", userName },
				{ "support_email", FROM_EMAIL },
				{ "live_chat_url", LIVECHAT_URL },
				{ "help_url", HELP_URL },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("Welcome.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = $"Welcome, {name} to Resgrid!";

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> TEAM_SendNofifySubCancelled(string name, string email, string departmentName, string departmentId, string reason, string processedOn,
			string planName, string refundIssued)
		{
			throw new NotImplementedException();
		}

		public async Task<bool> TEAM_SendNotifyRefundIssued(string departmentId, string departmentName, string processDate, string amount, string processor, string transactionId,
			string originalPaymentId)
		{
			throw new NotImplementedException();
		}

		public async Task<bool> SendNewDepartmentLinkMail(string name, string departmentName, string data, string email, int departmentId)
		{
			var templateModel = new Dictionary<string, object>
			{
				{ "name", name },
					{ "login_url", GetAppUrl("Account/LogOn") },
					{ "department_name", departmentName },
					{ "data", data },
					{ "support_email", FROM_EMAIL },
					{ "live_chat_url", LIVECHAT_URL },
					{ "help_url", HELP_URL },
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("DepartmentLinkCreated.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = $"Resgrid Department Link Created";

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendReportDeliveryMail(string email, string subject, string messageBody, string sentOn,
			string reportName, string attachmentFilename, byte[] attachmentData, string reportUrl, DepartmentEmailBranding branding)
		{
			if (attachmentData == null)
				return false;

			var templateModel = new Dictionary<string, object>
			{
				{ "title", subject },
				{ "report_name", reportName },
				{ "body", HtmlToTextHelper.ConvertHtml(messageBody) },
				{ "attachment_name", attachmentFilename },
				{ "attachment_size", StringHelpers.GetSizeInMemory(attachmentData.LongLength) },
				{ "attachment_type", "PDF" },
				{
					"report_links", String.IsNullOrWhiteSpace(reportUrl)
						? Array.Empty<Dictionary<string, object>>()
						: new[]
						{
							new Dictionary<string, object>
							{
								{ "url", reportUrl }
							}
						}
				},

				{ "action_url", GetAppUrl("User/Profile/Reporting") },
				{ "timestamp", sentOn }
			};

			AddDepartmentBranding(templateModel, branding);

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("ReportDelivery.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.AttachmentName = attachmentFilename;
				newEmail.AttachmentData = attachmentData;
				newEmail.AttachmentContentType = "application/pdf";
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = subject;

				return await _emailSender.Send(newEmail);
			}
			catch (Exception ex)
			{
				// A send that cannot be composed or delivered is a failed send; the cause must still be on record.
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendInvoiceMail(string email, string subject, string messageBody, string sentOn,
			string invoiceLabel, string attachmentFilename, byte[] attachmentData, string invoiceUrl, string payUrl, DepartmentEmailBranding branding,
			string attachmentContentType = "application/pdf")
		{
			if (attachmentData == null || String.IsNullOrWhiteSpace(email))
				return false;
			if (String.IsNullOrWhiteSpace(attachmentContentType)) attachmentContentType = "application/pdf";
			var attachmentTypeLabel = attachmentContentType.Equals("application/zip", StringComparison.OrdinalIgnoreCase) ? "ZIP" : attachmentContentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ? "PDF" : "file";

			var templateModel = new Dictionary<string, object>
			{
				{ "title", subject },
				{ "invoice_label", invoiceLabel },
				{ "body", HtmlToTextHelper.ConvertHtml(messageBody) },
				{ "attachment_name", attachmentFilename },
				{ "attachment_size", StringHelpers.GetSizeInMemory(attachmentData.LongLength) },
				{ "attachment_type", attachmentTypeLabel },
				{ "invoice_links", String.IsNullOrWhiteSpace(invoiceUrl) ? Array.Empty<Dictionary<string, object>>() : new[] { new Dictionary<string, object> { { "url", invoiceUrl } } } },
				{ "pay_links", String.IsNullOrWhiteSpace(payUrl) ? Array.Empty<Dictionary<string, object>>() : new[] { new Dictionary<string, object> { { "url", payUrl } } } },
				{ "timestamp", sentOn }
			};

			AddDepartmentBranding(templateModel, branding);

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("InvoiceDelivery.html"));
				var content = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = content;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.AttachmentName = attachmentFilename;
				newEmail.AttachmentData = attachmentData;
				newEmail.AttachmentContentType = attachmentContentType;
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = subject;

				return await _emailSender.Send(newEmail);
			}
			catch (Exception)
			{
			}

			return false;
		}

		public async Task<bool> SendCommunicationTestMail(string email, CommunicationTestEmailContent content)
		{
			// The model is built before the try below, so without this a null content would throw past
			// the catch that turns every other failure here into a recorded false. A send that cannot be
			// composed is a failed send, same as one the provider rejects.
			if (content == null || String.IsNullOrWhiteSpace(content.ConfirmUrl))
				return false;

			// Every string arrives already rendered in the recipient's language -- the template only
			// supplies the Resgrid chrome around them.
			var templateModel = new Dictionary<string, object>
			{
				{ "preheader", content.Preheader },
				{ "greeting", content.Greeting },
				{ "intro", content.Intro },
				{ "disclaimer", content.Disclaimer },
				{ "department_label", content.DepartmentLabel },
				{ "department_name", content.DepartmentName },
				{ "test_label", content.TestLabel },
				{ "test_name", content.TestName },
				{ "action", content.Action },
				{ "button_text", content.ButtonText },
				{ "confirm_url", content.ConfirmUrl },
				{ "trouble_text", content.TroubleText },
				{ "signoff", content.Signoff },
				{ "team_name", content.TeamName }
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("CommunicationTest.html"));
				var body = template(templateModel);

				Email newEmail = new Email();
				newEmail.HtmlBody = body;
				newEmail.TextBody = content.TextBody;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = content.Subject;

				return await _emailSender.Send(newEmail);
			}
			catch (Exception ex)
			{
				// A test that cannot reach someone is the answer the run is looking for, so this is
				// recorded as a failed send rather than thrown -- but it is still logged, because a
				// template or provider fault would otherwise read as "the member is unreachable".
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendCalendarRsvpMail(string email, CalendarRsvpEmailContent content)
		{
			if (String.IsNullOrWhiteSpace(email) || content == null || String.IsNullOrWhiteSpace(content.YesUrl)
				|| String.IsNullOrWhiteSpace(content.NoUrl) || String.IsNullOrWhiteSpace(content.MaybeUrl))
				return false;

			var templateModel = new Dictionary<string, object>
			{
				{ "preheader", content.Preheader },
				{ "heading", content.Heading },
				{ "intro", content.Intro },
				{ "department_name", content.DepartmentName },
				{ "question", content.Question },
				{ "yes_url", content.YesUrl },
				{ "no_url", content.NoUrl },
				{ "maybe_url", content.MaybeUrl },
				{ "trouble_text", content.TroubleText }
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("CalendarRsvp.html"));

				Email newEmail = new Email();
				newEmail.HtmlBody = template(templateModel);
				newEmail.TextBody = content.TextBody;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = CalendarRsvpSubject(content.Subject);

				return await _emailSender.Send(newEmail);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		private static string CalendarRsvpSubject(string subject) =>
			subject?.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

		public async Task<bool> SendCalendarRsvpConfirmationMail(string email, CalendarRsvpConfirmationEmailContent content)
		{
			if (String.IsNullOrWhiteSpace(email) || content == null)
				return false;

			var templateModel = new Dictionary<string, object>
			{
				{ "preheader", content.Preheader },
				{ "heading", content.Heading },
				{ "intro", content.Intro },
				{ "department_name", content.DepartmentName },
				{ "when", content.When },
				{ "view_url", content.ViewUrl },
				{ "change_text", content.ChangeText }
			};

			try
			{
				var template = Mustachio.Parser.Parse(GetTempate("CalendarRsvpConfirmation.html"));

				Email newEmail = new Email();
				newEmail.HtmlBody = template(templateModel);
				newEmail.TextBody = content.TextBody;
				newEmail.Sender = DONOTREPLY_EMAIL;
				newEmail.To.Add(email);
				newEmail.From = DONOTREPLY_EMAIL;
				newEmail.Subject = CalendarRsvpSubject(content.Subject);

				if (!String.IsNullOrWhiteSpace(content.ICal))
				{
					newEmail.AttachmentName = String.IsNullOrWhiteSpace(content.ICalFileName) ? "event.ics" : content.ICalFileName;
					newEmail.AttachmentData = System.Text.Encoding.UTF8.GetBytes(content.ICal);
					newEmail.AttachmentContentType = "text/calendar";
				}

				return await _emailSender.Send(newEmail);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		/// <summary>
		/// Department masthead variables (RMS plan section 4.10.1). The two sections are mutually exclusive, so a
		/// department without the opt-in (or without a logo) renders today's Resgrid chrome byte-for-byte and the
		/// department block only appears when both conditions hold. Mustache resolves names inside a section
		/// against the section value, so the department variables ride inside the department_branding object.
		/// The footer's Resgrid, LLC identity is never part of the swap.
		/// </summary>
		private static void AddDepartmentBranding(Dictionary<string, object> templateModel, DepartmentEmailBranding branding)
		{
			var enabled = branding != null && branding.Enabled && !String.IsNullOrWhiteSpace(branding.LogoUrl);

			templateModel["resgrid_branding"] = !enabled;
			templateModel["department_branding"] = enabled
				? new Dictionary<string, object>
				{
					{ "department_logo_url", branding.LogoUrl },
					{ "department_display_name", branding.DisplayName ?? String.Empty },
					{ "department_website", branding.Website ?? SystemBehaviorConfig.ResgridBaseUrl }
				}
				: (object)false;
		}

		private string GetTempate(string templateName)
		{
			var assembly = typeof(PostmarkTemplateProvider).Assembly;
			using (var resource = assembly.GetManifestResourceStream(assembly.GetName().Name + ".Template." + templateName))
			{
				using (var reader = new StreamReader(resource))
				{
					return reader.ReadToEnd();
				}
			}
		}

		private static string GetAppUrl(string relativePath)
		{
			return $"{SystemBehaviorConfig.ResgridBaseUrl?.TrimEnd('/')}/{relativePath.TrimStart('/')}";
		}
	}
}
