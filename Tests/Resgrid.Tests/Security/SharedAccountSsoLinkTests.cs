using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Security.Live;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// A department runs its own identity provider, so the email address that provider asserts never takes over an account other
	/// departments use too, unless the account's owner allowed it.
	/// </summary>
	[TestFixture]
	public class SharedAccountSsoLinkTests
	{
		private const int Dept = 64;
		private const string Person = "person-1";
		private const string Subject = "idp-subject-1";

		private DepartmentMember _member;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentMembersRepository> _members;
		private DepartmentSsoConfig _config;
		private DepartmentSsoService _service;

		[SetUp]
		public void SetUp()
		{
			_member = new DepartmentMember { DepartmentId = Dept, UserId = Person };
			_members = new Mock<IDepartmentMembersRepository>();
			_members.Setup(m => m.GetAllDepartmentMembersUnlimitedAsync(Dept)).ReturnsAsync(() => new List<DepartmentMember> { _member });
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetAllUsersForDepartment(Dept, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = Person, Email = "person@example.com" } });
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).ReturnsAsync(true);
			_config = new DepartmentSsoConfig { DepartmentId = Dept, DepartmentSsoConfigId = "cfg", IsEnabled = true };
			_service = new DepartmentSsoService(Mock.Of<IDepartmentSsoConfigRepository>(), Mock.Of<IDepartmentSecurityPolicyRepository>(), _members.Object, _departments.Object,
				Mock.Of<IUserProfileService>(), Mock.Of<IEncryptionService>(), new InMemoryCacheProvider(), Mock.Of<IExternalIdentityLinkService>(), Mock.Of<ILimitsService>(),
				Mock.Of<Resgrid.Model.Repositories.Queries.IUnitOfWork>(), Mock.Of<IDepartmentDataProtectionPolicyRepository>(),
				new Lazy<IDepartmentDataProtectionService>(() => Mock.Of<IDepartmentDataProtectionService>()), Mock.Of<IUserSessionMfaEvidenceRepository>(), Mock.Of<IAuditLogsRepository>());
		}

		private Task<IdentityUser> SignInAsync(string subject = Subject) => _service.ProvisionOrLinkUserAsync(Dept, new ClaimsPrincipal(new ClaimsIdentity(new[]
		{
			new Claim(ClaimTypes.NameIdentifier, subject), new Claim(ClaimTypes.Email, "person@example.com"), new Claim("email_verified", "true")
		}, "idp")), _config, "SSO1");

		private void VerifyNotLinked()
		{
			_member.ExternalSsoId.Should().BeNull();
			_members.Verify(m => m.SaveOrUpdateAsync(It.IsAny<DepartmentMember>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task An_asserted_email_does_not_link_a_shared_account()
		{
			(await SignInAsync()).Should().BeNull();

			VerifyNotLinked();
		}

		[Test]
		public async Task An_account_only_this_department_uses_still_links_by_verified_email()
		{
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).ReturnsAsync(false);

			(await SignInAsync()).Id.Should().Be(Person);

			_member.ExternalSsoId.Should().Be(Subject);
		}

		[Test]
		public async Task The_owners_permission_links_it_once_and_the_link_then_keeps_working()
		{
			(await _service.AllowSharedAccountLinkAsync(Dept, Person)).Should().BeTrue();

			(await SignInAsync()).Id.Should().Be(Person);
			(await SignInAsync()).Id.Should().Be(Person, "a linked account signs in by its subject, not by email");

			_member.ExternalSsoId = null; // unlinked again: the permission was used up
			(await SignInAsync("another-subject")).Should().BeNull();
			_member.ExternalSsoId.Should().BeNull();
		}

		[Test]
		public async Task Permission_for_another_department_does_not_help()
		{
			await _service.AllowSharedAccountLinkAsync(Dept + 1, Person);

			(await SignInAsync()).Should().BeNull();
			VerifyNotLinked();
		}
	}
}
