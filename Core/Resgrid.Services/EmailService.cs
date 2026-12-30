using System;
using System.IO;
using System.Net.Mail;
using Resgrid.Framework;
using CommunicationTestMessages = Resgrid.Localization.Areas.User.CommunicationTest.CommunicationTestMessageCatalog;
using SystemMessagesResources = Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.EmailProvider;
using Stripe;
using MailMessage = System.Net.Mail.MailMessage;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using System.Text;
using MimeKit;
using Resgrid.Model.Events;
using System.Linq;
using System.Threading.Tasks;

namespace Resgrid.Services
{
	public class EmailService : IEmailService
	{
		#region Private Members and Constructors
		private readonly IUserProfileService _userProfileService;
		private readonly IUsersService _usersService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IEmailProvider _emailProvider;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICallEmailProvider _callEmailProvider;
		private readonly IEmailSender _emailSender;
		private readonly IAmazonEmailSender _amazonEmailSender;
		private readonly IDepartmentProfileMediaService _departmentProfileMediaService;

		private SmtpClient _smtpClient;

		public EmailService(IUserProfileService userProfileService, IUsersService usersService, IGeoLocationProvider geoLocationProvider, IEmailProvider emailProvider,
			IDepartmentsService departmentsService, ICallEmailProvider callEmailProvider, IEmailSender emailSender, IAmazonEmailSender amazonEmailSender,
			IDepartmentProfileMediaService departmentProfileMediaService)
		{
			_userProfileService = userProfileService;
			_usersService = usersService;
			_geoLocationProvider = geoLocationProvider;
			_emailProvider = emailProvider;
			_departmentsService = departmentsService;
			_callEmailProvider = callEmailProvider;
			_emailSender = emailSender;
			_amazonEmailSender = amazonEmailSender;
			_departmentProfileMediaService = departmentProfileMediaService;

			_smtpClient = new SmtpClient
			{
				DeliveryMethod = SmtpDeliveryMethod.Network,
				Host = Config.OutboundEmailServerConfig.Host
			};
			_smtpClient.Credentials = new System.Net.NetworkCredential(Config.OutboundEmailServerConfig.UserName, Config.OutboundEmailServerConfig.Password);

			IEmailSender sender = new EmailSender
			{
				CreateClientFactory = () => new SmtpClientWrapper(_smtpClient)
			};

			_emailProvider.Configure(emailSender, "DO-NOT-REPLY@resgrid.com");
		}
		#endregion Private Members and Constructors

