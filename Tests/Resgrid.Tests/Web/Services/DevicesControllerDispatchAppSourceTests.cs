using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Device;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Only the push Source routes a registration to the Dispatch app's own subscriber: Omni's Dispatch app sends "Dispatch".
	/// The legacy Dispatch app sends none and keeps registering on the Responder subscriber, as it always has (owner
	/// decision 2026-11-30: Omni only). Its X-Resgrid-Client: dispatch header must not move it.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class DevicesControllerDispatchAppSourceTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "dispatcher-1";
		private const string Code = "DEPT";
		private const string Token = "device-token";

		private Mock<IPushService> _pushService;
		private Mock<ICqrsProvider> _cqrs;
		private CqrsEvent _queued;
		private DefaultHttpContext _httpContext;
		private DevicesController _controller;

		[SetUp]
		public void SetUp()
		{
			_pushService = new Mock<IPushService>();
			_queued = null;
			_cqrs = new Mock<ICqrsProvider>();
			_cqrs.Setup(x => x.EnqueueCqrsEventAsync(It.IsAny<CqrsEvent>())).Callback<CqrsEvent>(e => _queued = e).ReturnsAsync(true);

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Code = Code });

			_httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _httpContext };

			_controller = new DevicesController(_pushService.Object, _cqrs.Object, departments.Object, Mock.Of<IUnitsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		[Test]
		public async Task RegisterDevice_from_omnis_dispatch_app_should_queue_the_dispatch_source()
		{
			_httpContext.Request.Headers[ApiClientApplication.Header] = "dispatch";

			await _controller.RegisterDevice(new PushRegistrationInput { Token = Token, Platform = (int)Platforms.iOS, DeviceUuid = "uuid", Prefix = Code, Source = "Dispatch" });

			ObjectSerialization.Deserialize<PushUri>(_queued.Data).Source.Should().Be("Dispatch");
		}

		[Test]
		public async Task RegisterDevice_from_the_legacy_dispatch_app_should_stay_on_the_responder_subscriber()
		{
			// Exactly what a legacy Dispatch store build posts: its client header and no Source.
			_httpContext.Request.Headers[ApiClientApplication.Header] = "dispatch";

			await _controller.RegisterDevice(new PushRegistrationInput { Token = Token, Platform = (int)Platforms.iOS, DeviceUuid = "uuid", Prefix = Code });

			ObjectSerialization.Deserialize<PushUri>(_queued.Data).Source.Should().BeNullOrEmpty();
		}

		[Test]
		public async Task UnRegisterNativePush_should_pass_the_source_it_was_sent()
		{
			PushUri sent = null;
			_pushService.Setup(x => x.UnRegisterNativePush(It.IsAny<PushUri>())).Callback<PushUri>(p => sent = p).ReturnsAsync(true);

			await _controller.UnRegisterNativePush(new NativePushUnRegistrationInput { Token = Token, Prefix = Code, Source = "Dispatch" });

			sent.Source.Should().Be("Dispatch");
		}

		[Test]
		public async Task UnRegisterWebPush_from_the_legacy_dispatch_app_should_stay_on_the_responder_subscriber()
		{
			PushUri sent = null;
			_pushService.Setup(x => x.UnRegisterWebPush(It.IsAny<PushUri>())).Callback<PushUri>(p => sent = p).ReturnsAsync(true);
			_httpContext.Request.Headers[ApiClientApplication.Header] = "dispatch";

			await _controller.UnRegisterWebPush(new WebPushUnRegistrationInput { Token = Token, Prefix = Code });

			sent.Source.Should().BeNullOrEmpty();
		}
	}
}
