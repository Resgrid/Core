using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Per-department caps on actions that make Resgrid mail addresses a department controls (December 2026: a one-hour-old
	/// department rotated member emails and messaged each one, about 41,000 phishing emails in a day).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class DepartmentAbuseLimiterTests
	{
		private int _ageDays, _newPerHour, _newPerDay, _perDay, _emailChangesPerDay;
		private Mock<ICacheProvider> _cache;
		private Dictionary<string, long> _counts;
		private DepartmentAbuseLimiter _limiter;

		[SetUp]
		public void SetUp()
		{
			_ageDays = AbuseProtectionConfig.NewDepartmentAgeDays;
			_newPerHour = AbuseProtectionConfig.NewDepartmentMessagesPerHour;
			_newPerDay = AbuseProtectionConfig.NewDepartmentMessagesPerDay;
			_perDay = AbuseProtectionConfig.DepartmentMessagesPerDay;
			_emailChangesPerDay = AbuseProtectionConfig.DepartmentEmailChangesPerDay;

			AbuseProtectionConfig.NewDepartmentAgeDays = 30;
			AbuseProtectionConfig.NewDepartmentMessagesPerHour = 3;
			AbuseProtectionConfig.NewDepartmentMessagesPerDay = 5;
			AbuseProtectionConfig.DepartmentMessagesPerDay = 0;
			AbuseProtectionConfig.DepartmentEmailChangesPerDay = 2;

			_counts = new Dictionary<string, long>();
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, TimeSpan _) => _counts[key] = _counts.GetValueOrDefault(key) + 1);
			_limiter = new DepartmentAbuseLimiter(_cache.Object);
		}

		[TearDown]
		public void TearDown()
		{
			AbuseProtectionConfig.NewDepartmentAgeDays = _ageDays;
			AbuseProtectionConfig.NewDepartmentMessagesPerHour = _newPerHour;
			AbuseProtectionConfig.NewDepartmentMessagesPerDay = _newPerDay;
			AbuseProtectionConfig.DepartmentMessagesPerDay = _perDay;
			AbuseProtectionConfig.DepartmentEmailChangesPerDay = _emailChangesPerDay;
		}

		private static Department CreatedDaysAgo(double days) => new Department { DepartmentId = 15065, CreatedOn = DateTime.UtcNow.AddDays(-days) };

		private async Task<List<bool>> SendAsync(Department department, int times)
		{
			var results = new List<bool>();
			for (var i = 0; i < times; i++)
				results.Add(await _limiter.TryAcquireMessageSendAsync(department));
			return results;
		}

		[Test]
		public async Task A_new_department_is_refused_past_its_hourly_cap()
		{
			(await SendAsync(CreatedDaysAgo(0.05), 5)).Should().Equal(true, true, true, false, false);
		}

		[Test]
		public async Task A_new_department_is_refused_past_its_daily_cap_even_under_the_hourly_one()
		{
			AbuseProtectionConfig.NewDepartmentMessagesPerHour = 100;

			(await SendAsync(CreatedDaysAgo(2), 7)).Should().Equal(true, true, true, true, true, false, false);
		}

		[Test]
		public async Task Every_window_is_counted_even_when_an_earlier_one_refuses()
		{
			await SendAsync(CreatedDaysAgo(1), 4);

			_counts["security:dept-abuse:msg-new-hour:15065"].Should().Be(4);
			_counts["security:dept-abuse:msg-new-day:15065"].Should().Be(4);
		}

		[Test]
		public async Task Emergency_recalls_lookups_and_static_maps_each_have_their_own_daily_cap()
		{
			var saved = (AbuseProtectionConfig.DepartmentEmergencyRecallsPerDay, AbuseProtectionConfig.DepartmentInteractiveLookupsPerDay,
				AbuseProtectionConfig.FreePlanInteractiveLookupsPerDay, AbuseProtectionConfig.DepartmentStaticMapsPerDay);
			try
			{
				(AbuseProtectionConfig.DepartmentEmergencyRecallsPerDay, AbuseProtectionConfig.DepartmentInteractiveLookupsPerDay,
					AbuseProtectionConfig.FreePlanInteractiveLookupsPerDay, AbuseProtectionConfig.DepartmentStaticMapsPerDay) = (1, 3, 1, 1);

				(await _limiter.TryAcquireEmergencyRecallAsync(7)).Should().BeTrue();
				(await _limiter.TryAcquireEmergencyRecallAsync(7)).Should().BeFalse();
				(await _limiter.TryAcquireStaticMapAsync(7)).Should().BeTrue("another use's count does not touch this one");
				(await _limiter.TryAcquireStaticMapAsync(7)).Should().BeFalse();
				(await _limiter.TryAcquireInteractiveLookupAsync(7, isFreePlan: true)).Should().BeTrue();
				(await _limiter.TryAcquireInteractiveLookupAsync(7, isFreePlan: true)).Should().BeFalse();
				(await _limiter.TryAcquireInteractiveLookupAsync(8, isFreePlan: false)).Should().BeTrue();
				(await _limiter.TryAcquireInteractiveLookupAsync(8, isFreePlan: false)).Should().BeTrue();
			}
			finally
			{
				(AbuseProtectionConfig.DepartmentEmergencyRecallsPerDay, AbuseProtectionConfig.DepartmentInteractiveLookupsPerDay,
					AbuseProtectionConfig.FreePlanInteractiveLookupsPerDay, AbuseProtectionConfig.DepartmentStaticMapsPerDay) = saved;
			}
		}

		[Test]
		public async Task An_established_department_is_not_capped_by_default()
		{
			(await SendAsync(CreatedDaysAgo(400), 50)).Should().OnlyContain(allowed => allowed);
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task A_department_with_no_creation_date_is_treated_as_established()
		{
			(await SendAsync(new Department { DepartmentId = 9, CreatedOn = null }, 10)).Should().OnlyContain(allowed => allowed);
		}

		[Test]
		public async Task The_all_department_cap_applies_to_established_departments_when_set()
		{
			AbuseProtectionConfig.DepartmentMessagesPerDay = 2;

			(await SendAsync(CreatedDaysAgo(400), 3)).Should().Equal(true, true, false);
		}

		[Test]
		public async Task An_age_of_zero_turns_the_new_department_caps_off()
		{
			AbuseProtectionConfig.NewDepartmentAgeDays = 0;

			(await SendAsync(CreatedDaysAgo(0.01), 10)).Should().OnlyContain(allowed => allowed);
		}

		[Test]
		public async Task A_cache_outage_lets_the_message_through()
		{
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(0L);
			(await SendAsync(CreatedDaysAgo(0.01), 10)).Should().OnlyContain(allowed => allowed);

			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ThrowsAsync(new InvalidOperationException("redis down"));
			(await SendAsync(CreatedDaysAgo(0.01), 3)).Should().OnlyContain(allowed => allowed);
		}

		[Test]
		public async Task Email_changes_are_refused_past_the_daily_cap_per_department()
		{
			(await _limiter.TryAcquireEmailChangeAsync(15065)).Should().BeTrue();
			(await _limiter.TryAcquireEmailChangeAsync(15065)).Should().BeTrue();
			(await _limiter.TryAcquireEmailChangeAsync(15065)).Should().BeFalse();
			(await _limiter.TryAcquireEmailChangeAsync(1)).Should().BeTrue("each department has its own count");
		}

		[Test]
		public async Task A_cap_of_zero_turns_the_email_change_cap_off()
		{
			AbuseProtectionConfig.DepartmentEmailChangesPerDay = 0;

			for (var i = 0; i < 5; i++)
				(await _limiter.TryAcquireEmailChangeAsync(15065)).Should().BeTrue();
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}
	}

	/// <summary>
	/// The caps beyond composed messages: email arriving at a department's public addresses, typed-in outside recipients, the
	/// one-time codes that verification sends to any address, and the intake receipt that goes to a forgeable From address.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class DepartmentAbuseLimiterInboundAndExternalTests
	{
		private readonly Dictionary<string, int> _saved = new Dictionary<string, int>();
		private Mock<ICacheProvider> _cache;
		private Dictionary<string, long> _counts;
		private DepartmentAbuseLimiter _limiter;

		private static readonly string[] Fields =
		{
			nameof(AbuseProtectionConfig.NewDepartmentAgeDays), nameof(AbuseProtectionConfig.NewDepartmentMessagesPerHour),
			nameof(AbuseProtectionConfig.NewDepartmentMessagesPerDay), nameof(AbuseProtectionConfig.DepartmentInboundMessagesPerDay),
			nameof(AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay), nameof(AbuseProtectionConfig.DepartmentExternalEmailsPerDay),
			nameof(AbuseProtectionConfig.NewDepartmentExternalTextsPerDay), nameof(AbuseProtectionConfig.DepartmentExternalTextsPerDay),
			nameof(AbuseProtectionConfig.NewDepartmentVerificationSendsPerDay), nameof(AbuseProtectionConfig.DepartmentVerificationSendsPerDay),
			nameof(AbuseProtectionConfig.VerificationSendsPerDestinationPerDay), nameof(AbuseProtectionConfig.DepartmentIntakeAcknowledgementsPerDay)
		};

		private static void Set(string field, int value) => typeof(AbuseProtectionConfig).GetField(field).SetValue(null, value);
		private static int Get(string field) => (int)typeof(AbuseProtectionConfig).GetField(field).GetValue(null);

		[SetUp]
		public void SetUp()
		{
			foreach (var field in Fields)
				_saved[field] = Get(field);

			AbuseProtectionConfig.NewDepartmentAgeDays = 30;
			AbuseProtectionConfig.NewDepartmentMessagesPerHour = 100;
			AbuseProtectionConfig.NewDepartmentMessagesPerDay = 100;
			AbuseProtectionConfig.DepartmentInboundMessagesPerDay = 3;
			AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay = 5;
			AbuseProtectionConfig.DepartmentExternalEmailsPerDay = 10;
			AbuseProtectionConfig.NewDepartmentExternalTextsPerDay = 2;
			AbuseProtectionConfig.DepartmentExternalTextsPerDay = 10;
			AbuseProtectionConfig.NewDepartmentVerificationSendsPerDay = 4;
			AbuseProtectionConfig.DepartmentVerificationSendsPerDay = 100;
			AbuseProtectionConfig.VerificationSendsPerDestinationPerDay = 2;
			AbuseProtectionConfig.DepartmentIntakeAcknowledgementsPerDay = 2;

			_counts = new Dictionary<string, long>();
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, TimeSpan _) => _counts[key] = _counts.GetValueOrDefault(key) + 1);
			_cache.Setup(c => c.IncrementByAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, long amount, TimeSpan _) => _counts[key] = _counts.GetValueOrDefault(key) + amount);
			_limiter = new DepartmentAbuseLimiter(_cache.Object);
		}

		[TearDown]
		public void TearDown()
		{
			foreach (var pair in _saved)
				Set(pair.Key, pair.Value);
		}

		private static Department CreatedDaysAgo(double days, int id = 15065) => new Department { DepartmentId = id, CreatedOn = DateTime.UtcNow.AddDays(-days) };

		[Test]
		public async Task Inbound_email_is_refused_past_the_daily_cap_for_any_department()
		{
			var established = CreatedDaysAgo(400);
			var results = new List<bool>();
			for (var i = 0; i < 4; i++)
				results.Add(await _limiter.TryAcquireInboundMessageAsync(established));

			results.Should().Equal(true, true, true, false);
		}

		[Test]
		public async Task Inbound_email_shares_a_new_departments_message_caps()
		{
			AbuseProtectionConfig.NewDepartmentMessagesPerDay = 2;
			AbuseProtectionConfig.DepartmentInboundMessagesPerDay = 0;
			var young = CreatedDaysAgo(1);

			(await _limiter.TryAcquireMessageSendAsync(young)).Should().BeTrue();
			(await _limiter.TryAcquireInboundMessageAsync(young)).Should().BeTrue();
			(await _limiter.TryAcquireInboundMessageAsync(young)).Should().BeFalse("composed and inbound messages draw on the same new-department budget");
		}

		[Test]
		public async Task A_batch_larger_than_what_is_left_is_refused_and_taken_back_out()
		{
			var young = CreatedDaysAgo(1);

			(await _limiter.TryAcquireExternalEmailAsync(young, 4)).Should().BeTrue();
			(await _limiter.TryAcquireExternalEmailAsync(young, 3)).Should().BeFalse("4 + 3 passes the new-department cap of 5");

			_counts["security:dept-abuse:ext-email-new-day:15065"].Should().Be(4, "the refused batch is taken back out");
			_counts["security:dept-abuse:ext-email-day:15065"].Should().Be(4);
			(await _limiter.TryAcquireExternalEmailAsync(young, 1)).Should().BeTrue("a smaller batch still fits");
		}

		[Test]
		public async Task An_established_department_has_only_the_all_department_external_cap()
		{
			var established = CreatedDaysAgo(400);

			(await _limiter.TryAcquireExternalEmailAsync(established, 10)).Should().BeTrue();
			(await _limiter.TryAcquireExternalEmailAsync(established)).Should().BeFalse();
			_counts.Should().NotContainKey("security:dept-abuse:ext-email-new-day:15065");
		}

		[Test]
		public async Task External_texts_have_their_own_cap()
		{
			var young = CreatedDaysAgo(1);

			(await _limiter.TryAcquireExternalTextAsync(young)).Should().BeTrue();
			(await _limiter.TryAcquireExternalTextAsync(young)).Should().BeTrue();
			(await _limiter.TryAcquireExternalTextAsync(young)).Should().BeFalse();
			(await _limiter.TryAcquireExternalEmailAsync(young)).Should().BeTrue("texts and emails are counted apart");
		}

		[Test]
		public async Task Verification_codes_are_capped_per_destination_across_departments()
		{
			(await _limiter.TryAcquireVerificationSendAsync(CreatedDaysAgo(400, 1), "+1 (555) 010-0000")).Should().BeTrue();
			(await _limiter.TryAcquireVerificationSendAsync(CreatedDaysAgo(400, 2), "15550100000")).Should().BeTrue();
			(await _limiter.TryAcquireVerificationSendAsync(CreatedDaysAgo(400, 3), "+15550100000")).Should().BeFalse(
				"the same number is counted however it is written and whichever department asks");
			(await _limiter.TryAcquireVerificationSendAsync(CreatedDaysAgo(400, 3), "victim@example.com")).Should().BeTrue();
		}

		[Test]
		public async Task A_new_department_is_capped_on_verification_codes_across_destinations()
		{
			var young = CreatedDaysAgo(1);
			var results = new List<bool>();
			for (var i = 0; i < 5; i++)
				results.Add(await _limiter.TryAcquireVerificationSendAsync(young, $"person{i}@example.com"));

			results.Should().Equal(true, true, true, true, false);
		}

		[Test]
		public void Destination_keys_never_hold_the_address_and_normalize_case_and_punctuation()
		{
			var key = DepartmentAbuseLimiter.DestinationKey("Victim@Example.com");

			key.Should().NotContain("victim").And.HaveLength(64);
			DepartmentAbuseLimiter.DestinationKey(" victim@example.com ").Should().Be(key);
			DepartmentAbuseLimiter.DestinationKey("+44 20 7946 0000").Should().Be(DepartmentAbuseLimiter.DestinationKey("442079460000"));
			DepartmentAbuseLimiter.DestinationKey("  ").Should().BeNull();
			DepartmentAbuseLimiter.DestinationKey("()-").Should().BeNull();
		}

		[Test]
		public async Task Intake_acknowledgements_are_refused_past_the_daily_cap()
		{
			(await _limiter.TryAcquireIntakeAcknowledgementAsync(15065)).Should().BeTrue();
			(await _limiter.TryAcquireIntakeAcknowledgementAsync(15065)).Should().BeTrue();
			(await _limiter.TryAcquireIntakeAcknowledgementAsync(15065)).Should().BeFalse();
			(await _limiter.TryAcquireIntakeAcknowledgementAsync(0)).Should().BeTrue("no department, nothing to count against");
		}

		[Test]
		public async Task Free_plan_workflow_runs_are_capped_per_day_across_processes_and_a_refused_event_gives_its_runs_back()
		{
			var perMinute = WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute;
			var perDay = WorkflowConfig.FreePlanDailyRunLimit;
			WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = 100;
			WorkflowConfig.FreePlanDailyRunLimit = 5;
			try
			{
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 3)).Should().Be(FreePlanWorkflowCapResult.Allowed);
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 3)).Should().Be(FreePlanWorkflowCapResult.DailyCap, "3 + 3 runs is past the daily 5");
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 2)).Should().Be(FreePlanWorkflowCapResult.Allowed, "the refused event's 3 runs were given back, so 2 are left");
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.DailyCap);
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15066, 1)).Should().Be(FreePlanWorkflowCapResult.Allowed, "each department has its own count");
			}
			finally
			{
				WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = perMinute;
				WorkflowConfig.FreePlanDailyRunLimit = perDay;
			}
		}

		[Test]
		public async Task Free_plan_workflow_events_are_capped_per_minute_across_processes()
		{
			var perMinute = WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute;
			var perDay = WorkflowConfig.FreePlanDailyRunLimit;
			WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = 2;
			WorkflowConfig.FreePlanDailyRunLimit = 100;
			try
			{
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.Allowed);
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.Allowed);
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.PerMinuteCap,
					"the third event in a minute is past the per-minute 2, though the day has room");
			}
			finally
			{
				WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = perMinute;
				WorkflowConfig.FreePlanDailyRunLimit = perDay;
			}
		}

		[Test]
		public async Task A_free_plan_event_past_both_caps_names_the_per_minute_cap_and_gives_its_runs_back()
		{
			var perMinute = WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute;
			var perDay = WorkflowConfig.FreePlanDailyRunLimit;
			WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = 1;
			WorkflowConfig.FreePlanDailyRunLimit = 2;
			try
			{
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 2)).Should().Be(FreePlanWorkflowCapResult.Allowed);
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.PerMinuteCap,
					"both caps refuse; the per-minute one is named, as WorkflowEventProvider's own counters are checked in that order");

				WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = 100;
				(await _limiter.AcquireFreePlanWorkflowRunsAsync(15065, 1)).Should().Be(FreePlanWorkflowCapResult.DailyCap,
					"the refused event's run was given back, so the day still holds exactly the first event's 2");
			}
			finally
			{
				WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute = perMinute;
				WorkflowConfig.FreePlanDailyRunLimit = perDay;
			}
		}

		[Test]
		public void The_cap_log_names_a_window_under_an_hour_in_minutes()
		{
			DepartmentAbuseLimiter.WindowLabel(TimeSpan.FromMinutes(1)).Should().Be("1 min", "the free plan's per-minute workflow cap read \"0 h\"");
			DepartmentAbuseLimiter.WindowLabel(TimeSpan.FromHours(1)).Should().Be("1 h");
			DepartmentAbuseLimiter.WindowLabel(TimeSpan.FromDays(1)).Should().Be("24 h");
		}
	}
}