		/// <summary>
		/// Department masthead for a department-scoped operational email (RMS plan section 4.10.1). A lookup
		/// failure means Resgrid chrome, never a lost email: a degraded dispatch email is bad, an undelivered
		/// one is dangerous.
		/// </summary>
		private async Task<DepartmentEmailBranding> GetEmailBrandingAsync(int departmentId)
		{
			try
			{
				return await _departmentProfileMediaService.GetEmailBrandingAsync(departmentId) ?? DepartmentEmailBranding.Disabled(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return DepartmentEmailBranding.Disabled(departmentId);
			}
		}

		/// <summary>
		/// The plain-text notification email has no masthead to swap, so the department identity rides on the
		/// From display name instead ("Springfield Fire via Resgrid"). The address, and with it the sender
		/// accountability, stays Resgrid's.
		/// </summary>
		public static string NotificationFromDisplayName(DepartmentEmailBranding branding)
		{
			if (branding != null && branding.Enabled && !String.IsNullOrWhiteSpace(branding.DisplayName))
				return $"{branding.DisplayName.Trim()} via Resgrid";

			return "Resgrid";
		}

		public async Task<bool> SendWelcomeEmail(string departmentName, string name, string emailAddress, string userName, int departmentId)
		{
			try
			{
				await _emailProvider.SendWelcomeMail(name, departmentName, userName, emailAddress, departmentId);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendPasswordRecoveryEmail(string emailAddress, string name,
			string departmentName, string resetUrl, string ipAddress, string userAgent, DateTime requestedOn,
			bool isSsoManaged, string userName, DateTime? linkExpiresOn, TimeSpan? linkLifetime)
		{
			try
			{
				return await _emailProvider.SendPasswordRecoveryMail(name, emailAddress, departmentName,
					resetUrl, ipAddress, userAgent, requestedOn.ToString("u"), isSsoManaged, userName,
					linkLifetime.HasValue ? DescribeLinkLifetime(linkLifetime.Value) : null,
					linkExpiresOn?.ToString("u"));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		/// <summary>"2 hours", "24 hours", "45 minutes": how a reset email words its link's lifetime.</summary>
		public static string DescribeLinkLifetime(TimeSpan lifetime)
		{
			var minutes = Math.Max(1, (int)Math.Round(lifetime.TotalMinutes));
			if (minutes >= 60 && minutes % 60 == 0)
				return minutes == 60 ? "1 hour" : $"{minutes / 60} hours";

			return minutes == 1 ? "1 minute" : $"{minutes} minutes";
		}

		public async Task<bool> SendPasswordChangedByAdministratorEmail(string emailAddress, string name,
			string userName, string departmentName)
		{
			try
			{
				return await _emailProvider.SendPasswordChangedByAdministratorMail(name, userName, emailAddress, departmentName);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> Notify(EmailNotification email)
		{
			using (var mail = new MailMessage())
			{
				mail.To.Add("team@resgrid.com");
				mail.Subject = email.Subject;
				mail.From = new MailAddress("do-not-reply@resgrid.com");

				// Anonymous visitors write all three.
				mail.Body = string.Format("Name: {0}<br/> Email: {1}<br/> {2}", System.Net.WebUtility.HtmlEncode(email.Name),
					System.Net.WebUtility.HtmlEncode(email.From), System.Net.WebUtility.HtmlEncode(email.Body));
				mail.IsBodyHtml = true;

				await _emailSender.SendEmail(mail);
				return true;
			}
		}

		public async Task<bool> SystemTest(string emailAddress, EmailNotification email)
		{
			using (var mail = new MailMessage())
			{
				mail.To.Add(emailAddress);
				mail.Subject = email.Subject;

				if (!String.IsNullOrWhiteSpace(email.From))
					mail.From = new MailAddress(email.From);
				else
					mail.From = new MailAddress("do-not-reply@resgrid.com");

				mail.Body = string.Format("--SYSTEM TEST-- <br/>Email Id: {0} <br/>From: {1}, ", email.Body, email.Name);
				mail.IsBodyHtml = true;

				await _smtpClient.SendMailAsync(mail);
				return true;
			}
		}

		public async Task<bool> SendSignupEmail(string departmentName, string name, string emailAddress)
		{
			await _emailProvider.SendSignupMail(name, departmentName, emailAddress);
			return true;
		}

		public async Task<bool> SendMessageAsync(Message message, string senderName, int departmentId, UserProfile profile = null, IdentityUser user = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null && !String.IsNullOrWhiteSpace(message.ReceivingUserId))
				profile = await _userProfileService.GetProfileByUserIdAsync(message.ReceivingUserId);

			if (user == null && profile != null && profile.User != null)
				user = profile.User;

			if (user == null && !String.IsNullOrWhiteSpace(message.ReceivingUserId))
				user = _usersService.GetUserById(message.ReceivingUserId, false);

			var subject = string.Format("Resgrid Message from {0}", senderName);

			var senderEmail = String.Empty;

			if (message.SendingUser != null)
				senderEmail = message.SendingUser.Email;
			else
				senderEmail = "do-not-reply@resgrid.com";

			if (profile != null && profile.SendMessageEmail && IsMemberEmailVerified(profile))
			{
				var branding = await GetEmailBrandingAsync(departmentId);
				await _emailProvider.SendMessageMail(user.Email, subject, message.Subject, message.Body, senderEmail, senderName, message.SentOn.ToString("G") + " UTC", message.MessageId, branding);
			}

			return true;
		}

		public async Task<bool> SendCallAsync(Call call, CallDispatch dispatch, UserProfile profile = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			if (!IsMemberEmailVerified(profile))
				return false;

			string emailAddress = String.Empty;

			if (dispatch.User != null && dispatch.User != null)
				emailAddress = dispatch.User.Email;
			else
			{
				//Logging.LogError(string.Format("Send Call Email (Missing User Membership): {0} User: {1}", call.CallId, dispatch.UserId));
				var user = _usersService.GetUserById(dispatch.UserId, false);

				if (user != null && user != null)
					emailAddress = user.Email;
			}

			string subject = string.Empty;
			string priority = string.Empty;
			string address = "No Address Supplied";

			// The department's own priority by name: casting its id to the built-in enum printed the raw id.
			if (call.IsCritical)
			{
				subject = string.Format("Resgrid CRITICAL Call: {0} {1}", call.GetPriorityTag(), call.Name);
				priority = string.Format("{0} CRITICAL", call.GetPriorityDisplayText());
			}
			else
			{
				subject = string.Format("Resgrid Call: {0} {1}", call.GetPriorityTag(), call.Name);
				priority = call.GetPriorityDisplayText();
			}

			string coordinates = "No Coordinates Supplied";
			if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
				coordinates = call.GeoLocationData;

			if (!string.IsNullOrEmpty(call.Address))
				address = call.Address;
			else if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
			{
				string[] points = call.GeoLocationData.Split(char.Parse(","));

				if (points != null && points.Length == 2)
				{
					try
					{
						address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
					}
					catch (Exception)
					{
					}
				}
			}

			string dispatchedOn = String.Empty;

			if (call.Department != null)
				dispatchedOn = call.LoggedOn.TimeConverterToString(call.Department);
			else
				dispatchedOn = call.LoggedOn.ToString("G") + " UTC";

			// A local: the broadcast hands every recipient the same call, so writing to it repeats the codes once per member.
			string nature = call.NatureOfCall;

			if (call.Protocols != null && call.Protocols.Any())
			{
				string protocols = String.Empty;
				foreach (var protocol in call.Protocols.Where(x => !x.IsRemoved))
				{
					if (String.IsNullOrWhiteSpace(protocols))
						protocols = protocol.Data;
					else
						protocols = protocols + "," + protocol.Data;
				}

				if (!String.IsNullOrWhiteSpace(protocols))
					nature = nature + " (" + protocols + ")";
			}

			if (profile != null && profile.SendEmail && !String.IsNullOrWhiteSpace(emailAddress))
			{
				var branding = await GetEmailBrandingAsync(call.DepartmentId);
				await _emailProvider.SendCallMail(emailAddress, subject, call.Name, priority, nature, call.MapPage,
																	address, dispatchedOn, call.CallId, dispatch.UserId, coordinates, call.ShortenedAudioUrl, branding);
			}

			return true;
		}

		public async Task<bool> SendCancelCallAsync(Call call, CallDispatch dispatch, UserProfile profile = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			if (!IsMemberEmailVerified(profile))
				return false;

			string emailAddress = String.Empty;

			if (dispatch.User != null && dispatch.User != null)
				emailAddress = dispatch.User.Email;
			else
			{
				var user = _usersService.GetUserById(dispatch.UserId, false);

				if (user != null && user != null)
					emailAddress = user.Email;
			}

			string subject = string.Format("Resgrid CANCELLED Dispatch: {0} {1}", call.GetPriorityTag(), call.Name);
			string priority = call.GetPriorityDisplayText();
			string address = "No Address Supplied";

			string coordinates = "No Coordinates Supplied";
			if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
				coordinates = call.GeoLocationData;

			if (!string.IsNullOrEmpty(call.Address))
				address = call.Address;
			else if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
			{
				string[] points = call.GeoLocationData.Split(char.Parse(","));

				if (points != null && points.Length == 2)
				{
					try
					{
						address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
					}
					catch (Exception)
					{
					}
				}
			}

			string dispatchedOn = String.Empty;

			if (call.Department != null)
				dispatchedOn = call.LoggedOn.TimeConverterToString(call.Department);
			else
				dispatchedOn = call.LoggedOn.ToString("G") + " UTC";

			string natureOfCall = "DISPATCH CANCELLED - " + call.NatureOfCall;

			if (call.Protocols != null && call.Protocols.Any())
			{
				string protocols = String.Empty;
				foreach (var protocol in call.Protocols.Where(x => !x.IsRemoved))
				{
					if (String.IsNullOrWhiteSpace(protocols))
						protocols = protocol.Data;
					else
						protocols = protocols + "," + protocol.Data;
				}

				if (!String.IsNullOrWhiteSpace(protocols))
					natureOfCall = natureOfCall + " (" + protocols + ")";
			}

			if (profile != null && profile.SendEmail && !String.IsNullOrWhiteSpace(emailAddress))
			{
				var branding = await GetEmailBrandingAsync(call.DepartmentId);
				await _emailProvider.SendCallMail(emailAddress, subject, call.Name, priority, natureOfCall, call.MapPage,
																	address, dispatchedOn, call.CallId, dispatch.UserId, coordinates, call.ShortenedAudioUrl, branding);
			}

			return true;
		}

		public async Task<bool> SendTroubleAlert(TroubleAlertEvent troubleAlertEvent, Unit unit, Call call, string callAddress, string unitAddress, string personnelNames, UserProfile profile)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(unit.DepartmentId))
				return false;

			if (!IsMemberEmailVerified(profile))
				return false;

			string emailAddress = string.Empty;

			if (profile.User != null && profile.User != null)
				emailAddress = profile.User.Email;
			else
			{
				//Logging.LogError(string.Format("Send Call Email (Missing User Membership): {0} User: {1}", call.CallId, dispatch.UserId));
				var user = _usersService.GetUserById(profile.UserId, false);

				if (user != null && user != null)
					emailAddress = user.Email;
			}

			string subject = $"TROUBLE ALERT for {unit.Name} located at {unitAddress}";
			string dispatchedOn = String.Empty;
			Department d = await _departmentsService.GetDepartmentByIdAsync(unit.DepartmentId);

			if (d != null)
				dispatchedOn = troubleAlertEvent.TimeStamp.Value.TimeConverter(d).FormatForDepartment(d);
			else
				dispatchedOn = troubleAlertEvent.TimeStamp.Value.ToString("G") + " UTC";

			string gpsLocation = "No Unit GPS Location";
			string callName = "No Active Call";

			if (call != null)
				callName = call.Name;

			if (!String.IsNullOrWhiteSpace(troubleAlertEvent.Latitude) && !String.IsNullOrWhiteSpace(troubleAlertEvent.Longitude))
				gpsLocation = $"{troubleAlertEvent.Latitude},{troubleAlertEvent.Longitude}";

			if (profile != null && profile.SendEmail && !String.IsNullOrWhiteSpace(emailAddress))
			{
				await _emailProvider.SendTroubleAlertMail(emailAddress, unit.Name, gpsLocation, personnelNames, callAddress,
					unitAddress, dispatchedOn, callName);

				return true;
			}

			return false;
		}

		public async Task<bool> SendInviteAsync(Invite invite, string senderName, string senderEmail)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(invite.DepartmentId))
				return false;

			if (invite == null)
				return false;

			if (invite.Department == null)
				invite.Department = await _departmentsService.GetDepartmentByIdAsync(invite.DepartmentId);

			await _emailProvider.SendInviteMail(invite.Code.ToString(), invite.Department.Name, invite.EmailAddress, senderName, senderEmail);

			return true;
		}

		public async Task<bool> SendInvoiceAsync(EmailNotification email, int departmentId, string invoiceUrl, string payUrl, string invoiceLabel, string attachmentContentType = "application/pdf")
		{
			if (email == null || string.IsNullOrWhiteSpace(email.To) || email.AttachmentData == null)
				return false;
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			var branding = await GetEmailBrandingAsync(departmentId);
			return await _emailProvider.SendInvoiceMail(email.To, email.Subject, email.Body ?? string.Empty, DateTime.UtcNow.ToString("G") + " UTC",
				invoiceLabel, email.AttachmentName, email.AttachmentData, invoiceUrl, payUrl, branding, attachmentContentType);
		}

		public async Task<bool> SendReportDeliveryAsync(EmailNotification email, int departmentId, string reportUrl, string reportName)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			var body = string.Format("Your scheduled Resgrid report is attached. It will be as an email attachment. You can view the live report by clicking the link in the email and logging in.");

			var branding = await GetEmailBrandingAsync(departmentId);
			return await _emailProvider.SendReportDeliveryMail(email.To, email.Subject, body, DateTime.UtcNow.ToString("G") + " UTC", reportName, email.AttachmentName, email.AttachmentData, reportUrl, branding);
		}







































		public async Task<bool> SendDistributionListEmail(MimeMessage message, string emailAddress, string name, string listUsername, string listEmail)
		{
			// VERP https://www.limilabs.com/blog/verp-variable-envelope-return-path-net

			message.From.Clear();
			message.From.Add(new MailboxAddress(Encoding.ASCII, $"({listUsername}) List", listEmail));

			message.To.Clear();
			message.To.Add(new MailboxAddress(name, emailAddress));

			// The provider sends to every address on the message, and the list is mailed one member at a time.
			message.Cc.Clear();
			message.Bcc.Clear();

			// The caller reuses one message for the whole list: replace, so a member never gets the addresses of those before them.
			message.Headers.Replace(HeaderId.ReturnPath, $"{listUsername}+{emailAddress.Replace("@", "=")}@{Config.InboundEmailConfig.ListsDomain}");

			await _amazonEmailSender.SendDistributionListEmail(message);
			return true;
		}

		public async Task<bool> SendPaymentReceiptEmailAsync(Payment payment, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			IdentityUser user;

			if (department.ManagingUser != null)
				user = department.ManagingUser;
			else
				user = _usersService.GetUserById(department.ManagingUserId, false);

			var userProfile = await _userProfileService.GetProfileByUserIdAsync(department.ManagingUserId);

			await _emailProvider.SendPaymentReciept(department.Name, userProfile.FullName.AsFirstNameLastName, payment.PurchaseOn.TimeConverter(department).ToShortDateString(), payment.Amount.ToString("C", Cultures.UnitedStates), user.Email,
					((PaymentMethods)payment.Method).ToString(), payment.TransactionId, payment.Plan.Name, string.Format("{0} to {1}", payment.EffectiveOn.TimeConverter(department).ToShortDateString(),
					payment.EndingOn.TimeConverter(department).ToShortDateString()), payment.EndingOn.TimeConverter(department).ToShortDateString() + " " + payment.EndingOn.TimeConverter(department).ToShortTimeString(), payment.PaymentId);

			return true;
		}

		public async Task<bool> SendCancellationEmailAsync(Payment payment, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			if (department == null && payment != null && payment.Department != null)
				department = payment.Department;

			if (department == null)
				return false;

			var user = _usersService.GetUserById(department.ManagingUserId, false);
			var profile = await _userProfileService.GetProfileByUserIdAsync(user.UserId);

			if (user == null)
				return false;

			string name = "";
			if (profile != null)
				name = profile.FullName.AsFirstNameLastName;

			await _emailProvider.SendCancellationReciept(name, user.Email, payment.EndingOn.TimeConverter(department).ToShortDateString(), department.Name);

			return true;
		}

		public async Task<bool> SendChargeFailedEmailAsync(Payment payment, Department department, Resgrid.Model.Plan plan)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			if (payment != null && department != null)
			{
				var user = _usersService.GetUserById(department.ManagingUserId, false);
				var profile = await _userProfileService.GetProfileByUserIdAsync(user.UserId);
				string planName = "";

				if (plan != null)
					planName = plan.Name;

				if (profile != null)
					await _emailProvider.SendChargeFailed(profile.FullName.AsFirstNameLastName, user.Email, payment.EndingOn.TimeConverter(department).ToShortDateString(), department.Name, planName);
				else
					await _emailProvider.SendChargeFailed("", user.Email, payment.EndingOn.TimeConverter(department).ToShortDateString(), department.Name, planName);
			}

			return true;
		}

