using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	[TestFixture]
	[NonParallelizable]
	public class DispatchControllerIndexTests
	{
		private const int DepartmentId = 12;
		private const string UserId = "dispatcher-1";

		private Dictionary<Type, Mock> _mocks;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			M<IDepartmentSettingsService>()
				.Setup(x => x.GetBigBoardCenterGpsCoordinatesDepartmentAsync(DepartmentId))
				.ReturnsAsync("39.123,-119.456");
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private DispatchController Build()
		{
			var constructor = typeof(DispatchController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, UserId),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}, "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (DispatchController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		[Test]
		public async Task Index_should_render_the_Dashboard_view_explicitly()
		{
			var result = await Build().Index();

			var view = result.Should().BeOfType<ViewResult>().Which;
			view.ViewName.Should().Be("Dashboard",
				"Index delegates to Dashboard and Areas/User/Views/Dispatch/Index.cshtml does not exist");

			var model = view.Model.Should().BeOfType<CallsDashboardModel>().Which;
			model.Latitude.Should().Be("39.123");
			model.Longitude.Should().Be("-119.456");
			model.NewCall.Should().NotBeNull();
		}

		[Test]
		public async Task Dashboard_should_render_the_Dashboard_view_explicitly()
		{
			var result = await Build().Dashboard();

			var view = result.Should().BeOfType<ViewResult>().Which;
			view.ViewName.Should().Be("Dashboard");

			var model = view.Model.Should().BeOfType<CallsDashboardModel>().Which;
			model.Latitude.Should().Be("39.123");
			model.Longitude.Should().Be("-119.456");
			model.NewCall.Should().NotBeNull();
		}
	}
}
