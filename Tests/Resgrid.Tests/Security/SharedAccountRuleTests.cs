using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// One rule says whether an account belongs to more than one department: its password, sign-in email, phones and name are then
	/// the person's alone, never one administrator's.
	/// </summary>
	[TestFixture]
	public class SharedAccountRuleTests
	{
		private const int Dept = 12;
		private const string Person = "person-1";

		private List<DepartmentMember> _memberships;
		private Mock<IDepartmentMembersRepository> _members;
		private Mock<IUsersService> _users;
		private DepartmentsService _service;

		[SetUp]
		public void SetUp()
		{
			_memberships = new List<DepartmentMember> { new DepartmentMember { DepartmentId = Dept, UserId = Person } };
			_members = new Mock<IDepartmentMembersRepository>();
			_members.Setup(m => m.GetAllDepartmentMemberByUserIdAsync(Person)).ReturnsAsync(() => _memberships);
			_users = new Mock<IUsersService>();
			_users.SetupGet(u => u.AdminRoleId).Returns("role-admin");
			_users.SetupGet(u => u.AffiliateRoleId).Returns("role-affiliate");
			_service = new DepartmentsService(Mock.Of<IDepartmentsRepository>(), _members.Object, Mock.Of<ISubscriptionsService>(), Mock.Of<IDepartmentCallEmailsRepository>(),
				Mock.Of<IDepartmentCallPruningRepository>(), Mock.Of<ICacheProvider>(), _users.Object, Mock.Of<IDepartmentSettingsService>(),
				Mock.Of<IUserProfileService>(), Mock.Of<ILimitsService>(), Mock.Of<IEventAggregator>(), Mock.Of<IIdentityRepository>(), Mock.Of<IDepartmentCallPruningRepository>());
		}

		[Test]
		public async Task An_account_only_this_department_uses_is_its_own()
		{
			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).Should().BeFalse();
		}

		[Test]
		public async Task A_live_membership_elsewhere_makes_it_shared()
		{
			_memberships.Add(new DepartmentMember { DepartmentId = 99, UserId = Person });

			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).Should().BeTrue();
		}

		[Test]
		public async Task A_disabled_membership_elsewhere_still_counts_but_a_removed_one_does_not()
		{
			var other = new DepartmentMember { DepartmentId = 99, UserId = Person, IsDisabled = true };
			_memberships.Add(other);
			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).Should().BeTrue("the other department can enable them again");

			other.IsDeleted = true;
			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).Should().BeFalse();
		}

		[TestCase("role-admin")]
		[TestCase("role-affiliate")]
		public async Task A_system_account_is_never_one_departments(string role)
		{
			_users.Setup(u => u.IsUserInRole(Person, role)).Returns(true);

			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).Should().BeTrue();
		}

		[TestCase(null)]
		[TestCase(" ")]
		public async Task No_account_counts_as_shared(string userId)
		{
			(await _service.IsAccountSharedOutsideDepartmentAsync(Dept, userId)).Should().BeTrue("an unknown account gets no rights");
		}
	}
}
