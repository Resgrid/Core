using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>A scheduled call's check-in timers run from its dispatch time, not from when it was typed in.</summary>
	[TestFixture]
	public class ScheduledCallTimingTests
	{
		private CheckInTimerService _service;

		[SetUp]
		public void SetUp()
		{
			var configs = new Mock<ICheckInTimerConfigRepository>();
			configs.Setup(x => x.GetByDepartmentIdAsync(10)).ReturnsAsync(new List<CheckInTimerConfig>
			{
				new CheckInTimerConfig { TimerTargetType = 0, DurationMinutes = 30, WarningThresholdMinutes = 5, IsEnabled = true }
			});
			var overrides = new Mock<ICheckInTimerOverrideRepository>();
			overrides.Setup(x => x.GetMatchingOverridesAsync(10, null, 0)).ReturnsAsync(new List<CheckInTimerOverride>());
			var records = new Mock<ICheckInRecordRepository>();
			records.Setup(x => x.GetByCallIdAsync(1)).ReturnsAsync(new List<CheckInRecord>());
			_service = new CheckInTimerService(configs.Object, overrides.Object, records.Object, Mock.Of<IActionLogsService>(), Mock.Of<IUnitsService>(),
				Mock.Of<ICallsService>(), Mock.Of<ICoreEventService>());
		}

		private static Call Scheduled(double dispatchInMinutes, bool dispatched) => new Call
		{
			CallId = 1, DepartmentId = 10, State = (int)CallStates.Active, CheckInTimersEnabled = true,
			LoggedOn = DateTime.UtcNow.AddDays(-2), DispatchOn = DateTime.UtcNow.AddMinutes(dispatchInMinutes), HasBeenDispatched = dispatched,
			Dispatches = new List<CallDispatch> { new CallDispatch { UserId = "user1" } }, UnitDispatches = new List<CallDispatchUnit>()
		};

		[Test]
		public async Task Before_its_dispatch_time_no_check_in_is_due()
		{
			(await _service.GetActiveTimerStatusesForCallAsync(Scheduled(60, false))).Should().BeEmpty();
			(await _service.GetCallPersonnelCheckInStatusesAsync(Scheduled(60, false))).Should().BeEmpty();
		}

		[Test]
		public async Task After_dispatch_the_timer_counts_from_the_dispatch_time()
		{
			(await _service.GetActiveTimerStatusesForCallAsync(Scheduled(-5, true))).Should().ContainSingle().Which.Status.Should().Be("Green");
		}
	}

	public partial class DispatchRecommendationServiceTests
	{
		[Test]
		public async Task A_disabled_or_hidden_member_does_not_fill_a_role_requirement()
		{
			BuildCard(roleCount: 2);
			_departmentsService.Setup(x => x.GetActiveMemberUserIdsAsync(DepartmentId)).ReturnsAsync(new HashSet<string> { "user-2" });

			(await _service.GetRecommendationAsync(BuildRequest())).Personnel.Select(p => p.UserId).Should().Equal("user-2");
		}

		[Test]
		public async Task Members_that_cannot_be_read_leave_the_roster_as_it_is()
		{
			BuildCard(roleCount: 2);
			_departmentsService.Setup(x => x.GetActiveMemberUserIdsAsync(DepartmentId)).ThrowsAsync(new TimeoutException());

			(await _service.GetRecommendationAsync(BuildRequest())).Personnel.Should().HaveCount(2);
		}
	}
}
