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
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts plan §12.5 row SM1 "on member removal: feed tokens revoked": removing a member from a department revokes their shift calendar
	/// feed there (by the removing admin) before the membership goes, and a failure to revoke never blocks the removal (the feed also stops on
	/// its own, because a member calendar resolves only for a current member).
	/// </summary>
	[TestFixture]
	public class RosterShareMemberRemovalTests
	{
		private const int Dept = 41;

		private sealed class Removal
		{
			public readonly List<string> Calls = new List<string>();
			public readonly Mock<IRosterShareService> Shares = new Mock<IRosterShareService>();
			public readonly Mock<IDepartmentsService> Departments = new Mock<IDepartmentsService>();
			public DeleteService Service;
		}

		private static Removal Build()
		{
			var r = new Removal();
			r.Shares.Setup(s => s.RevokeForMemberAsync(Dept, "leaver", It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, string __, string actor, CancellationToken ___) => { r.Calls.Add("feeds:" + actor); return 1; });
			r.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			r.Departments.Setup(d => d.DeleteUserAsync(Dept, "leaver", "chief", It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => { r.Calls.Add("membership"); return null; });
			r.Departments.Setup(d => d.GetAllDepartmentsForUserAsync("leaver")).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Dept, UserId = "leaver" }, new DepartmentMember { DepartmentId = Dept + 1, UserId = "leaver" }
			});
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(a => a.CanUserDeleteUserAsync(Dept, "chief", "leaver")).ReturnsAsync(true);
			r.Service = new DeleteService(authorization.Object, r.Departments.Object, Mock.Of<ICallsService>(), Mock.Of<IActionLogsService>(), Mock.Of<IUsersService>(),
				Mock.Of<IUserProfileService>(), Mock.Of<IMessageService>(), Mock.Of<IDepartmentGroupsService>(), Mock.Of<IWorkLogsService>(), Mock.Of<IUserStateService>(),
				Mock.Of<IPersonnelRolesService>(), Mock.Of<IDistributionListsService>(), Mock.Of<IShiftsService>(), Mock.Of<IUnitsService>(), Mock.Of<ICertificationService>(),
				Mock.Of<ILogService>(), Mock.Of<IInventoryService>(), Mock.Of<IEventAggregator>(), Mock.Of<IAddressService>(), Mock.Of<IQueueService>(), Mock.Of<IEmailService>(),
				Mock.Of<IDeleteRepository>(), Mock.Of<IAuditLogsRepository>(), Mock.Of<IScheduledTasksService>(), Mock.Of<IUserSessionService>(),
				Mock.Of<IDepartmentMemberSensitiveDataService>(), Mock.Of<IDepartmentMemberEmergencyContactService>(),
				rosterShareService: r.Shares.Object);
			return r;
		}

		[Test]
		public async Task Removing_a_member_revokes_their_shift_calendar_feed_before_the_membership_goes()
		{
			var r = Build();

			(await r.Service.DeleteUserAsync(Dept, "chief", "leaver")).Should().Be(DeleteUserResults.NoFailure);

			r.Calls.Should().Equal("feeds:chief", "membership");
			r.Shares.Verify(s => s.RevokeForMemberAsync(Dept + 1, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
				"only the department the member leaves");
		}

		[Test]
		public async Task A_failure_revoking_the_feed_does_not_block_the_removal()
		{
			var r = Build();
			r.Shares.Setup(s => s.RevokeForMemberAsync(Dept, "leaver", It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("database"));

			(await r.Service.DeleteUserAsync(Dept, "chief", "leaver")).Should().Be(DeleteUserResults.NoFailure);
			r.Calls.Should().Equal("membership");
		}
	}
}
