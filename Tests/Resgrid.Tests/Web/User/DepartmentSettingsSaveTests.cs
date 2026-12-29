using System.Collections.Generic;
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
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.Departments.Text;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The Department Settings form renders no Big Board fields, so saving it must not overwrite them with the
	/// values an unposted field binds to (BigBoardHideUnavailable used to be reset to False on every save).
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentSettingsSaveTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "settings-admin";

		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IDepartmentsService> _departments;
		private Department _department;
		private DepartmentController _controller;

		[SetUp]
		public void SetUp()
		{
			var department = _department = new Department { DepartmentId = DepartmentId, ManagingUserId = UserId, Name = "Station 1", TimeZone = "Eastern Standard Time", DepartmentType = "Disaster Response" };
			var departments = _departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			departments.Setup(d => d.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<IdentityUser>());
			departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>());
			departments.Setup(d => d.UpdateDepartmentAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync((Department d, CancellationToken ct) => d);

			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(a => a.CanUserModifyDepartmentAsync(UserId, DepartmentId)).ReturnsAsync(true);

			var addresses = new Mock<IAddressService>();
			addresses.Setup(a => a.SaveAddressAsync(It.IsAny<Address>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Address a, CancellationToken ct) => { a.AddressId = 44; return a; });

			_settings = new Mock<IDepartmentSettingsService>();

			var localizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Department.Department>>();
			localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
				}, "test"))
			};
			// The audit event records the caller's address.
			httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			_controller = new DepartmentController(departments.Object, Mock.Of<IUsersService>(), Mock.Of<IActionLogsService>(), Mock.Of<IEmailService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IUserProfileService>(), Mock.Of<IDeleteService>(), Mock.Of<IInvitesService>(), authorization.Object,
				addresses.Object, Mock.Of<ISubscriptionsService>(), Mock.Of<ILimitsService>(), Mock.Of<ICallsService>(), _settings.Object, Mock.Of<IUnitsService>(),
				Mock.Of<ICertificationService>(), Mock.Of<INumbersService>(), Mock.Of<IScheduledTasksService>(), Mock.Of<IPersonnelRolesService>(),
				Mock.Of<IEventAggregator>(), Mock.Of<ICustomStateService>(), Mock.Of<ICqrsProvider>(), Mock.Of<IPrinterProvider>(), Mock.Of<IQueueService>(),
				Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(), Mock.Of<IContactsService>(), Mock.Of<ICheckInTimerService>(), Mock.Of<ISecurityPinService>(),
				Mock.Of<IRunCardsService>(), Mock.Of<IFeatureToggleService>(), Mock.Of<IDepartmentProfileMediaService>(),
				localizer.Object, Mock.Of<Resgrid.Model.AiDispatch.IAiDispatchEnrichmentService>(),
				Mock.Of<IProtectedReadService>(), Mock.Of<ICallNumberingService>(), Mock.Of<IDocumentNumberingService>(), Mock.Of<IOfflineMapPackService>(), Mock.Of<IStaticMapService>(), Mock.Of<IMapStyleService>(), Mock.Of<IRoutingService>(), Mock.Of<IDepartmentMapProvidersService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		[Test]
		public async Task Saving_the_settings_form_leaves_the_big_board_settings_it_does_not_render_alone()
		{
			var result = await _controller.Settings(Model(), new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>("the save itself must still succeed");
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.BigBoardHideUnavailable, It.IsAny<CancellationToken>()), Times.Never);
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.BigBoardMapZoomLevel, It.IsAny<CancellationToken>()), Times.Never);
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.BigBoardPageRefresh, It.IsAny<CancellationToken>()), Times.Never);
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, "True", DepartmentSettingTypes.DisabledAutoAvailable, It.IsAny<CancellationToken>()), Times.Once,
				"fields the form does render are still saved");
		}

		[TestCase("true", "True")]
		[TestCase("false", "False")]
		public async Task A_form_that_posts_hide_unavailable_still_saves_it(string posted, string stored)
		{
			var model = Model();
			model.MapHideUnavailable = bool.Parse(posted);
			var form = new FormCollection(new Dictionary<string, StringValues> { [nameof(DepartmentSettingsModel.MapHideUnavailable)] = posted });

			await _controller.Settings(model, form, CancellationToken.None);

			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, stored, DepartmentSettingTypes.BigBoardHideUnavailable, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public void The_settings_view_still_renders_no_big_board_inputs()
		{
			// If the view starts rendering these fields, the guard above is no longer needed and the test should change with it.
			var directory = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			var view = System.IO.File.ReadAllText(System.IO.Path.Combine(directory!.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views", "Department", "Settings.cshtml"));

			view.Should().NotContain("MapHideUnavailable").And.NotContain("MapZoomLevel").And.NotContain("RefreshTime");
		}

		[TestCase(true, true)]
		[TestCase(true, false)]
		[TestCase(false, true)]
		[TestCase(false, false)]
		public async Task Saving_the_text_settings_form_leaves_the_text_switches_it_does_not_render_alone(bool textToCall, bool textCommand)
		{
			_settings.Setup(s => s.GetDepartmentIsTextCallImportEnabledAsync(DepartmentId)).ReturnsAsync(textToCall);
			_settings.Setup(s => s.GetDepartmentIsTextCommandEnabledAsync(DepartmentId)).ReturnsAsync(textCommand);
			var model = new TextSetupModel { DepartmentTextToCallSourceNumbers = "5555550100" };

			await _controller.TextSettings(model, CancellationToken.None);

			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.EnableTextToCall, It.IsAny<CancellationToken>()), Times.Never);
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.EnableTextCommand, It.IsAny<CancellationToken>()), Times.Never);
			_settings.Verify(s => s.SaveOrUpdateSettingAsync(DepartmentId, "5555550100", DepartmentSettingTypes.TextToCallSourceNumbers, It.IsAny<CancellationToken>()), Times.Once,
				"fields the form does render are still saved");
			model.EnableTextToCall.Should().Be(textToCall);
			model.EnableTextCommand.Should().Be(textCommand);
		}

		[Test]
		public async Task Text_settings_with_both_stored_switches_on_still_need_source_numbers()
		{
			_settings.Setup(s => s.GetDepartmentIsTextCallImportEnabledAsync(DepartmentId)).ReturnsAsync(true);
			_settings.Setup(s => s.GetDepartmentIsTextCommandEnabledAsync(DepartmentId)).ReturnsAsync(true);

			await _controller.TextSettings(new TextSetupModel(), CancellationToken.None);

			_controller.ModelState[nameof(TextSetupModel.DepartmentTextToCallSourceNumbers)].Errors.Should().ContainSingle();
			_settings.Verify(s => s.DeleteSettingAsync(DepartmentId, DepartmentSettingTypes.TextToCallSourceNumbers, It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase("Security", "Security")]
		[TestCase("crisis and mental health response", "Crisis and Mental Health Response")]
		public async Task Choosing_an_organization_type_saves_its_catalog_spelling(string posted, string stored)
		{
			var model = Model();
			model.Department.DepartmentType = posted;

			var result = await _controller.Settings(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_departments.Verify(d => d.UpdateDepartmentAsync(It.Is<Department>(x => x.DepartmentType == stored), It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase(null)]
		[TestCase("")]
		public async Task A_form_without_a_type_keeps_the_saved_one(string posted)
		{
			var model = Model();
			model.Department.DepartmentType = posted;

			await _controller.Settings(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

			_departments.Verify(d => d.UpdateDepartmentAsync(It.Is<Department>(x => x.DepartmentType == "Disaster Response"), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_type_from_an_older_sign_up_list_survives_a_save()
		{
			_department.DepartmentType = "Private";
			var model = Model();
			model.Department.DepartmentType = "Private";

			await _controller.Settings(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

			_departments.Verify(d => d.UpdateDepartmentAsync(It.Is<Department>(x => x.DepartmentType == "Private"), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_type_that_is_not_in_the_list_is_refused_and_nothing_is_saved()
		{
			var model = Model();
			model.Department.DepartmentType = "Anything I like";

			var result = await _controller.Settings(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_controller.ModelState["Department.DepartmentType"].Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("OrgTypeInvalid");
			model.Department.DepartmentType.Should().Be("Disaster Response", "the page redisplays the saved type");
			_departments.Verify(d => d.UpdateDepartmentAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public void The_settings_view_offers_the_organization_type()
		{
			var directory = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			var view = System.IO.File.ReadAllText(System.IO.Path.Combine(directory!.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views", "Department", "Settings.cshtml"));

			view.Should().Contain("asp-for=\"Department.DepartmentType\"").And.Contain("DepartmentTypeSelectList.Build(");
		}

		private static DepartmentSettingsModel Model() => new DepartmentSettingsModel
		{
			Department = new Department { DepartmentId = DepartmentId, Name = "Station 1", TimeZone = "Eastern Standard Time", Address = new Address() },
			DisableAutoAvailable = true
		};
	}
}
