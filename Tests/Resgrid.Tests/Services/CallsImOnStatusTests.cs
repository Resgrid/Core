using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>A member who responds to a call nobody dispatched them to is on it until their status clears.</summary>
	[TestFixture, NonParallelizable]
	public class CallsImOnStatusTests
	{
		private const int DepartmentId = 5, CallId = 90, OnSceneDetailId = 501, ClearedDetailId = 502;
		private const string UserId = "User-1";

		private Mock<ICallsRepository> _calls;
		private Mock<IActionLogsService> _statuses;
		private CallsService _service;
		private bool _previousCacheEnabled;

		[SetUp]
		public void SetUp()
		{
			_previousCacheEnabled = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;

			_calls = new Mock<ICallsRepository>();
			_calls.Setup(x => x.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId, It.IsAny<int>()))
				.ReturnsAsync((int _, string _, int statusCallId) => statusCallId > 0 ? new[] { 1, statusCallId } : new[] { 1 });
			_calls.Setup(x => x.GetActiveCallsCountDispatchedToUserAsync(DepartmentId, UserId, It.IsAny<int>()))
				.ReturnsAsync((int _, string _, int statusCallId) => statusCallId > 0 ? 2 : 1);

			_statuses = new Mock<IActionLogsService>();
			var customStates = new Mock<ICustomStateService>();
			customStates.Setup(x => x.GetAllCustomStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>
			{
				new CustomState
				{
					Type = (int)CustomStateTypes.Personnel,
					Details = new List<CustomStateDetail>
					{
						new CustomStateDetail { CustomStateDetailId = OnSceneDetailId, BaseType = (int)ActionBaseTypes.OnScene },
						new CustomStateDetail { CustomStateDetailId = ClearedDetailId, BaseType = (int)ActionBaseTypes.Cleared }
					}
				}
			});

			_service = new CallsService(_calls.Object, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
				actionLogs: new Lazy<IActionLogsService>(() => _statuses.Object), customStates: new Lazy<ICustomStateService>(() => customStates.Object));
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _previousCacheEnabled;

		private void Status(int actionType, int? destinationType, int? destinationId = CallId, int departmentId = DepartmentId) =>
			_statuses.Setup(x => x.GetLastActionLogForUserAsync(UserId, DepartmentId)).ReturnsAsync(new ActionLog
			{
				UserId = UserId, DepartmentId = departmentId, ActionTypeId = actionType, DestinationType = destinationType, DestinationId = destinationId
			});

		[TestCase((int)ActionTypes.RespondingToScene)]
		[TestCase((int)ActionTypes.OnScene)]
		[TestCase(OnSceneDetailId)]
		public async Task a_working_status_on_a_call_puts_the_member_on_it(int actionType)
		{
			Status(actionType, (int)DestinationEntityTypes.Call);

			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1, CallId });
			(await _service.GetActiveCallsCountDispatchedToUserAsync(DepartmentId, UserId)).Should().Be(2, "the badge counts what the lists highlight");
		}

		[TestCase((int)ActionTypes.StandingBy)]
		[TestCase((int)ActionTypes.NotResponding)]
		[TestCase(ClearedDetailId)]
		public async Task a_clearing_status_takes_the_member_off_it(int actionType)
		{
			Status(actionType, (int)DestinationEntityTypes.Call);

			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1 });
			(await _service.GetActiveCallsCountDispatchedToUserAsync(DepartmentId, UserId)).Should().Be(1);
		}

		[Test]
		public async Task a_status_that_does_not_name_a_call_of_the_department_adds_nothing()
		{
			// A station id can equal a call id, and a status without a destination type may be either.
			Status((int)ActionTypes.RespondingToStation, (int)DestinationEntityTypes.Station);
			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1 });

			Status((int)ActionTypes.RespondingToScene, null);
			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1 });

			Status((int)ActionTypes.RespondingToScene, (int)DestinationEntityTypes.Call, departmentId: 6);
			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1 });

			_statuses.Setup(x => x.GetLastActionLogForUserAsync(UserId, DepartmentId)).ReturnsAsync((ActionLog)null);
			(await _service.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).Should().BeEquivalentTo(new[] { 1 });
		}

		[TestCase((int)DestinationEntityTypes.Call, null, true)]
		[TestCase(null, (int)DestinationEntityTypes.Call, true)]
		[TestCase((int)DestinationEntityTypes.Station, null, false)]
		public async Task saving_a_status_that_moves_on_or_off_a_call_drops_the_cached_badge_count(int? destinationType, int? previousDestinationType, bool dropped)
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var cache = new Mock<ICacheProvider>();
			cache.Setup(x => x.GetStringAsync(BadgeCountCacheKeys.OpenCallsVersion(DepartmentId))).ReturnsAsync("v3");
			var logs = new Mock<IActionLogsRepository>();
			logs.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ActionLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((ActionLog log, CancellationToken _, bool _) => log);
			logs.Setup(x => x.GetPreviousActionLogAsync(UserId, It.IsAny<int>())).ReturnsAsync(new ActionLog { UserId = UserId, DestinationType = previousDestinationType });
			var service = new ActionLogsService(logs.Object, Mock.Of<IUsersService>(), Mock.Of<IDepartmentMembersRepository>(), Mock.Of<IDepartmentGroupsService>(),
				Mock.Of<IDepartmentsService>(), Mock.Of<IDepartmentSettingsService>(), Mock.Of<IEventAggregator>(), Mock.Of<IGeoService>(), Mock.Of<ICustomStateService>(),
				cache.Object, Mock.Of<ICallStatusAttributionService>());

			await service.SaveActionLogAsync(new ActionLog { UserId = UserId, DepartmentId = DepartmentId, DestinationId = CallId, DestinationType = destinationType, Timestamp = DateTime.UtcNow });

			cache.Verify(x => x.RemoveAsync(BadgeCountCacheKeys.CallsImOn(DepartmentId, "user-1", "v3")), dropped ? Times.Once() : Times.Never());
		}
	}
}
