using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// An account email changed through UserManager never reaches SaveProfileAsync's contact-change check (the address is on the
	/// identity row), so the profile editor resets verification itself once the change succeeds. Without it the new address kept
	/// the grandfathered state and was mailed at once, which let a department admin relay phishing through member accounts.
	/// </summary>
	[TestFixture]
	public class UserProfileEmailVerificationResetTests
	{
		private Mock<IUserProfilesRepository> _repository;
		private UserProfileService _service;
		private UserProfile _saved;

		[SetUp]
		public void SetUp()
		{
			_repository = new Mock<IUserProfilesRepository>();
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<UserProfile>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback<UserProfile, CancellationToken, bool>((p, _, __) => _saved = p)
				.ReturnsAsync((UserProfile p, CancellationToken _, bool __) => p);
			var members = new Mock<IDepartmentMembersRepository>();
			members.Setup(m => m.GetAllDepartmentMemberByUserIdAsync(It.IsAny<string>())).ReturnsAsync(new List<DepartmentMember>());
			_service = new UserProfileService(_repository.Object, new Mock<ICacheProvider>().Object,
				new Mock<IChatbotIdentityRepository>().Object, members.Object);
		}

		// The store hands back a new instance per read, as Dapper does; the address is already the new one.
		private void StoredProfile(bool? emailVerified) =>
			_repository.Setup(r => r.GetProfileByUserIdAsync("member-1")).ReturnsAsync(() => new UserProfile
			{
				UserId = "member-1",
				MembershipEmail = "new-address@example.com",
				EmailVerified = emailVerified,
				EmailVerificationCode = "123456",
				EmailVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(10),
				EmailVerificationAttempts = 2,
				EmailVerificationAttemptsResetDate = DateTime.UtcNow,
				EmailVerificationSendCount = 2,
				EmailVerificationSendWindowStart = DateTime.UtcNow.AddMinutes(-5),
				MobileNumber = "+15555550100",
				MobileNumberVerified = true
			});

		[TestCase(null)]
		[TestCase(true)]
		public async Task A_changed_address_becomes_pending_and_is_not_sendable(bool? before)
		{
			StoredProfile(before);

			var result = await _service.ResetEmailVerificationAsync(15065, "member-1");

			result.Should().BeSameAs(_saved);
			_saved.EmailVerified.Should().BeFalse();
			_saved.EmailVerified.IsContactMethodAllowedForSending().Should().BeFalse();
			_saved.EmailVerificationCode.Should().BeNull();
			_saved.EmailVerificationCodeExpiry.Should().BeNull();
			_saved.EmailVerificationAttempts.Should().Be(0);
			_saved.EmailVerificationAttemptsResetDate.Should().BeNull();
		}

		[Test]
		public async Task The_send_budget_and_other_contacts_are_kept()
		{
			StoredProfile(null);

			await _service.ResetEmailVerificationAsync(15065, "member-1");

			_saved.EmailVerificationSendCount.Should().Be(2, "a fresh budget per change would let changes mail a code to one address after another");
			_saved.EmailVerificationSendWindowStart.Should().NotBeNull();
			_saved.MobileNumberVerified.Should().BeTrue();
		}

		[Test]
		public async Task A_user_with_no_profile_is_left_alone()
		{
			_repository.Setup(r => r.GetProfileByUserIdAsync("member-1")).ReturnsAsync((UserProfile)null);

			(await _service.ResetEmailVerificationAsync(15065, "member-1")).Should().BeNull();
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<UserProfile>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}
	}
}
