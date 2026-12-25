using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Tests.Helpers;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Routes;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>v4 lists read what they need for the whole list at once: stops and schedules of route plans, and only the POIs named.</summary>
	[TestFixture, NonParallelizable]
	public class BulkRouteAndPoiReadTests
	{
		private const int DepartmentId = 10;

		private Mock<IRouteService> _routes;
		private ControllerContext _context;

		[SetUp]
		public void SetUp()
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
					{ new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_context = new ControllerContext { HttpContext = http };

			_routes = new Mock<IRouteService>();
			_routes.Setup(r => r.GetRoutePlansForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<RoutePlan>
			{
				new RoutePlan { RoutePlanId = "b", Name = "North", DepartmentId = DepartmentId }, new RoutePlan { RoutePlanId = "a", Name = "South", DepartmentId = DepartmentId }
			});
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private RoutesController Routes() => new RoutesController(_routes.Object, Mock.Of<IContactsService>(), Mock.Of<IProtectedReadService>(), Mock.Of<IAuthorizationService>(),
			Mock.Of<IRoutePlanRoutingService>(), Mock.Of<IUnitsService>(), Mock.Of<IDepartmentGroupsService>(), Mock.Of<ICallsService>(), Mock.Of<ICallRoutesService>())
			{ ControllerContext = _context };

		[Test]
		public async Task Route_plans_carry_their_own_stop_count()
		{
			_routes.Setup(r => r.GetRouteStopCountsForDepartmentAsync(DepartmentId)).ReturnsAsync(new Dictionary<string, int> { ["a"] = 3 });

			var response = (await Routes().GetRoutePlans()).Result as OkObjectResult;

			((GetRoutePlansResult)response.Value).Data.Select(p => (p.RoutePlanId, p.StopsCount)).Should().Equal(("b", 0), ("a", 3));
			_routes.Verify(r => r.GetRouteStopsForPlanAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Scheduled_routes_are_the_active_schedules_in_plan_order()
		{
			_routes.Setup(r => r.GetSchedulesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<RouteSchedule>
			{
				new RouteSchedule { RouteScheduleId = "1", RoutePlanId = "a", IsActive = true },
				new RouteSchedule { RouteScheduleId = "2", RoutePlanId = "b", IsActive = false },
				new RouteSchedule { RouteScheduleId = "3", RoutePlanId = "b", IsActive = true },
				new RouteSchedule { RouteScheduleId = "4", RoutePlanId = "gone", IsActive = true }
			});

			var response = (await Routes().GetScheduledRoutes()).Result as OkObjectResult;

			((GetScheduledRoutesResult)response.Value).Data.Select(s => (s.RouteScheduleId, s.RoutePlanName)).Should().Equal(("3", "North"), ("1", "South"));
		}

		[Test]
		public async Task Unit_statuses_read_only_the_pois_the_units_are_going_to()
		{
			var units = new Mock<IUnitsService>();
			units.Setup(u => u.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit> { new Unit { UnitId = 1, DepartmentId = DepartmentId, Name = "Engine 1" } });
			units.Setup(u => u.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
				{ new UnitState { UnitId = 1, DestinationId = 5 }, new UnitState { UnitId = 2 } });
			var mapping = new Mock<IMappingService>();
			// The unit is hidden from the caller, so nothing past the shared reads runs.
			var controller = new UnitStatusController(Mock.Of<ICallsService>(), units.Object, Mock.Of<IDepartmentGroupsService>(), Mock.Of<IDepartmentSettingsService>(),
				Mock.Of<IActionLogsService>(), mapping.Object, Mock.Of<IIncidentCommandService>(), Mock.Of<IDepartmentsService>(), DispatchScopeMocks.Off(),
				Mock.Of<IAuthorizationService>(), Mock.Of<IInboundEmailReceiptsService>()) { ControllerContext = _context };

			await controller.GetAllUnitStatuses();

			mapping.Verify(m => m.GetPOIsByIdsAsync(DepartmentId, It.Is<IEnumerable<int?>>(ids => ids.Where(id => id != null).Single() == 5)), Times.Once);
			mapping.Verify(m => m.GetPOIsForDepartmentAsync(It.IsAny<int>()), Times.Never);
		}
	}
}
