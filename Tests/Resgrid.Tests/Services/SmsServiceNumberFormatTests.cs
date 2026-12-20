using System.Net.Mail;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.NumberProvider;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Outbound SMS leaves by two transports that need the number in different shapes, and
	/// UserProfile.GetPhoneNumber() is the right shape for neither once a number is stored in E.164:
	/// it strips the leading "+" but keeps the country code.
	///
	/// A direct provider send needs full E.164 - Twilio takes the value verbatim, and a non-US number
	/// without its "+" is meaningless. A carrier gateway address ("{0}@vtext.com") needs the bare
	/// national number - 11 digits addresses a mailbox that does not exist.
	/// </summary>
	[TestFixture]
	public class SmsServiceNumberFormatTests
	{
		private Mock<ITextMessageProvider> _textMessageProvider;
		private Mock<IEmailSender> _emailSender;
		private Mock<ISubscriptionsService> _subscriptions;
		private SmsService _service;

		[SetUp]
		public void SetUp()
		{
			_textMessageProvider = new Mock<ITextMessageProvider>();
			_emailSender = new Mock<IEmailSender>();
			_subscriptions = new Mock<ISubscriptionsService>();

			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
			Resgrid.Config.SystemBehaviorConfig.DepartmentsToForceSmsGateway.Clear();

			_service = new SmsService(
				new Mock<IUserProfileService>().Object,
				new Mock<IGeoLocationProvider>().Object,
				_textMessageProvider.Object,
				new Mock<IDepartmentSettingsService>().Object,
				_emailSender.Object,
				_subscriptions.Object,
				new Mock<ICacheProvider>().Object,
				// The real processor: deterministic, no I/O, and the point of the test is that the
				// service asks it for the correct form.
				new PhoneNumberProcesserProvider());
		}

		[Test]
		public async Task Pin_challenge_uses_dispatch_preferences_and_a_reply_capable_direct_number()
		{
			var profile = Profile("+12705550101", MobileCarriers.None);
			profile.SendSms = true;
			profile.SendNotificationSms = false;
			profile.MobileNumberVerified = true;
			_textMessageProvider.Setup(p => p.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<MobileCarriers>(), It.IsAny<int>(), false, false, 0)).ReturnsAsync(true);
			(await _service.SendProtectedDispatchChallengeAsync(profile, 7, "+15555550100", "OPEN challenge" )).Should().BeTrue();
			_textMessageProvider.Verify(p => p.SendTextMessage("+12705550101", It.Is<string>(s => s.Contains("OPEN challenge")),
				"+15555550100", MobileCarriers.None, 7, false, false, 0), Times.Once);
			profile.SendSms = false;
			(await _service.SendProtectedDispatchChallengeAsync(profile, 7, "+15555550100", "OPEN challenge")).Should().BeFalse();
			profile.SendSms = true;
			profile.MobileNumberVerified = false;
			(await _service.SendProtectedDispatchChallengeAsync(profile, 7, "+15555550100", "OPEN challenge")).Should().BeFalse();
			_textMessageProvider.Verify(p => p.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
		}

		[Test]
		public async Task Pin_challenge_honors_the_broadcast_kill_switch_and_the_plan_sms_gate()
		{
			var profile = Profile("+12705550101", MobileCarriers.None);
			profile.SendSms = true;
			profile.MobileNumberVerified = true;
			_textMessageProvider.Setup(p => p.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<MobileCarriers>(), It.IsAny<int>(), false, false, 0)).ReturnsAsync(true);
			_subscriptions.Setup(s => s.CanPlanSendCallSms(1)).Returns(false);

			(await _service.SendProtectedDispatchChallengeAsync(profile, 7, "+15555550100", "OPEN challenge", new Payment { PlanId = 1 })).Should().BeFalse();
			try
			{
				Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = true;
				(await _service.SendProtectedDispatchChallengeAsync(profile, 7, "+15555550100", "OPEN challenge")).Should().BeFalse();
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
			}

			_textMessageProvider.Verify(p => p.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		private static UserProfile Profile(string mobileNumber, MobileCarriers carrier) => new UserProfile
		{
			UserId = "user-1",
			MobileNumber = mobileNumber,
			MobileCarrier = (int)carrier,
			SendMessageSms = true,
			MobileNumberVerified = true
		};

		private Task SendAsync(UserProfile profile) =>
			_service.SendMessageAsync(new Message { Subject = "Subject", Body = "Body" }, "+15555550100", 1, profile);

		[TestCase("+12705550101")]
		[TestCase("(270) 555-0101")]
		[TestCase("2705550101")]
		public async Task Direct_send_receives_the_number_in_e164(string stored)
		{
			// Verizon is a direct-send carrier, so this goes to the provider rather than a gateway.
			await SendAsync(Profile(stored, MobileCarriers.Verizon));

			_textMessageProvider.Verify(x => x.SendTextMessage(
				"+12705550101", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(),
				It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
		}

		[Test]
		public async Task Direct_send_keeps_the_plus_on_a_non_us_number()
		{
			// Without the "+" this number has no meaning to the provider at all.
			await SendAsync(Profile("+61255501234", MobileCarriers.Telstra));

			_textMessageProvider.Verify(x => x.SendTextMessage(
				"+61255501234", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(),
				It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
		}

		[TestCase("+12705550101")]
		[TestCase("(270) 555-0101")]
		[TestCase("2705550101")]
		public async Task Carrier_gateway_receives_the_bare_national_number(string stored)
		{
			// MetroPCS has no direct-send route, so this addresses the carrier's SMS gateway.
			MailMessage sent = null;
			_emailSender.Setup(x => x.SendEmail(It.IsAny<MailMessage>()))
				.Callback<MailMessage>(m => sent = m)
				.ReturnsAsync(true);

			await SendAsync(Profile(stored, MobileCarriers.MetroPcs));

			sent.Should().NotBeNull();
			sent.To.Should().ContainSingle().Which.Address.Should().Be("2705550101@mymetropcs.com");
		}

		[Test]
		public async Task A_pending_number_gets_nothing()
		{
			// New and changed numbers start pending (false): nothing is texted until the owner verifies.
			var profile = Profile("+12705550101", MobileCarriers.Verizon);
			profile.MobileNumberVerified = false;

			await SendAsync(profile);

			_textMessageProvider.Verify(x => x.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		[TestCase(true, 1)]
		[TestCase(false, 0)]
		[NonParallelizable]
		public async Task A_number_from_before_verification_is_texted_only_while_legacy_numbers_are_allowed(bool allowLegacyNumbers, int sends)
		{
			// Owner decision 2026-12-19: email that was never verified is blocked, texts to numbers from before verification keep working for now.
			var previousPhones = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers;
			var previousContacts = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts;
			try
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = allowLegacyNumbers;
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = false;
				var profile = Profile("+12705550101", MobileCarriers.Verizon);
				profile.MobileNumberVerified = null;

				await SendAsync(profile);

				_textMessageProvider.Verify(x => x.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Exactly(sends));
			}
			finally
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = previousPhones;
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = previousContacts;
			}
		}

		[Test]
		public async Task An_unparseable_number_falls_back_to_the_previous_behaviour()
		{
			// Nothing valid to send to. Rather than dropping the message on a new code path, it goes
			// out exactly as it did before this change and the provider rejects it as it did before.
			await SendAsync(Profile("12345", MobileCarriers.Verizon));

			_textMessageProvider.Verify(x => x.SendTextMessage(
				"12345", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(),
				It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
		}
	}
}
