using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftSchedule;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts workspace pages (shifts plan §5.3, SM2; agent W2): the day feed's range, fill state and the caller's own state (waitlist rows are
	/// stored Denied = true and match on Kind alone), department wall-clock strings (never the server's or the browser's zone), the feed's
	/// refusal when the roster cannot be read, the approvals page for members without approvals, the workspace flag failing closed, the
	/// strings each page hands to its element, and the views (heading standard, no FullCalendar left on shift pages).
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ShiftScheduleControllerTests
	{
		private const int DepartmentId = 61;
		private const string Me = "me-1";
		private const string Other = "member-2";
		private const int EmtRole = 7;
		private const int MedicRole = 8;
		private const int StationOne = 3;

		private static readonly Department Department = new Department { DepartmentId = DepartmentId, Name = "Station 61", TimeZone = "Eastern Standard Time", Use24HourTime = true };

		private Dictionary<Type, Mock> _mocks;
		private DefaultHttpContext _http;
		private CultureInfo _culture;
		private CultureInfo _uiCulture;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentCulture;
			_uiCulture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

			_mocks = new Dictionary<Type, Mock>();
			var text = M<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace>>();
			text.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			text.Setup(x => x.GetAllStrings(It.IsAny<bool>())).Returns(new[]
			{
				new LocalizedString("Schedule.Loading", "Loading"),
				new LocalizedString("Calendar.Month", "Month"),
				new LocalizedString("Coverage.Label", "Coverage by day"),
				new LocalizedString("Signups.SignUp", "Sign up"),
				new LocalizedString("MySchedule.Upcoming", "Upcoming"),
				new LocalizedString("Approvals.Approve", "Approve"),
				new LocalizedString("Board.Title", "Roster board (W1)")
			});
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Department);
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = StationOne, DepartmentId = DepartmentId, Name = "Station 1" } });
			M<IPersonnelRolesService>().Setup(x => x.GetRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = EmtRole, DepartmentId = DepartmentId, Name = "EMT" },
				new PersonnelRole { PersonnelRoleId = MedicRole, DepartmentId = DepartmentId, Name = "Paramedic" }
			});
			M<IPersonnelRolesService>().Setup(x => x.GetRolesForUserAsync(Me, DepartmentId))
				.ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = EmtRole, DepartmentId = DepartmentId, Name = "EMT" } });
			M<IShiftsService>().Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift>());
			M<IShiftStaffingService>().Setup(x => x.GetStaffingForRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ShiftDayStaffing>());
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			CultureInfo.CurrentCulture = _culture;
			CultureInfo.CurrentUICulture = _uiCulture;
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

		private ShiftScheduleController Build()
		{
			var constructor = typeof(ShiftScheduleController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}
				return mock.Object;
			}).ToArray();

			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, Me), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString(CultureInfo.InvariantCulture)) };
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			var controller = (ShiftScheduleController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			controller.Url = Mock.Of<IUrlHelper>();
			return controller;
		}

		// ---------------------------------------------------------------- pure shaping

		[Test]
		public void range_defaults_to_a_week_back_for_six_weeks_and_never_reads_more_than_62_days()
		{
			var today = new DateTime(2026, 12, 7);

			ShiftScheduleDays.Range(null, null, today).Should().Be((new DateTime(2026, 11, 30), new DateTime(2027, 1, 10)));
			ShiftScheduleDays.Range("2026-12-01", null, today).Should().Be((new DateTime(2026, 12, 1), new DateTime(2027, 1, 11)));
			ShiftScheduleDays.Range(null, "2026-12-31", today).Should().Be((new DateTime(2026, 11, 20), new DateTime(2026, 12, 31)));
			ShiftScheduleDays.Range("2026-12-10", "2026-12-01", today).Should().Be((new DateTime(2026, 12, 10), new DateTime(2026, 12, 10)));
			ShiftScheduleDays.Range("2026-01-01", "2026-12-31", today).Should().Be((new DateTime(2026, 1, 1), new DateTime(2026, 3, 3)));
			// Only yyyy-MM-dd: anything else is no date (no culture-dependent parsing of 12/07/2026).
			ShiftScheduleDays.Range("12/07/2026", "nonsense", today).Should().Be((new DateTime(2026, 11, 30), new DateTime(2027, 1, 10)));
		}

		[Test]
		public void fill_state_is_filled_short_open_or_none()
		{
			ShiftScheduleDays.FillOf(0, 0).Should().Be("none");
			ShiftScheduleDays.FillOf(3, 0).Should().Be("filled");
			ShiftScheduleDays.FillOf(3, 1).Should().Be("short");
			ShiftScheduleDays.FillOf(3, 3).Should().Be("open");
			ShiftScheduleDays.FillOf(0, 2).Should().Be("short");
		}

		private static Shift SignupShift(bool requireApproval = false) => new Shift
		{
			ShiftId = 40,
			DepartmentId = DepartmentId,
			Name = "Night medic",
			Color = "#2f4050",
			AssignmentType = (int)ShiftAssignmentTypes.Signup,
			StartTime = "19:00",
			EndTime = "07:00",
			RequireApproval = requireApproval,
			Groups = new List<ShiftGroup>
			{
				new ShiftGroup
				{
					DepartmentGroupId = StationOne,
					Roles = new List<ShiftGroupRole>
					{
						new ShiftGroupRole { PersonnelRoleId = EmtRole, Required = 2 },
						new ShiftGroupRole { PersonnelRoleId = MedicRole, Required = 1 }
					}
				}
			}
		};

		private static ShiftDaySchedule Schedule(Shift shift, DateTime day, List<ShiftDayRosterEntry> roster = null, List<ShiftSignup> signups = null,
			Dictionary<int, Dictionary<int, int>> needs = null)
		{
			var shiftDay = new ShiftDay { ShiftDayId = 900, ShiftId = shift.ShiftId, Shift = shift, Day = day };
			return new ShiftDaySchedule
			{
				Shift = shift,
				Day = shiftDay,
				Roster = roster ?? new List<ShiftDayRosterEntry>(),
				Signups = signups ?? new List<ShiftSignup>(),
				Needs = needs ?? new Dictionary<int, Dictionary<int, int>> { [StationOne] = new Dictionary<int, int> { [EmtRole] = 1, [MedicRole] = 1 } },
				StartsOnUtc = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc),
				EndsOnUtc = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc)
			};
		}

		private static readonly IReadOnlyDictionary<int, string> GroupNames = new Dictionary<int, string> { [StationOne] = "Station 1" };
		private static readonly IReadOnlyDictionary<int, string> RoleNames = new Dictionary<int, string> { [EmtRole] = "EMT", [MedicRole] = "Paramedic" };

		[Test]
		public void a_night_shift_day_is_wall_clock_text_on_its_own_date_with_needs_by_group_and_role()
		{
			var now = new DateTime(2026, 12, 7, 10, 0, 0);
			var item = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), new DateTime(2026, 12, 8)), Me, now, GroupNames, RoleNames);

			item.Key.Should().Be("s:900");
			item.Kind.Should().Be(1);
			item.LocalDay.Should().Be("2026-12-08");
			item.Start.Should().Be("2026-12-08T19:00:00");
			item.End.Should().Be("2026-12-09T07:00:00");
			item.StartUtc.Should().Be("2026-12-09T00:00:00Z");
			item.AllDay.Should().BeFalse();
			item.Required.Should().Be(3);
			item.Needed.Should().Be(2);
			item.Fill.Should().Be("short");
			item.Groups.Should().ContainSingle();
			item.Groups[0].Name.Should().Be("Station 1");
			item.Groups[0].Needs.Select(n => (n.Name, n.Required, n.Needed)).Should().Equal(("EMT", 2, 1), ("Paramedic", 1, 1));
			item.MyState.Should().Be(0);
			item.CanSignup.Should().BeTrue();
			item.Started.Should().BeFalse();
		}

		[Test]
		public void a_waitlist_row_is_stored_denied_and_still_reads_as_waitlisted_not_denied()
		{
			// Agent B stores waitlist rows with Denied = true and Kind = 3 (like Removal rows); only a Kind 0 denial is a denied request.
			var signups = new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, UserId = Me, DepartmentGroupId = StationOne, Denied = true, Kind = (int)ShiftSignupKinds.Waitlist, SignupTimestamp = new DateTime(2026, 12, 1) },
				new ShiftSignup { ShiftSignupId = 2, UserId = Other, DepartmentGroupId = StationOne, Denied = true, Kind = (int)ShiftSignupKinds.Waitlist, SignupTimestamp = new DateTime(2026, 12, 2) }
			};

			var item = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), new DateTime(2026, 12, 8), signups: signups), Me, new DateTime(2026, 12, 7), GroupNames, RoleNames);

			item.MyState.Should().Be(4);
			item.Mine.Should().BeTrue();
			item.MyWaitlistId.Should().Be(1);
			item.MyGroupId.Should().Be(StationOne);
			item.Waitlisted.Should().Be(2);
			item.Groups[0].Waitlisted.Should().Be(2);
			item.CanSignup.Should().BeFalse("a waitlisted member leaves the waitlist rather than signing up again");
		}

		[Test]
		public void a_denied_request_reads_denied_and_a_removal_marker_does_not()
		{
			var denied = new List<ShiftSignup> { new ShiftSignup { ShiftSignupId = 5, UserId = Me, Denied = true, Kind = (int)ShiftSignupKinds.Signup } };
			ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), new DateTime(2026, 12, 8), signups: denied), Me, new DateTime(2026, 12, 7), GroupNames, RoleNames)
				.MyState.Should().Be(3);

			var removed = new List<ShiftSignup> { new ShiftSignup { ShiftSignupId = 6, UserId = Me, Denied = true, Kind = (int)ShiftSignupKinds.Removal } };
			ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), new DateTime(2026, 12, 8), signups: removed), Me, new DateTime(2026, 12, 7), GroupNames, RoleNames)
				.MyState.Should().Be(0);
		}

		[Test]
		public void the_callers_own_state_on_duty_pending_or_off_and_only_a_signup_can_be_withdrawn()
		{
			var day = new DateTime(2026, 12, 8);
			var now = new DateTime(2026, 12, 7);

			var onDuty = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), day, roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = "ME-1", DepartmentGroupId = StationOne, Source = ShiftRosterSources.Signup, ShiftSignupId = 77 }
			}), Me, now, GroupNames, RoleNames);
			onDuty.MyState.Should().Be(1, "user ids compare without case");
			onDuty.MySignupId.Should().Be(77);
			onDuty.OnDuty.Should().Be(1);
			onDuty.CanSignup.Should().BeFalse();

			var pending = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(true), day, roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Signup, ShiftSignupId = 78, ApprovalPending = true }
			}), Me, now, GroupNames, RoleNames);
			pending.MyState.Should().Be(2);
			pending.RequireApproval.Should().BeTrue();
			pending.OnDuty.Should().Be(0);

			var traded = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), day, roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Trade, ShiftSignupId = 79, TradedFromUserId = Other }
			}), Me, now, GroupNames, RoleNames);
			traded.MyState.Should().Be(1);
			traded.MySource.Should().Be((int)ShiftRosterSources.Trade);
			traded.MySignupId.Should().BeNull("a trade replacement is backed by someone else's sign-up");

			var off = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), day, roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Assigned, OnLeave = true }
			}), Me, now, GroupNames, RoleNames);
			off.MyState.Should().Be(5);
		}

		[Test]
		public void a_started_day_cannot_take_sign_ups()
		{
			var item = ShiftScheduleDays.FromSchedule(Schedule(SignupShift(), new DateTime(2026, 12, 8)), Me, new DateTime(2026, 12, 9, 8, 0, 0), GroupNames, RoleNames);
			item.Started.Should().BeTrue();
			item.IsOver.Should().BeTrue();
			item.CanSignup.Should().BeFalse();
		}

		// ---------------------------------------------------------------- the feed

		[Test]
		public async Task days_reads_the_department_range_and_answers_wall_clock_text_with_options()
		{
			var shift = SignupShift();
			M<IShiftsService>().Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31), null))
				.ReturnsAsync(new List<ShiftDaySchedule> { Schedule(shift, new DateTime(2026, 12, 8)) });
			M<IShiftsService>().Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift> { shift });

			var result = await Build().Days("2026-12-01", "2026-12-31");

			var json = result.Should().BeOfType<JsonResult>().Subject.Value.Should().BeOfType<ShiftScheduleDaysJson>().Subject;
			json.From.Should().Be("2026-12-01");
			json.To.Should().Be("2026-12-31");
			json.IanaTimeZone.Should().Be("America/New_York");
			json.Use24HourTime.Should().BeTrue();
			json.TodayLocal.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}$");
			json.NowLocal.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$", "wall-clock text never carries a zone");
			json.MyRoleIds.Should().Equal(EmtRole);
			json.Days.Should().ContainSingle().Which.Start.Should().Be("2026-12-08T19:00:00");
			json.Shifts.Should().ContainSingle().Which.Id.Should().Be("40");
			json.Groups.Should().ContainSingle().Which.Name.Should().Be("Station 1");
			json.CoverageVisible.Should().BeFalse("the member may not see coverage");
		}

		[Test]
		public async Task days_refuses_with_503_rather_than_an_empty_roster_when_the_roster_cannot_be_read()
		{
			M<IShiftsService>().Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
				.ThrowsAsync(new RosterUnavailableException(DepartmentId, new TimeoutException("down")));

			var controller = Build();
			var result = await controller.Days();

			controller.Response.StatusCode.Should().Be(503);
			result.Should().BeOfType<JsonResult>();
		}

		// ---------------------------------------------------------------- My schedule: history pages and removed days (smW4)

		[Test]
		public void history_pages_are_thirty_local_days_back_from_today_and_stop_a_year_back()
		{
			var today = new DateTime(2026, 12, 8);
			var floor = today.AddDays(-ShiftScheduleDays.HistoryMaxDaysBack);

			ShiftScheduleDays.HistoryPageDays.Should().Be(30);
			ShiftScheduleDays.HistoryMaxDaysBack.Should().Be(365);

			// First page: the 30 days ending today; the next page ends the day before it starts.
			ShiftScheduleDays.HistoryPage(null, today).Should().Be((new DateTime(2026, 11, 9), today, (DateTime?)new DateTime(2026, 11, 8)));
			ShiftScheduleDays.HistoryPage("2026-11-08", today).Should().Be((new DateTime(2026, 10, 10), new DateTime(2026, 11, 8), (DateTime?)new DateTime(2026, 10, 9)));

			// Never after today, never before the oldest day kept; anything but yyyy-MM-dd is today.
			ShiftScheduleDays.HistoryPage("2027-01-15", today).Should().Be((new DateTime(2026, 11, 9), today, (DateTime?)new DateTime(2026, 11, 8)));
			ShiftScheduleDays.HistoryPage("12/01/2026", today).Should().Be((new DateTime(2026, 11, 9), today, (DateTime?)new DateTime(2026, 11, 8)));
			ShiftScheduleDays.HistoryPage("2020-01-01", today).Should().Be((floor, floor, (DateTime?)null));

			// The last page is shorter and has no older page.
			var nearFloor = floor.AddDays(10);
			ShiftScheduleDays.HistoryPage(ShiftScheduleDays.DayText(nearFloor), today).Should().Be((floor, nearFloor, (DateTime?)null));
			var exact = floor.AddDays(29);
			ShiftScheduleDays.HistoryPage(ShiftScheduleDays.DayText(exact), today).Should().Be((floor, exact, (DateTime?)null));
			var oneMore = floor.AddDays(30);
			ShiftScheduleDays.HistoryPage(ShiftScheduleDays.DayText(oneMore), today).Should().Be((floor.AddDays(1), oneMore, (DateTime?)floor));

			// Walking the pages from today reaches the floor in 13 pages, every day once.
			var covered = new HashSet<DateTime>();
			string end = null;
			var pages = 0;
			while (true)
			{
				var (from, to, older) = ShiftScheduleDays.HistoryPage(end, today);
				pages++;
				for (var d = from; d <= to; d = d.AddDays(1))
					covered.Add(d).Should().BeTrue("pages never overlap");
				if (older == null)
					break;
				older.Value.Should().Be(from.AddDays(-1));
				end = ShiftScheduleDays.DayText(older.Value);
			}

			pages.Should().Be(13);
			covered.Count.Should().Be(ShiftScheduleDays.HistoryMaxDaysBack + 1);
			covered.Min().Should().Be(floor);
			covered.Max().Should().Be(today);
		}

		[Test]
		public void history_holds_over_days_the_member_was_on_or_off_on_leave_and_static_days_they_staffed()
		{
			ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = true, MyState = 1 }).Should().BeTrue();
			ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = true, MyState = 5 }).Should().BeTrue("off on leave is still the member's day");
			ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = false, MyState = 1 }).Should().BeFalse("a running or coming day is upcoming");
			foreach (var state in new[] { 0, 2, 3, 4 })
				ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = true, MyState = state }).Should().BeFalse($"state {state} never became duty");
			ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = true, Kind = 2, Mine = true, MyState = 1 }).Should().BeTrue();
			ShiftScheduleDays.InHistory(new ShiftScheduleDayJson { IsOver = true, Kind = 2, Mine = false }).Should().BeFalse();
			ShiftScheduleDays.InHistory(null).Should().BeFalse();
		}

		[Test]
		public async Task my_history_reads_the_page_and_answers_only_the_callers_past_days_newest_first()
		{
			var shift = SignupShift();
			var localToday = DateTime.UtcNow.TimeConverter(Department).Date;
			var (from, to, older) = ShiftScheduleDays.HistoryPage(null, localToday);

			var worked = Schedule(shift, localToday.AddDays(-10), roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Signup, ShiftSignupId = 70 }
			});
			worked.Day.ShiftDayId = 901;
			var off = Schedule(shift, localToday.AddDays(-3), roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Assigned, OnLeave = true }
			});
			off.Day.ShiftDayId = 902;
			var someoneElse = Schedule(shift, localToday.AddDays(-5), roster: new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Other, DepartmentGroupId = StationOne, Source = ShiftRosterSources.Signup, ShiftSignupId = 71 }
			});
			someoneElse.Day.ShiftDayId = 903;
			var refused = Schedule(shift, localToday.AddDays(-4), signups: new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 72, UserId = Me, Denied = true, Kind = (int)ShiftSignupKinds.Signup }
			});
			refused.Day.ShiftDayId = 904;
			var otherDepartment = Schedule(new Shift { ShiftId = 41, DepartmentId = DepartmentId + 1, Name = "Elsewhere", StartTime = "07:00", EndTime = "19:00" }, localToday.AddDays(-6),
				roster: new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = Me, Source = ShiftRosterSources.Signup } });
			otherDepartment.Day.ShiftDayId = 905;

			M<IShiftsService>().Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, from, to, null))
				.ReturnsAsync(new List<ShiftDaySchedule> { worked, off, someoneElse, refused, otherDepartment });

			var json = (await Build().MyHistory()).Should().BeOfType<JsonResult>().Subject.Value.Should().BeOfType<ShiftScheduleHistoryJson>().Subject;

			json.From.Should().Be(ShiftScheduleDays.DayText(from));
			json.To.Should().Be(ShiftScheduleDays.DayText(localToday));
			json.Older.Should().Be(ShiftScheduleDays.DayText(older.Value));
			json.MaxDaysBack.Should().Be(365);
			json.Days.Select(x => x.ShiftDayId).Should().Equal(new int?[] { 902, 901 }, "newest first; another member's, a refused and another department's day are not history");
			json.Days.Select(x => x.MyState).Should().Equal(5, 1);
			json.Days.Should().OnlyContain(x => x.IsOver && x.Groups.Count == 0 && x.GroupIds.Count == 0, "history rows carry no needs");
		}

		[Test]
		public async Task my_history_and_my_removed_refuse_with_503_rather_than_an_empty_list_when_the_roster_cannot_be_read()
		{
			M<IShiftsService>().Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
				.ThrowsAsync(new RosterUnavailableException(DepartmentId, new TimeoutException("down")));

			var history = Build();
			(await history.MyHistory("2026-11-01")).Should().BeOfType<JsonResult>();
			history.Response.StatusCode.Should().Be(503);

			var removed = Build();
			(await removed.MyRemoved()).Should().BeOfType<JsonResult>();
			removed.Response.StatusCode.Should().Be(503);
		}

		[Test]
		public async Task my_removed_reads_a_week_back_to_ninety_days_ahead_and_lists_removed_and_refused_days_with_the_note()
		{
			var shift = SignupShift();
			var localToday = DateTime.UtcNow.TimeConverter(Department).Date;
			var (from, to) = RemovedShiftDays.Window(localToday);

			var removed = Schedule(shift, localToday.AddDays(5), signups: new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 80, UserId = Me, DepartmentGroupId = StationOne, Denied = true, Kind = (int)ShiftSignupKinds.Removal, ReviewNote = "  Station closed  " }
			});
			removed.Day.ShiftDayId = 911;
			var refused = Schedule(shift, localToday.AddDays(-2), signups: new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 81, UserId = Me, Denied = true, Kind = (int)ShiftSignupKinds.Signup }
			});
			refused.Day.ShiftDayId = 912;
			var waitlisted = Schedule(shift, localToday.AddDays(6), signups: new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 82, UserId = Me, DepartmentGroupId = StationOne, Denied = true, Kind = (int)ShiftSignupKinds.Waitlist }
			});
			waitlisted.Day.ShiftDayId = 913;
			var backOn = Schedule(shift, localToday.AddDays(7), signups: new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 83, UserId = Me, DepartmentGroupId = StationOne, Denied = true, Kind = (int)ShiftSignupKinds.Removal }
			}, roster: new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = StationOne, Source = ShiftRosterSources.SupervisorAssigned } });
			backOn.Day.ShiftDayId = 914;

			M<IShiftsService>().Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, from, to, null))
				.ReturnsAsync(new List<ShiftDaySchedule> { removed, refused, waitlisted, backOn });

			var json = (await Build().MyRemoved()).Should().BeOfType<JsonResult>().Subject.Value.Should().BeOfType<ShiftScheduleRemovedJson>().Subject;

			json.From.Should().Be(ShiftScheduleDays.DayText(localToday.AddDays(-7)));
			json.To.Should().Be(ShiftScheduleDays.DayText(localToday.AddDays(90)));
			json.DaysAhead.Should().Be(90);
			json.Days.Select(x => x.ShiftDayId).Should().Equal(912, 911);

			var refusedRow = json.Days[0];
			refusedRow.Removed.Should().BeFalse();
			refusedRow.ShiftSignupId.Should().Be(81);
			refusedRow.IsOver.Should().BeTrue();
			refusedRow.GroupName.Should().BeEmpty();

			var removedRow = json.Days[1];
			removedRow.Key.Should().Be("s:911");
			removedRow.Removed.Should().BeTrue();
			removedRow.Note.Should().Be("Station closed");
			removedRow.GroupId.Should().Be(StationOne);
			removedRow.GroupName.Should().Be("Station 1");
			removedRow.Name.Should().Be("Night medic");
			removedRow.Start.Should().Be(ShiftScheduleDays.DayText(localToday.AddDays(5)) + "T19:00:00", "department wall clock");
			removedRow.End.Should().Be(ShiftScheduleDays.DayText(localToday.AddDays(6)) + "T07:00:00");
			removedRow.IsOver.Should().BeFalse();
		}

		[Test]
		public async Task my_schedule_hands_the_element_its_history_and_removed_routes()
		{
			var page = (ShiftSchedulePageView)((ViewResult)await Build().MySchedule()).Model;

			page.Config.HistoryUrl.Should().Be("/User/ShiftSchedule/MyHistory");
			page.Config.RemovedUrl.Should().Be("/User/ShiftSchedule/MyRemoved");
		}

		// ---------------------------------------------------------------- pages

		[Test]
		public async Task approvals_is_not_found_for_a_member_with_nothing_to_approve()
		{
			var controller = Build();

			(await controller.Approvals()).Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task the_workspace_flag_fails_closed()
		{
			M<IFeatureToggleService>().Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true, null)).ReturnsAsync(false);
			(await Build().IsWorkspaceEnabledAsync()).Should().BeFalse();

			M<IFeatureToggleService>().Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true, null)).ThrowsAsync(new InvalidOperationException("flags down"));
			(await Build().IsWorkspaceEnabledAsync()).Should().BeFalse();
		}

		[Test]
		public async Task each_page_hands_its_element_only_its_own_strings_and_a_department_config()
		{
			var controller = Build();

			var view = (await controller.Calendar(40)).Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("Page");
			var page = view.Model.Should().BeOfType<ShiftSchedulePageView>().Subject;
			page.Element.Should().Be("rg-shifts-calendar");
			page.Strings.Keys.Should().BeEquivalentTo("Schedule.Loading", "Calendar.Month", "Coverage.Label");
			page.Config.ShiftId.Should().Be(40);
			page.Config.DepartmentId.Should().Be(DepartmentId);
			page.Config.IanaTimeZone.Should().Be("America/New_York");
			page.Config.Use24HourTime.Should().BeTrue();
			page.Config.NotificationsUrl.Should().Be("/User/ShiftNotifications/Mine");
			page.Config.SubscribeUrl.Should().Be("/User/ShiftSharing/Index");
			page.Config.DayUrl.Should().Contain("{id}");

			var signups = (ShiftSchedulePageView)((ViewResult)await controller.Signups()).Model;
			signups.Element.Should().Be("rg-shift-signup-board");
			signups.Strings.Keys.Should().BeEquivalentTo("Schedule.Loading", "Signups.SignUp", "Coverage.Label");

			var mine = (ShiftSchedulePageView)((ViewResult)await controller.MySchedule()).Model;
			mine.Element.Should().Be("rg-shift-my-schedule");
			mine.Strings.Keys.Should().BeEquivalentTo("Schedule.Loading", "MySchedule.Upcoming");
		}

		// ---------------------------------------------------------------- views and assets

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return directory!.FullName;
		}

		private static string Read(params string[] parts) => System.IO.File.ReadAllText(Path.Combine(new[] { RepositoryRoot() }.Concat(parts).ToArray()));

		[Test]
		public void the_pages_render_inside_the_workspace_shell_with_its_tab_keys()
		{
			var page = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "ShiftSchedule", "Page.cshtml");
			page.Should().Contain("PartialAsync(\"~/Areas/User/Views/ShiftWorkspace/_Shell.cshtml\")", "the pages share the workspace heading and tab strip");
			page.Should().Contain("ViewData[\"WorkspaceTitle\"]").And.Contain("ViewData[\"WorkspaceSubtitle\"]").And.Contain("ViewData[\"WorkspaceTab\"]");
			page.Should().NotContain("<button", "module navigation is the tab strip under the heading, not buttons beside the title");
			System.IO.File.Exists(Path.Combine(RepositoryRoot(), "Web", "Resgrid.Web", "Areas", "User", "Views", "ShiftSchedule", "_Shell.cshtml"))
				.Should().BeFalse("the temporary shell was replaced by the workspace shell");
			foreach (var element in new[] { "rg-shifts-calendar", "rg-shift-signup-board", "rg-shift-my-schedule", "rg-shift-approvals" })
				page.Should().Contain($"<{element} strings=\"@strings\" config=\"@config\"", element + " gets its strings and config");

			// The sections are the workspace tab keys, so the right tab is marked active.
			ShiftScheduleController.CalendarSection.Should().Be(Resgrid.Web.ViewComponents.ShiftWorkspaceTabKeys.Calendar);
			ShiftScheduleController.SignupsSection.Should().Be(Resgrid.Web.ViewComponents.ShiftWorkspaceTabKeys.Signups);
			ShiftScheduleController.MyScheduleSection.Should().Be(Resgrid.Web.ViewComponents.ShiftWorkspaceTabKeys.MySchedule);
			ShiftScheduleController.ApprovalsSection.Should().Be(Resgrid.Web.ViewComponents.ShiftWorkspaceTabKeys.Approvals);
		}

		[Test]
		public void no_shift_page_loads_fullcalendar_any_more()
		{
			var calendar = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "ShiftCalendar.cshtml");
			calendar.Should().NotContainEquivalentOf("fullcalendar");
			calendar.Should().Contain("ShiftSchedule/_CalendarElement.cshtml");
			Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "Index.cshtml").Should().NotContainEquivalentOf("fullcalendar");

			var scripts = Path.Combine(RepositoryRoot(), "Web", "Resgrid.Web", "wwwroot", "js", "app", "internal", "shifts");
			System.IO.File.Exists(Path.Combine(scripts, "resgrid.shifts.calendar.js")).Should().BeFalse();
			System.IO.File.Exists(Path.Combine(scripts, "resgrid.shifts.index.js")).Should().BeFalse();
		}

		[Test]
		public void the_elements_are_registered_with_strings_and_config()
		{
			var elements = Read("Web", "Resgrid.Web", "Areas", "User", "Apps", "src", "elements.ts");
			foreach (var tag in new[] { "'rg-shifts-calendar'", "'rg-shift-signup-board'", "'rg-shift-my-schedule'", "'rg-shift-approvals'" })
				elements.Should().Contain(tag);
			elements.Should().Contain("{ attribute: 'config', property: 'config', type: 'json'");
			elements.Should().Contain("{ attribute: 'shiftid', property: 'shiftId', type: 'number' }");
		}

		[Test]
		public void every_key_the_server_side_reads_is_in_the_english_resources()
		{
			var resx = Read("Core", "Resgrid.Localization", "Areas", "User", "ShiftWorkspace", "ShiftWorkspace.en.resx");
			foreach (var key in new[]
			{
				"Calendar.Title", "Calendar.Subtitle", "Signups.Title", "Signups.Subtitle", "MySchedule.Title", "MySchedule.Subtitle", "Approvals.Title",
				"Approvals.Subtitle", "Schedule.Loading", "Schedule.LoadError"
			})
				resx.Should().Contain($"<data name=\"{key}\"", key);

			// Every page prefix stays inside W2's agreed set (W1 keeps its keys off them).
			ShiftScheduleController.StringPrefixes.Values.SelectMany(x => x).Distinct()
				.Should().BeSubsetOf(new[] { "Schedule.", "Calendar.", "Signups.", "MySchedule.", "Approvals.", "Coverage." });
		}
	}
}
