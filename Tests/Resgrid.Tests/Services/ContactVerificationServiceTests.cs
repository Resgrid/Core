using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	namespace ContactVerificationServiceTests
	{
		public class with_the_contact_verification_service : TestBase
		{
			protected Mock<IUserProfileService> _userProfileServiceMock;
			protected Mock<IUsersService> _usersServiceMock;
			protected Mock<IEmailService> _emailServiceMock;
			protected Mock<ISmsService> _smsServiceMock;
			protected Mock<ISystemAuditsService> _systemAuditsServiceMock;
			protected Mock<IEncryptionService> _encryptionServiceMock;
			protected Mock<IOutboundVoiceProvider> _outboundVoiceProviderMock;
			protected Mock<IPhoneNumberProcesserProvider> _phoneNumberProcesserMock;
			protected Mock<IDepartmentsService> _departmentsServiceMock;
			protected Mock<IDepartmentAbuseLimiter> _departmentAbuseLimiterMock;
			protected IContactVerificationService _contactVerificationService;

			[SetUp]
			public void SetUp()
			{
				_userProfileServiceMock = new Mock<IUserProfileService>();
				_usersServiceMock = new Mock<IUsersService>();
				_emailServiceMock = new Mock<IEmailService>();
				_smsServiceMock = new Mock<ISmsService>();
				_systemAuditsServiceMock = new Mock<ISystemAuditsService>();

				// Passthrough encryption mock: Encrypt wraps with "ENC:" prefix so tests can
				// verify the persisted value is transformed, and Decrypt strips it back.
				_encryptionServiceMock = new Mock<IEncryptionService>();
				_encryptionServiceMock
					.Setup(e => e.Encrypt(It.IsAny<string>()))
					.Returns<string>(plain => "ENC:" + plain);
				_encryptionServiceMock
					.Setup(e => e.Decrypt(It.IsAny<string>()))
					.Returns<string>(cipher => cipher.StartsWith("ENC:") ? cipher.Substring(4) : cipher);

				_systemAuditsServiceMock
					.Setup(s => s.SaveSystemAuditAsync(It.IsAny<SystemAudit>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(new SystemAudit());

				_outboundVoiceProviderMock = new Mock<IOutboundVoiceProvider>();
				_outboundVoiceProviderMock
					.Setup(v => v.SendVoiceVerificationCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
					.ReturnsAsync(true);

				// Phone processor: by default treat numbers as valid and echo them back as the "international" form so
				// the send paths proceed; individual tests can override to simulate an invalid/unsendable number.
				_phoneNumberProcesserMock = new Mock<IPhoneNumberProcesserProvider>();
				_phoneNumberProcesserMock
					.Setup(p => p.Process(It.IsAny<string>(), It.IsAny<string>()))
					.Returns<string, string>((num, cc) => new PhoneNumberResult { IsValid = !string.IsNullOrWhiteSpace(num), InternationalNumber = num, LocalNumber = num });

				// The cross-account verification caps (DepartmentAbuseLimiter) allow by default; individual tests refuse them.
				_departmentsServiceMock = new Mock<IDepartmentsService>();
				_departmentsServiceMock
					.Setup(d => d.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
					.ReturnsAsync((int id, bool _) => new Department { DepartmentId = id, CreatedOn = DateTime.UtcNow.AddYears(-1) });
				_departmentAbuseLimiterMock = new Mock<IDepartmentAbuseLimiter>();
				_departmentAbuseLimiterMock
					.Setup(l => l.TryAcquireVerificationSendAsync(It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(true);

				_contactVerificationService = new ContactVerificationService(
					_userProfileServiceMock.Object,
					_usersServiceMock.Object,
					_emailServiceMock.Object,
					_smsServiceMock.Object,
					_systemAuditsServiceMock.Object,
					_encryptionServiceMock.Object,
					_outboundVoiceProviderMock.Object,
					_phoneNumberProcesserMock.Object,
					_departmentsServiceMock.Object,
					_departmentAbuseLimiterMock.Object);
			}

			protected static UserProfile BuildProfile(string userId = "user1",
				string mobile = "5551234567",
				string home = "5559876543",
				string email = "user@example.com")
			{
				return new UserProfile
				{
					UserId = userId,
					FirstName = "Test",
					MobileNumber = mobile,
					HomeNumber = home,
					MembershipEmail = email
				};
			}
		}

		[TestFixture]
		public class when_sending_email_verification : with_the_contact_verification_service
		{
			[Test]
			public async Task should_generate_code_and_send_email()
			{
				var profile = BuildProfile();
				UserProfile savedProfile = null;

				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_usersServiceMock
					.Setup(s => s.GetUserById("user1", true))
					.Returns(new IdentityUser { Email = "user@example.com" });
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => savedProfile = p)
					.ReturnsAsync(profile);
				_emailServiceMock
					.Setup(e => e.SendEmailVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
					.ReturnsAsync(true);

				var result = await _contactVerificationService.SendEmailVerificationCodeAsync("user1", 1);

				result.Should().Be(ContactVerificationSendStatus.Sent);
				savedProfile.Should().NotBeNull();
				// The service encrypts the code before persisting; verify the stored value is ciphertext.
				savedProfile.EmailVerificationCode.Should().StartWith("ENC:");
				savedProfile.EmailVerificationCodeExpiry.Should().NotBeNull();
				savedProfile.EmailVerificationCodeExpiry!.Value.Should().BeAfter(DateTime.UtcNow);
				// The send is recorded in dedicated send-window state, persisted before delivery.
				savedProfile.EmailVerificationSendCount.Should().Be(1);
				savedProfile.EmailVerificationSendWindowStart.Should().NotBeNull();
			}

			[Test]
			public async Task should_allow_send_and_reset_count_after_window_elapses()
			{
				var profile = BuildProfile();
				profile.EmailVerificationSendWindowStart = DateTime.UtcNow.AddMinutes(-61); // window elapsed
				profile.EmailVerificationSendCount = Resgrid.Config.VerificationConfig.MaxVerificationSendsPerHour;
				UserProfile savedProfile = null;

				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_usersServiceMock
					.Setup(s => s.GetUserById("user1", true))
					.Returns(new IdentityUser { Email = "user@example.com" });
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => savedProfile = p)
					.ReturnsAsync(profile);
				_emailServiceMock
					.Setup(e => e.SendEmailVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
					.ReturnsAsync(true);

				var result = await _contactVerificationService.SendEmailVerificationCodeAsync("user1", 1);

				result.Should().Be(ContactVerificationSendStatus.Sent);
				savedProfile!.EmailVerificationSendCount.Should().Be(1);
				savedProfile.EmailVerificationSendWindowStart!.Value.Should().BeAfter(DateTime.UtcNow.AddMinutes(-1));
			}

			[Test]
			public async Task should_not_block_sends_based_on_confirm_attempt_counters()
			{
				// Confirm-attempt state at its daily cap must not affect the send flow.
				var profile = BuildProfile();
				profile.EmailVerificationAttempts = Resgrid.Config.VerificationConfig.MaxVerificationAttemptsPerDay;
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(10);

				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_usersServiceMock
					.Setup(s => s.GetUserById("user1", true))
					.Returns(new IdentityUser { Email = "user@example.com" });
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(profile);
				_emailServiceMock
					.Setup(e => e.SendEmailVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
					.ReturnsAsync(true);

				var result = await _contactVerificationService.SendEmailVerificationCodeAsync("user1", 1);

				result.Should().Be(ContactVerificationSendStatus.Sent);
			}
		}

		[TestFixture]
		public class when_sending_phone_verification : with_the_contact_verification_service
		{
			[Test]
			public async Task should_preserve_international_mobile_number_when_validating_and_sending()
			{
				// Arrange
				const string phoneNumber = "+447700900123";
				var profile = BuildProfile(mobile: phoneNumber);
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(profile);
				_smsServiceMock
					.Setup(s => s.SendSmsVerificationCodeAsync(phoneNumber, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
					.ReturnsAsync(true);

				// Act
				var result = await _contactVerificationService.SendMobileVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.Sent);
				_phoneNumberProcesserMock.Verify(p => p.Process(phoneNumber, null), Times.Once);
				_smsServiceMock.Verify(s => s.SendSmsVerificationCodeAsync(phoneNumber, It.IsAny<string>(), "15555550123", It.IsAny<string>()), Times.Once);
			}

			[Test]
			public async Task should_send_nothing_when_the_cross_account_verification_cap_refuses()
			{
				// Arrange: many accounts asking for codes to one number (or one department's members flooding codes) are refused
				// by DepartmentAbuseLimiter even though this profile's own hourly count is fine.
				const string phoneNumber = "+447700900123";
				var profile = BuildProfile(mobile: phoneNumber);
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_departmentAbuseLimiterMock
					.Setup(l => l.TryAcquireVerificationSendAsync(It.Is<Department>(d => d.DepartmentId == 1), phoneNumber, It.IsAny<CancellationToken>()))
					.ReturnsAsync(false);

				// Act
				var result = await _contactVerificationService.SendMobileVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.RateLimited);
				_smsServiceMock.Verify(s => s.SendSmsVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
				_userProfileServiceMock.Verify(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()), Times.Never);
			}

			[Test]
			public async Task should_preserve_international_home_number_when_validating_and_calling()
			{
				// Arrange
				const string phoneNumber = "+447700900123";
				var profile = BuildProfile(home: phoneNumber);
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(profile);

				// Act
				var result = await _contactVerificationService.SendHomeVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.Sent);
				_phoneNumberProcesserMock.Verify(p => p.Process(phoneNumber, null), Times.Once);
				_outboundVoiceProviderMock.Verify(
					v => v.SendVoiceVerificationCallAsync(phoneNumber, "user1", (int)ContactVerificationType.HomeNumber),
					Times.Once);
			}

			[Test]
			public async Task should_reset_home_voice_consumption_when_sending_a_new_home_code()
			{
				// Arrange
				var profile = BuildProfile();
				profile.HomeVerificationVoiceCodeConsumed = true;
				UserProfile savedProfile = null;

				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => savedProfile = p)
					.ReturnsAsync(profile);

				// Act
				var result = await _contactVerificationService.SendHomeVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.Sent);
				savedProfile.Should().NotBeNull();
				savedProfile!.HomeVerificationVoiceCodeConsumed.Should().BeFalse();
			}

			[Test]
			public async Task should_return_invalid_contact_when_home_number_cannot_be_parsed()
			{
				// Arrange
				var profile = BuildProfile(home: "+447700900123");
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_phoneNumberProcesserMock
					.Setup(p => p.Process(profile.HomeNumber, It.IsAny<string>()))
					.Returns(new PhoneNumberResult { IsValid = false });

				// Act
				var result = await _contactVerificationService.SendHomeVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.InvalidContact);
				_outboundVoiceProviderMock.Verify(
					v => v.SendVoiceVerificationCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()),
					Times.Never);
			}

			[Test]
			public async Task should_return_rate_limited_when_home_send_limit_is_reached()
			{
				// Arrange
				var profile = BuildProfile();
				profile.HomeVerificationSendWindowStart = DateTime.UtcNow.AddMinutes(-10);
				profile.HomeVerificationSendCount = Resgrid.Config.VerificationConfig.MaxVerificationSendsPerHour;
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);

				// Act
				var result = await _contactVerificationService.SendHomeVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.RateLimited);
				_outboundVoiceProviderMock.Verify(
					v => v.SendVoiceVerificationCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()),
					Times.Never);
			}

			[Test]
			public async Task should_return_delivery_failed_when_home_call_cannot_be_placed()
			{
				// Arrange
				var profile = BuildProfile();
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(profile);
				_outboundVoiceProviderMock
					.Setup(v => v.SendVoiceVerificationCallAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
					.ReturnsAsync(false);

				// Act
				var result = await _contactVerificationService.SendHomeVerificationCodeAsync("user1", 1, "15555550123");

				// Assert
				result.Should().Be(ContactVerificationSendStatus.DeliveryFailed);
			}
		}

		[TestFixture]
		public class when_confirming_verification_code : with_the_contact_verification_service
		{
			[TestCase("user@example.com", true)]
			[TestCase("changed@example.com", false)]
			public async Task a_sent_code_verifies_only_the_address_it_went_to(string addressWhenConfirming, bool expected)
			{
				var profile = BuildProfile();
				string sentCode = null;
				_userProfileServiceMock.Setup(s => s.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
				_userProfileServiceMock.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(profile);
				_usersServiceMock.Setup(u => u.GetUserById("user1", It.IsAny<bool>())).Returns(new IdentityUser { Id = "user1", Email = "user@example.com" });
				_emailServiceMock.Setup(e => e.SendEmailVerificationCodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
					.Callback((string _, string _, string code, string _) => sentCode = code).ReturnsAsync(true);

				(await _contactVerificationService.SendEmailVerificationCodeAsync("user1", 1)).Should().Be(ContactVerificationSendStatus.Sent);
				profile.MembershipEmail = addressWhenConfirming;

				(await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, sentCode)).Should().Be(expected);
				(profile.EmailVerified == true).Should().Be(expected);
			}

			[Test]
			public async Task should_mark_verified_on_correct_code_within_expiry()
			{
				var profile = BuildProfile();
				// Store the encrypted form (mock passthrough: "ENC:" + plaintext)
				profile.EmailVerificationCode = "ENC:123456";
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(25);
				profile.EmailVerificationAttempts = 0;

				UserProfile saved = null;
				_userProfileServiceMock
					.Setup(s => s.GetProfileByUserIdAsync("user1", true))
					.ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => saved = p)
					.ReturnsAsync(profile);

				var result = await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, "123456");

				result.Should().BeTrue();
				saved!.EmailVerified.Should().BeTrue();
				saved.EmailVerificationCode.Should().BeNull();
			}

			[Test]
			public async Task should_fail_on_expired_code()
			{
				var profile = BuildProfile();
				profile.EmailVerificationCode = "ENC:123456";
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(-5); // expired
				profile.EmailVerificationAttempts = 0;

				_userProfileServiceMock.Setup(s => s.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
				_userProfileServiceMock.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(profile);

				var result = await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, "123456");

				result.Should().BeFalse();
				profile.EmailVerified.Should().NotBe(true);
			}

			[Test]
			public async Task should_fail_and_increment_attempts_on_wrong_code()
			{
				var profile = BuildProfile();
				profile.EmailVerificationCode = "ENC:123456";
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(25);
				profile.EmailVerificationAttempts = 0;

				UserProfile saved = null;
				_userProfileServiceMock.Setup(s => s.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => saved = p)
					.ReturnsAsync(profile);

				var result = await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, "000000");

				result.Should().BeFalse();
				saved!.EmailVerificationAttempts.Should().Be(1);
				saved.EmailVerified.Should().NotBe(true);
			}

			[Test]
			public async Task should_fail_when_daily_attempt_cap_exceeded()
			{
				var profile = BuildProfile();
				profile.EmailVerificationCode = "ENC:123456";
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(25);
				profile.EmailVerificationAttempts = Resgrid.Config.VerificationConfig.MaxVerificationAttemptsPerDay; // at cap
				profile.EmailVerificationAttemptsResetDate = DateTime.UtcNow; // same day — no reset

				_userProfileServiceMock.Setup(s => s.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
				_userProfileServiceMock.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>())).ReturnsAsync(profile);

				var result = await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, "123456");

				result.Should().BeFalse();
			}

			[Test]
			public async Task should_reset_daily_attempts_after_reset_date_passes()
			{
				var profile = BuildProfile();
				profile.EmailVerificationCode = "ENC:123456";
				profile.EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(25);
				profile.EmailVerificationAttempts = Resgrid.Config.VerificationConfig.MaxVerificationAttemptsPerDay;
				profile.EmailVerificationAttemptsResetDate = DateTime.UtcNow.AddDays(-1); // yesterday — triggers reset

				UserProfile saved = null;
				_userProfileServiceMock.Setup(s => s.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
				_userProfileServiceMock
					.Setup(s => s.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
					.Callback<int, UserProfile, CancellationToken>((_, p, _) => saved = p)
					.ReturnsAsync(profile);

				// After reset the counter goes back to 0, so 1 attempt should succeed
				var result = await _contactVerificationService.ConfirmVerificationCodeAsync("user1", 1, ContactVerificationType.Email, "123456");

				result.Should().BeTrue();
				saved!.EmailVerified.Should().BeTrue();
			}
		}

		[TestFixture]
		public class when_resetting_verification_for_changed_contact : with_the_contact_verification_service
		{
			[Test]
			public async Task should_reset_mobile_verification_when_number_changes()
			{
				var existing = BuildProfile();
				existing.MobileNumber = "5551234567";
				existing.MobileNumberVerified = true;
				existing.MobileVerificationCode = "123456";

				var updated = BuildProfile();
				updated.MobileNumber = "5559999999"; // changed

				await _contactVerificationService.ResetVerificationForChangedContactAsync(existing, updated);

				updated.MobileNumberVerified.Should().BeFalse();
				updated.MobileVerificationCode.Should().BeNull();
				updated.MobileVerificationVoiceCodeConsumed.Should().BeFalse();
				updated.MobileVerificationAttempts.Should().Be(0);
			}

			[Test]
			public async Task should_not_reset_mobile_when_number_unchanged()
			{
				var existing = BuildProfile();
				existing.MobileNumberVerified = true;
				existing.MobileVerificationCode = "123456";

				var updated = BuildProfile(); // same mobile number
				updated.MobileNumberVerified = true;
				updated.MobileVerificationCode = "123456";

				await _contactVerificationService.ResetVerificationForChangedContactAsync(existing, updated);

				updated.MobileNumberVerified.Should().BeTrue();
				updated.MobileVerificationCode.Should().Be("123456");
			}

			[Test]
			public async Task should_reset_email_verification_when_email_changes()
			{
				var existing = BuildProfile();
				existing.MembershipEmail = "old@example.com";
				existing.EmailVerified = true;

				var updated = BuildProfile();
				updated.MembershipEmail = "new@example.com"; // changed

				await _contactVerificationService.ResetVerificationForChangedContactAsync(existing, updated);

				updated.EmailVerified.Should().BeFalse();
				updated.EmailVerificationCode.Should().BeNull();
			}

			[Test]
			public async Task should_reset_home_voice_consumption_when_number_changes()
			{
				var existing = BuildProfile();
				existing.HomeNumber = "5551112222";
				existing.HomeVerificationVoiceCodeConsumed = true;

				var updated = BuildProfile();
				updated.HomeNumber = "5553334444";
				updated.HomeVerificationVoiceCodeConsumed = true;

				await _contactVerificationService.ResetVerificationForChangedContactAsync(existing, updated);

				updated.HomeVerificationVoiceCodeConsumed.Should().BeFalse();
				updated.HomeVerificationCode.Should().BeNull();
			}
		}

		[TestFixture]
		public class when_checking_contact_method_allowed_for_sending : with_the_contact_verification_service
		{
			[Test]
			public void null_status_should_not_be_allowed()
			{
				// Never verified (set before verification existed, or by whoever typed it in): nothing is sent to it. A department
				// pointed member accounts at outside addresses in December 2026 and relayed phishing through them this way.
				bool? status = null;
				status.IsContactMethodAllowedForSending().Should().BeFalse();
				status.ToVerificationStatus().Should().Be(ContactVerificationStatus.Pending);
			}

			[Test]
			public void null_status_is_allowed_only_under_the_legacy_rollback_flag()
			{
				var previous = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts;
				try
				{
					Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = true;
					bool? status = null;
					status.IsContactMethodAllowedForSending().Should().BeTrue();
					status.ToVerificationStatus().Should().Be(ContactVerificationStatus.Grandfathered);
					((bool?)false).IsContactMethodAllowedForSending().Should().BeFalse("an explicit pending state is never sendable");
				}
				finally
				{
					Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = previous;
				}
			}

			[Test]
			public void verified_true_should_be_allowed()
			{
				bool? status = true;
				status.IsContactMethodAllowedForSending().Should().BeTrue();
			}

			[Test]
			public void pending_false_should_not_be_allowed()
			{
				bool? status = false;
				status.IsContactMethodAllowedForSending().Should().BeFalse();
			}
		}

		/// <summary>
		/// Owner decision 2026-12-19: email that was never verified is blocked at once, but phone numbers from before verification
		/// keep getting texts and calls for now (VerificationConfig.AllowLegacyUnverifiedPhoneNumbers). New and changed numbers start
		/// pending (false), so only legacy numbers are kept.
		/// </summary>
		[TestFixture, NonParallelizable]
		public class when_checking_a_phone_number_allowed_for_sending : with_the_contact_verification_service
		{
			private bool _legacyPhones, _legacyContacts;

			[SetUp]
			public void RememberFlags()
			{
				_legacyPhones = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers;
				_legacyContacts = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts;
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = false;
			}

			[TearDown]
			public void RestoreFlags()
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = _legacyPhones;
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = _legacyContacts;
			}

			[Test]
			public void a_legacy_number_is_sent_to_by_default_while_a_legacy_email_is_not()
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = true;
				bool? status = null;

				status.IsPhoneNumberAllowedForSending().Should().BeTrue();
				status.ToPhoneVerificationStatus().Should().Be(ContactVerificationStatus.Grandfathered);
				status.IsContactMethodAllowedForSending().Should().BeFalse("email that was never verified is blocked whatever the phone flag says");
			}

			[Test]
			public void a_pending_number_is_never_sent_to()
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = true;

				((bool?)false).IsPhoneNumberAllowedForSending().Should().BeFalse("new and changed numbers start pending");
				((bool?)true).IsPhoneNumberAllowedForSending().Should().BeTrue();
			}

			[Test]
			public void turning_the_flag_off_requires_a_verified_number()
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = false;
				bool? status = null;

				status.IsPhoneNumberAllowedForSending().Should().BeFalse();
				status.ToPhoneVerificationStatus().Should().Be(ContactVerificationStatus.Pending);
			}

			[Test]
			public void the_all_contacts_rollback_also_covers_numbers()
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = false;
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts = true;

				((bool?)null).IsPhoneNumberAllowedForSending().Should().BeTrue();
			}
		}
	}
}






