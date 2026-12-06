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
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// A shift person, sign-up, staffing entry or notification alert that still named the group blocked its delete
	/// (FK_dbo.ShiftPersons_dbo.DepartmentGroups_GroupId on POST User/Groups/DeleteGroup, 2026-12). The service now clears
	/// those optional references, in the same transaction, before the group row goes.
	/// </summary>
	[TestFixture]
	public class DepartmentGroupsServiceDeleteTests
	{
		private const int DepartmentId = 7;
		private const int GroupId = 42;

		[Test]
		public async Task Deleting_a_group_clears_its_optional_references_before_the_group_row_goes()
		{
			var order = new List<string>();
			var groups = new Mock<IDepartmentGroupsRepository>();
			groups.Setup(g => g.GetGroupByGroupIdAsync(GroupId))
				.ReturnsAsync(new DepartmentGroup { DepartmentGroupId = GroupId, DepartmentId = DepartmentId });
			groups.Setup(g => g.ClearOptionalGroupReferencesAsync(GroupId, DepartmentId, It.IsAny<CancellationToken>()))
				.Callback(() => order.Add("clear references")).ReturnsAsync(3);
			groups.Setup(g => g.DeleteAsync(It.Is<DepartmentGroup>(x => x.DepartmentGroupId == GroupId), It.IsAny<CancellationToken>()))
				.Callback(() => order.Add("delete group")).ReturnsAsync(true);

			var members = new Mock<IDepartmentGroupMembersRepository>();
			members.Setup(m => m.GetAllGroupMembersByGroupIdAsync(GroupId))
				.ReturnsAsync(new[] { new DepartmentGroupMember { DepartmentGroupMemberId = 1, DepartmentGroupId = GroupId, DepartmentId = DepartmentId, UserId = "member" } });
			members.Setup(m => m.DeleteAsync(It.IsAny<DepartmentGroupMember>(), It.IsAny<CancellationToken>()))
				.Callback(() => order.Add("delete member")).ReturnsAsync(true);

			var service = new DepartmentGroupsService(groups.Object, members.Object, Mock.Of<ISubscriptionsService>(), Mock.Of<IAddressService>(),
				Mock.Of<IDepartmentsService>(), Mock.Of<IGeoLocationProvider>(), Mock.Of<IDepartmentSettingsService>(), Mock.Of<IEventAggregator>(),
				Mock.Of<ICacheProvider>(), Mock.Of<IIdentityRepository>(), Mock.Of<IUnitOfWork>());

			(await service.DeleteGroupByIdAsync(GroupId)).Should().BeTrue();

			order.Should().Equal("delete member", "clear references", "delete group");
			groups.Verify(g => g.ClearOptionalGroupReferencesAsync(GroupId, DepartmentId, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_group_that_no_longer_exists_clears_nothing()
		{
			var groups = new Mock<IDepartmentGroupsRepository>();
			var service = new DepartmentGroupsService(groups.Object, Mock.Of<IDepartmentGroupMembersRepository>(), Mock.Of<ISubscriptionsService>(),
				Mock.Of<IAddressService>(), Mock.Of<IDepartmentsService>(), Mock.Of<IGeoLocationProvider>(), Mock.Of<IDepartmentSettingsService>(),
				Mock.Of<IEventAggregator>(), Mock.Of<ICacheProvider>(), Mock.Of<IIdentityRepository>(), Mock.Of<IUnitOfWork>());

			(await service.DeleteGroupByIdAsync(GroupId)).Should().BeFalse();

			groups.Verify(g => g.ClearOptionalGroupReferencesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			groups.Verify(g => g.DeleteAsync(It.IsAny<DepartmentGroup>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
