using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Email calls page units (setting 154, email-call-unit-dispatch-plan.md): a call an inbound dispatch email created with no unit
	/// pages the units the department chose, so a Unit app alerts as the Responder app does — never the units out of service or on
	/// another call, never another station's units from a group address, and never on a call that already has a unit.
	/// </summary>
	[TestFixture]
	public class EmailCallUnitDispatchServiceTests
	{
		private const int DepartmentId = 10;
		private const int StationGroupId = 5;
		private const int ChildGroupId = 6;
		private const int GrandchildGroupId = 8;
		private const int OtherStationGroupId = 7;
		private const int CustomUnavailableStatusId = 9001;

		private EmailCallUnitDispatchConfig _config;
		private List<Unit> _units;
		private List<UnitState> _latest;
		private List<CustomState> _customStates;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<ICallsService> _calls;
		private int _saves;
		private EmailCallUnitDispatchService _service;

		[SetUp]
		public void SetUp()
		{
			_config = new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.AllUnits };
			_units = new List<Unit>
			{
				Unit(1, StationGroupId, "Engine 1"),
				Unit(2, ChildGroupId, "Medic 2"),
				Unit(3, OtherStationGroupId, "Engine 3"),
				Unit(4, GrandchildGroupId, "Brush 4"),
				Unit(5, null, "Chief 5")
			};
			_latest = new List<UnitState>();
			_customStates = new List<CustomState>();
			_saves = 0;

			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetEmailCallUnitDispatchConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _config);

			var units = new Mock<IUnitsService>();
			units.Setup(u => u.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(() => _units);
			units.Setup(u => u.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(() => _latest);

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = StationGroupId, DepartmentId = DepartmentId },
				new DepartmentGroup { DepartmentGroupId = ChildGroupId, DepartmentId = DepartmentId, ParentDepartmentGroupId = StationGroupId },
				new DepartmentGroup { DepartmentGroupId = GrandchildGroupId, DepartmentId = DepartmentId, ParentDepartmentGroupId = ChildGroupId },
				new DepartmentGroup { DepartmentGroupId = OtherStationGroupId, DepartmentId = DepartmentId }
			});

			var customStates = new Mock<ICustomStateService>();
			customStates.Setup(c => c.GetAllCustomStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(() => _customStates);

			_calls = new Mock<ICallsService>();
			_calls.Setup(c => c.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken ct) =>
				{
					_saves++;
					return call;
				});
			_calls.Setup(c => c.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call call, bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, bool i, bool j) =>
				{
					call.UnitDispatches ??= new List<CallDispatchUnit>();
					return call;
				});

			_service = new EmailCallUnitDispatchService(_settings.Object, units.Object, groups.Object, customStates.Object, _calls.Object);
		}

		private static Unit Unit(int id, int? stationGroupId, string name) =>
			new Unit { UnitId = id, DepartmentId = DepartmentId, StationGroupId = stationGroupId, Name = name };

		private static Call NewCall() =>
			new Call { CallId = 900, DepartmentId = DepartmentId, State = (int)CallStates.Active, Name = "Structure Fire" };

		private static List<int> UnitIdsOn(Call call) => (call.UnitDispatches ?? new List<CallDispatchUnit>()).Select(x => x.UnitId).OrderBy(x => x).ToList();

		[Test]
		public async Task Off_leaves_the_call_as_the_email_made_it()
		{
			_config = new EmailCallUnitDispatchConfig();

			var call = await _service.FillAsync(NewCall(), null);

			UnitIdsOn(call).Should().BeEmpty();
			_saves.Should().Be(0);
		}

		[Test]
		public async Task All_units_on_the_department_address_pages_every_current_unit_and_saves_the_call_once()
		{
			_units.Add(new Unit { UnitId = 6, DepartmentId = DepartmentId, Name = "Old Tanker", IsDeleted = true });

			var call = await _service.FillAsync(NewCall(), null);

			UnitIdsOn(call).Should().Equal(1, 2, 3, 4, 5);
			call.UnitDispatches.Should().OnlyContain(d => d.CallId == 900 && d.LastDispatchedOn.HasValue);
			_saves.Should().Be(1);
		}

		[Test]
		public async Task A_group_address_pages_only_the_group_and_its_child_groups_units()
		{
			var call = await _service.FillAsync(NewCall(), StationGroupId);

			UnitIdsOn(call).Should().Equal(new[] { 1, 2, 4 }, "child and grandchild stations are in, another station and an unstationed unit are not");
		}

		[Test]
		public async Task Selected_units_page_only_the_chosen_ones_and_a_group_address_still_keeps_to_its_group()
		{
			_config = new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits, UnitIds = new List<int> { 1, 3 } };

			UnitIdsOn(await _service.FillAsync(NewCall(), null)).Should().Equal(1, 3);
			UnitIdsOn(await _service.FillAsync(NewCall(), StationGroupId)).Should().Equal(new[] { 1 }, "unit 3 belongs to another station");
		}

		[Test]
		public async Task Selected_with_no_unit_chosen_adds_nothing()
		{
			_config = new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits };

			UnitIdsOn(await _service.FillAsync(NewCall(), null)).Should().BeEmpty();
			_saves.Should().Be(0);
		}

		[Test]
		public async Task Units_out_of_service_or_on_another_call_are_skipped_built_in_and_custom_statuses_alike()
		{
			_customStates.Add(new CustomState
			{
				DepartmentId = DepartmentId,
				Type = (int)CustomStateTypes.Unit,
				Details = new List<CustomStateDetail> { new CustomStateDetail { CustomStateDetailId = CustomUnavailableStatusId, BaseType = (int)ActionBaseTypes.Unavailable } }
			});
			var now = DateTime.UtcNow;
			_latest.AddRange(new[]
			{
				new UnitState { UnitId = 1, State = (int)UnitStateTypes.Available, Timestamp = now.AddMinutes(-1) },
				// An older out-of-service status the unit has since left.
				new UnitState { UnitId = 1, State = (int)UnitStateTypes.OutOfService, Timestamp = now.AddHours(-3) },
				new UnitState { UnitId = 2, State = (int)UnitStateTypes.OutOfService, Timestamp = now },
				new UnitState { UnitId = 3, State = (int)UnitStateTypes.Responding, Timestamp = now },
				new UnitState { UnitId = 4, State = CustomUnavailableStatusId, Timestamp = now }
			});

			var call = await _service.FillAsync(NewCall(), null);

			UnitIdsOn(call).Should().Equal(new[] { 1, 5 }, "2 is out of service, 3 is responding to another call, 4 has the department's own unavailable status; 5 has no status on file");
		}

		[Test]
		public async Task A_call_that_already_has_a_unit_is_never_filled()
		{
			var call = NewCall();
			call.UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = 900, UnitId = 3 } };

			UnitIdsOn(await _service.FillAsync(call, null)).Should().Equal(new[] { 3 }, "the unit the email named or a run card picked keeps its choice");
			_saves.Should().Be(0);
		}

		[Test]
		public async Task Filling_twice_adds_the_units_once()
		{
			var call = await _service.FillAsync(NewCall(), null);
			call = await _service.FillAsync(call, null);

			UnitIdsOn(call).Should().Equal(1, 2, 3, 4, 5);
			_saves.Should().Be(1, "a redelivery finishing the page finds the units already on the call");
		}

		[Test]
		public async Task A_pending_or_unsaved_call_is_never_touched()
		{
			var pending = NewCall();
			pending.State = (int)CallStates.Pending;
			var unsaved = NewCall();
			unsaved.CallId = 0;

			UnitIdsOn(await _service.FillAsync(pending, null)).Should().BeEmpty();
			UnitIdsOn(await _service.FillAsync(unsaved, null)).Should().BeEmpty();
			_settings.Verify(s => s.GetEmailCallUnitDispatchConfigAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_failure_leaves_the_call_as_it_was_and_never_throws()
		{
			_calls.Setup(c => c.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("database unavailable"));
			var call = NewCall();

			var result = await _service.FillAsync(call, null);

			result.Should().BeSameAs(call, "the members are still paged");
		}

		[Test]
		public async Task A_cancelled_request_still_cancels()
		{
			_settings.Setup(s => s.GetEmailCallUnitDispatchConfigAsync(DepartmentId, It.IsAny<bool>())).ThrowsAsync(new OperationCanceledException());
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();

			Func<Task> act = () => _service.FillAsync(NewCall(), null, cancelled.Token);

			await act.Should().ThrowAsync<OperationCanceledException>();
		}

		[Test]
		public void Group_descendants_survive_a_cycle_in_bad_data()
		{
			var groups = new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = 1, ParentDepartmentGroupId = 2 },
				new DepartmentGroup { DepartmentGroupId = 2, ParentDepartmentGroupId = 1 },
				new DepartmentGroup { DepartmentGroupId = 3, ParentDepartmentGroupId = 2 }
			};

			EmailCallUnitDispatchService.GroupAndDescendants(1, groups).Should().BeEquivalentTo(new[] { 1, 2, 3 });
		}

		[Test]
		public void The_config_stores_a_known_mode_and_only_keeps_units_for_selected()
		{
			new EmailCallUnitDispatchConfig { Mode = 99 }.Normalized().GetMode().Should().Be(EmailCallUnitDispatchModes.Off);
			new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.AllUnits, UnitIds = new List<int> { 1 } }.Normalized().UnitIds.Should().BeEmpty();
			new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits, UnitIds = new List<int> { 4, 4, 0, -2, 7 } }.Normalized().UnitIds
				.Should().Equal(4, 7);

			new EmailCallUnitDispatchConfig().IsOn().Should().BeFalse();
			new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.AllUnits }.IsOn().Should().BeTrue();
			new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits }.IsOn().Should().BeFalse();
			new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits, UnitIds = new List<int> { 4 } }.IsOn().Should().BeTrue();
		}

		[Test]
		public void The_setting_and_its_modes_keep_their_numbers()
		{
			((int)DepartmentSettingTypes.EmailCallUnitDispatch).Should().Be(154);
			((int)EmailCallUnitDispatchModes.Off).Should().Be(0);
			((int)EmailCallUnitDispatchModes.AllUnits).Should().Be(1);
			((int)EmailCallUnitDispatchModes.SelectedUnits).Should().Be(2);
		}
	}

	/// <summary>Setting 154 through <see cref="DepartmentSettingsService"/>: a round trip, and Off whenever the row is missing or unreadable.</summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentSettingsServiceEmailCallUnitDispatchTests
	{
		private const int DepartmentId = 7;

		private Mock<IDepartmentSettingsRepository> _repository;
		private DepartmentSettingsService _service;
		private DepartmentSetting _row;
		private bool _originalCacheEnabled;

		[SetUp]
		public void SetUp()
		{
			_originalCacheEnabled = global::Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			global::Resgrid.Config.SystemBehaviorConfig.CacheEnabled = false;
			_row = null;

			_repository = new Mock<IDepartmentSettingsRepository>();
			_repository.Setup(r => r.GetDepartmentSettingByIdTypeAsync(DepartmentId, DepartmentSettingTypes.EmailCallUnitDispatch)).ReturnsAsync(() => _row);
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((DepartmentSetting setting, CancellationToken ct, bool first) =>
				{
					_row = setting;
					return setting;
				});

			_service = new DepartmentSettingsService(_repository.Object, Mock.Of<IAddressService>(), Mock.Of<IGeoLocationProvider>(), Mock.Of<ICacheProvider>());
		}

		[TearDown]
		public void TearDown()
		{
			global::Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _originalCacheEnabled;
		}

		[Test]
		public async Task A_missing_row_is_off()
		{
			(await _service.GetEmailCallUnitDispatchConfigAsync(DepartmentId)).IsOn().Should().BeFalse();
		}

		[Test]
		public async Task An_unreadable_row_is_off()
		{
			_row = new DepartmentSetting { DepartmentId = DepartmentId, SettingType = (int)DepartmentSettingTypes.EmailCallUnitDispatch, Setting = "not protobuf at all" };

			(await _service.GetEmailCallUnitDispatchConfigAsync(DepartmentId)).GetMode().Should().Be(EmailCallUnitDispatchModes.Off);
		}

		[Test]
		public async Task Selected_units_round_trip_normalised()
		{
			await _service.SetEmailCallUnitDispatchConfigAsync(DepartmentId,
				new EmailCallUnitDispatchConfig { Mode = (int)EmailCallUnitDispatchModes.SelectedUnits, UnitIds = new List<int> { 12, 12, 30 } });

			_row.SettingType.Should().Be((int)DepartmentSettingTypes.EmailCallUnitDispatch);
			var stored = await _service.GetEmailCallUnitDispatchConfigAsync(DepartmentId, true);
			stored.GetMode().Should().Be(EmailCallUnitDispatchModes.SelectedUnits);
			stored.UnitIds.Should().Equal(12, 30);
		}
	}
}
