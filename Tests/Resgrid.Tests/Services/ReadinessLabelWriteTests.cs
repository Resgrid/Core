using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>Scan label writes and reads (PR #595 review): the audit commits with the write, retired rows never fill the list page, codes come from the URL path.</summary>
	[TestFixture]
	public class ReadinessLabelWriteTests
	{
		private const int Department = 41;
		private InMemoryReadinessRows _rows;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IUnitOfWork> _uow;

		[SetUp]
		public void SetUp()
		{
			_rows = new InMemoryReadinessRows();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog l, CancellationToken _, bool _) => l);
			_uow = new Mock<IUnitOfWork>();
		}

		/// <summary>Runs a callback when the department lock is taken: a create that commits in between, after the early limit check.</summary>
		private sealed class LockHookRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			public Action OnLock;
			public LockHookRows(InMemoryReadinessRows inner) { _inner = inner; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow => _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) { OnLock?.Invoke(); OnLock = null; return _inner.LockDepartmentAsync(departmentId); }
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		private ReadinessLabelService Service(IReadinessRowRepository rows = null)
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int department, bool _) => new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == "admin" });
			departments.Setup(d => d.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool _) => new Department { DepartmentId = id, ManagingUserId = "owner" });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<PersonnelRole>());
			return new ReadinessLabelService(rows ?? _rows, departments.Object, new Mock<IPermissionsService>().Object, new Mock<IDepartmentGroupsService>().Object, roles.Object, _audit.Object,
				new Mock<IInventoryAuthorizationService>().Object, _uow.Object);
		}

		[Test]
		public void A_code_is_read_from_the_url_path_never_from_its_query()
		{
			ReadinessLabelService.NormalizeCode("https://app.example.org/r/ABCDEF1234?next=/r/ZZZZZZZZZZ").Should().Be("ABCDEF1234");
			ReadinessLabelService.NormalizeCode("https://app.example.org/r/ABCDEF1234#/r/ZZZZZZZZZZ").Should().Be("ABCDEF1234");
			ReadinessLabelService.NormalizeCode("/r/abcde-f1234/").Should().Be("ABCDEF1234");
			ReadinessLabelService.NormalizeCode("ABCDE F1234").Should().Be("ABCDEF1234", "a bare code is still accepted");
		}

		[Test]
		public async Task The_label_and_its_audit_commit_together()
		{
			var service = Service();
			var label = await service.CreateAsync(Department, "admin", ReadinessLabelTarget.InventoryAsset, Guid.NewGuid().ToString("D"), "EXT-0042");
			_uow.Verify(u => u.CommitChanges(), Times.Once());
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("audit store down"));
			await FluentActions.Awaiting(() => service.RetireAsync(Department, "admin", label.Id)).Should().ThrowAsync<InvalidOperationException>();
			_uow.Verify(u => u.DiscardChanges(), Times.Once(), "a failed audit rolls the retirement back");
			_uow.Verify(u => u.CommitChanges(), Times.Once());
		}

		[Test]
		public async Task The_label_limit_is_counted_again_under_the_department_lock()
		{
			var target = Guid.NewGuid().ToString("D");
			ReadinessLabel Label(string code) => new ReadinessLabel
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = DateTime.UtcNow, Code = code, TargetType = (int)ReadinessLabelTarget.InventoryAsset, TargetId = target
			};
			for (var i = 0; i < ReadinessLabelService.MaxLabelsPerTarget - 1; i++) _rows.Rows.Add(Label("L" + i.ToString("D9")));
			// Another create commits the 20th label after this one passed its early check and before it takes the lock.
			var rows = new LockHookRows(_rows) { OnLock = () => _rows.Rows.Add(Label("RACE000001")) };
			(await FluentActions.Awaiting(() => Service(rows).CreateAsync(Department, "admin", ReadinessLabelTarget.InventoryAsset, target, "EXT-0042"))
				.Should().ThrowAsync<ReadinessLabelException>()).Which.Code.Should().Be("TooManyLabels");
			_rows.Rows.OfType<ReadinessLabel>().Count(l => l.TargetId == target).Should().Be(ReadinessLabelService.MaxLabelsPerTarget, "the limit holds against the concurrent create");
			_uow.Verify(u => u.CommitChanges(), Times.Never());
		}

		[Test]
		public async Task A_retirement_that_committed_first_is_kept_and_not_audited_again()
		{
			var label = await Service().CreateAsync(Department, "admin", ReadinessLabelTarget.InventoryAsset, Guid.NewGuid().ToString("D"), "EXT-0042");
			_audit.Invocations.Clear();
			var retiredOn = DateTime.UtcNow.AddMinutes(-1);
			// Another administrator retires the label after this request read it as active, before this one takes the lock.
			var rows = new LockHookRows(_rows)
			{
				OnLock = () => { var stored = _rows.Rows.OfType<ReadinessLabel>().Single(l => l.Id == label.Id); stored.RetiredOn = retiredOn; stored.RetiredBy = "other-admin"; }
			};
			await Service(rows).RetireAsync(Department, "admin", label.Id);
			var after = _rows.Rows.OfType<ReadinessLabel>().Single(l => l.Id == label.Id);
			after.RetiredBy.Should().Be("other-admin", "the first retirement keeps who retired it");
			after.RetiredOn.Should().Be(retiredOn);
			_audit.Verify(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never(), "the first retirement's audit entry is the only one");
		}

		[Test]
		public async Task Active_labels_past_two_thousand_retired_ones_are_still_listed()
		{
			var target = Guid.NewGuid().ToString("D");
			for (var i = 0; i < 2000; i++)
				_rows.Rows.Add(new ReadinessLabel
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = DateTime.UtcNow.AddDays(-10), Code = "R" + i.ToString("D9"),
					TargetType = (int)ReadinessLabelTarget.InventoryAsset, TargetId = target, RetiredOn = DateTime.UtcNow.AddDays(-5)
				});
			_rows.Rows.Add(new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = DateTime.UtcNow, Code = "ACTIVE0001", TargetType = (int)ReadinessLabelTarget.InventoryAsset, TargetId = target });
			var service = Service();
			(await service.ListAsync(Department)).Select(l => l.Code).Should().Equal("ACTIVE0001");
			(await service.ListAsync(Department, ReadinessLabelTarget.InventoryAsset)).Select(l => l.Code).Should().Equal("ACTIVE0001");
			(await service.ListAsync(Department, ReadinessLabelTarget.InventoryAsset, target)).Select(l => l.Code).Should().Equal("ACTIVE0001");
			(await service.ListAsync(Department, includeRetired: true)).Should().HaveCount(2000, "the retired rows fill the page only when asked for");
		}

		[Test]
		public async Task Every_active_checkpoint_label_is_listed_past_one_page()
		{
			var created = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
			for (var i = 0; i < 2001; i++)
				_rows.Rows.Add(new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = created.AddSeconds(i), Code = "C" + i.ToString("D9"), TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint });

			var active = await Service().ListAsync(Department, ReadinessLabelTarget.FireWatchCheckpoint);

			active.Should().HaveCount(2001, "a watch start offers every active checkpoint label, not the oldest 2,000");
			active.Select(l => l.Id).Should().OnlyHaveUniqueItems();
		}
	}
}
