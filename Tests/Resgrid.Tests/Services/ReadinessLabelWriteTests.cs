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

		private ReadinessLabelService Service()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int department, bool _) => new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == "admin" });
			departments.Setup(d => d.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool _) => new Department { DepartmentId = id, ManagingUserId = "owner" });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<PersonnelRole>());
			return new ReadinessLabelService(_rows, departments.Object, new Mock<IPermissionsService>().Object, new Mock<IDepartmentGroupsService>().Object, roles.Object, _audit.Object,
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
	}
}
