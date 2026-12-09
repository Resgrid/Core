using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 response objectives (R19): the evaluator (share within the time, nearest-rank time at the target percentile, staff that never
	/// assembled counted as failed, calls without the times as no data, scope filters), the per-call sample built from dispatch, unit and status
	/// records, the presets, and the service's gate (department admins only, 404 while the pack is off) and range rules.
	/// </summary>
	[TestFixture]
	public class ResponseObjectivesTests
	{
		private static readonly DateTime T0 = new DateTime(2026, 3, 10, 10, 0, 0, DateTimeKind.Utc);

		private static ResponseCallSample Turnout(int seconds, string type = "Fire", int priority = 1, params int[] groups) => new ResponseCallSample
		{
			CallId = seconds, Type = type, Priority = priority, LoggedOnUtc = T0, FirstDispatchUtc = T0.AddSeconds(30), FirstEnrouteUtc = T0.AddSeconds(30 + seconds),
			GroupIds = new HashSet<int>(groups)
		};

		// ---------------------------------------------------------------- evaluator

		[Test]
		public void The_result_is_the_share_within_the_time_and_the_time_at_the_target_percentile()
		{
			var objective = new ResponseObjective { Key = "turnout", Name = "Turnout", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 80, TargetPercent = 90m };
			var calls = new[] { 30, 40, 50, 60, 70, 75, 80, 85, 100, 120 }.Select(s => Turnout(s)).ToList();

			var result = ResponseObjectiveEvaluator.Evaluate(objective, calls);

			result.CallsInScope.Should().Be(10);
			result.Samples.Should().Be(10);
			result.MetCount.Should().Be(7, "a time equal to the target meets it");
			result.MetPercent.Should().Be(70m);
			result.TimeAtTargetSeconds.Should().Be(100, "the 90th percentile by nearest rank is the 9th of 10");
			result.ObjectiveMet.Should().BeFalse();

			objective.TargetPercent = 70m;
			ResponseObjectiveEvaluator.Evaluate(objective, calls).ObjectiveMet.Should().BeTrue();
		}

		[Test]
		public void Calls_without_the_times_are_no_data_not_failures()
		{
			var objective = new ResponseObjective { Key = "travel", Name = "Travel", Metric = (int)ResponseObjectiveMetrics.Travel, Seconds = 240, TargetPercent = 90m };
			var arrived = Turnout(60); arrived.FirstOnSceneUtc = arrived.FirstEnrouteUtc.Value.AddSeconds(200);
			var neverArrived = Turnout(60);

			var result = ResponseObjectiveEvaluator.Evaluate(objective, new[] { arrived, neverArrived });

			result.CallsInScope.Should().Be(2);
			result.Samples.Should().Be(1);
			result.NoData.Should().Be(1);
			result.MetPercent.Should().Be(100m);
		}

		[Test]
		public void A_crew_that_never_assembled_counts_as_a_call_that_missed_the_objective()
		{
			var objective = new ResponseObjective
			{
				Key = "rural", Name = "Rural", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 14 * 60, TargetPercent = 80m, MinimumStaff = 4
			};
			var dispatched = T0.AddMinutes(1);
			var assembled = new ResponseCallSample
			{
				CallId = 1, LoggedOnUtc = T0, FirstDispatchUtc = dispatched,
				StaffOnSceneUtc = new List<DateTime> { dispatched.AddMinutes(-2), dispatched.AddMinutes(6), dispatched.AddMinutes(8), dispatched.AddMinutes(9), dispatched.AddMinutes(12) }
			};
			var short2 = new ResponseCallSample { CallId = 2, LoggedOnUtc = T0, FirstDispatchUtc = dispatched, StaffOnSceneUtc = new List<DateTime> { dispatched.AddMinutes(5), dispatched.AddMinutes(7) } };
			var notDispatched = new ResponseCallSample { CallId = 3, LoggedOnUtc = T0 };

			var result = ResponseObjectiveEvaluator.Evaluate(objective, new[] { assembled, short2, notDispatched });

			ResponseObjectiveEvaluator.Measure(objective, assembled).Should().Be(12 * 60, "a member on scene before the dispatch is not counted toward the crew");
			result.Samples.Should().Be(2);
			result.NeverAssembled.Should().Be(1);
			result.NoData.Should().Be(1);
			result.MetCount.Should().Be(1);
			result.MetPercent.Should().Be(50m);
			result.TimeAtTargetSeconds.Should().BeNull("the percentile lands on a crew that never assembled");
			result.ObjectiveMet.Should().BeFalse();
		}

		[Test]
		public void An_objective_with_no_measured_calls_is_not_met()
		{
			var objective = new ResponseObjective { Key = "t", Name = "T", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 60 };

			var result = ResponseObjectiveEvaluator.Evaluate(objective, Array.Empty<ResponseCallSample>());

			result.Samples.Should().Be(0);
			result.ObjectiveMet.Should().BeFalse();
			result.TimeAtTargetSeconds.Should().BeNull();
			ShiftPackReportDocuments.MetSentence(result, CultureInfo.GetCultureInfo("en")).Should().Be("No calls could be measured for this objective.");
		}

		[Test]
		public void Scope_filters_by_call_type_priority_and_group()
		{
			var objective = new ResponseObjective
			{
				Key = "t", Name = "T", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 60, CallTypes = new List<string> { " fire " }, Priorities = new List<int> { 1, 2 },
				GroupIds = new List<int> { 7 }
			};

			ResponseObjectiveEvaluator.InScope(objective, Turnout(10, "FIRE", 2, 7, 8)).Should().BeTrue();
			ResponseObjectiveEvaluator.InScope(objective, Turnout(10, "EMS", 2, 7)).Should().BeFalse();
			ResponseObjectiveEvaluator.InScope(objective, Turnout(10, "Fire", 3, 7)).Should().BeFalse();
			ResponseObjectiveEvaluator.InScope(objective, Turnout(10, "Fire", 1, 9)).Should().BeFalse();
			ResponseObjectiveEvaluator.InScope(new ResponseObjective { Metric = 2 }, Turnout(10, null, 0)).Should().BeTrue("an empty scope takes every call");
		}

		[TestCase(ResponseObjectiveMetrics.AlarmHandling, 30)]
		[TestCase(ResponseObjectiveMetrics.Turnout, 45)]
		[TestCase(ResponseObjectiveMetrics.Travel, 200)]
		[TestCase(ResponseObjectiveMetrics.DispatchToArrival, 245)]
		[TestCase(ResponseObjectiveMetrics.CallToArrival, 275)]
		public void Each_metric_measures_its_interval(ResponseObjectiveMetrics metric, double seconds)
		{
			var call = Turnout(45); call.FirstOnSceneUtc = call.FirstEnrouteUtc.Value.AddSeconds(200);

			ResponseObjectiveEvaluator.Measure(new ResponseObjective { Metric = (int)metric }, call).Should().Be(seconds);
		}

		// ---------------------------------------------------------------- the per-call sample

		[Test]
		public void The_sample_takes_the_first_dispatch_of_any_kind_and_the_first_unit_times()
		{
			var call = new Call { CallId = 5, Number = "26-5", Type = "Structure fire", Priority = 2, LoggedOn = T0 };
			var rows = new List<CallUnitTimesRow>
			{
				new CallUnitTimesRow { UnitId = 1, DispatchedOn = T0.AddSeconds(90), EnrouteOn = T0.AddSeconds(150), OnSceneOn = T0.AddSeconds(500) },
				new CallUnitTimesRow { UnitId = 2, DispatchedOn = T0.AddSeconds(95), EnrouteOn = T0.AddSeconds(140), OnSceneOn = T0.AddSeconds(520) },
				new CallUnitTimesRow { UnitId = 3, DispatchedOn = DateTime.MinValue }
			};
			var units = new Dictionary<int, Unit> { [1] = new Unit { UnitId = 1, StationGroupId = 11 }, [2] = new Unit { UnitId = 2, StationGroupId = null } };
			var groups = new List<CallDispatchGroup> { new CallDispatchGroup { CallId = 5, DepartmentGroupId = 22, DispatchedOn = T0.AddSeconds(70) } };

			var sample = ResponseObjectivesService.Sample(call, rows, units, new[] { T0.AddSeconds(80) }, groups, new[] { T0.AddSeconds(75) }, null, null);

			sample.LoggedOnUtc.Should().Be(T0);
			sample.FirstDispatchUtc.Should().Be(T0.AddSeconds(70), "a group page is a dispatch too; an unset time is ignored");
			sample.FirstEnrouteUtc.Should().Be(T0.AddSeconds(140));
			sample.FirstOnSceneUtc.Should().Be(T0.AddSeconds(500));
			sample.GroupIds.Should().BeEquivalentTo(new[] { 11, 22 });
			sample.Type.Should().Be("Structure fire");
			sample.Priority.Should().Be(2);
		}

		[Test]
		public void A_call_entered_after_the_fact_is_received_at_its_dispatch_time()
		{
			var call = new Call { CallId = 6, LoggedOn = T0, DispatchOn = T0.AddMinutes(10) };

			var sample = ResponseObjectivesService.Sample(call, null, null, new[] { T0.AddMinutes(10).AddSeconds(20) }, null, null, null, null);

			sample.LoggedOnUtc.Should().Be(T0.AddMinutes(10));
			sample.FirstDispatchUtc.Should().Be(T0.AddMinutes(10).AddSeconds(20));
		}

		[Test]
		public void A_dispatch_stamped_just_before_the_call_is_the_same_moment()
		{
			var call = new Call { CallId = 7, LoggedOn = T0 };

			ResponseObjectivesService.Sample(call, null, null, new[] { T0.AddSeconds(-20) }, null, null, null, null).FirstDispatchUtc.Should().Be(T0);
			ResponseObjectivesService.Sample(call, null, null, new[] { T0.AddMinutes(-5) }, null, null, null, null).FirstDispatchUtc.Should().Be(T0.AddMinutes(-5),
				"a dispatch well before the call is kept as recorded (alarm handling becomes no data)");
		}

		[Test]
		public void Staff_on_scene_is_each_members_first_on_scene_status_custom_statuses_through_their_base_type()
		{
			const int customOnScene = 9001;
			const int customStaging = 9002;
			var call = new Call { CallId = 8, LoggedOn = T0 };
			var logs = new[]
			{
				new ActionLog { UserId = "a", ActionTypeId = (int)ActionTypes.Responding, Timestamp = T0.AddMinutes(2) },
				new ActionLog { UserId = "a", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(9) },
				new ActionLog { UserId = "A", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(7) },
				new ActionLog { UserId = "b", ActionTypeId = customOnScene, Timestamp = T0.AddMinutes(8) },
				new ActionLog { UserId = "c", ActionTypeId = customStaging, Timestamp = T0.AddMinutes(6) },
				new ActionLog { UserId = "d", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = DateTime.MinValue }
			};
			var baseTypes = new Dictionary<int, int> { [customOnScene] = (int)ActionBaseTypes.AtPatient, [customStaging] = (int)ActionBaseTypes.Responding };

			var sample = ResponseObjectivesService.Sample(call, null, null, null, null, null, logs, baseTypes);

			sample.StaffOnSceneUtc.Should().Equal(T0.AddMinutes(7), T0.AddMinutes(8));
		}

		// ---------------------------------------------------------------- presets and validation

		[TestCase(ResponseObjectivePresets.Nfpa1710Style)]
		[TestCase(ResponseObjectivePresets.Nfpa1720Style)]
		[TestCase(ResponseObjectivePresets.Custom)]
		public void The_presets_save_as_they_are(string preset)
		{
			var set = ResponseObjectivesService.Normalize(ResponseObjectivePresets.Build(preset));

			set.Validate().Concat(ResponseObjectivesService.ExtraValidation(set)).Should().BeEmpty();
			ResponseObjectivePresets.SourceOf(preset).Should().Match(s => preset == ResponseObjectivePresets.Custom ? string.IsNullOrEmpty(s) : s.Contains("Confirm"));
		}

		[Test]
		public void Normalize_clears_the_staff_minimum_where_staff_is_not_measured_and_cleans_the_scope()
		{
			var set = new ResponseObjectiveSet
			{
				Name = " Set ", PresetKey = "elsewhere",
				Objectives = new List<ResponseObjective>
				{
					new ResponseObjective
					{
						Key = " Turnout ", Name = "Turnout", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 60, MinimumStaff = 4,
						CallTypes = new List<string> { "Fire", " fire ", "", "EMS" }, Priorities = new List<int> { 2, 1, 2 }, GroupIds = new List<int> { 0, 5, 5 }
					}
				}
			};

			ResponseObjectivesService.Normalize(set);

			var objective = set.Objectives.Single();
			set.PresetKey.Should().Be(ResponseObjectivePresets.Custom);
			objective.Key.Should().Be("turnout");
			objective.MinimumStaff.Should().Be(0);
			objective.CallTypes.Should().Equal("Fire", "EMS");
			objective.Priorities.Should().Equal(1, 2);
			objective.GroupIds.Should().Equal(5);
			ResponseObjectivesService.ExtraValidation(new ResponseObjectiveSet { Objectives = new List<ResponseObjective> { new() { Key = "Bad Key" } } })
				.Should().Contain("ObjectiveKeyFormat:Bad Key");
		}

		[Test]
		public void A_staff_objective_needs_a_staff_minimum()
		{
			var set = ResponseObjectivePresets.Build(ResponseObjectivePresets.Nfpa1720Style);
			set.Objectives[0].MinimumStaff = 0;

			set.Validate().Should().Contain("ObjectiveStaff:" + set.Objectives[0].Key);
		}

		// ---------------------------------------------------------------- service

		private const int Dept = 52;
		private const string Admin = "ADMIN";
		private const string Member = "MEMBER";

		private sealed class Clock : TimeProvider
		{
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(new DateTime(2026, 3, 20, 12, 0, 0, DateTimeKind.Utc));
		}

		private Mock<IShiftPacksService> _packs;
		private Mock<ICallsRepository> _calls;
		private Mock<ICallDispatchesRepository> _personDispatches;
		private Mock<ICallStatusAttributionService> _attribution;
		private ResponseObjectiveSet _set;

		[SetUp]
		public void SetUp()
		{
			_set = ResponseObjectivePresets.Build(ResponseObjectivePresets.Nfpa1720Style);
			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(true);
			_packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, ResponseObjectives = true });
			_packs.Setup(p => p.GetAccessAsync(Dept, Member)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, ResponseObjectives = true });
			_packs.Setup(p => p.GetSettingsAsync<ResponseObjectiveSet>(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(() => (_set, 2));
			_calls = new Mock<ICallsRepository>();
			_personDispatches = new Mock<ICallDispatchesRepository>();
			_attribution = new Mock<ICallStatusAttributionService>();
		}

		private ResponseObjectivesService Service()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			return new ResponseObjectivesService(_packs.Object, departments.Object, _calls.Object, _personDispatches.Object, Mock.Of<ICallDispatchGroupRepository>(),
				Mock.Of<ICallDispatchRoleRepository>(), _attribution.Object, Mock.Of<IUnitsService>(), Mock.Of<ICustomStateService>(), new Clock());
		}

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try { await call(); }
			catch (ShiftPackException ex) { return ex; }
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}

		[Test]
		public async Task Only_department_admins_reach_the_objectives()
		{
			var service = Service();

			(await service.GetContextAsync(Dept, Member)).Enabled.Should().BeFalse();
			var refusal = await Refusal(() => service.GetReportAsync(Dept, Member, new DateTime(2026, 3, 1), new DateTime(2026, 3, 19)));
			refusal.StatusCode.Should().Be(403);
			(await Refusal(() => service.SaveSettingsAsync(Dept, Member, _set, 2))).StatusCode.Should().Be(403);
			_calls.Verify(c => c.GetAllCallsByDepartmentDateRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);

			var context = await service.GetContextAsync(Dept, Admin);
			context.Enabled.Should().BeTrue();
			context.Revision.Should().Be(2);
			context.TodayLocal.Should().Be(new DateTime(2026, 3, 20));
		}

		[Test]
		public async Task Everything_is_404_while_the_pack_is_off()
		{
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(false);
			var service = Service();

			(await Refusal(() => service.GetReportAsync(Dept, Admin, new DateTime(2026, 3, 1), new DateTime(2026, 3, 19)))).Code.Should().Be("PackDisabled");
			(await Refusal(() => service.GetReportForDeliveryAsync(Dept))).Code.Should().Be("PackDisabled");
			(await service.GetContextAsync(Dept, Admin)).Enabled.Should().BeFalse();
		}

		[TestCase(2026, 3, 19, 2026, 3, 1)]
		[TestCase(2025, 1, 1, 2026, 1, 3)]
		public async Task A_range_backwards_or_longer_than_366_days_is_refused(int fy, int fm, int fd, int ty, int tm, int td)
		{
			var refusal = await Refusal(() => Service().GetReportAsync(Dept, Admin, new DateTime(fy, fm, fd), new DateTime(ty, tm, td)));

			refusal.StatusCode.Should().Be(400);
			refusal.Code.Should().Be("InvalidRange");
		}

		[Test]
		public async Task Saving_refuses_an_invalid_set_with_the_codes()
		{
			_set.Objectives[0].Seconds = 0;

			var refusal = await Refusal(() => Service().SaveSettingsAsync(Dept, Admin, _set, 2));

			refusal.Code.Should().Be("InvalidSettings");
			refusal.Errors.Should().Contain("ObjectiveSeconds:" + _set.Objectives[0].Key);
		}

		[Test]
		public async Task The_report_measures_the_ranges_calls_against_each_enabled_objective()
		{
			_set = new ResponseObjectiveSet
			{
				Name = "Test", PresetKey = ResponseObjectivePresets.Custom,
				Objectives = new List<ResponseObjective>
				{
					new() { Key = "alarm", Name = "Alarm", Metric = (int)ResponseObjectiveMetrics.AlarmHandling, Seconds = 60, TargetPercent = 90m },
					new() { Key = "three", Name = "Three", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 600, TargetPercent = 90m, MinimumStaff = 3 },
					new() { Key = "four", Name = "Four", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 600, TargetPercent = 90m, MinimumStaff = 4 },
					new() { Key = "off", Name = "Off", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 60, Enabled = false }
				}
			};
			var call = new Call { CallId = 30, DepartmentId = Dept, Number = "26-30", LoggedOn = T0 };
			var deleted = new Call { CallId = 31, DepartmentId = Dept, LoggedOn = T0.AddHours(1), IsDeleted = true };
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new[] { call, deleted });
			_personDispatches.Setup(d => d.GetCallDispatchesForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new[] { new CallDispatch { CallId = 30, UserId = "a", DispatchedOn = T0.AddMinutes(1) } });
			_attribution.Setup(a => a.GetActionLogsForCallsWithStatusAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync((new Dictionary<int, List<ActionLog>>
			{
				[30] = new List<ActionLog>
				{
					new() { UserId = "a", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(8) },
					new() { UserId = "b", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(9) },
					new() { UserId = "c", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(10) },
					new() { UserId = "d", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(12) }
				}
			}, true));

			var report = await Service().GetReportAsync(Dept, Admin, new DateTime(2026, 3, 1), new DateTime(2026, 3, 19));

			report.Calls.Should().Be(1);
			report.Results.Select(r => r.Key).Should().Equal("alarm", "three", "four");
			report.Results[0].TimeAtTargetSeconds.Should().Be(60);
			report.Results[0].ObjectiveMet.Should().BeTrue();
			report.Results[1].MetCount.Should().Be(1, "three on scene nine minutes after the dispatch");
			report.Results[2].MetCount.Should().Be(0, "the fourth arrived eleven minutes after the dispatch");
			ShiftPackReportDocuments.MetSentence(report.Results[2], CultureInfo.GetCultureInfo("en")).Should().Be("Met the objective 0% of the time (target 90%).");
		}
	}
}
