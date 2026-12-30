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
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Groups;
using Resgrid.Web.Services.Models.v4.Mapping;
using Resgrid.Web.Services.Models.v4.Units;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Units, groups and map pins of an external group (another organization's resources) are marked IsExternal and never
	/// dropped: the apps decide what to show, and a run card pick must still resolve to a name.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class ExternalResourcesApiTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "viewer-1";
		private const int OwnStation = 41;
		private const int PartnerStation = 42;

		private Dictionary<Type, Mock> _mocks;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();

			var own = new DepartmentGroup { DepartmentGroupId = OwnStation, DepartmentId = DepartmentId, Name = "Own", Type = (int)DepartmentGroupTypes.Station, Latitude = "51.2", Longitude = "2.9" };
			var partner = new DepartmentGroup { DepartmentGroupId = PartnerStation, DepartmentId = DepartmentId, Name = "Partner", Type = (int)DepartmentGroupTypes.Station, Latitude = "51.3", Longitude = "2.8" };
			var units = new List<Unit>
			{
				new Unit { UnitId = 1, DepartmentId = DepartmentId, Name = "Own 1", StationGroupId = OwnStation, StationGroup = own },
				new Unit { UnitId = 2, DepartmentId = DepartmentId, Name = "Partner 1", StationGroupId = PartnerStation, StationGroup = partner },
				new Unit { UnitId = 3, DepartmentId = DepartmentId, Name = "No group" }
			};

			// The flag sits on a group above the partner's station, so only the service can tell.
			M<IDepartmentGroupsService>().Setup(x => x.GetExternalGroupIdsAsync(DepartmentId)).ReturnsAsync(new HashSet<int> { 40, PartnerStation });
			M<IDepartmentGroupsService>().Setup(x => x.GetAllStationGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { own, partner });
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { own, partner });
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId });
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(units);
			M<IUnitsService>().Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>());
			M<IUnitsService>().Setup(x => x.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitActiveRole>());
			M<IUnitsService>().Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId)).ReturnsAsync(units
				.Select(u => new UnitsLocation { UnitId = u.UnitId, Latitude = 51.2m, Longitude = 2.9m, Timestamp = DateTime.UtcNow }).ToList());
			M<IUsersService>().Setup(x => x.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false)).ReturnsAsync(new List<UserGroupRole>
			{
				new UserGroupRole { UserId = "own", DepartmentGroupId = OwnStation, FirstName = "Own", LastName = "Medic" },
				new UserGroupRole { UserId = "partner", DepartmentGroupId = PartnerStation, FirstName = "Partner", LastName = "Medic" }
			});
			M<IUsersService>().Setup(x => x.GetLatestLocationsForDepartmentPersonnelAsync(DepartmentId)).ReturnsAsync(new[] { "own", "partner" }
				.Select(id => new PersonnelLocation { UserId = id, Latitude = 51.2m, Longitude = 2.9m, Timestamp = DateTime.UtcNow }).ToList());
			M<IActionLogsService>().Setup(x => x.GetLastActionLogsForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<ActionLog>());
			M<IMapIconsService>().Setup(x => x.GetResolverAsync(DepartmentId, It.IsAny<IEnumerable<UnitState>>()))
				.ReturnsAsync(new MapIconResolver(DepartmentId, null, null, null, null, null, null));
			M<IAuthorizationService>().Setup(x => x.CanUserViewUnitViaMatrixAsync(It.IsAny<int>(), UserId, DepartmentId)).ReturnsAsync(true);
			M<IAuthorizationService>().Setup(x => x.CanUserViewUnitLocationViaMatrixAsync(It.IsAny<int>(), UserId, DepartmentId)).ReturnsAsync(true);
			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonLocationViaMatrixAsync(It.IsAny<string>(), UserId, DepartmentId)).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
				_mocks[typeof(T)] = mock = new Mock<T>();

			return (Mock<T>)mock;
		}

		private T Build<T>() where T : ControllerBase
		{
			var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
					_mocks[p.ParameterType] = mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));

				return mock.Object;
			}).ToArray();

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
					{ new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (T)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private static T Value<T>(ActionResult<T> response) => (T)response.Result.Should().BeOfType<OkObjectResult>().Which.Value;

		[Test]
		public async Task Unit_lists_mark_external_units_and_keep_them()
		{
			var infos = Value<UnitsInfoResult>(await Build<UnitsController>().GetAllUnitsInfos(null));
			infos.Data.Select(u => (u.UnitId, u.IsExternal)).Should().Equal(("1", false), ("2", true), ("3", false));

			var units = Value<UnitsResult>(await Build<UnitsController>().GetAllUnits());
			units.Data.Select(u => (u.UnitId, u.IsExternal)).Should().Equal(("1", false), ("2", true), ("3", false));
		}

		[Test]
		public async Task Groups_report_a_flag_inherited_from_above()
		{
			var groups = Value<GroupResults>(await Build<GroupsController>().GetAllGroups());

			groups.Data.Select(g => (g.GroupId, g.IsExternal)).Should().Equal((OwnStation.ToString(), false), (PartnerStation.ToString(), true));
		}

		[Test]
		public async Task Map_pins_of_stations_units_and_people_are_marked_and_kept()
		{
			var map = Value<GetMapDataResult>(await Build<MappingController>().GetMapDataAndMarkers());

			map.Data.MapMakerInfos.Where(m => m.IsExternal).Select(m => m.Id).Should().BeEquivalentTo("s42", "u2", "ppartner");
			map.Data.MapMakerInfos.Where(m => !m.IsExternal).Select(m => m.Id).Should().BeEquivalentTo("s41", "u1", "u3", "pown");
		}

		[Test]
		public void People_follow_their_group()
		{
			var external = new HashSet<int> { PartnerStation };

			PersonnelController.IsExternalMember(new DepartmentGroup { DepartmentGroupId = PartnerStation }, external).Should().BeTrue();
			PersonnelController.IsExternalMember(new DepartmentGroup { DepartmentGroupId = OwnStation }, external).Should().BeFalse();
			PersonnelController.IsExternalMember(null, external).Should().BeFalse();
		}
	}
}
