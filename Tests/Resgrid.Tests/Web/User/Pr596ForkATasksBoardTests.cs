using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Tasks;

namespace Resgrid.Tests.Web.User
{
	/// <summary>PR #596 review round 2, fork A: the "needs an owner" tile drills to one paged service read with the owner predicate (no scan of
	/// the first open tasks), so a match past any scan window is listed and paged like every other board filter.</summary>
	public partial class TasksControllerTests
	{
		[Test]
		public async Task Board_needs_an_owner_filter_asks_the_service_for_the_tiles_set_one_page_at_a_time()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true };
			M<IDepartmentTasksService>().Setup(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q => q.OwnerInactiveOnly)))
				.ReturnsAsync(new DepartmentTaskPage { Items = { new DepartmentTaskSummary { Id = "t-501", OwnerInactive = true } }, Total = 26 });
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter { NeedsOwner = true, Page = 1 }));

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TaskBoardView>().Subject;
			model.Page.Items.Single().Id.Should().Be("t-501");
			model.Page.Total.Should().Be(26);
			model.Page.Skip.Should().Be(TasksController.BoardPageSize);
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskQuery>()), Times.Once, "one read: nothing is scanned");
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q =>
				q.Lane == DepartmentTaskLanes.Board && q.OwnerInactiveOnly && q.Skip == TasksController.BoardPageSize && q.Take == TasksController.BoardPageSize)), Times.Once);
		}
	}
}
