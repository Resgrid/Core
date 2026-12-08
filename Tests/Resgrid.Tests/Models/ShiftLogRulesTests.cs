using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;

namespace Resgrid.Tests.Models
{
	/// <summary>Workforce Pro SM12 pure rules: anchor windows across DST (America/New_York 2026), the sweep's open test, ids, digests, the F14 payload.</summary>
	[TestFixture]
	public class ShiftLogRulesTests
	{
		private static readonly NodaTime.DateTimeZone NewYork = ShiftLogRules.Zone("America/New_York");

		private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);

		[Test]
		public void Windows_and_Windows_zone_ids_resolve_to_the_same_zone()
		{
			ShiftLogRules.Zone("Eastern Standard Time").Id.Should().Be(NewYork.Id);
			ShiftLogRules.Zone(null).Id.Should().Be("America/Los_Angeles", "Pacific when unknown, like TimeConverterHelper");
			ShiftLogRules.Zone("Not/AZone").Id.Should().Be("America/Los_Angeles");
		}

		[Test]
		public void A_daily_window_on_spring_forward_day_is_23_elapsed_hours()
		{
			// 2026-03-08: 02:00 EST jumps to 03:00 EDT.
			var window = ShiftLogRules.DailyWindow(new DateTime(2026, 3, 8), 60, NewYork);
			window.StartUtc.Should().Be(Utc(2026, 3, 8, 6));
			window.EndUtc.Should().Be(Utc(2026, 3, 9, 5));
			(window.EndUtc - window.StartUtc).Should().Be(TimeSpan.FromHours(23));
		}

		[Test]
		public void A_daily_window_on_fall_back_day_is_25_elapsed_hours_and_the_ambiguous_start_takes_the_earlier_instant()
		{
			// 2026-11-01: 02:00 EDT falls back to 01:00 EST; 01:00 happens twice.
			var window = ShiftLogRules.DailyWindow(new DateTime(2026, 11, 1), 60, NewYork);
			window.StartUtc.Should().Be(Utc(2026, 11, 1, 5), "01:00 EDT, the first of the two");
			window.EndUtc.Should().Be(Utc(2026, 11, 2, 6));
			(window.EndUtc - window.StartUtc).Should().Be(TimeSpan.FromHours(25));
		}

		[Test]
		public void A_daily_start_in_the_spring_gap_moves_forward_and_windows_stay_contiguous()
		{
			var gap = ShiftLogRules.DailyWindow(new DateTime(2026, 3, 8), 150, NewYork); // 02:30 does not exist that day
			gap.StartUtc.Should().Be(Utc(2026, 3, 8, 7, 30), "lenient: 03:30 EDT");
			var before = ShiftLogRules.DailyWindow(new DateTime(2026, 3, 7), 150, NewYork);
			before.EndUtc.Should().Be(gap.StartUtc);
			gap.EndUtc.Should().Be(ShiftLogRules.DailyWindow(new DateTime(2026, 3, 9), 150, NewYork).StartUtc);
		}

		[Test]
		public void The_daily_window_at_an_instant_is_the_one_containing_it()
		{
			var start = 7 * 60;
			var inside = ShiftLogRules.DailyWindowAt(Utc(2026, 11, 28, 15), start, NewYork); // 10:00 EST
			inside.StartUtc.Should().Be(Utc(2026, 11, 28, 12));
			var early = ShiftLogRules.DailyWindowAt(Utc(2026, 11, 28, 11), start, NewYork); // 06:00 EST, before today's start
			early.StartUtc.Should().Be(Utc(2026, 11, 27, 12));
			early.Contains(Utc(2026, 11, 28, 11)).Should().BeTrue();
		}

		[Test]
		public void A_night_shift_across_fall_back_runs_13_hours_and_across_spring_forward_11()
		{
			var fall = ShiftLogRules.ShiftDayWindow(new DateTime(2026, 10, 31), "19:00", "07:00", null, NewYork, 41);
			fall.StartUtc.Should().Be(Utc(2026, 10, 31, 23));
			fall.EndUtc.Should().Be(Utc(2026, 11, 1, 12));
			(fall.EndUtc - fall.StartUtc).Should().Be(TimeSpan.FromHours(13));
			fall.ShiftDayId.Should().Be(41);

			var spring = ShiftLogRules.ShiftDayWindow(new DateTime(2026, 3, 7), "7:00 PM", "7:00 AM", null, NewYork);
			spring.StartUtc.Should().Be(Utc(2026, 3, 8, 0));
			spring.EndUtc.Should().Be(Utc(2026, 3, 8, 11));
			(spring.EndUtc - spring.StartUtc).Should().Be(TimeSpan.FromHours(11));
		}

