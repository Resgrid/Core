using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Tasks;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Workforce Pro SM10b on the Tasks pages: completion with a photo and the signature route, bulk actions, the recurring tab, the
	/// report downloads and the sourced task form.</summary>
	public partial class TasksControllerTests
	{
		private static IFormFile Upload(string name, string type, byte[] bytes)
		{
			var stream = new MemoryStream(bytes);
			return new FormFile(stream, 0, bytes.Length, "photo", name) { Headers = new HeaderDictionary(), ContentType = type };
		}

		[Test]
		public async Task Complete_sends_the_photo_and_the_session_proof()
		{
			var controller = Build("POST");
			var (result, _) = await Run(controller, () => controller.Complete("t-1", 4, " Replaced ", Upload("after.png", "image/png", new byte[] { 1, 2 }), null, null, CancellationToken.None));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("View");
			M<IDepartmentTasksService>().Verify(x => x.CompleteAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 4, It.Is<DepartmentTaskCompletionInput>(i =>
				i.Note == "Replaced" && i.File.FileName == "after.png" && i.File.Data.Length == 2 && i.Proof.UserId == Me && i.Proof.StepUpVerifiedOnUtc == null), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public void The_L2_completion_route_requires_a_fresh_step_up_and_uploads_are_bounded()
		{
			var signed = typeof(TasksController).GetMethod(nameof(TasksController.CompleteSigned))!;
			var attribute = signed.GetCustomAttribute<Resgrid.Web.Attributes.RequiresRecentTwoFactorAttribute>();
			attribute.Should().NotBeNull();
			attribute!.RequireForOperation.Should().BeTrue();
			attribute.StepUpArea.Should().Be(Resgrid.Model.Security.StepUpArea.Signatures);
			foreach (var name in new[] { nameof(TasksController.Complete), nameof(TasksController.CompleteSigned), nameof(TasksController.Attach) })
				typeof(TasksController).GetMethod(name)!.GetCustomAttribute<RequestSizeLimitAttribute>().Should().NotBeNull(name);
		}

		[Test]
		public async Task Bulk_parses_the_selection_and_reports_partial_failures()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true };
			M<IDepartmentTasksService>().Setup(x => x.BulkAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskBulkInput>()))
				.ReturnsAsync(new DepartmentTaskBulkResult { Succeeded = { "a" }, Failed = { new DepartmentTaskBulkFailure { TaskId = "b", StatusCode = 409, Code = "Conflict" } } });
			var controller = Build("POST");

			var (result, _) = await Run(controller, () => controller.Bulk(new TaskBulkForm { BulkAction = "reassign", Audience = "2:7", Selected = { "a:3", "b:5" } }));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Board");
			M<IDepartmentTasksService>().Verify(x => x.BulkAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskBulkInput>(b =>
				b.Action == (int)DepartmentTaskBulkActions.Reassign && b.AudienceKind == 2 && b.AudienceId == "7" && b.Items.Count == 2 && b.Items[0].TaskId == "a" && b.Items[1].Revision == 5)), Times.Once);
			controller.TempData[TasksController.MessageKey].Should().Be("BulkDone");
			controller.TempData[TasksController.ErrorKey].Should().Be("BulkFailed");
		}

		[Test]
		public async Task Bulk_and_the_recurring_tab_need_a_seated_manager()
		{
			var controller = Build("POST");
			var (result, _) = await Run(controller, () => controller.Bulk(new TaskBulkForm { BulkAction = "cancel", Selected = { "a:1" } }));
			result.Should().BeOfType<RedirectToActionResult>();
			controller.TempData[TasksController.ErrorKey].Should().Be("ErrorPermissionRequired");
			M<IDepartmentTasksService>().Verify(x => x.BulkAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskBulkInput>()), Times.Never);

			var page = Build();
			var (view, _) = await Run(page, () => page.Recurring(false));
			((TaskUnavailableView)((ViewResult)view).Model).StatusCode.Should().Be(403);
		}

		[Test]
		public async Task The_report_downloads_as_csv_and_excel_without_task_text()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true };
			M<IDepartmentTasksService>().Setup(x => x.GetReportAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskReportQuery>())).ReturnsAsync(new DepartmentTaskReport
			{
				Rows = { new DepartmentTaskReportRow { Label = "Jane Smith", Created = 4, Completed = 3, CompletedOnTime = 2, CompletedLate = 1, Overdue = 1 } },
				Total = new DepartmentTaskReportRow { Label = "Total", Created = 4, Completed = 3 }
			});
			var controller = Build();

			var (csv, _) = await Run(controller, () => controller.ReportExport(new TaskReportFilter { From = new DateTime(2026, 11, 1), Until = new DateTime(2026, 11, 28) }, "csv"));
			var file = csv.Should().BeOfType<FileContentResult>().Subject;
			file.ContentType.Should().Be("text/csv");
			file.FileDownloadName.Should().Be("task-completion-20261101-20261128.csv");
			Encoding.UTF8.GetString(file.FileContents).Should().Contain("Jane Smith,4,");

			var (xlsx, _) = await Run(controller, () => controller.ReportExport(new TaskReportFilter(), "xlsx"));
			xlsx.Should().BeOfType<FileContentResult>().Which.ContentType.Should().Be("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
			M<IDepartmentTasksService>().Verify(x => x.GetReportAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskReportQuery>(q =>
				q.FromUtc == new DateTime(2026, 11, 1) && q.UntilUtc == new DateTime(2026, 11, 29) && q.GroupBy == (int)DepartmentTaskReportGroupings.Owner)), Times.Once);
		}

		[Test]
		public async Task A_sourced_task_form_is_prefilled_from_the_source()
		{
			M<IDepartmentTasksService>().Setup(x => x.GetSourceDraftAsync(It.IsAny<DepartmentTaskActor>(), 3, "v-1")).ReturnsAsync(new DepartmentTaskSourceDraft
			{
				SourceKind = 3, SourceRef = "v-1", Title = "Corrective action for violation V-1", DescriptionRedacted = true, SourceLabel = "V-1", DueOn = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc)
			});
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.New(3, "v-1"));

			var view = (TaskEditView)((ViewResult)result).Model;
			view.Input.Title.Should().Be("Corrective action for violation V-1");
			view.Input.Description.Should().BeNull();
			view.SourceDescriptionRedacted.Should().BeTrue();
			view.Input.SourceKind.Should().Be(3);
			view.Input.SourceRef.Should().Be("v-1");

			var post = Build("POST");
			await Run(post, () => post.Save(new TaskFormInput { Title = "Fix exit", Audience = "1:" + Me, SourceKind = 3, SourceRef = "v-1", RequestId = "ignored" }));
			M<IDepartmentTasksService>().Verify(x => x.CreateAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskInput>(i =>
				i.SourceKind == 3 && i.SourceRef == "v-1" && i.CallId == null && i.RequestId == null), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public void The_category_form_maps_the_photo_and_signature_policy()
		{
			var input = TasksController.ToCategoryInput(new TaskCategoryFormInput { Name = "Corrective", CompletionPhotoRequired = true, CompletionSignatureLevel = 2 });
			input.CompletionPhotoRequired.Should().BeTrue();
			input.CompletionSignatureLevel.Should().Be((int)SignatureLevels.StepUp);
			TasksController.ToCategoryInput(new TaskCategoryFormInput { Name = "x", CompletionSignatureLevel = 3 }).CompletionSignatureLevel.Should().BeNull("only L1 and L2 are a member's levels");
		}
	}
}
