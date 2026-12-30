using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>The unit and personnel rosters name where each status is headed, with one read per kind of destination.</summary>
	[TestFixture]
	public class StatusDestinationNamesTests
	{
		private const int DepartmentId = 9;
		private const string UserId = "dispatcher";

		private Mock<ICallsService> _calls;
		private Mock<IDispatchScopeService> _scope;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IMappingService> _mapping;

		private class Row
		{
			public string Id { get; set; }
			public int? Type { get; set; }
			public string Name { get; set; }
		}

		[SetUp]
		public void SetUp()
		{
			_calls = new Mock<ICallsService>();
			_scope = new Mock<IDispatchScopeService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_mapping = new Mock<IMappingService>();
			_calls.Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call>
			{
				new Call { CallId = 38, Number = "QA-0001", Name = "Structure Fire", LoggedOn = DateTime.UtcNow },
				new Call { CallId = 39, Number = "QA-0002", Name = "Out of area", LoggedOn = DateTime.UtcNow }
			});
			_scope.Setup(x => x.FilterCallsForUserAsync(DepartmentId, UserId, It.IsAny<List<Call>>()))
				.ReturnsAsync((int _, string _, List<Call> calls) => calls.Where(c => c.CallId != 39).ToList());
			_groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 5, Name = "Station 2" } });
			_mapping.Setup(x => x.GetPOIsByIdsAsync(DepartmentId, It.IsAny<IEnumerable<int?>>())).ReturnsAsync(new List<Poi> { new Poi { PoiId = 7, Name = "Mercy General" } });
		}

		private Task Fill(params Row[] rows) =>
			new StatusDestinationNames(_calls.Object, _scope.Object, _groups.Object, _mapping.Object).FillAsync(DepartmentId, UserId, rows, r => (r.Id, r.Type), (r, name) => r.Name = name);

		[Test]
		public async Task Names_calls_stations_and_pois()
		{
			var call = new Row { Id = "38", Type = (int)DestinationEntityTypes.Call };
			var station = new Row { Id = "5", Type = (int)DestinationEntityTypes.Station };
			var poi = new Row { Id = "7", Type = (int)DestinationEntityTypes.Poi };

			await Fill(call, station, poi);

			call.Name.Should().EndWith(": Structure Fire");
			station.Name.Should().Be("Station 2");
			poi.Name.Should().Be("Mercy General");
			_calls.Verify(x => x.GetActiveCallsByDepartmentAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task Leaves_a_call_outside_the_callers_scope_unnamed()
		{
			var row = new Row { Id = "39", Type = (int)DestinationEntityTypes.Call };

			await Fill(row);

			row.Name.Should().BeNull();
		}

		[Test]
		public async Task Reads_nothing_when_no_status_has_a_destination()
		{
			await Fill(new Row(), new Row { Id = "0", Type = (int)DestinationEntityTypes.Call }, new Row { Id = "38" });

			_calls.VerifyNoOtherCalls();
			_scope.VerifyNoOtherCalls();
			_groups.VerifyNoOtherCalls();
			_mapping.VerifyNoOtherCalls();
		}
	}
}
