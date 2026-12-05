using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Records;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// The record budget the built-in lifeguard reports share (RecordValueScanner, 50,000 records a report): reading stops at the budget,
	/// never past it, and a report is marked incomplete only when a record is actually left unread. Driven through the beach report, which
	/// reads its daily log definitions one after another on one budget.
	/// </summary>
	[TestFixture]
	public class RecordValueScannerBudgetTests
	{
		private const int Dept = 31;
		private const string Runner = "runner";
		/// <summary>RecordValueScanner.MaxRecordsScanned (internal to Resgrid.Services).</summary>
		private const int MaxRecordsScanned = 50000;
		private static readonly DateTime Now = new DateTime(2026, 9, 15, 18, 0, 0, DateTimeKind.Utc);

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(Now); }

		private Dictionary<string, int> _records;
		private List<(string Key, int Skip, int Take, int Returned)> _reads;
		private BeachActivityService _service;

		[SetUp]
		public void SetUp()
		{
			_records = new Dictionary<string, int>(StringComparer.Ordinal);
			_reads = new List<(string, int, int, int)>();

			var definitions = new Mock<IRecordDefinitionsService>();
			definitions.Setup(d => d.ListAsync(Dept, true)).ReturnsAsync(() => _records.Keys.Select(k => new RecordDefinitionSummary { Key = k, Name = k, TemplateKey = RecordTemplateCatalog.LifeguardDailyLogKey }).ToList());
			definitions.Setup(d => d.GetAsync(Dept, It.IsAny<string>())).ReturnsAsync(new RecordDefinitionAggregate());

			// The projection query: this year's records of each definition, nothing a year earlier.
			var records = new Mock<IRecordsService>();
			records.Setup(r => r.QueryAsync(Dept, It.IsAny<RmsRecordQuery>())).ReturnsAsync((int _, RmsRecordQuery query) =>
			{
				var total = query.OccurredFrom < new DateTime(2026, 1, 1) ? 0 : _records[query.DefinitionKey];
				var count = Math.Max(0, Math.Min(query.Take, total - query.Skip));
				_reads.Add((query.DefinitionKey, query.Skip, query.Take, count));
				return Enumerable.Range(query.Skip, count).Select(i => new RmsRecordSearchProjection { SourceId = query.DefinitionKey + "-" + i }).ToList();
			});
			var rows = new Mock<IRmsOperationalRecordsRepository>();
			rows.Setup(r => r.GetByIdsAsync(Dept, It.IsAny<IEnumerable<string>>())).ReturnsAsync(new List<RmsOperationalRecord>());

			var authorization = new Mock<IRecordsAuthorizationService>();
			authorization.Setup(a => a.HasPermissionAsync(Runner, Dept, It.IsAny<PermissionTypes>())).ReturnsAsync(true);
			var cutover = new Mock<IRecordsCutoverService>();
			cutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState { DepartmentId = Dept, FlagEnabled = true, Activated = true });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Pacific Standard Time" });
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>());

			_service = new BeachActivityService(definitions.Object, records.Object, rows.Object, Mock.Of<IRmsRecordValuesRepository>(), Mock.Of<IRmsRecordValueGroupsRepository>(), authorization.Object,
				cutover.Object, departments.Object, groups.Object, Mock.Of<IDepartmentSettingsService>(), Mock.Of<ICallsService>(), Mock.Of<ICallStatusAttributionService>(),
				Mock.Of<ICustomStateService>(), new Clock());
		}

		private Task<BeachActivityReport> BuildAsync() => _service.BuildAsync(Dept, Runner, new DateTime(2026, 7, 1), new DateTime(2026, 7, 31), null, CancellationToken.None);

		[Test]
		public async Task A_report_that_ends_exactly_at_the_limit_is_complete()
		{
			_records["log"] = MaxRecordsScanned;

			var report = await BuildAsync();

			report.Truncated.Should().BeFalse("every record was read; the probe past the limit found nothing");
			_reads.Where(r => r.Key == "log").Sum(r => r.Returned).Should().Be(MaxRecordsScanned);
		}

		[Test]
		public async Task A_record_past_the_limit_marks_the_report_incomplete()
		{
			_records["log"] = MaxRecordsScanned + 1;

			var report = await BuildAsync();

			report.Truncated.Should().BeTrue();
			_reads.Where(r => r.Key == "log" && r.Take > 1).Sum(r => r.Returned).Should().Be(MaxRecordsScanned, "nothing past the budget is processed");
		}

		/// <summary>
		/// PR #597 review (Kody): a definition that ends exactly at the budget does not end the scan. Each later definition is still probed
		/// for one record, and the report is incomplete only when a later one has a record left.
		/// </summary>
		[TestCase(5, true)]
		[TestCase(0, false)]
		public async Task A_definition_ending_exactly_at_the_limit_still_has_the_next_one_probed(int later, bool truncated)
		{
			_records["a-log"] = MaxRecordsScanned;
			_records["b-log"] = later;

			var report = await BuildAsync();

			// The first b-log read is this period's (the year earlier has its own budget and reads after it).
			_reads.First(r => r.Key == "b-log").Take.Should().Be(1, "nothing is left of the budget, so b-log is only probed");
			report.Truncated.Should().Be(truncated);
		}

		[Test]
		public async Task A_later_definition_reads_only_what_is_left_of_the_budget()
		{
			_records["a-log"] = MaxRecordsScanned - 1;
			_records["b-log"] = 10;

			var report = await BuildAsync();

			_reads.First(r => r.Key == "b-log").Take.Should().Be(1, "one record is left of the budget, not a full page");
			_reads.Where(r => r.Take > 1 || r.Skip == 0).Sum(r => r.Returned).Should().Be(MaxRecordsScanned);
			report.Truncated.Should().BeTrue("the second definition still had records when the budget ran out");
		}
	}
}
