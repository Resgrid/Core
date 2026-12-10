using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Department call numbering (setting 115 + CallNumberSequences): the pattern grammar, the legacy "26-153" numbers a
	/// department keeps until it saves its own pattern, sequence seeding from numbers already issued, raised next numbers
	/// that only ever rise, and renumbering a year.
	/// </summary>
	[TestFixture]
	public class CallNumberingTests
	{
		private const int Dept = 7;

		#region Pattern

		[Test]
		public void A_department_with_no_saved_pattern_keeps_the_legacy_numbers()
		{
			var scope = CallNumberFormat.Resolve(CallNumberFormat.EffectivePattern(new CallNumberingConfig()), 0, new DateTime(2026, 10, 6));

			scope.Prefix.Should().Be("26-");
			scope.Suffix.Should().BeEmpty();
			scope.Format(153).Should().Be("26-153", "the legacy numbers are unpadded");
			scope.Period.Should().Be(CallNumberResetPeriod.Yearly);
		}

		[TestCase("FD{YYYY}-{SEQ}", 4, "FD2026-0007")]
		[TestCase("{YY}{MM}{DD}-{SEQ}", 3, "261006-007")]
		[TestCase("{SEQ}/{YYYY}", 5, "00007/2026")]
		[TestCase("CAD.{YYYY}.{MM}.{SEQ}", 1, "CAD.2026.10.7")]
		[TestCase("{SEQ}", 6, "000007")]
		[TestCase("{yyyy}_{seq}", 2, "2026_07")]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", 1, "06-10-2026-14:30-7")]
		[TestCase("{YYYY}{MM}{DD}{HH}{MIN}/{SEQ}", 3, "202610061430/007")]
		[TestCase("{SEQ}-{yy}{mm}{dd}.{hh}{min}", 2, "07-261006.1430")]
		public void Patterns_write_their_date_parts_around_the_sequence(string pattern, int width, string expected)
		{
			CallNumberFormat.Resolve(pattern, width, new DateTime(2026, 10, 6, 14, 30, 0)).Format(7).Should().Be(expected);
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("FD-{YYYY}")]
		[TestCase("{SEQ}-{SEQ}")]
		[TestCase("{YYYY}-{YYYY}-{SEQ}")]
		[TestCase("{MM}-{SEQ}")]
		[TestCase("{YYYY}-{DD}-{SEQ}")]
		[TestCase("FD {SEQ}")]
		[TestCase("FD#{SEQ}")]
		[TestCase("{GROUP}-{SEQ}")]
		[TestCase("{SEQ}-ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")]
		[TestCase("{HH}-{SEQ}")]
		[TestCase("{YYYY}{MM}-{HH}-{SEQ}")]
		[TestCase("{YYYY}{MM}{DD}-{MIN}-{SEQ}")]
		[TestCase("{YYYY}{MM}{DD}-{HH}{HH}-{SEQ}")]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MM}")]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MM}-{SEQ}")]
		[TestCase("FD?{SEQ}")]
		[TestCase("{YYYY}{MM}{DD}-{H}-{SEQ}")]
		public void Invalid_patterns_are_refused(string pattern)
		{
			CallNumberFormat.IsValid(pattern).Should().BeFalse();
			CallNumberFormat.Normalize(pattern).Should().BeNull();
		}

		[Test]
		public void Tokens_are_matched_in_any_case_and_written_back_in_upper_case()
		{
			CallNumberFormat.Normalize(" fd{yy}-{Seq} ").Should().Be("fd{YY}-{SEQ}");
			CallNumberFormat.EffectivePattern(new CallNumberingConfig { Pattern = "nope" }).Should().Be(CallNumberFormat.LegacyPattern, "a saved pattern that no longer validates never stops numbering");
		}

		[TestCase("{SEQ}", CallNumberResetPeriod.Never)]
		[TestCase("{YY}-{SEQ}", CallNumberResetPeriod.Yearly)]
		[TestCase("{YYYY}{MM}-{SEQ}", CallNumberResetPeriod.Monthly)]
		[TestCase("{YYYY}{MM}{DD}-{SEQ}", CallNumberResetPeriod.Daily)]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", CallNumberResetPeriod.Daily)]
		public void The_finest_date_part_decides_when_the_sequence_restarts(string pattern, CallNumberResetPeriod period)
		{
			CallNumberFormat.ResetPeriod(pattern).Should().Be(period);
		}

		[Test]
		public void The_time_of_day_is_written_into_the_number_but_the_sequence_is_the_days()
		{
			const string pattern = "{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}";
			var morning = CallNumberFormat.Resolve(pattern, 1, new DateTime(2026, 11, 16, 0, 5, 0));
			var evening = CallNumberFormat.Resolve(pattern, 1, new DateTime(2026, 11, 16, 19, 53, 0));

			evening.Format(14).Should().Be("16-11-2026-19:53-14");
			morning.Format(1).Should().Be("16-11-2026-00:05-1", "the hour is written 00 to 23, always two digits");
			evening.Key.Should().Be(morning.Key, "every call that day shares one sequence");
			evening.Key.Should().Be("16-11-2026-{HH}:{MIN}-#");
			evening.SearchPrefix.Should().Be("16-11-2026-??:??-");
			evening.SearchPrefix.Length.Should().Be(evening.Prefix.Length, "the seed scan reads the sequence from the rendered number's length");
			evening.PeriodStart.Should().Be(new DateTime(2026, 11, 16));
			evening.PeriodEnd.Should().Be(new DateTime(2026, 11, 17));
			CallNumberFormat.Resolve(pattern, 1, new DateTime(2026, 11, 17, 0, 0, 0)).Key.Should().Be("17-11-2026-{HH}:{MIN}-#");
		}

		[Test]
		public void A_time_after_the_sequence_stays_out_of_the_key_too()
		{
			var scope = CallNumberFormat.Resolve("{YYYY}{MM}{DD}-{SEQ}-{HH}{MIN}", 3, new DateTime(2026, 11, 16, 7, 9, 0));

			scope.Format(2).Should().Be("20261116-002-0709");
			scope.Key.Should().Be("20261116-#-{HH}{MIN}");
			scope.SearchSuffix.Should().Be("-????");
		}

		[Test]
		public void A_pattern_without_a_time_keeps_its_scope_key()
		{
			// Counter rows are keyed by this text; it must read exactly as before the time of day was added.
			var scope = CallNumberFormat.Resolve("FD{YYYY}{MM}{DD}-{SEQ}", 4, new DateTime(2026, 11, 16, 19, 53, 0));

			scope.Key.Should().Be("FD20261116-#");
			scope.SearchPrefix.Should().Be(scope.Prefix);
			scope.SearchSuffix.Should().Be(scope.Suffix);
		}

		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", false)]
		[TestCase("{YYYY}{MM}{DD}{HH}-{SEQ}", false)]
		[TestCase("FD:{YYYY}-{SEQ}", false)]
		[TestCase("FD-{YYYY}-{SEQ}", true)]
		public void Document_numbers_take_the_call_grammar_without_the_time_of_day(string pattern, bool valid)
		{
			CallNumberFormat.IsValid(pattern).Should().BeTrue();
			CallNumberFormat.IsValidWithoutTime(pattern).Should().Be(valid);
			DocumentNumbering.IsValid(DocumentNumberKinds.Find(DocumentNumberKinds.WorkOrder), pattern).Should().Be(valid);
		}

		[Test]
		public void A_scope_covers_exactly_its_local_period()
		{
			var scope = CallNumberFormat.Resolve("{YYYY}{MM}-{SEQ}", 4, new DateTime(2026, 2, 17, 9, 0, 0));

			scope.PeriodStart.Should().Be(new DateTime(2026, 2, 1));
			scope.PeriodEnd.Should().Be(new DateTime(2026, 3, 1));
			CallNumberFormat.Resolve("{SEQ}", 4, new DateTime(2026, 2, 17)).PeriodStart.Should().BeNull();
		}

		[Test]
		public void The_longest_number_fits_the_column_budget()
		{
			var pattern = "{YYYY}{MM}{DD}" + new string('A', CallNumberFormat.MaxPatternLength - "{YYYY}{MM}{DD}{SEQ}".Length) + "{SEQ}";
			CallNumberFormat.IsValid(pattern).Should().BeTrue();
			CallNumberFormat.Resolve(pattern, CallNumberFormat.MaxWidth, DateTime.UtcNow).Format(CallNumberFormat.MaxSequence).Length.Should().BeLessThanOrEqualTo(50);
		}

		[Test]
		public void Config_round_trips_through_protobuf()
		{
			var copy = ObjectSerialization.Deserialize<CallNumberingConfig>(ObjectSerialization.Serialize(new CallNumberingConfig { Pattern = "FD{YYYY}-{SEQ}", SequenceWidth = 1 }));

			copy.Pattern.Should().Be("FD{YYYY}-{SEQ}");
			CallNumberFormat.EffectiveWidth(copy.SequenceWidth).Should().Be(1);
			CallNumberFormat.EffectiveWidth(ObjectSerialization.Deserialize<CallNumberingConfig>(ObjectSerialization.Serialize(new CallNumberingConfig())).SequenceWidth).Should().Be(1);
		}

		[Test]
		public void The_year_start_round_trips_through_protobuf_and_unset_is_the_calendar_year()
		{
			var fiscal = ObjectSerialization.Deserialize<CallNumberingConfig>(ObjectSerialization.Serialize(
				new CallNumberingConfig { Pattern = "{YY}-{SEQ}", YearStartMonth = 11, YearStartDay = 15, YearLabel = (int)NumberingYearLabel.StartYear })).YearStart();
			fiscal.Month.Should().Be(11);
			fiscal.Day.Should().Be(15);
			fiscal.Label.Should().Be(NumberingYearLabel.StartYear);

			var unset = ObjectSerialization.Deserialize<CallNumberingConfig>(ObjectSerialization.Serialize(new CallNumberingConfig())).YearStart();
			unset.IsCalendarYear.Should().BeTrue();
			unset.Label.Should().Be(NumberingYearLabel.EndYear);
		}

		#endregion

		#region Sorting

		[Test]
		public void Legacy_numbers_sort_by_year_then_sequence_not_by_text()
		{
			Sorted(CallNumberFormat.LegacyPattern, "26-10", "26-11", "26-12", "26-25", "26-38", "26-5", "26-6", "26-7", "26-8", "25-100", "99-4")
				.Should().Equal("99-4", "25-100", "26-5", "26-6", "26-7", "26-8", "26-10", "26-11", "26-12", "26-25", "26-38");
		}

		[TestCase("FD{YYYY}-{SEQ}", "FD2026-0010,FD2026-12345,FD2026-0002,FD2025-0150,FD2026-9999", "FD2025-0150,FD2026-0002,FD2026-0010,FD2026-9999,FD2026-12345")]
		[TestCase("{SEQ}/{YYYY}", "10/2025,2/2026,1/2026,9/2025", "9/2025,10/2025,1/2026,2/2026")]
		[TestCase("{YY}{MM}{DD}{SEQ}", "26102310,2610239,2610241,2609309", "2609309,2610239,26102310,2610241")]
		[TestCase("CAD.{YYYY}.{MM}.{SEQ}", "CAD.2026.10.10,CAD.2026.09.12,CAD.2026.10.7", "CAD.2026.09.12,CAD.2026.10.7,CAD.2026.10.10")]
		[TestCase("{SEQ}", "100,9,10", "9,10,100")]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", "16-11-2026-19:53-14,01-12-2026-08:00-1,16-11-2026-09:10-2,15-11-2026-23:59-30,16-11-2026-21:00-15",
			"15-11-2026-23:59-30,16-11-2026-09:10-2,16-11-2026-19:53-14,16-11-2026-21:00-15,01-12-2026-08:00-1")]
		public void Custom_numbers_sort_in_the_order_they_were_issued(string pattern, string numbers, string expected)
		{
			// ',' is never a pattern literal, so it can separate the numbers here.
			Sorted(pattern, numbers.Split(',')).Should().Equal(expected.Split(','));
		}

		[Test]
		public void Legacy_numbers_issued_before_a_pattern_change_still_sort_by_year_and_sequence()
		{
			Sorted("FD{YYYY}-{SEQ}", "FD2026-0154", "26-153", "25-900", "FD2026-0155")
				.Should().Equal("25-900", "26-153", "FD2026-0154", "FD2026-0155");
		}

		[Test]
		public void Text_no_pattern_wrote_sorts_first_with_digit_runs_compared_as_numbers()
		{
			Sorted("{YYYY}-{SEQ}", "2026-1", "OLD-10", "old-9", null, "OLD-2-B")
				.Should().Equal(null, "OLD-2-B", "old-9", "OLD-10", "2026-1");
		}

		[Test]
		public void Sort_keys_compare_the_same_in_csharp_and_javascript()
		{
			// The grids compare keys with JavaScript's < (UTF-16 code units, like Ordinal) after DataTables lower-cases them, so a
			// key that is already lower case sorts there exactly as asserted here.
			var key = CallNumberFormat.SortKeys("Fd{YYYY}-{SEQ}");
			foreach (var number in new[] { "Fd2026-7", "26-153", "OLD-12", "X/Y_Z.9" })
				key(number).Should().Be(key(number).ToLowerInvariant());
		}

		private static string[] Sorted(string pattern, params string[] numbers)
		{
			return numbers.OrderBy(CallNumberFormat.SortKeys(pattern), StringComparer.Ordinal).ToArray();
		}

		#endregion

		#region Numbering year

		[TestCase(2026, 10, 31, 2026, "the day before the fiscal year starts is still FY2026")]
		[TestCase(2026, 11, 1, 2027, "a year starting 1 November 2026 is named by the year it ends in")]
		[TestCase(2027, 1, 15, 2027, "January is in the same fiscal year as the November before it")]
		[TestCase(2027, 10, 31, 2027, "the last day of FY2027")]
		[TestCase(2027, 11, 1, 2028, "the next fiscal year")]
		public void A_fiscal_year_is_named_by_the_year_it_ends_in(int y, int m, int d, int expected, string because)
		{
			new NumberingYearStart(11, 1, NumberingYearLabel.EndYear).YearOf(new DateTime(y, m, d, 9, 0, 0)).Should().Be(expected, because);
		}

		[TestCase(2026, 10, 31, 2025)]
		[TestCase(2026, 11, 1, 2026)]
		[TestCase(2027, 10, 31, 2026)]
		public void A_fiscal_year_can_be_named_by_the_year_it_starts_in(int y, int m, int d, int expected)
		{
			new NumberingYearStart(11, 1, NumberingYearLabel.StartYear).YearOf(new DateTime(y, m, d)).Should().Be(expected);
		}

		[Test]
		public void A_January_1_start_is_the_calendar_year_whichever_label_is_saved()
		{
			new NumberingYearStart(1, 1, NumberingYearLabel.EndYear).YearOf(new DateTime(2027, 1, 1)).Should().Be(2027);
			new NumberingYearStart(0, 0, NumberingYearLabel.StartYear).YearOf(new DateTime(2026, 12, 31, 23, 59, 0)).Should().Be(2026);
			new NumberingYearStart(0, 0, NumberingYearLabel.EndYear).IsCalendarYear.Should().BeTrue("unset month and day read as January 1");
		}

		[Test]
		public void A_numbering_year_starts_where_its_name_says()
		{
			var fiscal = new NumberingYearStart(7, 1, NumberingYearLabel.EndYear);
			fiscal.StartOf(new DateTime(2027, 3, 4)).Should().Be(new DateTime(2026, 7, 1));
			fiscal.StartOfYear(2027).Should().Be(new DateTime(2026, 7, 1), "FY2027 of a July fiscal year starts in July 2026");
			new NumberingYearStart(7, 1, NumberingYearLabel.StartYear).StartOfYear(2027).Should().Be(new DateTime(2027, 7, 1));
			NumberingYearStart.Calendar.StartOfYear(2027).Should().Be(new DateTime(2027, 1, 1));
		}

		[TestCase(2, 29, false)]
		[TestCase(2, 28, true)]
		[TestCase(4, 31, false)]
		[TestCase(13, 1, false)]
		[TestCase(0, 1, false)]
		[TestCase(12, 31, true)]
		public void A_year_start_is_a_day_every_year_has(int month, int day, bool valid)
		{
			NumberingYearStart.IsValid(month, day).Should().Be(valid);
		}

		[Test]
		public void A_saved_year_start_that_no_longer_validates_numbers_by_the_calendar_year()
		{
			new NumberingYearStart(2, 30, NumberingYearLabel.EndYear).IsCalendarYear.Should().BeTrue();
			new NumberingYearStart(14, 1, NumberingYearLabel.EndYear).IsCalendarYear.Should().BeTrue();
		}

		[Test]
		public void A_yearly_pattern_writes_and_restarts_on_the_fiscal_year()
		{
			var start = new NumberingYearStart(11, 1, NumberingYearLabel.EndYear);

			var before = CallNumberFormat.Resolve("{YY}-{SEQ}", 4, new DateTime(2026, 10, 31, 23, 59, 0), start);
			before.Format(1).Should().Be("26-0001");
			before.PeriodStart.Should().Be(new DateTime(2025, 11, 1));
			before.PeriodEnd.Should().Be(new DateTime(2026, 11, 1));

			var after = CallNumberFormat.Resolve("{YY}-{SEQ}", 4, new DateTime(2026, 11, 1), start);
			after.Format(1).Should().Be("27-0001");
			after.Year.Should().Be(2027);
			after.PeriodStart.Should().Be(new DateTime(2026, 11, 1));
			after.PeriodEnd.Should().Be(new DateTime(2027, 11, 1));

			CallNumberFormat.Resolve("{YY}-{SEQ}", 4, new DateTime(2027, 1, 1), start).Key.Should().Be(after.Key, "January 1 does not restart a fiscal year");
		}

		[Test]
		public void Month_and_day_patterns_always_follow_the_calendar()
		{
			var start = new NumberingYearStart(11, 1, NumberingYearLabel.EndYear);

			var scope = CallNumberFormat.Resolve("{YYYY}{MM}{DD}-{SEQ}", 3, new DateTime(2026, 11, 2, 8, 0, 0), start);

			scope.Format(4).Should().Be("20261102-004", "a date in the number reads as the day it was logged");
			scope.PeriodStart.Should().Be(new DateTime(2026, 11, 2));
			scope.PeriodEnd.Should().Be(new DateTime(2026, 11, 3));
		}

		#endregion

		#region Service

		private CallNumberingConfig _saved;
		private FakeSequences _sequences;
		private List<Call> _calls;
		private Department _department;
		private CallNumberingService _service;
		private Mock<IDepartmentDataProtectionService> _protection;
		private Mock<Resgrid.Model.Repositories.Queries.IUnitOfWork> _unitOfWork;

		[SetUp]
		public void SetUp()
		{
			_saved = new CallNumberingConfig();
			_sequences = new FakeSequences();
			_calls = new List<Call>();
			_department = new Department { DepartmentId = Dept };

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetCallNumberingConfigAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(() => ObjectSerialization.Deserialize<CallNumberingConfig>(ObjectSerialization.Serialize(_saved)));
			settings.Setup(s => s.SetCallNumberingConfigAsync(Dept, It.IsAny<CallNumberingConfig>(), It.IsAny<CancellationToken>()))
				.Callback((int d, CallNumberingConfig c, CancellationToken t) => _saved = c)
				.ReturnsAsync(new DepartmentSetting());
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _department);
			_sequences.Calls = _calls;
			var claims = new Mock<IDepartmentNumberClaimsRepository>();
			claims.Setup(c => c.TryReserveAsync(Dept, "call", It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, string _, string number, CancellationToken _) =>
					!_calls.Any(c => string.Equals(c.Number, number, StringComparison.OrdinalIgnoreCase)) && _sequences.Claims.Add(number));
			claims.Setup(c => c.ReadOccupiedNumbersAsync(Dept, "call", It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => _calls.Select(call => call.Number).Concat(_sequences.Claims).ToList());
			claims.Setup(c => c.ReserveCallChangesAsync(Dept, It.IsAny<IReadOnlyList<CallNumberChange>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyList<CallNumberChange> changes, CancellationToken _) => changes.Count(c => _sequences.Claims.Add(c.Number)));
			_unitOfWork = new Mock<Resgrid.Model.Repositories.Queries.IUnitOfWork>();
			_protection = new Mock<IDepartmentDataProtectionService>();
			_service = new CallNumberingService(settings.Object, departments.Object, _sequences, claims.Object, _unitOfWork.Object,
				protection: new Lazy<IDepartmentDataProtectionService>(() => _protection.Object));
		}

		[Test]
		public async Task Existing_number_range_is_skipped_by_status_and_allocation()
		{
			var date = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
			_saved = new CallNumberingConfig { Pattern = "A{SEQ}", SequenceWidth = 1 };
			(await _service.AllocateCallNumberAsync(Dept, date)).Should().Be("A1");
			_saved.SequenceWidth = 5;
			foreach (var sequence in Enumerable.Range(2, 1024))
				_sequences.Claims.Add($"A{sequence:D5}");

			var status = await _service.GetNextAsync(Dept, _saved, date);
			status.NextNumber.Should().Be("A01026");
			(await _service.AllocateCallNumberAsync(Dept, date)).Should().Be("A01026");
		}

		[Test, NonParallelizable]
		public async Task Reassignment_is_opt_in_and_orders_numbers_only_within_their_exact_rendered_scope()
		{
			var enabled = WorkerConfig.CallNumberReassignmentEnabled;
			var day = new DateTime(2026, 7, 3, 12, 0, 0);
			_saved = new CallNumberingConfig { Pattern = "{YYYY}{MM}{DD}-{HH}{MIN}-{SEQ}", SequenceWidth = 3 };
			Issued("20260703-1200-019", day);
			Issued("20260703-1200-003", day.AddSeconds(10));
			Issued("20260703-1201-002", day.AddMinutes(1));
			Issued("20260703-1201-001", day.AddMinutes(1), deleted: true);
			Issued("not-in-format", day.AddHours(1));
			Issued("20250703-1200-001", day.AddYears(-1));
			try
			{
				WorkerConfig.CallNumberReassignmentEnabled = false;
				(await _service.PreviewReassignmentAsync(Dept, day, default)).Should().BeNull();
				_protection.Verify(p => p.GetStateAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);

				WorkerConfig.CallNumberReassignmentEnabled = true;
				var preview = await _service.PreviewReassignmentAsync(Dept, day, default);
				preview.IsReassignment.Should().BeTrue();
				preview.IneligibleCalls.Should().Be(1);
				preview.Changes.Select(c => (c.CallId, c.FromCallId, c.Number)).Should().Equal(
					(1, (int?)2, "20260703-1200-003"), (2, (int?)1, "20260703-1200-019"));
				(await _service.PreviewRenumberAsync(Dept, day, default)).IsReassignment.Should().BeFalse();

				_calls[1].LoggedOn = day.AddMinutes(1);
				var stale = await _service.PreviewReassignmentAsync(Dept, day, default);
				stale.Fingerprint.Should().NotBe(preview.Fingerprint);
				stale.Changes.Should().BeEmpty();

				_protection.Setup(p => p.GetStateAsync(Dept, true)).ReturnsAsync(DepartmentDataProtectionState.EnrollmentQueued);
				(await _service.PreviewReassignmentAsync(Dept, day, default)).Should().BeNull();
			}
			finally { WorkerConfig.CallNumberReassignmentEnabled = enabled; }
		}

		private async Task<CallNumberRenumberResult> ConfirmAsync(int departmentId, DateTime date)
		{
			var preview = await _service.PreviewRenumberAsync(departmentId, date);
			return preview == null ? new CallNumberRenumberResult() :
				await ApplyReviewedAsync(departmentId, date, preview.Fingerprint);
		}

		private async Task<CallNumberRenumberResult> ApplyReviewedAsync(int departmentId, DateTime date, string fingerprint)
		{
			_unitOfWork.Setup(u => u.Transaction).Returns(Mock.Of<System.Data.Common.DbTransaction>());
			try
			{
				return await _service.ApplyQueuedRenumberAsync(new CallRenumberJob
				{
					DepartmentId = departmentId, ReferenceUtc = date, Fingerprint = fingerprint, UserId = "admin",
					Reason = "Test numbering", ExpiresOn = DateTime.UtcNow.AddMinutes(15)
				}, default);
			}
			finally { _unitOfWork.Setup(u => u.Transaction).Returns((System.Data.Common.DbTransaction)null); }
		}

		private void Issued(string number, DateTime loggedOnUtc, bool deleted = false)
		{
			_calls.Add(new Call { CallId = _calls.Count + 1, DepartmentId = Dept, Number = number, LoggedOn = loggedOnUtc, IsDeleted = deleted });
		}

		[Test]
		public async Task Legacy_numbers_carry_on_from_the_highest_already_issued()
		{
			for (var i = 1; i <= 153; i++)
				Issued("26-" + i, new DateTime(2026, 1, 1).AddHours(i));
			Issued("25-900", new DateTime(2025, 12, 31, 12, 0, 0));

			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6, 12, 0, 0))).Should().Be("26-154");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6, 12, 1, 0))).Should().Be("26-155");
			_sequences.SeedScans.Should().Be(1, "only the first call of a scope reads the numbers already issued");
		}

		[Test]
		public async Task Deleted_calls_keep_their_numbers()
		{
			Issued("26-1", new DateTime(2026, 1, 2));
			Issued("26-2", new DateTime(2026, 1, 3), deleted: true);

			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 3, 1))).Should().Be("26-3");
		}

		[Test]
		public async Task A_new_pattern_starts_its_own_sequence()
		{
			Issued("26-40", new DateTime(2026, 5, 1));
			_saved = new CallNumberingConfig { Pattern = "FD{YYYY}-{SEQ}", SequenceWidth = 4 };

			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6))).Should().Be("FD2026-0001");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6))).Should().Be("FD2026-0002");
		}

		[Test]
		public async Task A_daily_pattern_restarts_each_local_day()
		{
			_saved = new CallNumberingConfig { Pattern = "{YYYY}{MM}{DD}-{SEQ}", SequenceWidth = 3 };

			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6, 8, 0, 0))).Should().Be("20261006-001");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6, 23, 0, 0))).Should().Be("20261006-002");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 7, 0, 5, 0))).Should().Be("20261007-001");
		}

		[Test]
		public async Task A_pattern_with_the_time_writes_each_calls_time_and_counts_the_day()
		{
			_saved = new CallNumberingConfig { Pattern = "{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", SequenceWidth = 1 };

			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 19, 53, 0))).Should().Be("16-11-2026-19:53-1");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 19, 53, 40))).Should().Be("16-11-2026-19:53-2", "two calls in the same minute still get their own numbers");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 21, 4, 0))).Should().Be("16-11-2026-21:04-3");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 17, 0, 1, 0))).Should().Be("17-11-2026-00:01-1");
			_sequences.Rows.Keys.Should().BeEquivalentTo(new[] { "16-11-2026-{HH}:{MIN}-#", "17-11-2026-{HH}:{MIN}-#" }, "one counter per day, not per minute");
		}

		[Test]
		public async Task A_pattern_with_the_time_writes_the_departments_local_time()
		{
			_department.TimeZone = "W. Europe Standard Time";
			_saved = new CallNumberingConfig { Pattern = "{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", SequenceWidth = 1 };

			// 18:53 UTC on 16 November is 19:53 in Brussels (CET, UTC+1); 23:30 UTC is already 17 November there.
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 18, 53, 0, DateTimeKind.Utc))).Should().Be("16-11-2026-19:53-1");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 23, 30, 0, DateTimeKind.Utc))).Should().Be("17-11-2026-00:30-1");
		}

		[Test]
		public async Task A_time_pattern_carries_on_from_numbers_already_issued_that_day_whatever_time_they_wrote()
		{
			_saved = new CallNumberingConfig { Pattern = "{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", SequenceWidth = 1 };
			Issued("16-11-2026-08:12-1", new DateTime(2026, 11, 16, 8, 12, 0));
			Issued("16-11-2026-11:40-2", new DateTime(2026, 11, 16, 11, 40, 0), deleted: true);
			Issued("15-11-2026-22:00-9", new DateTime(2026, 11, 15, 22, 0, 0));

			(await _service.GetNextAsync(Dept, null, new DateTime(2026, 11, 16, 19, 53, 0))).NextNumber.Should().Be("16-11-2026-19:53-3");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 16, 19, 53, 0))).Should().Be("16-11-2026-19:53-3");
		}

		[Test]
		public async Task A_raised_next_number_shown_a_minute_earlier_still_applies_to_a_time_pattern()
		{
			_saved = new CallNumberingConfig { Pattern = "{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", SequenceWidth = 1 };
			// Shown at midnight, saved now: a different minute (and hour) of the same day.
			var shown = await _service.GetNextAsync(Dept, null, DateTime.UtcNow.Date);

			var result = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = _saved.Pattern, SequenceWidth = 1, ScopeKey = shown.ScopeKey, NextSequence = 40 });

			result.NextNotApplied.Should().BeFalse("the scope is the day, so the page's key does not go stale each minute");
			(await _service.GetNextAsync(Dept, null, DateTime.UtcNow)).NextSequence.Should().Be(40);
		}

		[Test]
		public async Task Renumbering_a_time_pattern_keeps_each_calls_own_time()
		{
			_saved = new CallNumberingConfig { Pattern = "{YYYY}{MM}{DD}-{HH}{MIN}-{SEQ}", SequenceWidth = 2 };
			Issued("a", new DateTime(2026, 3, 1, 9, 15, 0));
			Issued("b", new DateTime(2026, 3, 1, 7, 5, 0));
			Issued("c", new DateTime(2026, 3, 2, 23, 59, 0));

			(await ConfirmAsync(Dept, new DateTime(2026, 6, 1))).Renumbered.Should().BeTrue();

			_calls.Single(c => c.CallId == 2).Number.Should().Be("20260301-0705-01");
			_calls.Single(c => c.CallId == 1).Number.Should().Be("20260301-0915-02");
			_calls.Single(c => c.CallId == 3).Number.Should().Be("20260302-2359-01");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 3, 1, 12, 0, 0))).Should().Be("20260301-1200-03");
		}

		[Test]
		public async Task Dates_are_the_departments_local_date()
		{
			_department.TimeZone = "Central Standard Time";

			// 05:30 UTC on 1 January is still 31 December in Chicago.
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2027, 1, 1, 5, 30, 0, DateTimeKind.Utc))).Should().Be("26-1");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2027, 1, 1, 6, 30, 0, DateTimeKind.Utc))).Should().Be("27-1");
		}

		[Test]
		public async Task Next_number_preview_does_not_take_a_number()
		{
			Issued("26-9", new DateTime(2026, 4, 1));

			(await _service.GetNextAsync(Dept, null, new DateTime(2026, 10, 6))).NextNumber.Should().Be("26-10");
			(await _service.GetNextAsync(Dept, null, new DateTime(2026, 10, 6))).NextNumber.Should().Be("26-10");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 10, 6))).Should().Be("26-10");
		}

		[Test]
		public async Task A_raised_next_number_is_issued_next_and_only_ever_rises()
		{
			Issued("26-12", new DateTime(2026, 4, 1));
			var now = DateTime.UtcNow;
			var current = await _service.GetNextAsync(Dept, null, now);

			var raised = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = CallNumberFormat.LegacyPattern, ScopeKey = current.ScopeKey, NextSequence = 500 });
			raised.BelowCurrent.Should().BeNull();
			raised.NextNotApplied.Should().BeFalse();
			(await _service.GetNextAsync(Dept, null, now)).NextSequence.Should().Be(500);

			var lowered = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = CallNumberFormat.LegacyPattern, ScopeKey = current.ScopeKey, NextSequence = 200 });
			lowered.BelowCurrent.Should().NotBeNull();
			lowered.BelowCurrent.NextSequence.Should().Be(500);
			(await _service.AllocateCallNumberAsync(Dept, now)).Should().EndWith("-500");
			_sequences.Rows.Single().Value.FloorSetByUserId.Should().Be("admin");
		}

		[Test]
		public async Task A_next_number_typed_against_the_old_pattern_is_not_applied_to_a_new_one()
		{
			var current = await _service.GetNextAsync(Dept, null, DateTime.UtcNow);

			var result = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "FD{YYYY}-{SEQ}", SequenceWidth = 4, ScopeKey = current.ScopeKey, NextSequence = 90 });

			result.NextNotApplied.Should().BeTrue();
			_saved.Pattern.Should().Be("FD{YYYY}-{SEQ}");
			_sequences.Rows.Should().BeEmpty();
		}

		[Test]
		public async Task A_stale_settings_revision_cannot_replace_a_newer_pattern()
		{
			var original = CallNumberFormat.Revision(_saved);
			_saved.Pattern = "NEW-{SEQ}";
			var result = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate
			{
				Pattern = "OLD-{SEQ}", ExpectedRevision = original, SequenceWidth = 3
			});
			result.Stale.Should().BeTrue();
			_saved.Pattern.Should().Be("NEW-{SEQ}");
		}

		[Test]
		public async Task A_refused_pattern_saves_nothing()
		{
			var result = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "{MM}-{SEQ}", SequenceWidth = 4, NextSequence = 90 });

			result.PatternRejected.Should().BeTrue();
			_saved.Pattern.Should().BeNull();
			_sequences.Rows.Should().BeEmpty();
		}

		[Test]
		public async Task Renumbering_a_year_starts_each_sequence_at_its_raised_starting_point()
		{
			_saved = new CallNumberingConfig { Pattern = "{YYYY}-{SEQ}", SequenceWidth = 3 };
			Issued("x", new DateTime(2026, 3, 1));
			Issued("y", new DateTime(2026, 1, 15));
			Issued("z", new DateTime(2025, 12, 30));
			await _sequences.RaiseFloorAsync(Dept, "2026-#", 40, "admin", DateTime.UtcNow);

			(await ConfirmAsync(Dept, new DateTime(2026, 6, 1))).Renumbered.Should().BeTrue();

			_calls.Single(c => c.CallId == 2).Number.Should().Be("2026-040");
			_calls.Single(c => c.CallId == 1).Number.Should().Be("2026-041");
			_calls.Single(c => c.CallId == 3).Number.Should().Be("z", "calls outside the year are untouched");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 6, 1))).Should().Be("2026-042");
		}

		[Test]
		public async Task Renumbering_preserves_deleted_case_variants_and_in_flight_allocations()
		{
			_saved = new CallNumberingConfig { Pattern = "FD-{YY}-{SEQ}" };
			var date = new DateTime(2026, 6, 1);
			Issued("fd-26-1", date, deleted: true);
			Issued("old", date);
			var pending = await _service.AllocateCallNumberAsync(Dept, date);
			pending.Should().Be("FD-26-2");
			var result = await ConfirmAsync(Dept, date);
			result.Changed.Should().Be(1);
			_calls[1].Number.Should().Be("FD-26-3");
			Issued(pending, date);
			(await _service.AllocateCallNumberAsync(Dept, date)).Should().Be("FD-26-4");
		}

		[Test]
		public async Task Restoring_an_earlier_pattern_skips_numbers_issued_by_another_scope()
		{
			var date = new DateTime(2026, 6, 1);
			Issued(await _service.AllocateCallNumberAsync(Dept, date), date);
			_saved.Pattern = "26-{SEQ}0";
			Issued(await _service.AllocateCallNumberAsync(Dept, date), date);
			_saved.Pattern = "{YY}-{SEQ}";
			for (var i = 0; i < 9; i++)
				Issued(await _service.AllocateCallNumberAsync(Dept, date), date);
			_calls.Select(c => c.Number).Should().OnlyHaveUniqueItems();
			_calls.Last().Number.Should().Be("26-11");
		}

		[Test]
		public async Task Changed_calls_invalidate_the_reviewed_mapping()
		{
			var date = new DateTime(2026, 6, 1);
			Issued("old", date);
			var preview = await _service.PreviewRenumberAsync(Dept, date);
			Issued("another", date);
			(await ApplyReviewedAsync(Dept, date, preview.Fingerprint)).Renumbered.Should().BeFalse();
			_calls.Select(c => c.Number).Should().Equal("old", "another");
		}

		[Test]
		public async Task Preserve_ownership_excludes_protected_calls_and_detects_new_protection()
		{
			var date = new DateTime(2026, 6, 1);
			Issued("old", date);
			Issued("protected", date);
			_calls[1].Part2ConsentOnFile = true;

			var preview = await _service.PreviewRenumberAsync(Dept, date);
			preview.Changes.Should().ContainSingle().Which.CallId.Should().Be(1);
			preview.IneligibleCalls.Should().Be(1);
			_calls[0].Part2ConsentOnFile = true;

			(await ApplyReviewedAsync(Dept, date, preview.Fingerprint)).Renumbered.Should().BeFalse();
			_calls.Select(c => c.Number).Should().Equal("old", "protected");
			_protection.Setup(p => p.GetStateAsync(Dept, true)).ReturnsAsync(DepartmentDataProtectionState.EnrollmentQueued);
			(await _service.PreviewRenumberAsync(Dept, date)).Should().BeNull();
		}

		[Test]
		public async Task Existing_assignments_are_preserved_and_the_counter_never_goes_back()
		{
			_saved = new CallNumberingConfig { Pattern = "{YYYY}-{SEQ}", SequenceWidth = 3 };
			Issued("2026-001", new DateTime(2026, 1, 1));
			Issued("2026-009", new DateTime(2026, 1, 5));
			(await _sequences.TakeNextAsync(Dept, "2026-#", 9)).Should().Be(10);

			(await ConfirmAsync(Dept, new DateTime(2026, 6, 1))).Renumbered.Should().BeTrue();

			_calls.Select(c => c.Number).Should().Equal(new[] { "2026-001", "2026-009" });
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 6, 1))).Should().Be("2026-011");
		}

		[Test]
		public async Task A_pattern_without_a_year_is_never_renumbered_by_year()
		{
			_saved = new CallNumberingConfig { Pattern = "{SEQ}", SequenceWidth = 6 };
			Issued("000005", new DateTime(2026, 3, 1));

			(await ConfirmAsync(Dept, new DateTime(2026, 6, 1))).Renumbered.Should().BeFalse();
			_calls.Single().Number.Should().Be("000005");
		}

		[Test]
		public async Task Calls_follow_the_calendar_year_by_default_while_a_fiscal_year_restarts_on_its_own_day()
		{
			_saved = new CallNumberingConfig { Pattern = "{YY}-{SEQ}", SequenceWidth = 4 };
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 15))).Should().Be("26-0001");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2027, 1, 1, 0, 5, 0))).Should().Be("27-0001", "dispatch numbering starts fresh on January 1");

			_saved = new CallNumberingConfig { Pattern = "FY{YY}-{SEQ}", SequenceWidth = 4, YearStartMonth = 11, YearStartDay = 1 };
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2027, 10, 31, 12, 0, 0))).Should().Be("FY27-0001");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2027, 11, 1, 0, 5, 0))).Should().Be("FY28-0001");
		}

		[Test]
		public async Task A_fiscal_year_starts_at_the_departments_local_midnight()
		{
			_department.TimeZone = "Central Standard Time";
			_saved = new CallNumberingConfig { Pattern = "{YY}-{SEQ}", SequenceWidth = 4, YearStartMonth = 11, YearStartDay = 1 };

			// 04:30 UTC on 1 November 2026 is still 31 October (23:30 CDT) in Chicago; 05:30 UTC is past local midnight.
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 1, 4, 30, 0, DateTimeKind.Utc))).Should().Be("26-0001");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc))).Should().Be("27-0001");
		}

		[Test]
		public async Task Naming_a_fiscal_year_after_its_start_year_carries_on_from_the_calendar_numbers_with_the_same_name()
		{
			// Calendar 2026 issued 26-1 to 26-5 before the department moved to a November year named by its start year, so
			// FY2026 (November 2026 to October 2027) writes the same "26-" text. It must not issue 26-1 again.
			for (var i = 1; i <= 5; i++)
				Issued("26-" + i, new DateTime(2026, 2, i));
			_saved = new CallNumberingConfig { Pattern = CallNumberFormat.LegacyPattern, YearStartMonth = 11, YearStartDay = 1, YearLabel = (int)NumberingYearLabel.StartYear };

			(await _service.GetNextAsync(Dept, null, new DateTime(2026, 11, 15))).NextNumber.Should().Be("26-6");
			(await _service.AllocateCallNumberAsync(Dept, new DateTime(2026, 11, 15))).Should().Be("26-6");
		}

		[Test]
		public async Task Moving_to_a_November_year_after_it_started_restarts_at_01_and_renumbering_brings_its_calls_across()
		{
			// A department on the calendar year that raised its next number to continue an older system's count, then in
			// December sets its numbering year to start on November 1. The calls it logged since November 1 carry on the
			// calendar numbers until the year is renumbered.
			_department.TimeZone = "Eastern Standard Time";
			Issued("26-1", new DateTime(2026, 9, 20, 14, 0, 0, DateTimeKind.Utc));
			await _sequences.RaiseFloorAsync(Dept, "26-#", 1154, "admin", new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc));
			Issued("26-1154", new DateTime(2026, 10, 10, 16, 0, 0, DateTimeKind.Utc));
			Issued("26-1155", new DateTime(2026, 11, 1, 3, 30, 0, DateTimeKind.Utc));   // 23:30 on 31 October in Ontario
			Issued("26-1156", new DateTime(2026, 11, 1, 15, 55, 0, DateTimeKind.Utc));
			Issued("26-1157", new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));
			Issued("26-1158", new DateTime(2026, 12, 8, 15, 30, 0, DateTimeKind.Utc));
			Issued("26-1159", new DateTime(2026, 12, 8, 16, 0, 0, DateTimeKind.Utc), deleted: true);
			_sequences.Rows["26-#"].LastSequence = 1159;
			var december = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

			// On the calendar year nothing is out of place: every 2026 call has a 2026 number.
			var calendar = await _service.GetYearStatusAsync(Dept, december);
			calendar.CanRenumber.Should().BeTrue();
			calendar.RenumberFrom.Should().Be(new DateTime(2026, 1, 1));
			calendar.CallsWithEarlierNumbers.Should().Be(0);
			calendar.CarriedOverNumber.Should().BeNull();

			// Named by the year it starts in, November 2026 to October 2027 is "26" again: it carries on after the calendar
			// numbers with the same text, the next number cannot be lowered under them, and the page says why.
			var current = await _service.GetNextAsync(Dept, null, december);
			var startYear = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "{YY}-{SEQ}", SequenceWidth = 2, YearStartMonth = 11, YearStartDay = 1, YearLabel = (int)NumberingYearLabel.StartYear, ScopeKey = current.ScopeKey, NextSequence = 1 });
			startYear.BelowCurrent.Should().NotBeNull();
			startYear.BelowCurrent.NextNumber.Should().Be("26-1160");
			var startYearStatus = await _service.GetYearStatusAsync(Dept, december);
			startYearStatus.RenumberFrom.Should().Be(new DateTime(2026, 11, 1));
			startYearStatus.CarriedOverNumber.Should().Be("26-1155", "the last calendar-2026 call before local midnight on 1 November");
			startYearStatus.CallsWithEarlierNumbers.Should().Be(0);

			// Named by the year it ends in, it is "27": a new sequence from 01, and the year's calls still carry 26- numbers.
			await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "{YY}-{SEQ}", SequenceWidth = 2, YearStartMonth = 11, YearStartDay = 1, YearLabel = (int)NumberingYearLabel.EndYear });
			(await _service.GetNextAsync(Dept, null, december)).NextNumber.Should().Be("27-01");
			var endYearStatus = await _service.GetYearStatusAsync(Dept, december);
			endYearStatus.CarriedOverNumber.Should().BeNull();
			endYearStatus.CallsWithEarlierNumbers.Should().Be(3, "the deleted call keeps its number and is not counted");

			var renumbered = await ConfirmAsync(Dept, december);
			renumbered.Renumbered.Should().BeTrue();
			renumbered.From.Should().Be(new DateTime(2026, 11, 1));
			renumbered.Calls.Should().Be(3);
			renumbered.Changed.Should().Be(3);

			_calls.OrderBy(c => c.LoggedOn).Select(c => c.Number).Should().Equal("26-1", "26-1154", "26-1155", "27-01", "27-02", "27-03", "26-1159");
			(await _service.GetYearStatusAsync(Dept, december)).CallsWithEarlierNumbers.Should().Be(0);
			(await _service.AllocateCallNumberAsync(Dept, december)).Should().Be("27-04");

			var again = await ConfirmAsync(Dept, december);
			again.Changed.Should().Be(0, "a renumbered year already holds its own numbers");
		}

		[Test]
		public async Task A_pattern_that_never_restarts_has_no_year_to_renumber()
		{
			_saved = new CallNumberingConfig { Pattern = "{SEQ}", SequenceWidth = 6 };

			var status = await _service.GetYearStatusAsync(Dept, new DateTime(2026, 12, 9));

			status.CanRenumber.Should().BeFalse();
			status.RenumberFrom.Should().BeNull();
		}

		[TestCase("{YY}-{SEQ}", "27-01", true)]
		[TestCase("{YY}-{SEQ}", "27-1", true)]
		[TestCase("{YY}-{SEQ}", "27-1384", true)]
		[TestCase("{YY}-{SEQ}", "26-1", false)]
		[TestCase("{YY}-{SEQ}", "27-", false)]
		[TestCase("{YY}-{SEQ}", "27-1a", false)]
		[TestCase("{YY}-{SEQ}", null, false)]
		[TestCase("FD{YYYY}-{SEQ}/E", "FD2027-0042/E", true)]
		[TestCase("FD{YYYY}-{SEQ}/E", "FD2027-0042", false)]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", "09-12-2026-03:41-7", true)]
		[TestCase("{DD}-{MM}-{YYYY}-{HH}:{MIN}-{SEQ}", "09-12-2026-xx:41-7", false)]
		public void A_scope_knows_the_numbers_it_wrote(string pattern, string number, bool wrote)
		{
			var scope = CallNumberFormat.Resolve(pattern, 2, new DateTime(2026, 12, 9, 10, 15, 0), new NumberingYearStart(11, 1, NumberingYearLabel.EndYear));

			scope.Wrote(number).Should().Be(wrote);
		}

		[Test]
		public async Task Saving_stores_the_year_start_and_a_day_every_year_has()
		{
			var saved = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "{YY}-{SEQ}", SequenceWidth = 4, YearStartMonth = 11, YearStartDay = 1, YearLabel = (int)NumberingYearLabel.StartYear });
			saved.YearStartRejected.Should().BeFalse();
			_saved.YearStartMonth.Should().Be(11);
			_saved.YearStartDay.Should().Be(1);
			_saved.YearLabel.Should().Be((int)NumberingYearLabel.StartYear);

			var leap = await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "FD{YYYY}-{SEQ}", SequenceWidth = 4, YearStartMonth = 2, YearStartDay = 29 });
			leap.YearStartRejected.Should().BeTrue();
			_saved.Pattern.Should().Be("{YY}-{SEQ}", "a refused year start saves nothing");
			_saved.YearStartMonth.Should().Be(11);

			await _service.SaveAsync(Dept, "admin", new CallNumberingUpdate { Pattern = "{YY}-{SEQ}", SequenceWidth = 4 });
			_saved.YearStart().Month.Should().Be(11, "a save that does not post a year start keeps the saved one");
		}

		[Test]
		public async Task Renumbering_a_fiscal_year_renumbers_that_year_and_skips_numbers_written_around_it()
		{
			_saved = new CallNumberingConfig { Pattern = "{YYYY}-{SEQ}", SequenceWidth = 3, YearStartMonth = 11, YearStartDay = 1, YearLabel = (int)NumberingYearLabel.StartYear };
			Issued("2026-001", new DateTime(2026, 2, 1)); // calendar 2026, before the November year start was set
			Issued("a", new DateTime(2026, 10, 30));      // FY2025
			Issued("b", new DateTime(2026, 11, 2));       // FY2026
			Issued("c", new DateTime(2027, 1, 5));        // FY2026

			(await ConfirmAsync(Dept, new DateTime(2026, 12, 1))).Renumbered.Should().BeTrue();

			_calls.Single(c => c.Number == "a").Should().NotBeNull("October is the previous fiscal year");
			_calls.Single(c => c.CallId == 3).Number.Should().Be("2026-002", "2026-001 already belongs to a calendar-2026 call");
			_calls.Single(c => c.CallId == 4).Number.Should().Be("2026-003");
			_calls.Select(c => c.Number).Should().OnlyHaveUniqueItems();
		}

		#endregion

		/// <summary>In-memory CallNumberSequences with the repository's semantics, reading issued numbers from the test's calls.</summary>
		private sealed class FakeSequences : ICallNumberSequencesRepository
		{
			public Dictionary<string, CallNumberSequence> Rows { get; } = new Dictionary<string, CallNumberSequence>(StringComparer.Ordinal);
			public List<Call> Calls { get; set; }
			public int SeedScans { get; private set; }

			public HashSet<string> Claims { get; } = new(StringComparer.OrdinalIgnoreCase);
			private readonly List<string> _history = new();

			public Task<IReadOnlyList<CallNumberHistoryEntry>> FindCallNumberHistoryAsync(int departmentId, string number, CancellationToken cancellationToken)
				=> Task.FromResult<IReadOnlyList<CallNumberHistoryEntry>>(Array.Empty<CallNumberHistoryEntry>());

			public Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken) => Task.CompletedTask;

			public Task LockDepartmentForRenumberingAsync(int departmentId, CancellationToken cancellationToken) => Task.CompletedTask;

			public Task<List<CallNumberChange>> ReadCallsForRenumberAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken)
				=> Task.FromResult(Calls.Where(c => !c.IsDeleted && c.LoggedOn >= fromUtc && c.LoggedOn < beforeUtc)
					.OrderBy(c => c.LoggedOn).ThenBy(c => c.CallId)
					.Select(c => new CallNumberChange { CallId = c.CallId, LoggedOn = c.LoggedOn, PreviousNumber = c.Number, IsNumberProtected = c.Part2ConsentOnFile }).ToList());

			public Task<List<CallNumberChange>> ReadRecoveryChangesAsync(int departmentId, Guid operationId, CancellationToken cancellationToken)
				=> Task.FromResult(new List<CallNumberChange>());

			public Task<bool> IsReassignmentAvailableAsync(int departmentId, CancellationToken cancellationToken)
				=> Task.FromResult(true);

			public Task<List<CallNumberChange>> ReadReassignmentChangesAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, Guid? reverseJobId, CancellationToken cancellationToken)
				=> ReadCallsForRenumberAsync(departmentId, fromUtc, beforeUtc, cancellationToken);

			public Task PrepareReassignmentAsync(CallRenumberJob job, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken)
				=> throw new NotSupportedException();

			public Task<List<string>> ReadDuplicateCallNumbersAsync(int departmentId, CancellationToken cancellationToken)
				=> Task.FromResult(Calls.Where(c => !string.IsNullOrWhiteSpace(c.Number)).GroupBy(c => c.Number, StringComparer.OrdinalIgnoreCase)
					.Where(group => group.Count() > 1).Select(group => group.Key).ToList());

			public Task<List<string>> ReadReservedCallNumbersAsync(int departmentId, CancellationToken cancellationToken)
				=> Task.FromResult(Calls.Select(c => c.Number).Where(n => n != null).Concat(Claims).Concat(_history).ToList());

			public async Task<string> GetHighestIssuedTextAsync(int departmentId, string prefix, string suffix, DateTime fromUtc, DateTime toUtc)
			{
				var highest = await GetHighestIssuedAsync(departmentId, prefix, suffix, fromUtc, toUtc);
				return highest == 0 ? null : Calls.FirstOrDefault(c => c.LoggedOn >= fromUtc && c.LoggedOn < toUtc
					&& c.Number == prefix + highest + suffix)?.Number;
			}

			public Task<int> CountCallsOutsideFormatAsync(int departmentId, string prefix, string suffix, int width, DateTime fromUtc, DateTime beforeUtc)
				=> Task.FromResult(Calls.Count(c => !c.IsDeleted && c.LoggedOn >= fromUtc && c.LoggedOn < beforeUtc
					&& (c.Number == null || !c.Number.StartsWith(prefix) || !c.Number.EndsWith(suffix) || c.Number.Length < prefix.Length + suffix.Length + width)));

			public Task ApplyChangesAsync(int departmentId, string userId, string reason, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken, Guid? operationId = null)
			{
				foreach (var change in changes)
				{
					if (change.PreviousNumber != null)
						_history.Add(change.PreviousNumber);
					Calls.Single(c => c.CallId == change.CallId).Number = change.Number;
				}
				return Task.CompletedTask;
			}

			public Task<CallNumberSequence> GetSequenceAsync(int departmentId, string scopeKey) =>
				Task.FromResult(Rows.TryGetValue(scopeKey, out var row) ? row : null);

			public Task<int> TakeNextAsync(int departmentId, string scopeKey, int seed, CancellationToken cancellationToken = default)
			{
				if (!Rows.TryGetValue(scopeKey, out var row))
					Rows[scopeKey] = row = new CallNumberSequence { DepartmentId = departmentId, ScopeKey = scopeKey, LastSequence = Math.Max(0, seed) + 1 };
				else
					row.LastSequence++;
				row.ModifiedOn = DateTime.UtcNow;
				return Task.FromResult(row.LastSequence);
			}

			public Task RaiseFloorAsync(int departmentId, string scopeKey, int nextSequence, string userId, DateTime now, CancellationToken cancellationToken = default)
			{
				if (!Rows.TryGetValue(scopeKey, out var row))
					Rows[scopeKey] = row = new CallNumberSequence { DepartmentId = departmentId, ScopeKey = scopeKey, LastSequence = nextSequence - 1, ModifiedOn = now };
				row.LastSequence = Math.Max(row.LastSequence, nextSequence - 1);
				row.FloorSequence = Math.Max(row.FloorSequence, nextSequence);
				row.FloorSetByUserId = userId;
				row.FloorSetOn = now;
				return Task.CompletedTask;
			}

			public Task<int> RaiseLastSequenceAsync(int departmentId, string scopeKey, int lastSequence, CancellationToken cancellationToken = default)
			{
				if (!Rows.TryGetValue(scopeKey, out var row))
					Rows[scopeKey] = row = new CallNumberSequence { DepartmentId = departmentId, ScopeKey = scopeKey, ModifiedOn = DateTime.UtcNow };
				row.LastSequence = Math.Max(row.LastSequence, lastSequence);
				return Task.FromResult(row.LastSequence);
			}

			public Task<List<string>> GetDeletedCallNumbersAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
				Task.FromResult(Calls.Where(c => c.IsDeleted && c.Number != null && c.LoggedOn >= fromUtc && c.LoggedOn < toUtc).Select(c => c.Number).ToList());

			public Task<List<string>> GetCallNumbersAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
				Task.FromResult(Calls.Where(c => c.Number != null && c.LoggedOn >= fromUtc && c.LoggedOn < toUtc).Select(c => c.Number).ToList());

			public Task<int> GetHighestIssuedAsync(int departmentId, string numberPrefix, string numberSuffix, DateTime? fromUtc, DateTime? toUtc)
			{
				SeedScans++;
				var highest = 0;
				foreach (var call in Calls.Where(c => (!fromUtc.HasValue || c.LoggedOn >= fromUtc) && (!toUtc.HasValue || c.LoggedOn < toUtc)))
				{
					var n = call.Number ?? string.Empty;
					if (n.Length <= numberPrefix.Length + numberSuffix.Length || !Matches(n.Substring(0, numberPrefix.Length), numberPrefix) ||
						!Matches(n.Substring(n.Length - numberSuffix.Length), numberSuffix))
						continue;
					var mid = n.Substring(numberPrefix.Length, n.Length - numberPrefix.Length - numberSuffix.Length);
					if (mid.All(char.IsDigit) && int.TryParse(mid, out var value))
						highest = Math.Max(highest, value);
				}
				return Task.FromResult(highest);
			}

			/// <summary>Ordinal, with '?' matching any one character, as the repository's LIKE does.</summary>
			private static bool Matches(string text, string pattern) =>
				text.Length == pattern.Length && !text.Where((c, i) => pattern[i] != '?' && pattern[i] != c).Any();
		}
	}
}
