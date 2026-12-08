using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.ServicesCore.Helpers;
using ShiftsApiController = Resgrid.Web.Services.Controllers.v4.ShiftsController;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Shifts SM1 v4 GetRoster: the resolver's segments with UTC instants and the department's zone, local days converted in the
	/// department's zone, the hidden-member flag for shift supervisors only, and a failed read reported as a failure (SF-13), never as
	/// an empty roster.
	/// </summary>
	[TestFixture]
	public class ShiftRosterApiTests
	{
		private const int DepartmentId = 10;
		private const string Me = "me-user";

		private Mock<IRosterService> _roster;
		private Mock<IAuthorizationService> _authorization;
		private Department _department;
		private ShiftsApiController _controller;
		private Activity _activity;
		private (DateTime From, DateTime To)? _asked;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			departments.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = "alice", FirstName = "Alice", LastName = "A" }
			});

			_authorization = new Mock<IAuthorizationService>();
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(ShiftManagementScope.None());

			_roster = new Mock<IRosterService>();
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, RosterResolveOptions __, CancellationToken ___) =>
				{
					_asked = (from, to);
					return new RosterWindow
					{
						DepartmentId = DepartmentId,
						TimeZone = _department.TimeZone,
						FromUtc = from,
						ToUtc = to,
						Segments = new List<RosterSegment>
						{
							new RosterSegment
							{
								DepartmentId = DepartmentId, UserId = "alice", ShiftId = 3, ShiftDayId = 30, ShiftName = "A Platoon", GroupId = 7,
								StartsOnUtc = new DateTime(2026, 3, 7, 12, 0, 0), EndsOnUtc = new DateTime(2026, 3, 8, 11, 0, 0),
								Source = RosterSegmentSources.Standing, IsHiddenMember = true
							}
						}
					};
				});

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_activity = new Activity("ShiftRosterApiTests").Start();

			_controller = new ShiftsApiController(Mock.Of<IShiftsService>(), departments.Object, Mock.Of<IPersonnelRolesService>(),
				Mock.Of<IDepartmentGroupsService>(), _authorization.Object, Mock.Of<IShiftStaffingService>(), Mock.Of<IWorkShiftsService>(),
				Mock.Of<IDepartmentSettingsService>(), Mock.Of<IUnitsService>(), Mock.Of<ICertificationService>(), _roster.Object,
				Mock.Of<ILaborRulesService>(), Mock.Of<Resgrid.Model.Providers.IEventAggregator>(), Mock.Of<Resgrid.Model.Services.IShiftPositionsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		[Test]
		public async Task Local_days_are_read_in_the_department_zone_and_segments_carry_utc_instants()
		{
			var result = (await _controller.GetRoster("2026-03-07", "2026-03-08")).Value;

			result.Status.Should().Be(ResponseHelper.Success);
			_asked.Should().NotBeNull();
			_asked.Value.From.Should().Be(new DateTime(2026, 3, 7, 5, 0, 0), "midnight EST");
			_asked.Value.To.Should().Be(new DateTime(2026, 3, 9, 4, 0, 0), "midnight EDT after the spring change");
			result.Data.TimeZone.Should().Be("Eastern Standard Time");

			var segment = result.Data.Segments.Should().ContainSingle().Subject;
			segment.Name.Should().Be("Alice A");
			segment.StartsOnUtc.Should().Be("2026-03-07T12:00:00.0000000Z");
			segment.EndsOnUtc.Should().Be("2026-03-08T11:00:00.0000000Z");
			segment.Hours.Should().Be(23m);
			segment.OnDuty.Should().BeTrue();
			segment.GroupId.Should().Be("7");
			segment.IsHiddenMember.Should().BeFalse("only shift supervisors see who is hidden");
		}

		[Test]
		public async Task Supervisors_see_the_hidden_member_flag()
		{
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(new ShiftManagementScope { AllGroups = true });

			var result = (await _controller.GetRoster("2026-03-07", "2026-03-07")).Value;

			result.Data.Segments.Should().ContainSingle().Which.IsHiddenMember.Should().BeTrue();
		}

		[Test]
		public async Task A_failed_roster_read_is_a_failure_not_an_empty_roster()
		{
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(DepartmentId, new InvalidOperationException("db down")));

			var result = (await _controller.GetRoster("2026-03-07", "2026-03-07")).Value;

			result.Status.Should().Be(ResponseHelper.Failure);
			result.Data.Segments.Should().BeEmpty();
		}

		[Test]
		public async Task A_range_longer_than_62_days_is_refused()
		{
			var result = (await _controller.GetRoster("2026-01-01", "2026-06-01")).Value;

			result.Status.Should().Be(ResponseHelper.Failure);
			_roster.Verify(x => x.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
