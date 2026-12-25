using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web
{
	/// <summary>What every page of the web application asks for again: the department's module switches and its static files.</summary>
	[TestFixture, NonParallelizable]
	public class FrequentPageReadTests
	{
		private static readonly FieldInfo SettingsService = typeof(SettingsHelper).GetField("_departmentSettingsService", BindingFlags.NonPublic | BindingFlags.Static);

		private IHttpContextAccessor _previousAccessor;
		private object _previousSettings;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_previousSettings = SettingsService.GetValue(null);
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;
			SettingsService.SetValue(null, _previousSettings);
		}

		private static void StartRequest(int departmentId) =>
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor
			{
				HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimaryGroupSid, departmentId.ToString()) }, "Test")) }
			};

		[Test]
		public void The_menu_reads_the_module_settings_once_per_request()
		{
			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetDepartmentModuleSettingsAsync(7, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings { MappingDisabled = true });
			settings.Setup(s => s.GetDepartmentModuleSettingsAsync(8, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings { MessagingDisabled = true });
			SettingsService.SetValue(null, settings.Object);

			StartRequest(7);
			SettingsHelper.IsMappingEnabled().Should().BeFalse();
			SettingsHelper.IsMessagingEnabled().Should().BeTrue();
			SettingsHelper.IsShiftsEnabled().Should().BeTrue();
			settings.Verify(s => s.GetDepartmentModuleSettingsAsync(7, It.IsAny<bool>()), Times.Once);

			StartRequest(7);
			SettingsHelper.IsMappingEnabled().Should().BeFalse();
			settings.Verify(s => s.GetDepartmentModuleSettingsAsync(7, It.IsAny<bool>()), Times.Exactly(2), "the next request reads them again");

			StartRequest(8);
			SettingsHelper.IsMappingEnabled().Should().BeTrue();
			SettingsHelper.IsMessagingEnabled().Should().BeFalse();
		}

		[TestCase("?v=abc", true)]
		[TestCase("?v=older", false, Description = "a new page served by an old server during a deployment, or the other way round")]
		[TestCase("?v=", false)]
		[TestCase("", false)]
		public void Only_the_current_version_of_a_static_file_is_kept_by_browsers(string query, bool expected)
		{
			var versions = new Mock<IFileVersionProvider>();
			versions.Setup(v => v.AddFileVersionToPath(It.IsAny<PathString>(), "/js/site.js")).Returns("/js/site.js?v=abc");
			var request = new DefaultHttpContext().Request;
			request.Path = "/js/site.js";
			request.QueryString = new QueryString(query);

			VersionedStaticFiles.IsCurrentVersion(request, versions.Object).Should().Be(expected);
		}
	}
}