		public async Task<bool> SendCancellationWithRefundEmailAsync(Payment payment, Charge charge, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			var user = _usersService.GetUserById(department.ManagingUserId, false);
			var profile = await _userProfileService.GetProfileByUserIdAsync(user.UserId);

			await _emailProvider.SendRefundReciept(profile.FirstName + " " + profile.LastName, user.Email, department.Name, DateTime.UtcNow.TimeConverter(department).ToShortDateString(), (float.Parse(charge.AmountRefunded.ToString()) / 100f).ToString("C", Cultures.UnitedStates),
					((PaymentMethods)payment.Method).ToString(), charge.Id, payment.PaymentId.ToString());

			return true;
		}

		public async Task<bool> SendUserCancellationNotificationToTeamAsync(Department department, Payment payment, string userId, string reason)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			var user = _usersService.GetUserById(department.ManagingUserId, false);
			var profile = await _userProfileService.GetProfileByUserIdAsync(user.UserId);

			bool refundIssued = false;

			if (DateTime.UtcNow <= payment.PurchaseOn.AddDays(30))
				refundIssued = true;

			await _emailProvider.TEAM_SendNofifySubCancelled(profile.FirstName + " " + profile.LastName, user.Email,
					department.Name, department.DepartmentId.ToString(), reason, DateTime.UtcNow.ToShortDateString() + " " + DateTime.UtcNow.ToShortTimeString(),
					payment.Plan.Name, refundIssued.ToString());

