using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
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
			_repository.Setup(r => r.UpdatePermissionActionAsync(DepartmentId, (int)PermissionTypes.CreateCall, (int)PermissionActions.Everyone, (bool?)true, "admin", It.IsAny<DateTime>())).ReturnsAsync(1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.CreateCall)).ReturnsAsync(stored);

			var saved = await _service.SetPermissionActionAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.Everyone, "stale", true, true);

			saved.Should().BeSameAs(stored, "the reply is the row as stored, with the roles another save may have written");
			_repository.Verify(r => r.UpdatePermissionDataAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never, "the stale roles are never written");
		}

		[Test]
		public async Task A_roles_save_on_an_existing_row_changes_only_the_roles_column()
		{
			var stored = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.CreateCall, Action = (int)PermissionActions.DepartmentAdminsOnly, Data = "9" };
			_repository.Setup(r => r.UpdatePermissionDataAsync(DepartmentId, (int)PermissionTypes.CreateCall, "9", (bool?)false, "admin", It.IsAny<DateTime>())).ReturnsAsync(1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.CreateCall)).ReturnsAsync(stored);

			var saved = await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.Everyone, "9", false, false);

			saved.Action.Should().Be((int)PermissionActions.DepartmentAdminsOnly, "the action read before a concurrent action save is never written back");
			_repository.Verify(r => r.UpdatePermissionActionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_row_saved_for_the_first_time_is_written_whole_with_the_other_controls_value()
		{
			Permission inserted = null;
			_repository.Setup(r => r.UpdatePermissionDataAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(0);
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((Permission p, CancellationToken _, bool __) => inserted = p).ReturnsAsync((Permission p, CancellationToken _, bool __) => p);

			var saved = await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.CreateCall, PermissionActions.DepartmentAndGroupAdmins, "3", null, true);

			inserted.Should().NotBeNull();
			inserted.Action.Should().Be((int)PermissionActions.DepartmentAndGroupAdmins);
			inserted.Data.Should().Be("3");
			inserted.LockToGroup.Should().BeTrue();
			saved.Should().BeSameAs(inserted);
		}

		[Test]
		public async Task A_first_save_that_finds_the_row_a_concurrent_first_save_inserted_changes_only_its_own_column()
		{
			// PR #595: with no row, the roles save fell back to a whole-row save; if the action save inserted the row in between, that whole-row
			// save replaced the action the other request had just stored with this request's default.
			var stored = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.RecordInventoryUsage, Action = (int)PermissionActions.DepartmentAdminsOnly };
			var updates = 0;
			_repository.Setup(r => r.UpdatePermissionDataAsync(DepartmentId, (int)PermissionTypes.RecordInventoryUsage, "4", null, "admin", It.IsAny<DateTime>()))
				.ReturnsAsync(() => ++updates == 1 ? 0 : 1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.RecordInventoryUsage)).ReturnsAsync(stored);

			var saved = await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.RecordInventoryUsage, PermissionActions.Everyone, "4", null, false);

			updates.Should().Be(2, "the scoped update runs again once the row exists");
			saved.Action.Should().Be((int)PermissionActions.DepartmentAdminsOnly);
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never, "the other request's action is never overwritten");
		}

		[Test]
		public async Task A_first_save_inserts_its_new_row_without_reading_again_so_a_row_inserted_meanwhile_is_never_overwritten()
		{
			// PR #595 round 5: the fallback for a missing row was the whole-row save, which read the row again. A concurrent first save that
			// inserted the row between the two reads had that row's action overwritten with this request's default (an administrators-only
			// restriction widened to Everyone, silently). The fallback now inserts a new row and never writes a row it did not create.
			var concurrent = new Permission { PermissionId = 77, DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.RecordInventoryUsage, Action = (int)PermissionActions.DepartmentAdminsOnly };
			var reads = 0;
			_repository.Setup(r => r.UpdatePermissionDataAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(0);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.RecordInventoryUsage)).ReturnsAsync(() => ++reads == 1 ? null : concurrent);
			Permission written = null;
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((Permission p, CancellationToken _, bool __) => written = p).ReturnsAsync((Permission p, CancellationToken _, bool __) => p);

			await _service.SetPermissionRolesAsync(DepartmentId, "admin", PermissionTypes.RecordInventoryUsage, PermissionActions.Everyone, "4", null, false);

			written.Should().NotBeNull();
			written.Should().NotBeSameAs(concurrent, "the row the other request inserted is never written by this one");
			written.PermissionId.Should().Be(0, "the fallback inserts a new row");
			concurrent.Action.Should().Be((int)PermissionActions.DepartmentAdminsOnly);
			reads.Should().Be(1, "the new-row path does not read the row again");
		}

		[Test]
		public async Task A_scoped_save_without_a_posted_lock_keeps_the_stored_lock_and_a_new_row_uses_the_screen_lock()
		{
			_repository.Setup(r => r.UpdatePermissionActionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool?>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(0);
			Permission inserted = null;
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Permission>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((Permission p, CancellationToken _, bool __) => inserted = p).ReturnsAsync((Permission p, CancellationToken _, bool __) => p);

			await _service.SetPermissionActionAsync(DepartmentId, "admin", PermissionTypes.DeleteCall, PermissionActions.DepartmentAndGroupAdmins, null, null, true);

			_repository.Verify(r => r.UpdatePermissionActionAsync(DepartmentId, (int)PermissionTypes.DeleteCall, (int)PermissionActions.DepartmentAndGroupAdmins, null, "admin", It.IsAny<DateTime>()),
				Times.Once, "the existing-row update keeps whatever lock is stored");
			inserted.LockToGroup.Should().BeTrue("a row saved for the first time takes the lock the screen shows");
		}

		[Test]
		public async Task A_committed_dispatch_login_save_refreshes_chat_access_even_when_reloading_the_row_fails()
		{
			// PR #595 round 6: the row was reloaded before the dispatch chat refresh, so a failed reload after the committed scoped update
			// skipped the refresh and left chat authorization caches stale.
			var channels = new Mock<IChatChannelRepository>();
			channels.Setup(c => c.GetAllByDepartmentIdAsync(DepartmentId, true)).ReturnsAsync(Array.Empty<ChatChannel>());
			var events = new Mock<IEventAggregator>();
			var service = new PermissionsService(_repository.Object, Mock.Of<IUsersService>(), Mock.Of<IDepartmentGroupsService>(),
				new Lazy<IChatChannelRepository>(() => channels.Object), new Lazy<IChatPermissionService>(() => Mock.Of<IChatPermissionService>()), events.Object);
			_repository.Setup(r => r.UpdatePermissionActionAsync(DepartmentId, (int)PermissionTypes.DispatchAppLogin, It.IsAny<int>(), It.IsAny<bool?>(), "admin", It.IsAny<DateTime>())).ReturnsAsync(1);
			_repository.Setup(r => r.GetPermissionByDepartmentTypeAsync(DepartmentId, (int)PermissionTypes.DispatchAppLogin)).ThrowsAsync(new InvalidOperationException("read failed"));

			var save = () => service.SetPermissionActionAsync(DepartmentId, "admin", PermissionTypes.DispatchAppLogin, PermissionActions.DepartmentAdminsOnly, null, null, false);

			await save.Should().ThrowAsync<InvalidOperationException>();
			channels.Verify(c => c.GetAllByDepartmentIdAsync(DepartmentId, true), Times.Once, "the refresh runs before the reload");
			events.Verify(e => e.SendMessage(It.IsAny<ChatEventRaised>()), Times.Once);
		}
	}
}
