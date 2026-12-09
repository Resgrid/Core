using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ResponseObjectives;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// PR #602 review fixes (fork D2) for response objectives: an unread status, dispatch, group or unit source makes the affected measurements no
	/// data (never a staffing failure, never a dropped call), the dispatch reads cover only the calls kept, an unrepresentable end date is
	/// refused, the CSV says when results are partial, and the settings page keeps unused rows valid, stored targets exact, the default range
	/// safe and saved-but-unavailable priorities and groups selected.
	/// </summary>
	[TestFixture]
	public class ResponseObjectivesPr602D2Tests
	{
		private const int Dept = 52;
		private const string Admin = "ADMIN";
		private static readonly DateTime T0 = new DateTime(2026, 3, 10, 10, 0, 0, DateTimeKind.Utc);

		private sealed class Clock : TimeProvider
		{
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(new DateTime(2026, 3, 20, 12, 0, 0, DateTimeKind.Utc));
		}

		private ResponseObjectiveSet _set;
		private Mock<IShiftPacksService> _packs;
		private Mock<ICallsRepository> _calls;
		private Mock<ICallDispatchesRepository> _personDispatches;
		private Mock<ICallDispatchGroupRepository> _groupDispatches;
		private Mock<ICallDispatchRoleRepository> _roleDispatches;
		private Mock<ICallStatusAttributionService> _attribution;
		private Mock<IUnitsService> _units;
		private bool _logsRead;

		private static ResponseObjective Staff() => new ResponseObjective
		{
			Key = "staff", Name = "Staff", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 600, TargetPercent = 90m, MinimumStaff = 2
		};

		private static ResponseObjective Alarm(params int[] groups) => new ResponseObjective
		{
			Key = "alarm" + groups.Length, Name = "Alarm", Metric = (int)ResponseObjectiveMetrics.AlarmHandling, Seconds = 60, TargetPercent = 90m, GroupIds = groups.ToList()
		};

		[SetUp]
		public void SetUp()
		{
			_logsRead = true;
			_set = new ResponseObjectiveSet { Name = "Test", PresetKey = ResponseObjectivePresets.Custom, Objectives = new List<ResponseObjective> { Staff(), Alarm(), Alarm(7) } };
			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(true);
			_packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, ResponseObjectives = true });
			_packs.Setup(p => p.GetSettingsAsync<ResponseObjectiveSet>(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(() => (_set, 2));
			_calls = new Mock<ICallsRepository>();
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new[]
			{
				new Call { CallId = 30, DepartmentId = Dept, Number = "26-30", LoggedOn = T0 },
				new Call { CallId = 31, DepartmentId = Dept, Number = "26-31", LoggedOn = T0.AddDays(2) }
			});
			_personDispatches = new Mock<ICallDispatchesRepository>();
			_personDispatches.Setup(d => d.GetCallDispatchesForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new[]
			{
				new CallDispatch { CallId = 30, UserId = "a", DispatchedOn = T0.AddSeconds(30) },
				new CallDispatch { CallId = 31, UserId = "a", DispatchedOn = T0.AddDays(2).AddSeconds(30) }
			});
			_groupDispatches = new Mock<ICallDispatchGroupRepository>();
			_groupDispatches.Setup(d => d.GetCallDispatchGroupsForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new[] { new CallDispatchGroup { CallId = 30, DepartmentGroupId = 7, DispatchedOn = T0.AddSeconds(40) } });
			_roleDispatches = new Mock<ICallDispatchRoleRepository>();
			_roleDispatches.Setup(d => d.GetCallDispatchRolesForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(Array.Empty<CallDispatchRole>());
			_units = new Mock<IUnitsService>();
			_units.Setup(u => u.GetUnitsForDepartmentIncludingDeletedAsync(Dept)).ReturnsAsync(new List<Unit>());
			_attribution = new Mock<ICallStatusAttributionService>();
			_attribution.Setup(a => a.GetActionLogsForCallsWithStatusAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>()))
				.ReturnsAsync(() => (_logsRead ? new Dictionary<int, List<ActionLog>>
				{
					[30] = new List<ActionLog>
					{
						new() { UserId = "a", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(5) },
						new() { UserId = "b", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = T0.AddMinutes(6) }
					}
				} : new Dictionary<int, List<ActionLog>>(), _logsRead));
		}

		private ResponseObjectivesService Service()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			return new ResponseObjectivesService(_packs.Object, departments.Object, _calls.Object, _personDispatches.Object, _groupDispatches.Object, _roleDispatches.Object,
				_attribution.Object, _units.Object, Mock.Of<ICustomStateService>(), new Clock());
		}

		private Task<ResponseObjectivesReport> Report() => Service().GetReportAsync(Dept, Admin, new DateTime(2026, 3, 1), new DateTime(2026, 3, 19));

		// ---------------------------------------------------------------- CR052 unread statuses

		[Test]
		public async Task Read_statuses_measure_staffing_and_a_call_nobody_reached_never_assembled()
		{
			var report = await Report();

			var staff = report.Results.Single(r => r.Key == "staff");
			staff.Samples.Should().Be(2);
			staff.MetCount.Should().Be(1, "two members on scene within ten minutes of the dispatch");
			staff.NeverAssembled.Should().Be(1, "statuses were read and nobody arrived on the second call");
			report.NotRead.Should().BeEmpty();
			report.Complete.Should().BeTrue();
		}

		[Test]
		public async Task Unread_statuses_make_staffing_no_data_never_a_failure()
		{
			_logsRead = false;

			var report = await Report();

			var staff = report.Results.Single(r => r.Key == "staff");
			staff.CallsInScope.Should().Be(2);
			staff.NoData.Should().Be(2);
			staff.NeverAssembled.Should().Be(0);
			staff.MetCount.Should().Be(0);
			report.NotRead.Should().Equal("personnel statuses");
			report.Results.Single(r => r.Key == "alarm0").Samples.Should().Be(2, "the alarm-handling times do not need the statuses");
		}

		// ---------------------------------------------------------------- CR053 unread dispatch sources

		[Test]
		public async Task An_unread_personnel_dispatch_source_withholds_every_dispatch_based_time()
		{
			_personDispatches.Setup(d => d.GetCallDispatchesForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ThrowsAsync(new InvalidOperationException("db"));

			var report = await Report();

			report.NotRead.Should().Contain("personnel dispatches");
			foreach (var result in report.Results)
			{
				result.Samples.Should().Be(0, result.Key + " starts or ends at the first dispatch, which is unknown");
				result.NeverAssembled.Should().Be(0);
			}
			report.Results.Single(r => r.Key == "alarm0").NoData.Should().Be(2);
		}

		[Test]
		public async Task An_unread_group_source_keeps_calls_in_a_group_scoped_objective_as_no_data()
		{
			_groupDispatches.Setup(d => d.GetCallDispatchGroupsForCallsInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ThrowsAsync(new InvalidOperationException("db"));

			var report = await Report();

			report.NotRead.Should().Contain("group dispatches");
			var scoped = report.Results.Single(r => r.Key == "alarm1");
			scoped.CallsInScope.Should().Be(2, "a call left out only by unread groups may belong to the objective");
			scoped.NoData.Should().Be(2);
			scoped.Samples.Should().Be(0);
		}

		[Test]
		public void A_call_out_of_scope_for_another_reason_stays_out_when_groups_are_unknown()
		{
			var objective = Alarm(7);
			objective.CallTypes = new List<string> { "Fire" };
			var call = new ResponseCallSample { CallId = 1, Type = "EMS", LoggedOnUtc = T0, FirstDispatchUtc = T0.AddSeconds(10), GroupsUnknown = true };

			ResponseObjectiveEvaluator.ScopeUnknown(objective, call).Should().BeFalse();
			ResponseObjectiveEvaluator.Evaluate(objective, new[] { call }).CallsInScope.Should().Be(0);
			ResponseObjectiveEvaluator.ScopeUnknown(Alarm(), call).Should().BeFalse("an unscoped objective never depends on the groups");
		}

		// ---------------------------------------------------------------- CR124 reads cover the kept calls

		[Test]
		public async Task The_dispatch_reads_cover_only_the_calls_kept()
		{
			await Report();

			_personDispatches.Verify(d => d.GetCallDispatchesForCallsInRangeAsync(Dept, T0, T0.AddDays(2)), Times.Once);
			_groupDispatches.Verify(d => d.GetCallDispatchGroupsForCallsInRangeAsync(Dept, T0, T0.AddDays(2)), Times.Once);
			_roleDispatches.Verify(d => d.GetCallDispatchRolesForCallsInRangeAsync(Dept, T0, T0.AddDays(2)), Times.Once);
		}

		// ---------------------------------------------------------------- CR125 / CR131 ranges

		[TestCase(9999, 12, 31, 9999, 12, 31)]
		[TestCase(2200, 12, 31, 2201, 1, 1)]
		[TestCase(1999, 12, 31, 2000, 1, 2)]
		public async Task A_range_outside_the_supported_years_is_refused_not_thrown(int fy, int fm, int fd, int ty, int tm, int td)
		{
			Func<Task> report = () => Service().GetReportAsync(Dept, Admin, new DateTime(fy, fm, fd), new DateTime(ty, tm, td));

			(await report.Should().ThrowAsync<ShiftPackException>()).Which.Code.Should().Be("InvalidRange");
		}

		[Test]
		public void The_default_range_never_underflows()
		{
			var (from, to) = ResponseObjectivesController.Range(null, "0001-01-01", new DateTime(2026, 3, 20));

			from.Should().Be(DateTime.MinValue);
			to.Should().Be(DateTime.MinValue);
			ResponseObjectivesController.Range(null, "0001-01-29", new DateTime(2026, 3, 20)).From.Should().Be(DateTime.MinValue);
			ResponseObjectivesController.Range(null, "0001-01-30", new DateTime(2026, 3, 20)).From.Should().Be(DateTime.MinValue);
			ResponseObjectivesController.Range(null, null, new DateTime(2026, 3, 20)).Should().Be((new DateTime(2026, 2, 19), new DateTime(2026, 3, 20)));
		}

		// ---------------------------------------------------------------- CR055 / CR130 / CR137 settings

		[Test]
		public void An_unused_objective_row_is_valid_for_the_browser_and_dropped_on_save()
		{
			var blank = ResponseObjectivesController.BlankObjectiveRow();

			blank.Seconds.Should().BeInRange(1, 86400, "the time input has min=1 and max=86400");
			var (set, errors) = ResponseObjectivesController.ToSet(new ObjectiveSetForm { Name = "Set", Objectives = new List<ObjectiveForm> { blank } });
			errors.Should().BeEmpty();
			set.Objectives.Should().BeEmpty();
		}

		[Test]
		public void A_stored_target_percent_round_trips_exactly()
		{
			var stored = new ResponseObjectiveSet { Name = "Set", Objectives = new List<ResponseObjective> { Alarm() } };
			stored.Objectives[0].TargetPercent = 99.999m;

			var form = ResponseObjectivesController.ToForm(stored);

			form.Objectives.Single().TargetPercent.Should().Be("99.999");
			ResponseObjectivesController.ToSet(form).Set.Objectives.Single().TargetPercent.Should().Be(99.999m);
		}

		[Test]
		public void Saved_choices_no_longer_offered_stay_selectable()
		{
			var offered = new List<KeyValuePair<int, string>> { new(1, "High"), new(2, "Low") };

			var options = ResponseObjectivesController.KeepSaved(offered, new[] { 42, 2, 42, 9 }, id => "gone " + id);

			options.Select(o => o.Key).Should().Equal(1, 2, 9, 42);
			options.Single(o => o.Key == 42).Value.Should().Be("gone 42");
			ResponseObjectivesController.UnavailableOption("Urgent", 42, null, CultureInfo.InvariantCulture).Should().Be("Urgent (no longer available)");
			ResponseObjectivesController.UnavailableOption(null, 42, null, CultureInfo.InvariantCulture).Should().Be("#42 (no longer available)");
		}

		// ---------------------------------------------------------------- CR050 CSV completeness

		[Test]
		public void The_objectives_csv_says_whether_every_call_was_measured()
		{
			var en = CultureInfo.GetCultureInfo("en");
			ResponseObjectivesReport Report(bool truncated, params string[] notRead) => new ResponseObjectivesReport
			{
				From = new DateTime(2026, 1, 1), To = new DateTime(2026, 1, 31), Calls = 10, SetName = "Set", Truncated = truncated, NotRead = notRead.ToList(),
				Results = new List<ResponseObjectiveResult> { new() { Key = "t", Name = "Turnout", Metric = 2, Seconds = 80, TargetPercent = 90m, CallsInScope = 10, Samples = 10, MetCount = 7, MetPercent = 70m } }
			};

			var complete = ShiftPackReportDocuments.ResponseObjectivesCsv(Report(false), en).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
			var cut = ShiftPackReportDocuments.ResponseObjectivesCsv(Report(true), en).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
			var unread = ShiftPackReportDocuments.ResponseObjectivesCsv(Report(false, "group dispatches"), en).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

			complete[0].Should().EndWith(",\"Complete\",\"Completeness note\"");
			complete[1].Should().EndWith(",\"Yes\",");
			cut[1].Should().Contain(",\"No\",\"Only the first " + ResponseObjectivesLimits.MaxCalls.ToString(en) + " calls of the range were read.");
			unread[1].Should().EndWith(",\"No\",\"Some dispatch records could not be read; affected times show as no data.\"");
			cut[1].Substring(0, cut[1].LastIndexOf(",\"No\",", StringComparison.Ordinal)).Should().Be(complete[1].Substring(0, complete[1].LastIndexOf(",\"Yes\",", StringComparison.Ordinal)));
			ShiftPackReportDocuments.ResponseObjectivesCsv(Report(true), CultureInfo.GetCultureInfo("fr")).Split("\r\n")[1].Should().Contain(",\"Non\",");
		}
	}
}
