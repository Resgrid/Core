using System;
using System.Collections.Generic;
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
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Departments.CallSettings;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Department → Call Settings → Updates from your CAD lists the recent dispatch emails that did not become a call (M0503), so a
	/// department can see its CAD mail is arriving and test it. The list never costs the settings page: a read failure is shown as such.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CadUpdatesDroppedEmailsTests
	{
		private const int DepartmentId = 14910;
		private const string UserId = "cad-admin";

		private Mock<IDroppedDispatchEmailsService> _dropped;
		private Mock<IDepartmentGroupsService> _groups;
		private CadUpdatesController _controller;

		[SetUp]
		public void SetUp()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time", Use24HourTime = true });
			departments.Setup(d => d.GetDepartmentEmailSettingsAsync(DepartmentId))
				.ReturnsAsync(new DepartmentCallEmail { DepartmentId = DepartmentId, FormatType = (int)CallEmailTypes.Active911 });

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetEmailLabeledFieldsConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new EmailLabeledFieldsConfig());

			_dropped = new Mock<IDroppedDispatchEmailsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 5, DepartmentId = DepartmentId, Name = "Station 2" } });

			var localizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Department.CadUpdates>>();
			localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			localizer.Setup(l => l[It.IsAny<string>(), It.IsAny<object[]>()]).Returns((string key, object[] args) => new LocalizedString(key, key));

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
				}, "test"))
			};
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			_controller = new CadUpdatesController(settings.Object, departments.Object, Mock.Of<IEmailCallUpdateService>(), localizer.Object,
				_dropped.Object, _groups.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private async Task<CadUpdatesView> IndexModelAsync()
		{
			var result = await _controller.Index();
			return (CadUpdatesView)((ViewResult)result).Model;
		}

		[Test]
		public async Task The_page_lists_the_dropped_emails_in_the_departments_time()
		{
			_dropped.Setup(d => d.GetRecentForDepartmentAsync(DepartmentId, DroppedDispatchEmailsDefaults.PageSize, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<DroppedDispatchEmail>
				{
					new DroppedDispatchEmail
					{
						DepartmentId = DepartmentId, DepartmentGroupId = 5, Source = (int)CallEmailUpdateSources.GroupDispatchAddress,
						ReceivedOn = new DateTime(2026, 12, 13, 15, 4, 5, DateTimeKind.Utc), Sender = "cad@county.example", Subject = "Dispatch 9-1-1",
						FormatType = (int)CallEmailTypes.Active911, Reason = (int)DroppedDispatchEmailReasons.FormatFoundNoCall,
						Body = "CALL: Fire", BodyState = (int)DroppedDispatchEmailBodyStates.Kept
					},
					new DroppedDispatchEmail
					{
						DepartmentId = DepartmentId, Source = (int)CallEmailUpdateSources.DispatchAddress, ReceivedOn = new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc),
						Sender = "cad@county.example", Subject = "Page", FormatType = (int)CallEmailTypes.Active911,
						Reason = (int)DroppedDispatchEmailReasons.FormatFoundNoCall, BodyState = (int)DroppedDispatchEmailBodyStates.Withheld
					}
				});

			var model = await IndexModelAsync();

			model.DroppedEmailsUnavailable.Should().BeFalse();
			model.DroppedEmailsShown.Should().Be(DroppedDispatchEmailsDefaults.PageSize);
			model.DroppedEmailsRetentionDays.Should().Be(DroppedDispatchEmailsDefaults.RetentionDays);
			model.DroppedEmails.Should().HaveCount(2);

			var group = model.DroppedEmails[0];
			group.ReceivedOn.Should().Be("12/13/2026 10:04:05", "shown in the department's time zone and clock");
			group.Sender.Should().Be("cad@county.example");
			group.Subject.Should().Be("Dispatch 9-1-1");
			group.FormatName.Should().Be(nameof(CallEmailTypes.Active911));
			group.DepartmentGroupId.Should().Be(5);
			group.GroupName.Should().Be("Station 2");
			group.Body.Should().Be("CALL: Fire", "the test button fills the test box with it");

			var department = model.DroppedEmails[1];
			department.DepartmentGroupId.Should().BeNull();
			department.Body.Should().BeNull();
			department.BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Withheld);
		}

		[Test]
		public async Task A_list_that_cannot_be_read_is_shown_as_unavailable_and_the_settings_still_load()
		{
			_dropped.Setup(d => d.GetRecentForDepartmentAsync(DepartmentId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((List<DroppedDispatchEmail>)null);

			var model = await IndexModelAsync();

			model.DroppedEmailsUnavailable.Should().BeTrue();
			model.DroppedEmails.Should().BeEmpty();
			model.FormatType.Should().Be((int)CallEmailTypes.Active911);
		}

		[Test]
		public async Task A_service_that_throws_never_fails_the_page()
		{
			_dropped.Setup(d => d.GetRecentForDepartmentAsync(DepartmentId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("database unavailable"));

			var model = await IndexModelAsync();

			model.DroppedEmailsUnavailable.Should().BeTrue();
		}

		[Test]
		public async Task A_group_list_that_fails_only_loses_the_group_name()
		{
			_dropped.Setup(d => d.GetRecentForDepartmentAsync(DepartmentId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<DroppedDispatchEmail>
				{
					new DroppedDispatchEmail { DepartmentId = DepartmentId, DepartmentGroupId = 5, ReceivedOn = DateTime.UtcNow, FormatType = 1 }
				});
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(DepartmentId)).ThrowsAsync(new TimeoutException("cache down"));

			var model = await IndexModelAsync();

			model.DroppedEmailsUnavailable.Should().BeFalse();
			model.DroppedEmails.Should().ContainSingle().Which.GroupName.Should().BeNull();
		}

		[Test]
		public async Task No_dropped_emails_shows_an_empty_list()
		{
			_dropped.Setup(d => d.GetRecentForDepartmentAsync(DepartmentId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<DroppedDispatchEmail>());

			var model = await IndexModelAsync();

			model.DroppedEmailsUnavailable.Should().BeFalse();
			model.DroppedEmails.Should().BeEmpty();
			_groups.Verify(g => g.GetAllGroupsForDepartmentAsync(It.IsAny<int>()), Times.Never);
		}
	}
}