		[Test]
		public void An_SM1_shift_day_window_uses_stored_instants_then_the_time_model_and_keeps_the_text_fallback()
		{
			// No SM1 columns, no stored instants: the text times as before (a night shift across fall back runs 13 hours).
			var legacy = new Shift { StartTime = "19:00", EndTime = "07:00" };
			var fall = ShiftLogRules.ShiftDayWindow(new ShiftDay { ShiftDayId = 41, Day = new DateTime(2026, 10, 31) }, legacy, NewYork);
			fall.StartUtc.Should().Be(Utc(2026, 10, 31, 23));
			fall.EndUtc.Should().Be(Utc(2026, 11, 1, 12));
			fall.ShiftDayId.Should().Be(41);
			fall.LocalDay.Should().Be(new DateTime(2026, 10, 31));

			// The start minute and duration win over the text: a 48-hour tour keeps its length (the text cannot say "two days later").
			var tour = new Shift { StartTime = "07:00", EndTime = "07:00", StartMinuteOfDay = 7 * 60, DurationMinutes = 48 * 60 };
			var long48 = ShiftLogRules.ShiftDayWindow(new ShiftDay { ShiftDayId = 42, Day = new DateTime(2026, 11, 20) }, tour, NewYork);
			long48.StartUtc.Should().Be(Utc(2026, 11, 20, 12));
			long48.EndUtc.Should().Be(Utc(2026, 11, 22, 12));

			// A day that started before a time edit keeps the instants it was stamped with.
			var frozen = new ShiftDay { ShiftDayId = 43, Day = new DateTime(2026, 11, 20), StartsOnUtc = Utc(2026, 11, 20, 11), EndsOnUtc = Utc(2026, 11, 21, 11) };
			var kept = ShiftLogRules.ShiftDayWindow(frozen, tour, NewYork);
			kept.StartUtc.Should().Be(Utc(2026, 11, 20, 11));
			kept.EndUtc.Should().Be(Utc(2026, 11, 21, 11));
			kept.StartUtc.Kind.Should().Be(DateTimeKind.Utc);
		}

		[Test]
		public void The_sweep_opens_only_a_running_window_that_started_after_the_anchor_and_within_the_grace()
		{
			var window = new ShiftLogWindow { StartUtc = Utc(2026, 11, 28, 12), EndUtc = Utc(2026, 11, 29, 12) };
			ShiftLogRules.SweepMayOpen(window, Utc(2026, 11, 28, 12, 5), Utc(2026, 11, 1, 0)).Should().BeTrue();
			ShiftLogRules.SweepMayOpen(window, Utc(2026, 11, 28, 11, 55), Utc(2026, 11, 1, 0)).Should().BeFalse("not started");
			ShiftLogRules.SweepMayOpen(window, Utc(2026, 11, 28, 12, 5), Utc(2026, 11, 28, 12, 1)).Should().BeFalse("started before the anchor existed: no backfill");
			ShiftLogRules.SweepMayOpen(window, Utc(2026, 11, 28, 15), Utc(2026, 11, 1, 0)).Should().BeFalse("long passed (an outage or an unlicensed stretch): never opened late");
			ShiftLogRules.SweepMayOpen(window, Utc(2026, 11, 29, 12), Utc(2026, 11, 1, 0)).Should().BeFalse("ended");
		}

		[Test]
		public void A_window_has_one_record_id_whoever_opens_it()
		{
			var a = ShiftLogRules.RecordIdFor(7, "ANCHOR-1", Utc(2026, 11, 28, 12));
			a.Should().Be(ShiftLogRules.RecordIdFor(7, "anchor-1", Utc(2026, 11, 28, 12)));
			Guid.TryParse(a, out _).Should().BeTrue();
			a.Should().NotBe(ShiftLogRules.RecordIdFor(7, "anchor-1", Utc(2026, 11, 29, 12)));
			a.Should().NotBe(ShiftLogRules.RecordIdFor(8, "anchor-1", Utc(2026, 11, 28, 12)));
		}

