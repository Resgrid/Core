using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1 performance budget (shifts plan: "10 years of history, 500 members and 40 shifts must meet the budget of on-duty ≤ 50 ms warm
	/// and ≤ 300 ms cold"). RosterService and RosterResolver run against in-memory stores that answer by range like the real reads, so the
	/// numbers are the service's own work, not the database's. Cold is an uncached read (a fresh service, nothing cached); warm is the cached
	/// on-duty bucket. Both run after a JIT warm-up and take the median of several runs so a slow CI agent's one-off pause does not fail them.
	/// Filter with <c>--filter TestCategory=Performance</c> (or exclude with <c>TestCategory!=Performance</c>).
	/// </summary>
	[TestFixture]
	[Category("Performance")]
	[NonParallelizable]
	public class RosterPerformanceBudgetTests
	{
		private const int DepartmentId = 1;
		private const int MemberCount = 500;
		private const int ShiftCount = 40;
		private const int GroupCount = 10;
		private const int Years = 10;
		private const int ColdRuns = 7;
		private const int WarmRuns = 15;
		private const double ColdBudgetMs = 300;
		private const double WarmBudgetMs = 50;

		private static readonly string[] RoleNames = { "Firefighter", "Engineer", "Captain", "Paramedic" };

		private Department _department;
		private List<Shift> _shifts;
		private SortedDictionary<DateTime, List<ShiftDay>> _daysByDate;
		private List<DepartmentMember> _members;
		private Dictionary<string, List<PersonnelRole>> _roles;
		private List<ShiftSignup> _signups;
		private List<MemberLeavePeriod> _leave;
		private int _dayCount;
		private bool _cacheWas;

		[OneTimeSetUp]
		public void BuildDepartment()
		{
			_department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			var users = Enumerable.Range(0, MemberCount).Select(i => $"user-{i:D3}").ToList();
			_members = users.Select(u => new DepartmentMember { DepartmentId = DepartmentId, UserId = u }).ToList();

			var roles = RoleNames.Select((name, i) => new PersonnelRole { PersonnelRoleId = i + 1, DepartmentId = DepartmentId, Name = name }).ToList();
			_roles = users.Select((u, i) => (u, i)).ToDictionary(x => x.u, x => new List<PersonnelRole> { roles[x.i % roles.Count] }, StringComparer.OrdinalIgnoreCase);

			// 40 shifts of four kinds (24 h from 07:00, 12 h days, 12 h nights, 10 h from 08:00), each with a group, role needs and about 12
			// standing members; every shift has a day on every date of ten years centred on today.
			_shifts = new List<Shift>();
			var kinds = new[] { (420, 1440), (420, 720), (1140, 720), (480, 600) };
			for (var s = 0; s < ShiftCount; s++)
			{
				var (start, duration) = kinds[s % kinds.Length];
				var shiftId = s + 1;
				var groupId = s % GroupCount + 1;
				_shifts.Add(new Shift
				{
					ShiftId = shiftId, DepartmentId = DepartmentId, Name = $"Shift {shiftId}", AssignmentType = (int)ShiftAssignmentTypes.Assigned,
					StartMinuteOfDay = start, DurationMinutes = duration, StartTime = ShiftTimes.FormatMinute(start, true),
					EndTime = ShiftTimes.FormatMinute((start + duration) % ShiftTimes.MinutesPerDay, true),
					Groups = new List<ShiftGroup>
					{
						new ShiftGroup
						{
							ShiftGroupId = shiftId, ShiftId = shiftId, DepartmentGroupId = groupId,
							Roles = roles.Select(r => new ShiftGroupRole { PersonnelRoleId = r.PersonnelRoleId, Required = 2 }).ToList()
						}
					},
					Personnel = users.Where((_, i) => i % ShiftCount == s).Select(u => new ShiftPerson { ShiftId = shiftId, UserId = u, GroupId = groupId }).ToList()
				});
			}

			var today = DateTime.UtcNow.Date;
			var first = today.AddYears(-Years / 2);
			var last = today.AddYears(Years / 2);
			_daysByDate = new SortedDictionary<DateTime, List<ShiftDay>>();
			var id = 0;
			for (var date = first; date <= last; date = date.AddDays(1))
			{
				var local = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
				var list = new List<ShiftDay>(ShiftCount);
				foreach (var shift in _shifts)
				{
					var day = new ShiftDay { ShiftDayId = ++id, ShiftId = shift.ShiftId, Day = local };
					ShiftTimes.Stamp(day, shift, _department);
					list.Add(day);
				}
				_daysByDate[local] = list;
			}
			_dayCount = id;

			// Some sign-ups (extra members on nearby days) and leave, so the resolver merges and checks, not only copies standing rosters.
			_signups = new List<ShiftSignup>();
			var signupId = 0;
			for (var offset = -3; offset <= 3; offset++)
			{
				var local = DateTime.SpecifyKind(today.AddDays(offset), DateTimeKind.Unspecified);
				foreach (var shift in _shifts)
				{
					var user = users[(shift.ShiftId * 7 + offset + MemberCount) % MemberCount];
					_signups.Add(new ShiftSignup
					{
						ShiftSignupId = ++signupId, ShiftId = shift.ShiftId, UserId = user, ShiftDay = local, DepartmentGroupId = shift.Groups.First().DepartmentGroupId,
						SignupTimestamp = local.AddDays(-7)
					});
				}
			}

			_leave = users.Where((_, i) => i % 25 == 0).Select(u => new MemberLeavePeriod
			{
				DepartmentId = DepartmentId, UserId = u, StartsOn = DateTime.UtcNow.AddDays(-1), EndsOn = DateTime.UtcNow.AddDays(2)
			}).ToList();
		}

		[SetUp]
		public void SetUp() => _cacheWas = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _cacheWas;

		private RosterService Service(ICacheProvider cache)
		{
			var reads = new Mock<IRosterReadRepository>();
			reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _shifts);
			reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken __) => DaysBetween(from, to).ToList());
			reads.Setup(x => x.GetShiftDaysEndingAfterAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, DateTime endsAfter, CancellationToken __) =>
					DaysBetween(from, to).Where(d => d.EndsOnUtc.HasValue && d.EndsOnUtc.Value > endsAfter).ToList());

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			departments.Setup(x => x.GetAllMembersForDepartmentIncludingDeletedAsync(DepartmentId)).ReturnsAsync(() => _members);

			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId)).ReturnsAsync(() => _roles);

			var signups = new Mock<IShiftSignupRepository>();
			signups.Setup(x => x.GetShiftSignupsByDepartmentIdAndDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime to) => _signups.Where(x => x.ShiftDay >= from && x.ShiftDay < to).ToList());

			var leave = new Mock<IMemberLeaveService>();
			leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime to) => _leave.Where(p => p.StartsOn < to && p.EndsOn > from).ToList());

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(x => x.GetShiftRosterPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy());

			var adjustments = new Mock<IShiftSegmentAdjustmentsRepository>();
			adjustments.Setup(x => x.GetForShiftDaysAsync(DepartmentId, It.IsAny<IEnumerable<int>>())).ReturnsAsync(new List<ShiftSegmentAdjustment>());

			return new RosterService(reads.Object, Mock.Of<IShiftsRepository>(), Mock.Of<IShiftDaysRepository>(), signups.Object, Mock.Of<IShiftSignupTradeRepository>(),
				departments.Object, roles.Object, Mock.Of<IDepartmentGroupsService>(), settings.Object, leave.Object, cache, Mock.Of<IDeploymentPersonnelRepository>(),
				Mock.Of<IDeploymentRepository>(), new Lazy<IShiftStaffingService>(() => Mock.Of<IShiftStaffingService>()),
				new Lazy<IShiftDispatchersService>(() => Mock.Of<IShiftDispatchersService>()), new Lazy<ICertificationService>(() => Mock.Of<ICertificationService>()),
				new Lazy<ICalendarService>(() => Mock.Of<ICalendarService>()), new Lazy<IRosterTrainingBookings>(() => Mock.Of<IRosterTrainingBookings>()),
				adjustments.Object, null);
		}

		private IEnumerable<ShiftDay> DaysBetween(DateTime fromLocalDate, DateTime toLocalDate)
		{
			// The store reads an index by date, as the database does: the cost of a range is the range, not ten years.
			for (var date = fromLocalDate.Date; date <= toLocalDate.Date; date = date.AddDays(1))
			{
				if (_daysByDate.TryGetValue(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), out var days))
				{
					foreach (var day in days)
						yield return new ShiftDay { ShiftDayId = day.ShiftDayId, ShiftId = day.ShiftId, Day = day.Day, StartsOnUtc = day.StartsOnUtc, EndsOnUtc = day.EndsOnUtc };
				}
			}
		}

		private static ICacheProvider MemoryCache()
		{
			var store = new Dictionary<string, string>(StringComparer.Ordinal);
			var cache = new Mock<ICacheProvider>();
			cache.Setup(x => x.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string key) => store.TryGetValue(key, out var value) ? value : null);
			cache.Setup(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, string value, TimeSpan _) => { store[key] = value; return true; });
			cache.Setup(x => x.GetOrAddStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, string value, TimeSpan _) => store.TryGetValue(key, out var existing) ? existing : store[key] = value);
			return cache.Object;
		}

		private static async Task<(double Ms, int Count)> TimeAsync(Func<Task<List<RosterSegment>>> read)
		{
			var watch = Stopwatch.StartNew();
			var segments = await read();
			watch.Stop();
			return (watch.Elapsed.TotalMilliseconds, segments?.Count ?? 0);
		}

		private static double Median(List<double> values)
		{
			var sorted = values.OrderBy(x => x).ToList();
			return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
		}

		[Test]
		public void The_department_is_the_size_the_budget_names()
		{
			_members.Should().HaveCount(MemberCount);
			_shifts.Should().HaveCount(ShiftCount);
			_dayCount.Should().BeGreaterThanOrEqualTo(ShiftCount * 365 * Years);
		}

		[Test]
		public async Task On_duty_meets_the_cold_budget()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = false;

			// JIT and first-touch warm-up: these runs are not measured.
			for (var i = 0; i < 2; i++)
				await Service(MemoryCache()).GetOnDutyAtAsync(DepartmentId, DateTime.UtcNow);

			var times = new List<double>();
			var count = 0;
			for (var i = 0; i < ColdRuns; i++)
			{
				var service = Service(MemoryCache());
				var (ms, onDuty) = await TimeAsync(() => service.GetOnDutyAtAsync(DepartmentId, DateTime.UtcNow));
				times.Add(ms);
				count = onDuty;
			}

			var median = Median(times);
			TestContext.WriteLine($"Cold on-duty: median {median:F1} ms over {ColdRuns} runs ({string.Join(", ", times.Select(x => x.ToString("F1")))}); {count} on duty.");
			count.Should().BeGreaterThan(0, "the read must do real work: someone is on duty now");
			median.Should().BeLessThanOrEqualTo(ColdBudgetMs, "on-duty cold budget (shifts plan)");
		}

		[Test]
		public async Task On_duty_meets_the_warm_budget()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var service = Service(MemoryCache());

			// Fills the on-duty bucket (and warms the JIT); not measured.
			var first = await service.GetOnDutyAtAsync(DepartmentId, DateTime.UtcNow);
			await service.GetOnDutyAtAsync(DepartmentId, DateTime.UtcNow);

			var times = new List<double>();
			var count = 0;
			for (var i = 0; i < WarmRuns; i++)
			{
				var (ms, onDuty) = await TimeAsync(() => service.GetOnDutyAtAsync(DepartmentId, DateTime.UtcNow));
				times.Add(ms);
				count = onDuty;
			}

			var median = Median(times);
			TestContext.WriteLine($"Warm on-duty: median {median:F1} ms over {WarmRuns} runs ({string.Join(", ", times.Select(x => x.ToString("F1")))}); {count} on duty.");
			first.Should().NotBeEmpty();
			count.Should().BeGreaterThan(0);
			median.Should().BeLessThanOrEqualTo(WarmBudgetMs, "on-duty warm budget (shifts plan)");
		}
	}
}
