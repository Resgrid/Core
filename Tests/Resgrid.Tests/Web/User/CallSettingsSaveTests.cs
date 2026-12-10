using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Departments.CallSettings;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The Call Settings form renders the email format and call numbering, not a POP3 mailbox. Saving it must keep a stored
	/// mailbox (every save used to blank it) and save the numbering.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallSettingsSaveTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "settings-admin";

		private DepartmentCallEmail _stored;
		private DepartmentCallEmail _saved;
		private Mock<ICallNumberingService> _numbering;
		private Mock<ICallRenumberJobService> _jobs;
		private Mock<ICallRenumberJobsRepository> _jobRows;
		private Mock<IAuthorizationService> _authorization;
		private EmailCallUnitDispatchConfig _unitDispatchSaved;
		private DefaultHttpContext _httpContext;
		private DepartmentController _controller;

		[SetUp]
		public void SetUp()
		{
			_stored = new DepartmentCallEmail { DepartmentCallEmailId = 3, DepartmentId = DepartmentId, Hostname = "pop.example.org", Port = 995, UseSsl = true, Username = "cad", Password = "mailbox-secret", FormatType = 1 };
			_saved = null;

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" });
			departments.Setup(d => d.GetDepartmentEmailSettingsAsync(DepartmentId)).ReturnsAsync(() => _stored);
			departments.Setup(d => d.SaveDepartmentEmailSettingsAsync(It.IsAny<DepartmentCallEmail>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((DepartmentCallEmail e, CancellationToken ct) => _saved = e);
			departments.Setup(d => d.SaveDepartmentCallPruningAsync(It.IsAny<DepartmentCallPruning>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((DepartmentCallPruning p, CancellationToken ct) => p);

			_authorization = new Mock<IAuthorizationService>();
			_authorization.Setup(a => a.CanUserModifyDepartmentAsync(UserId, DepartmentId)).ReturnsAsync(true);

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetCallNumberingConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new CallNumberingConfig());
			_unitDispatchSaved = null;
			settings.Setup(s => s.SetEmailCallUnitDispatchConfigAsync(DepartmentId, It.IsAny<EmailCallUnitDispatchConfig>(), It.IsAny<CancellationToken>()))
				.Callback((int id, EmailCallUnitDispatchConfig config, CancellationToken ct) => _unitDispatchSaved = config.Normalized())
				.ReturnsAsync(new DepartmentSetting());
			settings.Setup(s => s.GetEmailCallUnitDispatchConfigAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(() => _unitDispatchSaved ?? new EmailCallUnitDispatchConfig());

			// Unit 77 belongs to another department: a posted id the department does not own is never stored.
			var units = new Mock<IUnitsService>();
			units.Setup(u => u.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = 31, DepartmentId = DepartmentId, Name = "Engine 1" },
				new Unit { UnitId = 32, DepartmentId = DepartmentId, Name = "Rescue 1" },
				new Unit { UnitId = 33, DepartmentId = DepartmentId, Name = "Old Tanker", IsDeleted = true }
			});

			_numbering = new Mock<ICallNumberingService>();
			_numbering.Setup(n => n.GetNextAsync(DepartmentId, It.IsAny<CallNumberingConfig>(), It.IsAny<System.DateTime>()))
				.ReturnsAsync(new CallNumberSequenceStatus { ScopeKey = "26-#", NextSequence = 22, NextNumber = "26-22", Period = CallNumberResetPeriod.Yearly });
			_numbering.Setup(n => n.SaveAsync(DepartmentId, UserId, It.IsAny<CallNumberingUpdate>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CallNumberingSaveResult());

			var localizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Department.Department>>();
			localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			localizer.Setup(l => l[It.IsAny<string>(), It.IsAny<object[]>()]).Returns((string key, object[] args) => new LocalizedString(key, key));

			_httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
				}, "test"))
			};
			// The numbering audit event records the caller's address.
			_httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _httpContext };

			_jobs = new Mock<ICallRenumberJobService>();
			_jobs.Setup(j => j.CanManageAsync(UserId, DepartmentId)).ReturnsAsync(true);
			_jobRows = new Mock<ICallRenumberJobsRepository>();
			_controller = new DepartmentController(departments.Object, Mock.Of<IUsersService>(), Mock.Of<IActionLogsService>(), Mock.Of<IEmailService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IUserProfileService>(), Mock.Of<IDeleteService>(), Mock.Of<IInvitesService>(), _authorization.Object,
				Mock.Of<IAddressService>(), Mock.Of<ISubscriptionsService>(), Mock.Of<ILimitsService>(), Mock.Of<ICallsService>(), settings.Object, units.Object,
				Mock.Of<ICertificationService>(), Mock.Of<INumbersService>(), Mock.Of<IScheduledTasksService>(), Mock.Of<IPersonnelRolesService>(),
				Mock.Of<IEventAggregator>(), Mock.Of<ICustomStateService>(), Mock.Of<ICqrsProvider>(), Mock.Of<IPrinterProvider>(), Mock.Of<IQueueService>(),
				Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(), Mock.Of<IContactsService>(), Mock.Of<ICheckInTimerService>(), Mock.Of<ISecurityPinService>(),
				Mock.Of<IRunCardsService>(), Mock.Of<IFeatureToggleService>(), Mock.Of<IDepartmentProfileMediaService>(),
				localizer.Object, Mock.Of<Resgrid.Model.AiDispatch.IAiDispatchEnrichmentService>(),
				Mock.Of<IProtectedReadService>(), _numbering.Object, Mock.Of<IDocumentNumberingService>(), Mock.Of<IOfflineMapPackService>(), Mock.Of<IStaticMapService>(), Mock.Of<IMapStyleService>(), Mock.Of<IRoutingService>(), Mock.Of<IDepartmentMapProvidersService>(), callRenumberJobService: _jobs.Object, callRenumberJobs: _jobRows.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private void Post(Dictionary<string, StringValues> fields)
		{
			_httpContext.Request.ContentType = "application/x-www-form-urlencoded";
			_httpContext.Request.Form = new FormCollection(fields);
		}

		private static CallSettingsView Model() => new CallSettingsView
		{
			EmailSettings = new DepartmentCallEmail { DepartmentCallEmailId = 3 },
			CallType = 4,
			CallNumberPattern = "FD{YYYY}-{SEQ}",
			CallNumberSequenceWidth = 4,
			CallNumberScopeKey = "26-#"
		};

		[Test]
		public async Task Saving_keeps_a_stored_mailbox_the_form_does_not_render()
		{
			Post(new Dictionary<string, StringValues> { ["EmailSettings.DepartmentCallEmailId"] = "3", ["CallType"] = "4" });

			var result = await _controller.CallSettings(Model(), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_saved.Should().NotBeNull();
			_saved.Hostname.Should().Be("pop.example.org");
			_saved.Password.Should().Be("mailbox-secret");
			_saved.Username.Should().Be("cad");
			_saved.Port.Should().Be(995);
			_saved.UseSsl.Should().BeTrue();
			_saved.FormatType.Should().Be(4, "the email format is on the form and still saves");
		}

		[Test]
		public async Task A_form_that_posts_the_mailbox_still_saves_it()
		{
			Post(new Dictionary<string, StringValues> { ["EmailSettings.Hostname"] = "mail.example.org" });
			var model = Model();
			model.EmailSettings.Hostname = "mail.example.org";
			model.EmailSettings.Port = 110;

			await _controller.CallSettings(model, CancellationToken.None);

			_saved.Hostname.Should().Be("mail.example.org");
			_saved.Port.Should().Be(110);
		}

		[Test]
		public async Task Saving_saves_the_call_numbering_and_shows_what_was_saved()
		{
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.CallNumberNextSequence = 154;

			var result = (ViewResult)await _controller.CallSettings(model, CancellationToken.None);

			_numbering.Verify(n => n.SaveAsync(DepartmentId, UserId, It.Is<CallNumberingUpdate>(u =>
				u.Pattern == "FD{YYYY}-{SEQ}" && u.SequenceWidth == 4 && u.ScopeKey == "26-#" && u.NextSequence == 154), It.IsAny<CancellationToken>()), Times.Once);
			var view = (CallSettingsView)result.Model;
			view.CallNumberNextNumber.Should().Be("26-22");
			view.CallNumberNextSequence.Should().BeNull("a raised number is never left in its box to be resubmitted");
			view.ErrorMessage.Should().BeNull();
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task Refused_numbering_save_preserves_a_matching_pattern_and_revision(bool stale)
		{
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.CallNumberSettingsRevision = "submitted-revision";
			var submittedPattern = model.CallNumberPattern;
			_controller.ModelState.SetModelValue(nameof(CallSettingsView.CallNumberPattern), submittedPattern, submittedPattern);
			_controller.ModelState.MarkFieldValid(nameof(CallSettingsView.CallNumberPattern));
			_numbering.Setup(n => n.SaveAsync(DepartmentId, UserId, It.IsAny<CallNumberingUpdate>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new CallNumberingSaveResult { Stale = stale, PatternRejected = !stale });

			var result = (ViewResult)await _controller.CallSettings(model, CancellationToken.None);
			var view = (CallSettingsView)result.Model;

			result.ViewData["CallNumberPreviewDisabled"].Should().Be(true);
			if (stale)
			{
				view.CallNumberPattern.Should().Be(CallNumberFormat.EffectivePattern(new CallNumberingConfig()));
				view.CallNumberSettingsRevision.Should().Be(CallNumberFormat.Revision(new CallNumberingConfig()));
				_controller.ModelState.Keys.Should().NotContain(nameof(CallSettingsView.CallNumberPattern));
			}
			else
			{
				view.CallNumberPattern.Should().Be(submittedPattern);
				view.CallNumberSettingsRevision.Should().Be("submitted-revision");
			}
		}

		[Test]
		public async Task Saving_selected_email_call_units_keeps_only_the_departments_current_units()
		{
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.EmailCallUnitDispatchMode = (int)EmailCallUnitDispatchModes.SelectedUnits;
			model.EmailCallUnitDispatchUnitIds = new List<int> { 32, 77, 33 };

			var view = (CallSettingsView)((ViewResult)await _controller.CallSettings(model, CancellationToken.None)).Model;

			_unitDispatchSaved.Should().NotBeNull();
			_unitDispatchSaved.GetMode().Should().Be(EmailCallUnitDispatchModes.SelectedUnits);
			_unitDispatchSaved.UnitIds.Should().Equal(new[] { 32 }, "another department's unit and a deleted unit are dropped");
			view.EmailCallUnitDispatchUnitIds.Should().Equal(new[] { 32 }, "the page shows what was stored");
			view.Units.Select(u => u.UnitId).Should().Equal(new[] { 31, 32 }, "the picker lists current units by name");
		}

		[Test]
		public async Task Selected_email_call_units_with_none_of_the_departments_units_is_not_saved()
		{
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.EmailCallUnitDispatchMode = (int)EmailCallUnitDispatchModes.SelectedUnits;
			model.EmailCallUnitDispatchUnitIds = new List<int> { 77 };

			await _controller.CallSettings(model, CancellationToken.None);

			_controller.ModelState.IsValid.Should().BeFalse();
			_controller.ModelState.Keys.Should().Contain(nameof(CallSettingsView.EmailCallUnitDispatchUnitIds));
			_unitDispatchSaved.Should().BeNull("nothing on the form is saved while it has an error");
			_saved.Should().BeNull();
		}

		[Test]
		public async Task Selected_email_call_units_with_nothing_picked_is_a_form_error_not_a_crash()
		{
			// A multi-select with no option picked posts nothing, and the binder can leave the list null.
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.EmailCallUnitDispatchMode = (int)EmailCallUnitDispatchModes.SelectedUnits;
			model.EmailCallUnitDispatchUnitIds = null;

			var view = (CallSettingsView)((ViewResult)await _controller.CallSettings(model, CancellationToken.None)).Model;

			_controller.ModelState.Keys.Should().Contain(nameof(CallSettingsView.EmailCallUnitDispatchUnitIds));
			_unitDispatchSaved.Should().BeNull();
			view.EmailCallUnitDispatchUnitIds.Should().NotBeNull("the page renders the picker from it").And.BeEmpty();
		}

		[Test]
		public async Task Saving_all_units_stores_no_unit_list()
		{
			Post(new Dictionary<string, StringValues>());
			var model = Model();
			model.EmailCallUnitDispatchMode = (int)EmailCallUnitDispatchModes.AllUnits;
			model.EmailCallUnitDispatchUnitIds = new List<int> { 31 };

			await _controller.CallSettings(model, CancellationToken.None);

			_unitDispatchSaved.GetMode().Should().Be(EmailCallUnitDispatchModes.AllUnits);
			_unitDispatchSaved.UnitIds.Should().BeEmpty("a unit list is kept only for Selected units");
		}

		[Test]
		public async Task Renumbering_submits_the_server_review_identifier_and_reason()
		{
			_controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(_httpContext, Mock.Of<Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider>());
			var reviewId = System.Guid.NewGuid();
			var preview = new CallNumberRenumberPreview { Fingerprint = "reviewed" };
			_numbering.Setup(n => n.PreviewRenumberAsync(DepartmentId, It.IsAny<System.DateTime>(), default)).ReturnsAsync(preview);
			_jobs.Setup(j => j.SaveReviewAsync(DepartmentId, UserId, preview, null, null, default)).ReturnsAsync(reviewId);
			_jobs.Setup(j => j.ApproveAsync(DepartmentId, UserId, reviewId, "Fiscal year change", false, default))
				.ReturnsAsync(new CallRenumberJob { JobId = reviewId });

			await _controller.RenumberCallNumbers(System.Guid.Empty, default);
			var review = (await _controller.PreviewCallRenumbering(null, default)).Should().BeOfType<ViewResult>().Which;
			review.ViewData["ReviewId"].Should().Be(reviewId);
			var result = await _controller.RenumberCallNumbers(reviewId, default, "Fiscal year change");
			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("CallRenumberJobs");
			_jobs.Verify(j => j.ApproveAsync(DepartmentId, UserId, reviewId, "Fiscal year change", false, default), Times.Once);
			_jobs.Verify(j => j.ApproveAsync(DepartmentId, UserId, It.IsAny<System.Guid>(), It.IsAny<string>(), It.IsAny<bool>(), default), Times.Once);
		}

		[Test]
		public async Task Historical_reassignment_preview_uses_the_department_date_and_saves_the_mode()
		{
			var date = new System.DateTime(2025, 7, 1);
			var preview = new CallNumberRenumberPreview { IsReassignment = true };
			var reviewId = System.Guid.NewGuid();
			_numbering.Setup(n => n.PreviewReassignmentAsync(DepartmentId, date.AddHours(4), default)).ReturnsAsync(preview);
			_jobs.Setup(j => j.SaveReviewAsync(DepartmentId, UserId, preview, date.AddHours(4), null, default)).ReturnsAsync(reviewId);

			var result = (await _controller.PreviewCallRenumbering(date, default, reassign: true)).Should().BeOfType<ViewResult>().Which;

			result.ViewData["ReviewId"].Should().Be(reviewId);
			_jobs.Verify(j => j.SaveReviewAsync(DepartmentId, UserId, preview, date.AddHours(4), null, default), Times.Once);
		}

		[Test]
		public async Task Number_history_reveals_only_call_assignments_the_administrator_can_view()
		{
			var operationId = System.Guid.NewGuid();
			_numbering.Setup(n => n.FindCallNumberHistoryAsync(DepartmentId, "2025-001", default)).ReturnsAsync(
				new[]
				{
					new CallNumberHistoryEntry { CallId = 43, PreviousNumber = "2025-001", Number = "2025-002", OperationId = operationId },
					new CallNumberHistoryEntry { CallId = 44, PreviousNumber = "2025-002", Number = "2025-001", OperationId = operationId }
				});
			_authorization.Setup(a => a.GetViewableCallIdsAsync(UserId, DepartmentId, It.IsAny<System.Collections.Generic.IEnumerable<int>>(), default))
				.ReturnsAsync(new System.Collections.Generic.HashSet<int> { 43 });

			var result = await _controller.CallNumberHistory("2025-001", default);

			var history = result.Should().BeOfType<ViewResult>().Which.Model.Should()
				.BeAssignableTo<System.Collections.Generic.IReadOnlyList<CallNumberHistoryEntry>>().Which;
			history.Should().ContainSingle().Which.CallId.Should().Be(43);
		}

		[Test]
		public async Task A_pattern_with_no_year_reports_that_nothing_can_be_renumbered()
		{
			_controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(_httpContext, Mock.Of<Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider>());
			await _controller.PreviewCallRenumbering(null, CancellationToken.None);
			_controller.TempData["CallNumberRenumberError"].Should().Be("CallNumberRenumberNoYear");
		}

		[Test]
		public async Task Only_a_department_admin_can_renumber_the_year()
		{
			_jobs.Setup(j => j.CanManageAsync(UserId, DepartmentId)).ReturnsAsync(false);

			var result = await _controller.RenumberCallNumbers(System.Guid.Empty, default);

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			_numbering.Verify(n => n.RenumberCallsForYearAsync(It.IsAny<int>(), It.IsAny<System.DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