		[Test]
		public void A_digest_round_trips_its_canonical_form_and_displays_counts_with_the_fingerprint_never_references()
		{
			var digest = new ShiftLogDigest
			{
				Kind = ShiftLogDigestKinds.Activity, WindowStartUtc = Utc(2026, 11, 28, 12), WindowEndUtc = Utc(2026, 11, 29, 12), ComputedOn = Utc(2026, 11, 28, 18),
				Sources = new List<ShiftLogDigestSource>
				{
					new ShiftLogDigestSource { Key = ShiftLogDigestSources.Calls, Count = 2, References = { new ShiftLogDigestReference { Id = "101", At = Utc(2026, 11, 28, 13) }, new ShiftLogDigestReference { Id = "102" } } },
					new ShiftLogDigestSource { Key = ShiftLogDigestSources.InventoryUsage, Unavailable = true }
				}
			};
			var json = ShiftLogDigest.Serialize(digest);
			ShiftLogDigest.Serialize(ShiftLogDigest.Parse(json)).Should().Be(json, "the stored form is canonical");
			var fingerprint = ShiftLogDigest.Fingerprint(json);
			fingerprint.Should().HaveLength(64);
			var display = ShiftLogDigest.Display(digest, fingerprint);
			display.Should().Contain("Calls: 2").And.Contain("Inventory used: unavailable").And.Contain(fingerprint.Substring(0, 16));
			display.Should().NotContain("101", "references are ids for the live items, not display text");
		}

		[Test]
		public void The_F14_payload_maps_its_changes_to_triggers_321_to_323_and_carries_no_text()
		{
			new ShiftLogWorkflowEvent { Change = ShiftLogWorkflowChanges.Opened }.Trigger.Should().Be((WorkflowTriggerEventType)321);
			new ShiftLogWorkflowEvent { Change = ShiftLogWorkflowChanges.HandoverSigned }.Trigger.Should().Be((WorkflowTriggerEventType)322);
			new ShiftLogWorkflowEvent { Change = ShiftLogWorkflowChanges.HandoverAcknowledged }.Trigger.Should().Be((WorkflowTriggerEventType)323);
			var banned = new[] { "Content", "Note", "Comment", "Location", "Json", "Name", "Title", "Number", "Reason", "Description", "Text", "Summary" };
			typeof(ShiftLogWorkflowEvent).GetProperties().Select(p => p.Name).Should().NotContain(name => banned.Any(b => name.Contains(b)));
		}

		[Test]
		public void The_handover_artifact_binds_ids_window_counts_and_the_digest_never_text()
		{
			var link = new ShiftLogLink { Id = "log-1", DepartmentId = 7, RecordId = "rec-1", AnchorId = "a-1", WindowStartUtc = Utc(2026, 11, 28, 12), WindowEndUtc = Utc(2026, 11, 29, 12) };
			var artifact = JObject.Parse(ShiftLogRules.HandoverArtifact(link, 4, "abc", "USER-1"));
			artifact["kind"].ToString().Should().Be("shift-log-handover/1");
			((int)artifact["entries"]).Should().Be(4);
			artifact["signer"].ToString().Should().Be("user-1");
			artifact.Properties().Select(p => p.Name).Should().BeEquivalentTo("kind", "department", "log", "record", "anchor", "start", "end", "entries", "activity", "signer");
			SignatureUse.ShiftLogHandover.Floor.Should().Be(SignatureLevels.Attest);
			SignatureUse.ShiftLogHandover.SubjectKind.Should().Be(SignatureSubjectKinds.ShiftLogHandover);
			((int)SignatureSubjectKinds.ShiftLogHandover).Should().Be(29);
			((int)RmsFieldType.ActivityDigest).Should().Be(26);
		}

		[Test]
		public void The_state_follows_the_link_and_the_record()
		{
			var link = new ShiftLogLink();
			ShiftLogRules.StateOf(link, false).Should().Be(ShiftLogStates.Open);
			link.HandoverSignedOn = Utc(2026, 11, 29, 11);
			ShiftLogRules.StateOf(link, false).Should().Be(ShiftLogStates.HandoverSigned);
			link.AcknowledgedOn = Utc(2026, 11, 29, 12);
			ShiftLogRules.StateOf(link, false).Should().Be(ShiftLogStates.HandoverAcknowledged);
			ShiftLogRules.StateOf(link, true).Should().Be(ShiftLogStates.Finalized);
			ShiftLogRules.ReadIds(ShiftLogRules.WriteIds(new[] { "b", "A", "a", null })).Should().Equal("A", "b");
		}
	}
}
