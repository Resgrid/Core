using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftTimeOff;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts SM4 time off on the web (PR #599 review): the approval queue is read once per request, a failed upload after the request was
	/// saved lands on the request, an oversized document is an upload error and not a refusal, chain links show only to readers the approvals
	/// engine admits, My time off reads every saved request ahead, hours never read "7,5" as 75, a lost policy scope says so, and dates the
	/// pages cannot represent fall back instead of overflowing.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ShiftTimeOffControllerTests
	{
		private const int DepartmentId = 52;
		private const string Me = "me-1";
		private const string Other = "member-2";

		private static readonly Department Department = new Department { DepartmentId = DepartmentId, Name = "Station 52", TimeZone = "Eastern Standard Time" };

		private Dictionary<Type, Mock> _mocks;
		private DefaultHttpContext _http;
		private CultureInfo _culture;
		private CultureInfo _uiCulture;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentCulture;
			_uiCulture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

			_mocks = new Dictionary<Type, Mock>();
			M<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTimeOff.ShiftTimeOff>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			M<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTimeOff.ShiftTimeOff>>().Setup(x => x[It.IsAny<string>(), It.IsAny<object[]>()])
				.Returns((string key, object[] _) => new LocalizedString(key, key));
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Department);
			M<ITimeOffService>().Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			M<ITimeOffService>().Setup(x => x.GetTypesAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 4, DepartmentId = DepartmentId, Name = "Vacation" }
			});
			M<ITimeOffService>().Setup(x => x.GetPoliciesAsync(DepartmentId)).ReturnsAsync(new List<TimeOffPolicy>());
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			CultureInfo.CurrentCulture = _culture;
			CultureInfo.CurrentUICulture = _uiCulture;
		}

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}
			return (Mock<T>)mock;
		}

		private ShiftTimeOffController Build(bool admin = false, string method = "GET")
		{
			var constructor = typeof(ShiftTimeOffController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}
				return mock.Object;
			}).ToArray();

			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, Me), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString(CultureInfo.InvariantCulture)) };
			if (admin)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			_http.Request.Method = method;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			var controller = (ShiftTimeOffController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		/// <summary>What the action filter does before every page but Download (the Shifts module switch itself is the service locator's).</summary>
		private static async Task PrepareShell(ShiftTimeOffController controller)
		{
			var shell = typeof(ShiftTimeOffController).GetMethod("ShellAsync", BindingFlags.Instance | BindingFlags.NonPublic);
			controller.ViewData[ShiftTimeOffController.ShellKey] = await (Task<TimeOffShellView>)shell.Invoke(controller, null);
		}

		private static TimeOffRequest ChainRequest(int id, int approvalRequestId) => new TimeOffRequest
		{
			TimeOffRequestId = id, DepartmentId = DepartmentId, UserId = Other, TimeOffTypeId = 4, State = (int)TimeOffRequestStates.Pending,
			StartsOnUtc = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
			Hours = 8m, SubmittedOn = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
			ApprovalMode = (int)TimeOffApprovalModes.ApprovalChain, ApprovalRequestId = approvalRequestId
		};

		private static Mock<IFormFile> File(long length)
		{
			var file = new Mock<IFormFile>();
			file.SetupGet(x => x.Length).Returns(length);
			file.SetupGet(x => x.FileName).Returns("note.pdf");
			file.SetupGet(x => x.ContentType).Returns("application/pdf");
			file.Setup(x => x.CopyToAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
			return file;
		}

		private void SetUpSubmittableType()
		{
			M<ITimeOffService>().Setup(x => x.GetTypeAsync(DepartmentId, 4)).ReturnsAsync(new TimeOffType { TimeOffTypeId = 4, DepartmentId = DepartmentId, Name = "Vacation" });
			M<ITimeOffService>().Setup(x => x.PreviewAsync(It.IsAny<TimeOffSubmitInput>())).ReturnsAsync(new TimeOffPreview { Refusal = TimeOffRefusals.None, Hours = 8m });
		}

		private static TimeOffRequestInput Form() => new TimeOffRequestInput { TimeOffTypeId = 4, StartDate = "2026-12-21", EndDate = "2026-12-21" };

		// ---------------------------------------------------------------- the approval queue (CodeRabbit 866)

		[Test]
		public async Task Approvals_reuses_the_queue_the_shell_read_for_its_badge()
		{
			M<ITimeOffService>().Setup(x => x.GetApprovalQueueAsync(DepartmentId, Me)).ReturnsAsync(new List<TimeOffRequest> { ChainRequest(7, 70) });
			M<ITimeOffService>().Setup(x => x.GetActorAsync(DepartmentId, Me)).ReturnsAsync(new TimeOffActor { UserId = Me });
			var controller = Build();
			await PrepareShell(controller);

			var result = await controller.Approvals();

			((TimeOffApprovalsView)((ViewResult)result).Model).Rows.Should().ContainSingle();
			M<ITimeOffService>().Verify(x => x.GetApprovalQueueAsync(DepartmentId, Me), Times.Once);
		}

		// ---------------------------------------------------------------- chain links (Approvals.cshtml 72-75)

		[Test]
		public async Task An_approver_the_chain_does_not_admit_gets_no_link_to_the_approvals_page()
		{
			M<ITimeOffService>().Setup(x => x.GetApprovalQueueAsync(DepartmentId, Me)).ReturnsAsync(new List<TimeOffRequest> { ChainRequest(7, 70), ChainRequest(8, 80) });
			M<ITimeOffService>().Setup(x => x.GetActorAsync(DepartmentId, Me)).ReturnsAsync(new TimeOffActor { UserId = Me });
			M<IApprovalChainService>().Setup(x => x.CanViewAsync(DepartmentId, 70, Me, false)).ReturnsAsync(false);
			M<IApprovalChainService>().Setup(x => x.CanViewAsync(DepartmentId, 80, Me, false)).ReturnsAsync(true);
			var controller = Build();
			await PrepareShell(controller);

			var rows = ((TimeOffApprovalsView)((ViewResult)await controller.Approvals()).Model).Rows;

			rows.Single(r => r.TimeOffRequestId == 7).CanOpenApproval.Should().BeFalse("the approvals engine answers this reader with a 404");
			rows.Single(r => r.TimeOffRequestId == 8).CanOpenApproval.Should().BeTrue();
			// The queue asks the visibility check only, never for the full approval page (signature state, subject, steps) per row.
			M<IApprovalChainService>().Verify(x => x.GetViewAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_department_admin_always_gets_the_link_without_asking_the_engine()
		{
			M<ITimeOffService>().Setup(x => x.GetApprovalQueueAsync(DepartmentId, Me)).ReturnsAsync(new List<TimeOffRequest> { ChainRequest(7, 70) });
			M<ITimeOffService>().Setup(x => x.GetActorAsync(DepartmentId, Me)).ReturnsAsync(new TimeOffActor { UserId = Me, IsDepartmentAdmin = true });
			var controller = Build(admin: true);
			await PrepareShell(controller);

			var rows = ((TimeOffApprovalsView)((ViewResult)await controller.Approvals()).Model).Rows;

			rows.Single().CanOpenApproval.Should().BeTrue();
			M<IApprovalChainService>().Verify(x => x.CanViewAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task The_request_page_hides_the_chain_link_from_a_reader_the_engine_does_not_admit()
		{
			var request = ChainRequest(7, 70);
			M<ITimeOffService>().Setup(x => x.GetRequestViewAsync(DepartmentId, 7, Me)).ReturnsAsync(new TimeOffRequestView { Request = request, ApprovalRequestId = 70 });
			M<IApprovalChainService>().Setup(x => x.CanViewAsync(DepartmentId, 70, Me, false)).ReturnsAsync(false);

			var model = (TimeOffDetailView)((ViewResult)await Build().Detail(7)).Model;

			model.View.ApprovalRequestId.Should().Be(70, "the page still says the chain routes it");
			model.ShowApprovalLink.Should().BeFalse();
		}

		// ---------------------------------------------------------------- the document on Send (CodeRabbit 566, 609)

		[Test]
		public async Task An_oversized_document_is_an_upload_error_and_the_request_can_still_be_sent()
		{
			SetUpSubmittableType();
			var controller = Build(method: "POST");

			var result = await controller.Submit(Form(), File(TimeOffRequestFile.MaxBytes + 1L).Object, CancellationToken.None);

			var view = (ViewResult)result;
			view.ViewName.Should().Be("Review");
			var model = (TimeOffReviewView)view.Model;
			model.Refusal.Should().BeNull("a refusal hides the file picker and Send");
			model.UploadError.Should().Be("ErrorFileTooLarge");
			M<ITimeOffService>().Verify(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_document_that_fails_after_the_request_was_saved_lands_on_the_request_with_the_error()
		{
			SetUpSubmittableType();
			M<ITimeOffService>().Setup(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(TimeOffResult.Ok(new TimeOffRequest { TimeOffRequestId = 33, UserId = Me, State = (int)TimeOffRequestStates.Pending }));
			M<ITimeOffService>().Setup(x => x.AttachFileAsync(DepartmentId, 33, Me, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("storage is down"));
			var controller = Build(method: "POST");

			var result = await controller.Submit(Form(), File(1024).Object, CancellationToken.None);

			var redirect = (RedirectToActionResult)result;
			redirect.ActionName.Should().Be("Detail");
			redirect.RouteValues["id"].Should().Be(33);
			controller.TempData[ShiftTimeOffController.ErrorKey].Should().Be("AttachFailedAfterSubmit", "only the upload is retried, not a second request");
			controller.TempData[ShiftTimeOffController.MessageKey].Should().Be("SubmittedPending");
			M<ITimeOffService>().Verify(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		// ---------------------------------------------------------------- My time off (CodeRabbit 294)

		[Test]
		public async Task My_time_off_reads_every_saved_request_ahead()
		{
			M<ITimeOffService>().Setup(x => x.GetMemberRequestsAsync(DepartmentId, Me, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<TimeOffRequest>());

			await Build().Index();

			M<ITimeOffService>().Verify(x => x.GetMemberRequestsAsync(DepartmentId, Me, It.IsAny<DateTime>(), ShiftTimeOffController.IndexFutureEndUtc), Times.Once);
			ShiftTimeOffController.IndexFutureEndUtc.Year.Should().Be(9999, "requests may be up to 3660 days long and recorded ones have no advance limit");
		}

		// ---------------------------------------------------------------- policy hours and scope (CodeRabbit 1306, 1389)

		[TestCase("7,5")]
		[TestCase("1,000")]
		public async Task Auto_approve_hours_never_read_a_comma_as_a_group_separator(string hours)
		{
			M<ITimeOffService>().Setup(x => x.GetBlackoutsAsync(DepartmentId)).ReturnsAsync(new List<TimeOffBlackout>());

			var result = await Build(admin: true, method: "POST").SavePolicy(new TimeOffPolicyInput { AutoApproveMaxHours = hours }, CancellationToken.None);

			((TimeOffPoliciesView)((ViewResult)result).Model).Error.Should().Be("ErrorHoursNumber");
			M<ITimeOffService>().Verify(x => x.SavePolicyAsync(It.IsAny<TimeOffPolicy>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Auto_approve_hours_read_a_comma_decimal_in_a_culture_that_writes_one()
		{
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
			TimeOffPolicy saved = null;
			M<ITimeOffService>().Setup(x => x.SavePolicyAsync(It.IsAny<TimeOffPolicy>(), Me, It.IsAny<CancellationToken>()))
				.Callback<TimeOffPolicy, string, CancellationToken>((p, _, _) => saved = p)
				.ReturnsAsync((TimeOffPolicy p, string _, CancellationToken _) => { p.TimeOffPolicyId = 5; return p; });

			await Build(admin: true, method: "POST").SavePolicy(new TimeOffPolicyInput { AutoApproveMaxHours = "7,5" }, CancellationToken.None);

			saved.AutoApproveMaxHours.Should().Be(7.5m);
		}

		[Test]
		public async Task A_new_policy_that_loses_its_scope_to_another_save_says_the_scope_is_taken()
		{
			M<ITimeOffService>().Setup(x => x.GetBlackoutsAsync(DepartmentId)).ReturnsAsync(new List<TimeOffBlackout>());
			M<ITimeOffService>().SetupSequence(x => x.GetPoliciesAsync(DepartmentId))
				.ReturnsAsync(new List<TimeOffPolicy>())
				.ReturnsAsync(new List<TimeOffPolicy> { new TimeOffPolicy { TimeOffPolicyId = 9, DepartmentId = DepartmentId } })
				.ReturnsAsync(new List<TimeOffPolicy> { new TimeOffPolicy { TimeOffPolicyId = 9, DepartmentId = DepartmentId } });
			M<ITimeOffService>().Setup(x => x.SavePolicyAsync(It.IsAny<TimeOffPolicy>(), Me, It.IsAny<CancellationToken>())).ReturnsAsync((TimeOffPolicy)null);

			var result = await Build(admin: true, method: "POST").SavePolicy(new TimeOffPolicyInput(), CancellationToken.None);

			((TimeOffPoliciesView)((ViewResult)result).Model).Error.Should().Be("ErrorPolicyScopeTaken");
		}

		// ---------------------------------------------------------------- dates the pages cannot represent

		[Test]
		public async Task A_request_on_the_last_representable_day_is_refused_as_unreadable_dates_not_an_overflow()
		{
			M<ITimeOffService>().Setup(x => x.GetTypeAsync(DepartmentId, 4)).ReturnsAsync(new TimeOffType { TimeOffTypeId = 4, DepartmentId = DepartmentId, Name = "Vacation" });
			M<ITimeOffService>().Setup(x => x.EnsureDefaultTypesAsync(DepartmentId, Me, It.IsAny<CancellationToken>())).ReturnsAsync(new List<TimeOffType>());

			var result = await Build(method: "POST").Review(new TimeOffRequestInput { TimeOffTypeId = 4, StartDate = "9999-12-31", EndDate = "9999-12-31" });

			var view = (ViewResult)result;
			view.ViewName.Should().Be("New");
			((TimeOffNewView)view.Model).Error.Should().Be("ErrorDates");
			M<ITimeOffService>().Verify(x => x.PreviewAsync(It.IsAny<TimeOffSubmitInput>()), Times.Never);
		}

		[Test]
		public async Task Employees_off_falls_back_to_the_default_window_for_a_date_it_cannot_show()
		{
			M<ITimeOffService>().Setup(x => x.GetEmployeesOffAsync(DepartmentId, Me, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<TimeOffOffEntry>());

			var result = await Build().Off(DateTime.MaxValue.Date, null);

			var model = (TimeOffOffView)((ViewResult)result).Model;
			model.Error.Should().Be("ErrorDates");
			var today = DateTime.UtcNow.Date;
			M<ITimeOffService>().Verify(x => x.GetEmployeesOffAsync(DepartmentId, Me, It.Is<DateTime>(d => Math.Abs((d - today).TotalDays) <= 1), It.IsAny<DateTime>()), Times.Once);
		}
	}
}
