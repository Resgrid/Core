using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Services
{
	/// <summary>PR #595 round 3: counts and impairment detail read complete history; the web form helpers for rounds, dates and checkpoints.</summary>
	public partial class FireProtectionServiceTests
	{
		private DateTime UtcNow => _clock.Now.UtcDateTime;

		private FireWatch SeedWatch(FireWatchState state, DateTime started, DateTime? closed = null, DateTime? nextDue = null, DateTime? missedSince = null)
		{
			var watch = new FireWatch
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started, CreatedBy = Admin, State = (int)state, StartedOn = started,
				ClosedOn = closed, NextRoundDueOn = nextDue, MissedSince = missedSince, RoundIntervalMinutes = 15, UpdatedOn = started
			};
			_rows.Rows.Add(watch);
			return watch;
		}

		private FireImpairment SeedActiveImpairment(int intervals)
		{
			var started = UtcNow.AddDays(-30);
			var impairment = new FireImpairment
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started, CreatedBy = Admin, Title = "Riser 2", Kind = (int)FireImpairmentKind.Emergency,
				State = (int)FireImpairmentState.Active, StartedOn = started, ThresholdMinutes = 600, UpdatedOn = started
			};
			_rows.Rows.Add(impairment);
			// Closed one-minute intervals, oldest first, so a 500-row read would miss the newest ones.
			for (var i = 0; i < intervals; i++)
			{
				var from = started.AddMinutes(i * 10);
				_rows.Rows.Add(new FireImpairmentInterval
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = from, CreatedBy = Admin, FireImpairmentId = impairment.Id, StartedOn = from, EndedOn = from.AddMinutes(1)
				});
			}
			return impairment;
		}

		[Test]
		public async Task Counts_keep_a_cancelled_watch_s_rounds_and_misses_and_use_the_board_s_overdue_rule()
		{
			var from = UtcNow.AddDays(-1); var to = UtcNow.AddMinutes(1);
			var cancelled = SeedWatch(FireWatchState.Cancelled, UtcNow.AddHours(-6), closed: UtcNow.AddHours(-2));
			for (var i = 1; i <= 2; i++)
				_rows.Rows.Add(new FireWatchRound { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddHours(-5 + i), FireWatchId = cancelled.Id, Sequence = i, PerformedOn = UtcNow.AddHours(-5 + i) });
			_rows.Rows.Add(new FireWatchEvent { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddHours(-3), FireWatchId = cancelled.Id, Kind = (int)FireWatchEventKind.RoundMissed });
			// Past its round deadline but not yet swept: the board already shows it overdue.
			SeedWatch(FireWatchState.Active, UtcNow.AddHours(-1), nextDue: UtcNow.AddMinutes(-5));
			SeedWatch(FireWatchState.Active, UtcNow.AddHours(-1), nextDue: UtcNow.AddMinutes(10));

			var counts = await Service().CountsAsync(Department, from, to);

			counts.RoundsRecorded.Should().Be(2);
			counts.RoundsMissed.Should().Be(1);
			counts.WatchesClosed.Should().Be(0, "a cancelled watch is not a closed one");
			counts.ActiveWatches.Should().Be(2);
			counts.OverdueWatches.Should().Be(1);
			var board = await Service().BoardAsync(As(Admin));
			board.OverdueWatches.Should().Be(counts.OverdueWatches);
		}

		[Test]
		public async Task Restoring_an_impairment_audits_and_publishes_the_out_of_service_time_of_every_interval()
		{
			var impairment = SeedActiveImpairment(501);

			await Service().RestoreImpairmentAsync(As(Admin), impairment.Id, impairment.Revision, true);

			var restored = _audits.Last(a => a.Data != null && a.Data.Contains("\"Restored\""));
			Newtonsoft.Json.Linq.JObject.Parse(restored.Data)["OutOfServiceMinutes"].Value<int>().Should().Be(501);
			var published = _events.Last(e => e.Trigger == Resgrid.Model.WorkflowTriggerEventType.FireImpairmentRestored);
			Newtonsoft.Json.Linq.JObject.FromObject(published.Payload)["OutOfServiceMinutes"].Value<int>().Should().Be(501);
		}

		[Test]
		public async Task Impairment_detail_reads_every_interval_and_sees_a_notification_past_the_first_500()
		{
			var impairment = SeedActiveImpairment(501);
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new FireImpairmentNotification
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddDays(-20).AddMinutes(i), CreatedBy = Admin, FireImpairmentId = impairment.Id,
					Party = (int)FireNotificationParty.Internal, Phase = (int)FireNotificationPhase.ShutOff, Method = (int)FireNotificationMethod.Phone, NotifiedOn = UtcNow.AddDays(-20).AddMinutes(i)
				});
			_rows.Rows.Add(new FireImpairmentNotification
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddHours(-1), CreatedBy = Admin, FireImpairmentId = impairment.Id,
				Party = (int)FireNotificationParty.FireDepartment, Phase = (int)FireNotificationPhase.ShutOff, Method = (int)FireNotificationMethod.Phone, NotifiedOn = UtcNow.AddHours(-1)
			});

			var view = await Service().ImpairmentAsync(As(Admin), impairment.Id);

			view.Intervals.Should().HaveCount(501);
			view.TotalMinutes.Should().BeApproximately(501, 0.001);
			view.Notifications.Should().HaveCount(501);
			view.Requirements.Single(r => r.Party == FireNotificationParty.FireDepartment && r.Phase == FireNotificationPhase.ShutOff).Done.Should().NotBeNull();
		}

		[Test]
		public void Typed_label_codes_keep_a_code_typed_in_groups_together_and_still_split_separate_codes()
		{
			FireProtectionController.SplitLabelCodes("ABCDE 12345").Should().Equal("ABCDE 12345");
			ReadinessLabelService.NormalizeCode(FireProtectionController.SplitLabelCodes("ABCDE 12345").Single()).Should().Be("ABCDE12345");
			FireProtectionController.SplitLabelCodes("A B C D E 1 2 3 4 5").Should().HaveCount(1);
			FireProtectionController.SplitLabelCodes("ABCDE12345 FGHJK67890").Should().Equal("ABCDE12345", "FGHJK67890");
			FireProtectionController.SplitLabelCodes("ABCDE12345,FGHJK67890\nMNPQR11111").Should().Equal("ABCDE12345", "FGHJK67890", "MNPQR11111");
			FireProtectionController.SplitLabelCodes("ABCDE-12345 FGHJK 67890").Should().Equal("ABCDE-12345", "FGHJK 67890");
			FireProtectionController.SplitLabelCodes("https://resgrid.example/r/ABCDE12345 FGHJK67890").Should().Equal("https://resgrid.example/r/ABCDE12345", "FGHJK67890");
			// A short (mistyped) code does not swallow the next one: it is sent as typed and fails as an unknown code.
			FireProtectionController.SplitLabelCodes("ABCDE1234 FGHJK67890").Should().Equal("ABCDE1234", "FGHJK67890");
			FireProtectionController.SplitLabelCodes(null).Should().BeEmpty();
			FireProtectionController.SplitLabelCodes("  \n , ").Should().BeEmpty();
		}

		[Test]
		public void A_date_or_number_that_failed_binding_is_refused_but_blank_system_rows_are_not()
		{
			var state = new ModelStateDictionary();
			state.AddModelError("Input.Systems[2].SystemType", "The value '0' is invalid.");
			FireProtectionController.HasUnboundField(state, "PlannedStartOn", "ExpectedRestoreOn", "ThresholdHours").Should().BeFalse();
			state.AddModelError("Input.ExpectedRestoreOn", "The value 'tomorrow' is not valid.");
			FireProtectionController.HasUnboundField(state, "PlannedStartOn", "ExpectedRestoreOn", "ThresholdHours").Should().BeTrue();

			var notify = new ModelStateDictionary();
			notify.SetModelValue("NotifiedOn", "", "");
			FireProtectionController.HasUnboundField(notify, "NotifiedOn").Should().BeFalse("a blank time is valid and means now");
			notify.AddModelError("NotifiedOn", "The value '2026-13-45' is not valid.");
			FireProtectionController.HasUnboundField(notify, "NotifiedOn").Should().BeTrue();
		}

		[Test]
		public void The_checkpoint_page_lists_every_active_label_before_retired_history()
		{
			ReadinessLabel Label(string code, bool retired) => new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), Code = code, RetiredOn = retired ? UtcNow : null };
			var activeOld = Label("AAAAA00001", false); var activeNew = Label("AAAAA00002", false);
			var retired = Enumerable.Range(0, 3).Select(i => Label("RRRRR0000" + i, true)).ToList();
			// The capped read with retired rows: oldest first, so the newest active label is not in it.
			var capped = retired.Concat(new[] { activeOld }).ToList();

			var list = FireProtectionController.CheckpointList(new[] { activeOld, activeNew }, capped);

			list.Select(l => l.Code).Should().Equal("AAAAA00001", "AAAAA00002", "RRRRR00000", "RRRRR00001", "RRRRR00002");
		}
	}
}
