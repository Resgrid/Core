using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using CommonServiceLocator;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 personnel info for someone with no status inside the auto-available hour: the department's own Available option
	/// (id, text, colour) when it uses custom staff statuses, else the built-in Standing By. Either way it means Available,
	/// which is what the apps' "available only" filters key on.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class PersonnelDefaultStatusApiTests
	{
		private static Task<Resgrid.Web.Services.Models.v4.Personnel.PersonnelInfoResultData> Convert(CustomStateDetail defaultStatus) =>
			PersonnelController.ConvertPersonnelInfo(new IdentityUser { Id = "u1", Email = "u1@example.test" }, new Department { DepartmentId = 14856 },
				new UserProfile { UserId = "u1", FirstName = "Jordan", LastName = "Kim" }, null, null, null, null, canViewPII: false, canViewLocation: false, defaultStatus);

		[Test]
		public async Task No_recent_status_shows_the_departments_own_Available_option()
		{
			var data = await Convert(new CustomStateDetail { CustomStateDetailId = 19721, ButtonText = "Available", ButtonColor = "#2f9e44", BaseType = (int)ActionBaseTypes.Available });

			data.StatusId.Should().Be("19721");
			data.Status.Should().Be("Available");
			data.StatusColor.Should().Be("#2f9e44");
			data.StatusBaseType.Should().Be((int)ActionBaseTypes.Available);
		}

		[Test]
		public async Task Without_a_default_it_is_the_built_in_Standing_By_in_its_usual_colour()
		{
			var data = await Convert(null);

			data.StatusId.Should().Be(((int)ActionTypes.StandingBy).ToString());
			data.Status.Should().Be("Standing By");
			data.StatusColor.Should().Be("#777", "an explicit Standing By status reports the same colour");
			data.StatusBaseType.Should().Be((int)ActionBaseTypes.Available);
		}

		[Test]
		public async Task Status_and_staffing_times_come_with_the_utc_instant_marked_as_such()
		{
			// Staffing names come from the static CustomStatesHelper, which reads the service locator.
			var previous = ServiceLocator.IsLocationProviderSet ? ServiceLocator.Current : null;
			var locator = new Mock<IServiceLocator>();
			locator.Setup(x => x.GetInstance<ICustomStateService>()).Returns(new Mock<ICustomStateService>().Object);
			ServiceLocator.SetLocatorProvider(() => locator.Object);
			try
			{
				var set = new DateTime(2026, 12, 29, 21, 27, 37);
				var data = await PersonnelController.ConvertPersonnelInfo(new IdentityUser { Id = "u1" }, new Department { DepartmentId = 14856, TimeZone = "India Standard Time" },
					new UserProfile { UserId = "u1" }, null, null, null, new UserState { UserId = "u1", Timestamp = set }, canViewPII: false, canViewLocation: false, null);

				data.StaffingTimestamp.Should().Be(new DateTime(2026, 12, 30, 2, 57, 37));
				data.StaffingTimestampUtc.Should().Be(set);
				data.StatusTimestampUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
				Newtonsoft.Json.JsonConvert.SerializeObject(data).Should().Contain("\"StaffingTimestampUtc\":\"2026-12-29T21:27:37.000Z\"");
			}
			finally
			{
				ServiceLocator.SetLocatorProvider(previous == null ? null : () => previous);
			}
		}

		#region Current status

		private const int DepartmentId = 14856;
		private const string Caller = "u1";

		[TearDown]
		public void TearDown()
		{
			ApiClaims._httpContextAccessor = null;
		}

		private static PersonnelStatusesController StatusesController(Mock<IActionLogsService> actionLogs, CustomStateDetail defaultStatus)
		{
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.CanUserViewPersonViaMatrixAsync(It.IsAny<string>(), Caller, DepartmentId)).ReturnsAsync(true);
			authorization.Setup(x => x.CanUserViewPersonLocationViaMatrixAsync(It.IsAny<string>(), Caller, DepartmentId)).ReturnsAsync(true);
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = "owner" });
			var customStates = new Mock<ICustomStateService>();
			customStates.Setup(x => x.GetDefaultPersonnelStatusAsync(DepartmentId)).ReturnsAsync(defaultStatus);

			var known = new Dictionary<Type, object>
			{
				[typeof(IAuthorizationService)] = authorization.Object,
				[typeof(IDepartmentsService)] = departments.Object,
				[typeof(IActionLogsService)] = actionLogs.Object,
				[typeof(ICustomStateService)] = customStates.Object
			};
			var constructor = typeof(PersonnelStatusesController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
				known.TryGetValue(p.ParameterType, out var value) ? value :
				((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))).Object).ToArray();
			var controller = (PersonnelStatusesController)constructor.Invoke(arguments);

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Caller),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		[Test]
		public async Task Current_status_with_none_inside_the_hour_is_the_departments_Available_option()
		{
			var actionLogs = new Mock<IActionLogsService>();
			actionLogs.Setup(x => x.GetLastActionLogForUserAsync(Caller, DepartmentId)).ReturnsAsync((ActionLog)null);
			var controller = StatusesController(actionLogs, new CustomStateDetail { CustomStateDetailId = 19721, ButtonText = "Available", BaseType = (int)ActionBaseTypes.Available });

			var result = (await controller.GetCurrentStatus(null)).Value;

			result.Status.Should().Be(Resgrid.Web.Services.Helpers.ResponseHelper.Success, "the apps read a missing status as no data, not as Available");
			result.Data.Should().NotBeNull();
			result.Data.StatusType.Should().Be(19721);
			result.Data.UserId.Should().Be(Caller);
			result.Data.GeoLocationData.Should().BeNull();
		}

		[Test]
		public async Task Current_status_with_none_inside_the_hour_on_built_in_statuses_is_Standing_By()
		{
			var actionLogs = new Mock<IActionLogsService>();
			actionLogs.Setup(x => x.GetLastActionLogForUserAsync(Caller, DepartmentId)).ReturnsAsync((ActionLog)null);
			var controller = StatusesController(actionLogs, null);

			var result = (await controller.GetCurrentStatus(null)).Value;

			result.Status.Should().Be(Resgrid.Web.Services.Helpers.ResponseHelper.Success);
			result.Data.StatusType.Should().Be((int)ActionTypes.StandingBy);
		}

		[Test]
		public async Task A_recent_status_is_returned_unchanged()
		{
			var actionLogs = new Mock<IActionLogsService>();
			actionLogs.Setup(x => x.GetLastActionLogForUserAsync(Caller, DepartmentId))
				.ReturnsAsync(new ActionLog { UserId = Caller, DepartmentId = DepartmentId, ActionTypeId = 19722, Timestamp = DateTime.UtcNow.AddMinutes(-5) });
			var controller = StatusesController(actionLogs, new CustomStateDetail { CustomStateDetailId = 19721 });

			var result = (await controller.GetCurrentStatus(null)).Value;

			result.Data.StatusType.Should().Be(19722);
		}

		#endregion Current status

		#region Destination name

		/// <summary>PR #614: rows written before destinations were typed carry one only for the built-in responding / at-station statuses.</summary>
		[TestCase((int)ActionTypes.RespondingToScene, null, "QA-0001: Structure Fire")]
		[TestCase((int)ActionTypes.RespondingToStation, null, "Station 2")]
		[TestCase((int)ActionTypes.AvailableStation, null, "Station 2")]
		[TestCase((int)ActionTypes.RespondingToScene, (int)DestinationEntityTypes.Station, "Station 2")]
		[TestCase((int)ActionTypes.OnScene, null, null)]
		public async Task A_status_names_its_destination_also_when_the_row_is_untyped(int actionType, int? destinationType, string name)
		{
			const int destination = 38;
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = "owner" });
			departments.Setup(x => x.GetDepartmentMemberAsync(Caller, DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { UserId = Caller, DepartmentId = DepartmentId });
			var users = new Mock<IUsersService>();
			users.Setup(x => x.GetUserById(Caller, It.IsAny<bool>())).Returns(new IdentityUser { Id = Caller, UserId = Caller });
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.CanUserViewPersonViaMatrixAsync(Caller, Caller, DepartmentId)).ReturnsAsync(true);
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(Caller, It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = Caller });
			var actionLogs = new Mock<IActionLogsService>();
			actionLogs.Setup(x => x.GetLastActionLogForUserAsync(Caller, DepartmentId)).ReturnsAsync(new ActionLog
				{ UserId = Caller, DepartmentId = DepartmentId, ActionTypeId = actionType, DestinationId = destination, DestinationType = destinationType, Timestamp = DateTime.UtcNow });
			var calls = new Mock<ICallsService>();
			var active = new List<Call> { new Call { CallId = destination, Number = "QA-0001", Name = "Structure Fire", LoggedOn = DateTime.UtcNow } };
			calls.Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(active);
			var scope = new Mock<IDispatchScopeService>();
			scope.Setup(x => x.FilterCallsForUserAsync(DepartmentId, Caller, active)).ReturnsAsync(active);
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = destination, Name = "Station 2" } });

			var known = new Dictionary<Type, object>
			{
				[typeof(IDepartmentsService)] = departments.Object, [typeof(IUsersService)] = users.Object, [typeof(IAuthorizationService)] = authorization.Object,
				[typeof(IUserProfileService)] = profiles.Object, [typeof(IActionLogsService)] = actionLogs.Object, [typeof(ICallsService)] = calls.Object,
				[typeof(IDispatchScopeService)] = scope.Object, [typeof(IDepartmentGroupsService)] = groups.Object
			};
			var constructor = typeof(PersonnelController).GetConstructors().Single();
			var controller = (PersonnelController)constructor.Invoke(constructor.GetParameters().Select(p => known.TryGetValue(p.ParameterType, out var value) ? value :
				((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))).Object).ToArray());
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Caller), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test"))
			};
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			controller.ControllerContext = new ControllerContext { HttpContext = http };

			// Status names come from the static CustomStatesHelper, which reads the service locator.
			var previous = ServiceLocator.IsLocationProviderSet ? ServiceLocator.Current : null;
			var locator = new Mock<IServiceLocator>();
			locator.Setup(x => x.GetInstance<ICustomStateService>()).Returns(new Mock<ICustomStateService>().Object);
			ServiceLocator.SetLocatorProvider(() => locator.Object);
			try
			{
				var response = (await controller.GetPersonnelInfo(Caller)).Result.Should().BeOfType<OkObjectResult>().Which;
				var data = response.Value.Should().BeOfType<Resgrid.Web.Services.Models.v4.Personnel.PersonnelInfoResult>().Which.Data;

				data.StatusDestinationName.Should().Be(name);
				data.StatusDestinationType.Should().Be(destinationType, "the stored type is reported as it is");
			}
			finally
			{
				ServiceLocator.SetLocatorProvider(previous == null ? null : () => previous);
			}
		}

		#endregion Destination name
	}
}
