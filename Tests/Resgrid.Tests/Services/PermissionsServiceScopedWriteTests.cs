using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #595: the Permissions screen's action dropdown and roles picker save through separate endpoints. A whole-row save from one put
	/// back the other's value it had read, so a concurrent save of the other control was silently undone. Each now writes only its own
	/// column of an existing row; a row saved for the first time is still written whole.
	/// </summary>
	[TestFixture]
	public class PermissionsServiceScopedWriteTests
	{
		private const int DepartmentId = 41;
		private Mock<IPermissionsRepository> _repository;
		private PermissionsService _service;

		[SetUp]
		public void SetUp()
		{
			_repository = new Mock<IPermissionsRepository>();
			_service = new PermissionsService(_repository.Object, Mock.Of<IUsersService>(), Mock.Of<IDepartmentGroupsService>());
		}

		[Test]
		public async Task An_action_save_on_an_existing_row_changes_only_the_action_column()
		{
			var stored = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.CreateCall, Action = (int)PermissionActions.Everyone, Data = "3,7" };
			_repository.Setup(r => r.UpdatePermissionActionAsync(DepartmentId, (int)PermissionTypes.CreateCall, (int)PermissionActions.Everyone, true, "admin", It.IsAny<DateTime>())).ReturnsAsync(1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.CreateCall)).ReturnsAsync(stored);

			var saved = await _service.SetPermissionActionAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.Everyone, "stale", true);

			saved.Should().BeSameAs(stored, "the reply is the row as stored, with the roles another save may have written");
			_repository.Verify(r => r.UpdatePermissionDataAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never, "the stale roles are never written");
		}

		[Test]
		public async Task A_roles_save_on_an_existing_row_changes_only_the_roles_column()
		{
			var stored = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.CreateCall, Action = (int)PermissionActions.DepartmentAdminsOnly, Data = "9" };
			_repository.Setup(r => r.UpdatePermissionDataAsync(DepartmentId, (int)PermissionTypes.CreateCall, "9", false, "admin", It.IsAny<DateTime>())).ReturnsAsync(1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.CreateCall)).ReturnsAsync(stored);

			var saved = await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.Everyone, "9", false);

			saved.Action.Should().Be((int)PermissionActions.DepartmentAdminsOnly, "the action read before a concurrent action save is never written back");
			_repository.Verify(r => r.UpdatePermissionActionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_row_saved_for_the_first_time_is_written_whole_with_the_other_controls_value()
		{
			Permission inserted = null;
			_repository.Setup(r => r.UpdatePermissionDataAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(0);
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((Permission p, CancellationToken _, bool __) => inserted = p).ReturnsAsync((Permission p, CancellationToken _, bool __) => p);

			var saved = await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.DepartmentAndGroupAdmins, "3", true);

			inserted.Should().NotBeNull();
			inserted.Action.Should().Be((int)PermissionActions.DepartmentAndGroupAdmins);
			inserted.Data.Should().Be("3");
			inserted.LockToGroup.Should().BeTrue();
			saved.Should().BeSameAs(inserted);
		}
	}
}
