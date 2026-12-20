using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Web.ViewComponents;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The places outside the senders that apply "never verified is not verified" (December 2026, after a department pointed
	/// member accounts at outside addresses and relayed phishing through them): distribution lists, and the reminder bar that
	/// tells members their contacts are not being used.
	/// </summary>
	[TestFixture]
	public class UnverifiedContactGateTests
	{
		[TestCase(true, true)]
		[TestCase(false, false)]
		[TestCase(null, false)]
		public void A_list_forwards_only_to_members_whose_email_is_verified(bool? verified, bool forwarded)
		{
			var profiles = new Dictionary<string, UserProfile> { ["u1"] = new UserProfile { UserId = "u1", EmailVerified = verified } };

			DistributionListLogic.IsVerified(profiles, "u1").Should().Be(forwarded);
		}

		[Test]
		public void A_list_member_without_a_profile_gets_nothing()
		{
			DistributionListLogic.IsVerified(new Dictionary<string, UserProfile>(), "u1").Should().BeFalse();
			DistributionListLogic.IsVerified(null, "u1").Should().BeFalse();
			DistributionListLogic.IsVerified(new Dictionary<string, UserProfile> { ["u1"] = new UserProfile { EmailVerified = true } }, null).Should().BeFalse();
		}

		[Test]
		public void The_reminder_shows_for_an_email_that_was_never_verified()
		{
			ContactVerificationPromptViewComponent.NeedsVerification(new UserProfile { EmailVerified = null }).Should().BeTrue();
			ContactVerificationPromptViewComponent.NeedsVerification(new UserProfile { EmailVerified = false }).Should().BeTrue();
		}

		[Test]
		public void The_reminder_shows_for_an_unverified_mobile_number_only_when_there_is_one()
		{
			ContactVerificationPromptViewComponent.NeedsVerification(new UserProfile { EmailVerified = true, MobileNumber = "+15555550100", MobileNumberVerified = false }).Should().BeTrue();
			ContactVerificationPromptViewComponent.NeedsVerification(new UserProfile { EmailVerified = true, MobileNumber = "+15555550100", MobileNumberVerified = true }).Should().BeFalse();
			ContactVerificationPromptViewComponent.NeedsVerification(new UserProfile { EmailVerified = true, MobileNumber = " ", MobileNumberVerified = false }).Should().BeFalse();
		}

		[Test, NonParallelizable]
		public void The_reminder_follows_the_legacy_number_rule_because_it_only_names_what_is_blocked()
		{
			var previous = Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers;
			try
			{
				var legacyNumber = new UserProfile { EmailVerified = true, MobileNumber = "+15555550100", MobileNumberVerified = null };

				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = true;
				ContactVerificationPromptViewComponent.NeedsVerification(legacyNumber).Should().BeFalse("a number from before verification is still texted");

				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = false;
				ContactVerificationPromptViewComponent.NeedsVerification(legacyNumber).Should().BeTrue();
			}
			finally
			{
				Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers = previous;
			}
		}

		[Test]
		public void No_profile_no_reminder()
		{
			ContactVerificationPromptViewComponent.NeedsVerification(null).Should().BeFalse();
		}
	}
}
