using System;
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
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #597 review: Public Conditions → Publish notice. A start or expiry that did not parse binds as null, so publishing anyway put up a
	/// notice that started at once or never expired. Such a request is refused; a blank expiry is still a notice without an end.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PublicConditionsMvcTests
	{
		private const int DepartmentId = 7;
		private const string UserId = "captain";

		private Mock<IPublicConditionsService> _conditions;

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private PublicConditionsController Build()
		{
			_conditions = new Mock<IPublicConditionsService>();
			_conditions.Setup(c => c.PublishNoticeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PublicConditionNoticeInput>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new PublicConditionNotice());
			_conditions.Setup(c => c.IsAvailableAsync(It.IsAny<int>())).ReturnsAsync(true);
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			var text = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.PublicConditions.PublicConditions>>();
			text.Setup(t => t[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, UserId),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}, "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			return new PublicConditionsController(_conditions.Object, departments.Object, text.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[TestCase("expiresOn")]
		[TestCase("startsOn")]
		public async Task A_notice_time_that_did_not_parse_is_refused_not_published(string field)
		{
			var controller = Build();
			controller.ModelState.AddModelError(field, "The value 'next tuesday' is not valid.");

			var result = await controller.PublishNotice(null, (int)PublicNoticeSeverities.Warning, "Beach closed", null, null, null, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData["PublicConditionsError"].Should().Be("InvalidInput");
			_conditions.Verify(c => c.PublishNoticeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PublicConditionNoticeInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_bad_time_with_the_module_off_is_a_404_not_an_input_error()
		{
			var controller = Build();
			_conditions.Setup(c => c.IsAvailableAsync(DepartmentId)).ReturnsAsync(false);
			controller.ModelState.AddModelError("expiresOn", "The value 'next tuesday' is not valid.");

			var result = await controller.PublishNotice(null, (int)PublicNoticeSeverities.Warning, "Beach closed", null, null, null, CancellationToken.None);

			result.Should().BeOfType<NotFoundResult>();
			controller.TempData.ContainsKey("PublicConditionsError").Should().BeFalse();
			_conditions.Verify(c => c.PublishNoticeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PublicConditionNoticeInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_blank_expiry_still_publishes_a_notice_without_an_end()
		{
			var controller = Build();

			await controller.PublishNotice(null, (int)PublicNoticeSeverities.Warning, "Beach closed", null, null, null, CancellationToken.None);

			controller.TempData["PublicConditionsMessage"].Should().Be("NoticePublished");
			_conditions.Verify(c => c.PublishNoticeAsync(DepartmentId, UserId,
				It.Is<PublicConditionNoticeInput>(i => i.Title == "Beach closed" && i.ExpiresOnUtc == null && i.StartsOnUtc == null), It.IsAny<CancellationToken>()), Times.Once);
		}
	}
}
