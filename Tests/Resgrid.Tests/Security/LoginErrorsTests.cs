using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Security;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// The reasons a password sign-in is refused at the token endpoint (login_error), which the Resgrid apps turn into
	/// guidance: which membership states map to which reason, and how much of a lockout is left to wait out.
	/// </summary>
	[TestFixture]
	public class LoginErrorsTests
	{
		private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

		[Test]
		public void ForMembership_ActiveMember_IsNotRefused()
		{
			LoginErrors.ForMembership(new DepartmentMember { IsDisabled = false }).Should().BeNull();
			LoginErrors.ForMembership(new DepartmentMember { ImportActivationState = (int)ImportActivationState.Activated }).Should().BeNull();
		}

		[Test]
		public void ForMembership_NoOrDeletedMembership_IsNoDepartment()
		{
			LoginErrors.ForMembership(null).Should().Be(LoginErrors.NoDepartment);
			LoginErrors.ForMembership(new DepartmentMember { IsDeleted = true, IsDisabled = true }).Should().Be(LoginErrors.NoDepartment);
		}

		[Test]
		public void ForMembership_DisabledMember_IsAccountDisabled()
		{
			LoginErrors.ForMembership(new DepartmentMember { IsDisabled = true }).Should().Be(LoginErrors.AccountDisabled);
		}

		[TestCase(ImportActivationState.Dormant)]
		[TestCase(ImportActivationState.Invited)]
		public void ForMembership_ImportedNotYetActivated_IsAccountNotActivated(ImportActivationState state)
		{
			LoginErrors.ForMembership(new DepartmentMember { ImportActivationState = (int)state }).Should().Be(LoginErrors.AccountNotActivated);
		}

		[Test]
		public void Describe_EveryRefusal_HasItsOwnDescription()
		{
			var codes = new[]
			{
				LoginErrors.NoDepartment, LoginErrors.AccountNotActivated, LoginErrors.AccountDisabled, LoginErrors.SsoRequired,
				LoginErrors.MaximumSessions, LoginErrors.DepartmentAccessDenied
			};

			foreach (var code in codes)
				LoginErrors.Describe(code).Should().NotBe(LoginErrors.InvalidCredentialsDescription, code);

			LoginErrors.Describe(LoginErrors.InvalidCredentials).Should().Be(LoginErrors.InvalidCredentialsDescription);
		}

		[Test]
		public void LockoutMinutesRemaining_RoundsUpAndNeverReadsZero()
		{
			LoginErrors.LockoutMinutesRemaining(Now.AddMinutes(14).AddSeconds(5), Now).Should().Be(15);
			LoginErrors.LockoutMinutesRemaining(Now.AddSeconds(10), Now).Should().Be(1);
			LoginErrors.LockoutMinutesRemaining(Now.AddSeconds(-10), Now).Should().Be(1);
		}

		[Test]
		public void LockoutMinutesRemaining_NoEndOrLongLockout_IsNotTemporary()
		{
			LoginErrors.LockoutMinutesRemaining(null, Now).Should().BeNull();
			LoginErrors.LockoutMinutesRemaining(Now.AddDays(2), Now).Should().BeNull();
			LoginErrors.LockoutMinutesRemaining(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero), Now).Should().BeNull();
		}

		[Test]
		public void LockedOutDescription_SaysHowLongOrWhoToAsk()
		{
			LoginErrors.LockedOutDescription(15).Should().Contain("15 minutes");
			LoginErrors.LockedOutDescription(1).Should().Contain("1 minute,");
			LoginErrors.LockedOutDescription(null).Should().Contain("department administrator");
		}
	}
}