			return true;
		}

		public async Task<bool> SendRefundIssuedNotificationToTeam(Payment payment, Charge charge, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			await _emailProvider.TEAM_SendNotifyRefundIssued(department.DepartmentId.ToString(), department.Name, DateTime.UtcNow.ToShortDateString() + " " + DateTime.UtcNow.ToShortTimeString(),
													(float.Parse(charge.AmountRefunded.ToString()) / 100f).ToString("C", Cultures.UnitedStates), ((PaymentMethods)payment.Method).ToString(), charge.Id, payment.PaymentId.ToString());

			return true;
		}

		public async Task<bool> SendUpgradePaymentReceiptEmail(Payment newPayment, Payment oldPayment, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(department.DepartmentId))
				return false;

			var user = _usersService.GetUserById(department.ManagingUserId, false);

			await  _emailProvider.SendUpgradePaymentReciept(department.Name, newPayment.PurchaseOn.TimeConverter(department).ToShortDateString(), newPayment.Amount.ToString("C", Cultures.UnitedStates), user.Email,
					((PaymentMethods)newPayment.Method).ToString(), newPayment.TransactionId, oldPayment.Plan.Name, newPayment.Plan.Name, string.Format("{0} to {1}", newPayment.EffectiveOn.TimeConverter(department).ToShortDateString(),
					newPayment.EndingOn.TimeConverter(department).ToShortDateString()), newPayment.EndingOn.TimeConverter(department).ToShortDateString() + " " + newPayment.EndingOn.TimeConverter(department).ToShortTimeString());

