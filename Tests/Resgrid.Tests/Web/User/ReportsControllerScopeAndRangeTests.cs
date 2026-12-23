using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Reports.Activity;
using Resgrid.Web.Areas.User.Models.Reports.Calls;
using Resgrid.Web.Areas.User.Models.Reports.Params;
using Resgrid.Web.Areas.User.Models.Reports.Personnel;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Reports: an emailed report is built for its own department and lists who its subscriber may see, the open-call report
	/// seats each unit's own crew, the activity report reads each call once, and a picked range is department-local time.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ReportsControllerScopeAndRangeTests
	{
		private const int DepartmentId = 41;
		private const string Caller = "caller-1";

		private Dictionary<Type, Mock> _mocks;
		private string _internalToken;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_internalToken = Resgrid.Config.SecurityConfig.InternalReportsToken;

			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = "owner", TimeZone = "Eastern Standard Time" });
			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonViaMatrixAsync(It.IsAny<string>(), Caller, DepartmentId)).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SecurityConfig.InternalReportsToken = _internalToken;
			ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private ReportsController Build(bool signedIn = true)
		{
			var constructor = typeof(ReportsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(signedIn
					? new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Caller), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test")
					: new ClaimsIdentity())
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (ReportsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private static TModel Model<TModel>(IActionResult result) => result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TModel>().Which;

		[Test]
		public async Task An_emailed_personnel_report_lists_the_people_its_subscriber_may_see()
		{
			Resgrid.Config.SecurityConfig.InternalReportsToken = "internal-reports-test-value";
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentUnlimitedMinusDisabledAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "seen", UserName = "seen" }, new IdentityUser { Id = "unseen", UserName = "unseen" } });
			M<IDepartmentsService>().Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int departmentId, bool _) => new DepartmentMember { DepartmentId = departmentId, UserId = userId });
			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonViaMatrixAsync("seen", "subscriber", DepartmentId)).ReturnsAsync(true);
			M<IDepartmentGroupsService>().Setup(x => x.GetGroupForUserAsync("seen", DepartmentId)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 1, Name = "Station 1" });
			M<IPersonnelRolesService>().Setup(x => x.GetRolesForUserAsync("seen", DepartmentId)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { Name = "Medic" } });
			M<IUserProfileService>().Setup(x => x.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync((string userId, bool _) => new UserProfile { UserId = userId, FirstName = "First", LastName = userId });
			M<IDepartmentMemberSensitiveDataService>().Setup(x => x.GetResolvedForDepartmentAsync(DepartmentId, It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(new Dictionary<string, DepartmentMemberSensitiveData>());
			// The delivery worker calls with the token and nobody signed in.
			var controller = Build(signedIn: false);
			controller.Request.Headers["X-Internal-Reports-Token"] = "internal-reports-test-value";

			var row = Model<PersonnelReportView>(await controller.InternalRunReport((int)ReportTypes.Personnel, DepartmentId, "subscriber")).Rows.Should().ContainSingle().Which;

			row.Username.Should().Be("seen");
			row.Group.Should().Be("Station 1");
			row.Roles.Should().Be("Medic");
		}

		[Test]
		public async Task The_open_call_report_seats_each_units_own_crew()
		{
			M<ICallsService>().Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call>
			{
				new Call
				{
					CallId = 1, DepartmentId = DepartmentId, Name = "Fire", LoggedOn = DateTime.UtcNow,
					UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { UnitId = 1, DispatchedOn = DateTime.UtcNow }, new CallDispatchUnit { UnitId = 2, DispatchedOn = DateTime.UtcNow } }
				}
			});
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			M<IUsersService>().Setup(x => x.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new[] { "Ann", "Bob", "Cat", "Dan" }.Select(name => new UserGroupRole { UserId = name, FirstName = name, LastName = "Doe" }).ToList());
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = 1, Name = "Engine 1", Roles = new List<UnitRole> { new UnitRole { Name = "Driver" } } },
				// Two seats of one name.
				new Unit { UnitId = 2, Name = "Engine 2", Roles = new List<UnitRole> { new UnitRole { Name = "Driver" }, new UnitRole { Name = "Firefighter" }, new UnitRole { Name = "Firefighter" } } }
			});
			M<IUnitsService>().Setup(x => x.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitActiveRole>
			{
				new UnitActiveRole { UnitId = 1, Role = "Driver", UserId = "Ann" },
				new UnitActiveRole { UnitId = 2, Role = "Driver", UserId = "Bob" },
				new UnitActiveRole { UnitId = 2, Role = "Firefighter", UserId = "Cat" },
				new UnitActiveRole { UnitId = 2, Role = "Firefighter", UserId = "Dan" }
			});

			var units = Model<OpenCallResourceView>(await Build().ActiveCallsResourcesReport()).Calls.Single().Units;

			units[0].Roles.Values.Select(x => x.Name).Should().Equal("Ann Doe");
			units[1].Roles.Values.Select(x => x.Name).Should().Equal("Bob Doe", "Cat Doe", "Dan Doe");
			units[1].Roles.Keys.Should().Equal("Driver", "Firefighter", "Firefighter (2)");
		}

		[Test]
		public async Task The_activity_report_reads_each_call_once_and_skips_a_member_without_a_profile()
		{
			ArrangeMembers("Ann", "Bob", "no-profile");
			M<IUserProfileService>().Setup(x => x.GetAllProfilesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>
			{
				["Ann"] = new UserProfile { UserId = "Ann", FirstName = "Ann", LastName = "Doe" },
				["Bob"] = new UserProfile { UserId = "Bob", FirstName = "Bob", LastName = "Doe" }
			});
			M<IDepartmentGroupsService>().Setup(x => x.GetAllDepartmentGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, DepartmentGroup> { ["Ann"] = new DepartmentGroup { DepartmentGroupId = 1, Name = "Station 1" } });
			M<ICallsService>().Setup(x => x.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<Call>
			{
				new Call { CallId = 1, DepartmentId = DepartmentId, Type = "Fire", Dispatches = new List<CallDispatch> { new CallDispatch { UserId = "Ann" }, new CallDispatch { UserId = "Bob" } } }
			});
			M<IActionLogsService>().Setup(x => x.GetAllActionLogsInDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<ActionLog>
			{
				new ActionLog { UserId = "Ann", DestinationId = 1 }, new ActionLog { UserId = "Ann", DestinationId = 1 }, new ActionLog { UserId = "Ann", DestinationId = 2 }
			});
			M<IRecordsReportingService>().Setup(x => x.GetActivityAsync(DepartmentId, Caller, It.IsAny<RmsOperationalRecordType>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ReportActivityEntry>());
			M<IRecordsReportingService>().Setup(x => x.GetCallActivityAsync(DepartmentId, Caller, 1)).ReturnsAsync(new List<ReportActivityEntry>
			{
				new ReportActivityEntry { Participants = new List<ReportActivityParticipant> { new ReportActivityParticipant { UserId = "Ann" }, new ReportActivityParticipant { UserId = "Bob" } } }
			});

			var responses = Model<DepartmentActivityView>(await Build().DepartmentActivityReport()).Responses;

			responses.Select(x => x.Name).Should().Equal("Ann Doe", "Bob Doe");
			responses[0].Group.Should().Be("Station 1");
			responses[0].TotalCalls.Should().Be(1);
			responses[0].CallTypeCount.Should().Equal(new Tuple<string, int>("Fire", 3));
			responses[1].CallTypeCount.Should().Equal(new Tuple<string, int>("Fire", 1));
			M<IRecordsReportingService>().Verify(x => x.GetCallActivityAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>()), Times.Once);
			M<IActionLogsService>().Verify(x => x.GetAllActionLogsInDateRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Once);
		}

		private void ArrangeMembers(params string[] userIds) =>
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(userIds.Select(id => new IdentityUser { Id = id, UserName = id }).ToList());

		// Midnight to midnight in January, in a department five hours behind UTC.
		private static readonly DateTime Start = new DateTime(2026, 1, 15);
		private static readonly DateTime End = new DateTime(2026, 1, 16);
		private static readonly DateTime StartUtc = new DateTime(2026, 1, 15, 5, 0, 0);
		private static readonly DateTime EndUtc = new DateTime(2026, 1, 16, 5, 0, 0);

		/// <summary>A cleared date reaches the action as 1/1/0001 or as nothing, and SQL Server refuses that date.</summary>
		[Test]
		public async Task A_cleared_date_gives_the_departments_current_year_and_a_picked_one_is_kept()
		{
			var year = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")).Year;
			var picked = new DateTime(2026, 3, 4, 5, 6, 0);

			(await RangeAfterFilter(typeof(DateTime), default(DateTime), default(DateTime))).Should().Equal(new DateTime(year, 1, 1), new DateTime(year, 12, 31, 23, 59, 59));
			(await RangeAfterFilter(typeof(DateTime), picked, picked.AddDays(1))).Should().Equal(picked, picked.AddDays(1));
			(await RangeAfterFilter(typeof(DateTime?), default(DateTime), picked)).Should().Equal(null, picked);
		}

		private async Task<object[]> RangeAfterFilter(Type type, object start, object end)
		{
			var controller = Build();
			var descriptor = new ActionDescriptor
			{
				Parameters = new List<ParameterDescriptor>
				{
					new ParameterDescriptor { Name = "start", ParameterType = type },
					new ParameterDescriptor { Name = "end", ParameterType = type }
				}
			};
			var action = new ActionContext(controller.HttpContext, new RouteData(), descriptor);
			var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), new Dictionary<string, object> { ["start"] = start, ["end"] = end }, controller);

			await controller.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), controller)));

			return new[] { context.ActionArguments["start"], context.ActionArguments["end"] };
		}

		[Test]
		public async Task The_report_forms_offer_the_whole_current_year()
		{
			M<IUserProfileService>().Setup(x => x.GetAllProfilesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());

			var model = Model<PersonnelHoursReportParams>(await Build().PersonnelHoursReportParams());

			model.Start.Should().Be(new DateTime(model.Start.Year, 1, 1));
			model.End.Should().Be(new DateTime(model.Start.Year, 12, 31, 23, 59, 59));
		}

		[Test]
		public async Task The_hours_report_reads_the_picked_range_in_department_time()
		{
			ArrangeMembers();
			M<ICallsService>().Setup(x => x.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<Call>());
			M<IRecordsReportingService>().Setup(x => x.GetActivityAsync(DepartmentId, Caller, It.IsAny<RmsOperationalRecordType>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ReportActivityEntry>());

			var model = Model<PersonnelHoursView>(await Build().PersonnelHoursReport(Start, End));

			model.Start.Should().Be(Start, "the page shows the range as it was picked");
			model.End.Should().Be(End);
			M<ICallsService>().Verify(x => x.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, StartUtc, EndUtc), Times.Once);
			M<IRecordsReportingService>().Verify(x => x.GetActivityAsync(DepartmentId, Caller, It.IsAny<RmsOperationalRecordType>(), StartUtc, EndUtc), Times.Exactly(3));
		}

		[Test]
		public async Task The_staffing_history_and_attendance_reports_read_the_picked_range_in_department_time()
		{
			M<IUserStateService>().Setup(x => x.GetAllStatesForDepartmentInDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<UserState>());
			M<ICalendarService>().Setup(x => x.GetCheckInsByDepartmentDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<CalendarItemCheckIn>());
			M<ICalendarService>().Setup(x => x.GetAllCalendarItemsForDepartmentInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<CalendarItem>());

			await Build().PersonnelStaffingHistoryReport(false, 0, null, Start, End);
			await Build().EventAttendanceReport(Start, End);

			M<IUserStateService>().Verify(x => x.GetAllStatesForDepartmentInDateRangeAsync(DepartmentId, StartUtc, EndUtc), Times.Once);
			M<ICalendarService>().Verify(x => x.GetCheckInsByDepartmentDateRangeAsync(DepartmentId, StartUtc, EndUtc), Times.Once);
			M<ICalendarService>().Verify(x => x.GetAllCalendarItemsForDepartmentInRangeAsync(DepartmentId, StartUtc, EndUtc), Times.Once);
		}
	}
}