			return true;

		}

		//public string TestEmailSettings(DepartmentCallEmail emailSettings)
		//{
		//	return _callEmailProvider.TestEmailSettings(emailSettings);
		//}

		public async Task<bool> SendReportDeliveryEmail(EmailNotification email)
		{
			using (var mail = new MailMessage())
			{
				mail.To.Add(email.To);
				mail.Subject = email.Subject;
				mail.From = new MailAddress("DO-NOT-REPLY@resgrid.com", "Resgrid Report Delivery");

				mail.Body = string.Format("Your scheduled Resgrid report is attached.");
				mail.IsBodyHtml = false;

				var ms = new MemoryStream(email.AttachmentData);
				var a = new System.Net.Mail.Attachment(ms, email.AttachmentName);
				mail.Attachments.Add(a);

				//_smtpClient.Send(mail);

				try
				{
					await _emailSender.SendEmail(mail);
					return true;
				}
				catch (SmtpException sex) { }
			}

			return false;
		}

		public async Task<bool> SendNotificationAsync(string userId, string message, int departmentId, UserProfile profile = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile != null && profile.SendNotificationEmail && IsMemberEmailVerified(profile))
			{
				string email = null;

				if (!String.IsNullOrWhiteSpace(profile.MembershipEmail))
					email = profile.MembershipEmail;
				else if (profile.User != null && profile.User != null)
					email = profile.User.Email;
				else
					email = _usersService.GetMembershipByUserId(userId).Email;

				if (email != null)
				{
					var branding = await GetEmailBrandingAsync(departmentId);

					using (var mail = new MailMessage())
					{
						mail.To.Add(email);
						mail.Subject = SystemMessagesResources.Get("NotificationEmailSubject", profile?.Language);
						mail.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, NotificationFromDisplayName(branding));

						mail.Body = message;
						mail.IsBodyHtml = false;

						await _emailSender.SendEmail(mail);
					}
				}
			}

			return true;
		}

		public async Task<bool> SendCalendarAsync(string userId, string message, int departmentId, UserProfile profile = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile != null && profile.SendNotificationEmail && IsMemberEmailVerified(profile))
			{
				string email = null;

				if (!String.IsNullOrWhiteSpace(profile.MembershipEmail))
					email = profile.MembershipEmail;
				else if (profile.User != null && profile.User != null)
					email = profile.User.Email;
				else
					email = _usersService.GetMembershipByUserId(userId).Email;

				if (email != null)
				{
					using (var mail = new MailMessage())
					{
						mail.To.Add(email);
						mail.Subject = SystemMessagesResources.Get("CalendarEmailSubject", profile?.Language);
						mail.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "Resgrid");

						mail.Body = message;
						mail.IsBodyHtml = false;

						await _emailSender.SendEmail(mail);
					}
				}
			}

			return true;
		}

		public async Task<bool> SendNewDepartmentLinkMailAsync(DepartmentLink link)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(link.DepartmentId))
				return false;

			var sourceDepartment = await _departmentsService.GetDepartmentByIdAsync(link.DepartmentId);
			var targetDepartment = await _departmentsService.GetDepartmentByIdAsync(link.LinkedDepartmentId);

			if (sourceDepartment == null || targetDepartment == null)
				return false;

			var managingProfile = await _userProfileService.GetProfileByUserIdAsync(targetDepartment.ManagingUserId);

			if (!IsMemberEmailVerified(managingProfile) || String.IsNullOrWhiteSpace(managingProfile.User?.Email))
				return false;

			return await _emailProvider.SendNewDepartmentLinkMail(managingProfile.FullName.AsFirstNameLastName, sourceDepartment.Name, "", managingProfile.User.Email, targetDepartment.DepartmentId);
		}

		public async Task<bool> SendDeleteDepartmentEmail(string sendingToEmail, string sendingToName, QueueItem queueItem)
		{
			if (queueItem == null)
				return false;

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(int.Parse(queueItem.SourceId)))
				return false;

			var department = await _departmentsService.GetDepartmentByIdAsync(int.Parse(queueItem.SourceId));
			var userProfile = await _userProfileService.GetProfileByUserIdAsync(queueItem.QueuedByUserId);

			if (queueItem.ToBeCompletedOn.HasValue)
				return await _emailProvider.SendDeleteDepartmentEmail(userProfile.FullName.AsFirstNameLastName, department.Name, queueItem.ToBeCompletedOn.Value.TimeConverter(department), sendingToName, sendingToEmail);

			return false;
		}

		/// <summary>This mail goes to an address nobody has confirmed yet, so a "first name" that is really a message or a link is left out.</summary>
		public static string SafeGreetingName(string firstName)
		{
			var name = firstName?.Trim();
			return string.IsNullOrEmpty(name) || name.Length > 50 || name.IndexOfAny(new[] { '/', '\\', '\r', '\n', '@' }) >= 0 ||
				name.Contains("www.", StringComparison.OrdinalIgnoreCase) ? string.Empty : name;
		}

		public async Task<bool> SendEmailVerificationCodeAsync(string toEmailAddress, string firstName, string verificationCode, string culture = null)
		{
			if (string.IsNullOrWhiteSpace(toEmailAddress))
				return false;

			try
			{
				using var mail = new MailMessage();
				mail.To.Add(toEmailAddress);
				mail.Subject = SystemMessagesResources.Get("VerificationCodeEmailSubject", culture);
				mail.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "Resgrid");
				mail.Body = SystemMessagesResources.Get("VerificationCodeEmailBody", culture, SafeGreetingName(firstName), verificationCode, Config.VerificationConfig.VerificationCodeExpiryMinutes);
				mail.IsBodyHtml = false;

				await _emailSender.SendEmail(mail);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendGdprDataExportReadyAsync(string toEmailAddress, string firstName, string downloadUrl, DateTime expiresAt, string culture = null)
		{
			if (string.IsNullOrWhiteSpace(toEmailAddress))
				return false;

			try
			{
				using var mail = new MailMessage();
				mail.To.Add(toEmailAddress);
				mail.Subject = SystemMessagesResources.Get("GdprExportReadySubject", culture);
				mail.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "Resgrid");
				mail.Body = SystemMessagesResources.Get("GdprExportReadyBody", culture, firstName, downloadUrl, expiresAt);
				mail.IsBodyHtml = false;

				await _emailSender.SendEmail(mail);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendCommunicationTestEmailAsync(string toEmailAddress, string firstName, string departmentName, string testName, string confirmUrl, string culture = null)
		{
			if (string.IsNullOrWhiteSpace(toEmailAddress))
				return false;

			try
			{
				// Sent through the template provider so it carries the same Resgrid chrome and
				// clickable confirmation button as every other system email, rather than arriving as
				// a wall of plain text with a URL the recipient has to copy by hand.
				var content = new CommunicationTestEmailContent
				{
					Subject = CommunicationTestMessages.BuildEmailSubject(testName, culture),
					Preheader = CommunicationTestMessages.BuildEmailPreheader(culture),
					Greeting = CommunicationTestMessages.BuildEmailGreeting(firstName, culture),
					Intro = CommunicationTestMessages.BuildEmailIntro(departmentName, testName, culture),
					Disclaimer = CommunicationTestMessages.BuildEmailDisclaimer(culture),
					Action = CommunicationTestMessages.BuildEmailAction(culture),
					ButtonText = CommunicationTestMessages.BuildEmailButton(culture),
					ConfirmUrl = confirmUrl,
					TroubleText = CommunicationTestMessages.BuildEmailTrouble(culture),
					Signoff = CommunicationTestMessages.BuildEmailSignoff(culture),
					TeamName = CommunicationTestMessages.BuildEmailTeam(culture),
					DepartmentLabel = CommunicationTestMessages.BuildEmailDepartmentLabel(culture),
					DepartmentName = departmentName,
					TestLabel = CommunicationTestMessages.BuildEmailTestLabel(culture),
					TestName = testName,
					TextBody = CommunicationTestMessages.BuildEmailBody(firstName, departmentName, testName, confirmUrl, culture)
				};

				return await _emailProvider.SendCommunicationTestMail(toEmailAddress, content);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return false;
		}

		public async Task<bool> SendCalendarRsvpEmailAsync(string userId, CalendarItem calendarItem, string title, string message, bool calendarEmail,
			UserProfile profile = null)
		{
			var token = calendarItem != null && calendarItem.SignupType == (int)CalendarItemSignupTypes.RSVP
				? CalendarRsvpLinks.CreateToken(calendarItem, userId)
				: null;

			// No signed buttons (no passphrase configured, or the event is over): the plain email, as before.
			if (token == null)
			{
				if (calendarEmail)
					return await SendCalendarAsync(userId, $"{title} {message}", calendarItem?.DepartmentId ?? 0, profile);

				return await SendNotificationAsync(userId, $"{title} {message}", calendarItem?.DepartmentId ?? 0, profile);
			}

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(calendarItem.DepartmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile == null || !profile.SendNotificationEmail || !IsMemberEmailVerified(profile))
				return true;

			var email = ResolveNotificationEmail(userId, profile);
			if (email == null)
				return true;

			var department = await _departmentsService.GetDepartmentByIdAsync(calendarItem.DepartmentId, false);
			var content = CalendarRsvpEmailComposer.BuildRsvpContent(calendarItem, title, message, department?.Name, token);

			return await _emailProvider.SendCalendarRsvpMail(email, content);
		}

		public async Task<bool> SendCalendarRsvpConfirmationEmailAsync(string userId, CalendarItem calendarItem, CalendarRsvpChoices choice, string iCal,
			UserProfile profile = null)
		{
			if (calendarItem == null || string.IsNullOrWhiteSpace(userId))
				return false;

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(calendarItem.DepartmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			// The member answered from an email, so the address is known to work; the notification setting is not
			// consulted, but an address that failed verification is never written to.
			if (!IsMemberEmailVerified(profile))
				return false;

			var email = ResolveNotificationEmail(userId, profile);
			if (email == null)
				return false;

			var department = await _departmentsService.GetDepartmentByIdAsync(calendarItem.DepartmentId, false);
			var content = CalendarRsvpEmailComposer.BuildConfirmationContent(calendarItem, choice, department, iCal);

			return await _emailProvider.SendCalendarRsvpConfirmationMail(email, content);
		}

		/// <summary>
		/// The member mail gate, checked here as well as by CommunicationService so a caller that comes straight to this service
		/// cannot skip it: a member's address gets mail only once its owner has verified it. A missing profile has nothing verified.
		/// </summary>
		private static bool IsMemberEmailVerified(UserProfile profile) => profile != null && profile.EmailVerified.IsContactMethodAllowedForSending();

		/// <summary>The address the notification emails go to: the membership email, else the account email.</summary>
		private string ResolveNotificationEmail(string userId, UserProfile profile)
		{
			if (!String.IsNullOrWhiteSpace(profile?.MembershipEmail))
				return profile.MembershipEmail;

			if (!String.IsNullOrWhiteSpace(profile?.User?.Email))
				return profile.User.Email;

			var membershipEmail = _usersService.GetMembershipByUserId(userId)?.Email;
			return String.IsNullOrWhiteSpace(membershipEmail) ? null : membershipEmail;
		}
	}
}
