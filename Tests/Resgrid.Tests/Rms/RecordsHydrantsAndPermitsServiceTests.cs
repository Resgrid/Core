using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using static Resgrid.Tests.Rms.RmsPreventionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>RMS-5 hydrants: NFPA 291 arithmetic, service state, CSV import, map layer and nearest lookup.</summary>
	[TestFixture]
	public class RecordsHydrantsServiceTests
	{
		private RmsPreventionHarness _h;

		[SetUp]
		public void SetUp() => _h = new RmsPreventionHarness();

		[TestCase(0.9, 2.5, 25, 840, RmsHydrantFlowClass.B)]
		[TestCase(0.9, 2.5, 64, 1340, RmsHydrantFlowClass.A)]
		[TestCase(0.8, 4.0, 40, 2410, RmsHydrantFlowClass.AA)]
		[TestCase(0.7, 2.5, 9, 390, RmsHydrantFlowClass.C)]
		public void Flow_follows_nfpa_291(double c, double d, int pitot, int expectedGpm, RmsHydrantFlowClass expectedClass)
		{
			var gpm = HydrantFlowCalculator.FlowGpm((decimal)c, (decimal)d, pitot);
			gpm.Should().Be(expectedGpm);
			HydrantFlowCalculator.Classify(gpm).Should().Be(expectedClass);
			HydrantFlowCalculator.Classify(null).Should().Be(RmsHydrantFlowClass.Unknown);
			HydrantFlowCalculator.FlowGpm(0, 2.5m, 25).Should().Be(0);
		}

		// Q_R = Q_F × ((S − 20) / (S − R))^0.54, rounded to 10 gpm.
		[TestCase(1000, 80, 60, 1810, RmsHydrantFlowClass.AA)] // (60/20)^0.54 = 1.8098: observed class A, rated AA
		[TestCase(800, 60, 40, 1160, RmsHydrantFlowClass.A)]   // (40/20)^0.54 = 1.4540: observed B, rated A
		[TestCase(1200, 70, 30, 1350, RmsHydrantFlowClass.A)]  // (50/40)^0.54 = 1.1281: same class either way
		[TestCase(550, 50, 10, 470, RmsHydrantFlowClass.C)]    // residual under 20 psi: (30/40)^0.54 = 0.8561 rates lower, B becomes C
		[TestCase(980, 65, 45, 1520, RmsHydrantFlowClass.AA)]  // (45/20)^0.54 = 1.5494
		public void Class_follows_the_rated_flow_at_20_psi_residual(int observed, int staticPsi, int residualPsi, int expectedRated, RmsHydrantFlowClass expectedClass)
		{
			HydrantFlowCalculator.RatedFlowGpm(observed, staticPsi, residualPsi).Should().Be(expectedRated);
			HydrantFlowCalculator.ClassificationFlowGpm(observed, staticPsi, residualPsi).Should().Be(expectedRated);
			HydrantFlowCalculator.Classify(observed, staticPsi, residualPsi).Should().Be(expectedClass);
		}

		[TestCase(1000, 20, 10, Description = "static at 20 psi cannot be rated at 20 psi")]
		[TestCase(1000, 15, 10, Description = "static below 20 psi")]
		[TestCase(1000, 60, 60, Description = "residual equal to static (no drawdown)")]
		[TestCase(1000, 60, 70, Description = "residual above static")]
		[TestCase(1000, 60, 0, Description = "no residual entered")]
		[TestCase(1000, 60, null, Description = "no residual")]
		[TestCase(1000, null, 40, Description = "no static")]
		public void Without_usable_pressures_the_observed_flow_decides_the_class(int observed, int? staticPsi, int? residualPsi)
		{
			HydrantFlowCalculator.RatedFlowGpm(observed, staticPsi, residualPsi).Should().BeNull();
			HydrantFlowCalculator.ClassificationFlowGpm(observed, staticPsi, residualPsi).Should().Be(observed);
			HydrantFlowCalculator.Classify(observed, staticPsi, residualPsi).Should().Be(RmsHydrantFlowClass.A);
		}

		[Test]
		public void No_flow_is_unknown_whatever_the_pressures()
		{
			HydrantFlowCalculator.RatedFlowGpm(null, 80, 60).Should().BeNull();
			HydrantFlowCalculator.RatedFlowGpm(0, 80, 60).Should().BeNull();
			HydrantFlowCalculator.Classify(null, 80, 60).Should().Be(RmsHydrantFlowClass.Unknown);
		}

		[Test]
		public async Task A_hand_entered_flow_is_rated_when_both_pressures_are_known_and_classed_as_given_otherwise()
		{
			var rated = await _h.HydrantsService.SaveAsync(Dept, Admin, new RmsHydrant { HydrantNumber = "H-201", Latitude = 45.5m, Longitude = -122.6m, FlowGpm = 800, StaticPressurePsi = 60, ResidualPressurePsi = 40 });
			rated.FlowGpm.Should().Be(800, "the observed flow is kept");
			rated.FlowClass.Should().Be((int)RmsHydrantFlowClass.A);

			var given = await _h.HydrantsService.SaveAsync(Dept, Admin, new RmsHydrant { HydrantNumber = "H-202", Latitude = 45.5m, Longitude = -122.6m, FlowGpm = 800 });
			given.FlowClass.Should().Be((int)RmsHydrantFlowClass.B);

			// Adding the pressures later re-classes from the stored flow.
			var pressures = new RmsHydrant { RmsHydrantId = given.RmsHydrantId, HydrantNumber = "H-202", Latitude = 45.5m, Longitude = -122.6m, StaticPressurePsi = 60, ResidualPressurePsi = 40 };
			var reclassed = await _h.HydrantsService.SaveAsync(Dept, Admin, pressures);
			reclassed.FlowGpm.Should().Be(800);
			reclassed.FlowClass.Should().Be((int)RmsHydrantFlowClass.A);
		}

		[Test]
		public async Task A_flow_test_without_pressures_keeps_the_observed_class()
		{
			var hydrant = await _h.HydrantsService.SaveAsync(Dept, Admin, new RmsHydrant { HydrantNumber = "H-301", Latitude = 45.5m, Longitude = -122.6m });
			var test = await _h.HydrantsService.RecordFlowTestAsync(Dept, Admin, new RmsHydrantFlowTest { RmsHydrantId = hydrant.RmsHydrantId, PitotPressurePsi = 64, OutletDiameterInches = 2.5m, Coefficient = 0.9m });

			test.FlowGpm.Should().Be(1340);
			test.FlowClass.Should().Be((int)RmsHydrantFlowClass.A);
			HydrantFlowCalculator.RatedFlowGpm(test.FlowGpm, test.StaticPressurePsi, test.ResidualPressurePsi).Should().BeNull();
		}

		[Test]
		public async Task A_flow_test_updates_the_hydrant_and_maintenance_can_return_it_to_service()
		{
			var hydrant = await _h.HydrantsService.SaveAsync(Dept, Admin, new RmsHydrant { HydrantNumber = "H-101", Latitude = 45.5m, Longitude = -122.6m, Type = (int)RmsHydrantType.DryBarrel, MainSizeInches = 8 });
			hydrant.InService.Should().BeTrue();
			var test = await _h.HydrantsService.RecordFlowTestAsync(Dept, Admin, new RmsHydrantFlowTest { RmsHydrantId = hydrant.RmsHydrantId, StaticPressurePsi = 70, ResidualPressurePsi = 55, PitotPressurePsi = 64, OutletDiameterInches = 2.5m, Coefficient = 0.9m });
			// Observed 1340 gpm at 55 psi residual from 70 static rates 1340 × (50/15)^0.54 = 2567 → 2570 gpm at 20 psi: class AA
			// (NFPA 291 classes by the rated flow; the observed flow alone would read A).
			test.FlowGpm.Should().Be(1340);
			test.FlowClass.Should().Be((int)RmsHydrantFlowClass.AA);
			hydrant.FlowGpm.Should().Be(1340);
			hydrant.FlowClass.Should().Be((int)RmsHydrantFlowClass.AA);
			HydrantFlowCalculator.RatedFlowGpm(hydrant.FlowGpm, hydrant.StaticPressurePsi, hydrant.ResidualPressurePsi).Should().Be(2570);
			hydrant.LastTestedOn.Should().NotBeNull();

			Func<Task> noReason = () => _h.HydrantsService.SetServiceStateAsync(Dept, Admin, hydrant.RmsHydrantId, false, "");
			await noReason.Should().ThrowAsync<ArgumentException>();
			await _h.HydrantsService.SetServiceStateAsync(Dept, Admin, hydrant.RmsHydrantId, false, "Sheared by vehicle");
			(await _h.HydrantsService.GetMapLayerAsync(Dept, Member, null, null, null, null)).Should().ContainSingle(p => p.HydrantNumber == "H-101" && !p.InService && p.FlowClass == (int)RmsHydrantFlowClass.AA && p.FlowGpm == 1340 && p.RatedFlowGpm == 2570);
			await _h.HydrantsService.RecordMaintenanceAsync(Dept, Admin, new RmsHydrantMaintenance { RmsHydrantId = hydrant.RmsHydrantId, Kind = (int)RmsHydrantMaintenanceKind.Repair, ReturnedToService = true, Notes = "Replaced barrel" });
			hydrant.InService.Should().BeTrue();
			hydrant.OutOfServiceReason.Should().BeNull();
			(await _h.HydrantsService.GetAsync(Dept, Member, hydrant.RmsHydrantId)).Maintenance.Should().HaveCount(1);
			(await _h.HydrantsService.CountTestDueAsync(Dept, DateTime.UtcNow.AddMonths(13))).Should().Be(1);
		}

		[Test]
		public async Task Csv_import_creates_updates_and_rejects_rows_and_the_nearest_lookup_orders_by_distance()
		{
			await _h.HydrantsService.SaveAsync(Dept, Admin, new RmsHydrant { HydrantNumber = "H-1", Latitude = 45.5m, Longitude = -122.6m });
			var result = await _h.HydrantsService.ImportCsvAsync(Dept, Admin,
				"number,latitude,longitude,type,address,main_size,flow_gpm,owner\nH-1,45.5001,-122.6001,wet barrel,1 River Rd,6,1100,City\nH-2,45.6,-122.7,dry,,8,,\nH-3,bad,-122.7,dry,,,,\n,45.6,-122.7,dry,,,,\nH-4,45.51,-122.61,cistern,Tank Hill,,,Private Water Co\n");
			result.RowsRead.Should().Be(5);
			result.Created.Should().Be(0);
			result.Updated.Should().Be(0);
			result.ValidationFailed.Should().BeTrue();
			result.Rejected.Should().HaveCount(2);
			_h.Hydrants.Rows.Should().ContainSingle();
			result = await _h.HydrantsService.ImportCsvAsync(Dept, Admin,
				"number,latitude,longitude,type,address,main_size,flow_gpm,owner\nH-1,45.5001,-122.6001,wet barrel,1 River Rd,6,1100,City\nH-2,45.6,-122.7,dry,,8,,\nH-4,45.51,-122.61,cistern,Tank Hill,,,Private Water Co\n");
			result.Created.Should().Be(2);
			result.Updated.Should().Be(1);
			var h1 = _h.Hydrants.Rows.Single(h => h.HydrantNumber == "H-1");
			h1.Type.Should().Be((int)RmsHydrantType.WetBarrel);
			h1.FlowGpm.Should().Be(1100);
			h1.FlowClass.Should().Be((int)RmsHydrantFlowClass.A);
			h1.Source.Should().Be("manual", "an update keeps the row's original source");
			_h.Hydrants.Rows.Single(h => h.HydrantNumber == "H-2").Source.Should().Be("csv-import");
			_h.Hydrants.Rows.Single(h => h.HydrantNumber == "H-4").Type.Should().Be((int)RmsHydrantType.Cistern);

			var nearest = await _h.HydrantsService.GetNearestAsync(Dept, 45.5m, -122.6m, 2, 5000);
			nearest.Select(h => h.HydrantNumber).Should().Equal("H-1", "H-4");
			(await _h.HydrantsService.GetMapLayerAsync(Dept, Member, 45.55m, 45.65m, -122.75m, -122.65m)).Should().ContainSingle(p => p.HydrantNumber == "H-2");
		}
	}

	/// <summary>RMS-5 permits: application, plan review cycles, issue/expiry, fee reference and the expiry sweep (trigger 163).</summary>
	[TestFixture]
	public class RecordsPermitsServiceTests
	{
		private RmsPreventionHarness _h;
		private RmsPermitType _hotWork;
		private RmsPermitType _tent;

		[SetUp]
		public async Task SetUp()
		{
			_h = new RmsPreventionHarness();
			_hotWork = await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { Name = "Hot work", Code = "HW", DefaultValidityDays = 30, RequiresPlanReview = false, FeeAmount = 75m, ConditionsTemplate = "Fire watch for 60 minutes after work ends.", IsActive = true });
			_tent = await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { Name = "Tent over 400 sq ft", Code = "TENT", DefaultValidityDays = 10, RequiresPlanReview = true, IsActive = true });
		}

		[Test]
		public async Task The_permit_list_filters_by_a_department_formatted_number()
		{
			// The department's own pattern (Records Settings, Other record numbers) writes HW26-0007; any way of typing it finds it.
			_h.NumberingConfig = new RecordsNumberingConfig();
			_h.NumberingConfig.DocumentPatterns.Add(new DocumentNumberPattern { Kind = DocumentNumberKinds.Permit, Pattern = "HW{YY}-{SEQ}", SequenceWidth = 4 });
			var yy = (DateTime.UtcNow.Year % 100).ToString("D2");
			var occupancy = _h.SeedOccupancy();
			foreach (var description in new[] { "Welding", "Grinding" })
				await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, RmsOccupancyId = occupancy.RmsOccupancyId, ApplicantName = "Sam", Description = description });

			async Task<List<string>> Find(string number) => (await _h.PermitsService.ListAsync(Dept, Admin, new RmsPermitQuery { Number = number })).Select(p => p.PermitNumber).ToList();

			(await Find($"hw-{yy}-0002")).Should().Equal($"HW{yy}-0002");
			(await Find("0001")).Should().Equal($"HW{yy}-0001");
			(await Find($"HW{yy}")).Should().HaveCount(2);
			(await Find("PRM")).Should().BeEmpty("the built-in prefix is not what this department issues");
			(await _h.PermitsService.CountAsync(Dept, Admin, new RmsPermitQuery { Number = "0002" })).Should().Be(1);
		}

		[Test]
		public async Task A_permit_moves_through_review_issue_and_expiry_with_dates_from_its_type()
		{
			var occupancy = _h.SeedOccupancy();
			var permit = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _tent.RmsPermitTypeId, RmsOccupancyId = occupancy.RmsOccupancyId, ApplicantName = "Sam Applicant", ApplicantPhone = "555-0100", Description = "Festival tent" });
			permit.PermitNumber.Should().Be($"PRM-{DateTime.UtcNow.Year}-0001");
			permit.State.Should().Be((int)RmsPermitState.UnderReview, "the type requires plan review");
			permit.ApplicantName.Should().Be("Sam Applicant");
			_h.Protection.Writes.Should().Contain("permit");

			var cycle1 = await _h.PermitsService.RecordPlanReviewAsync(Dept, Admin, permit.RmsPermitId, RmsPlanReviewOutcome.CorrectionsRequired, "Show exit spacing.");
			cycle1.CycleNumber.Should().Be(1);
			permit.State.Should().Be((int)RmsPermitState.UnderReview);
			var cycle2 = await _h.PermitsService.RecordPlanReviewAsync(Dept, Admin, permit.RmsPermitId, RmsPlanReviewOutcome.Approved, "Exits acceptable.");
			cycle2.CycleNumber.Should().Be(2);
			permit.State.Should().Be((int)RmsPermitState.Approved);

			Func<Task> skip = () => _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Expired, null, null, null);
			await skip.Should().ThrowAsync<InvalidOperationException>();
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Issued, null, null, null);
			permit.IssuedOn.Should().NotBeNull();
			permit.ExpiresOn.Should().BeCloseTo(permit.EffectiveOn.Value.AddDays(10), TimeSpan.FromSeconds(1));
			await _h.PermitsService.RecordFeePaidAsync(Dept, Admin, permit.RmsPermitId, 120m, "INV-2026-0009");
			permit.InvoiceReference.Should().Be("INV-2026-0009");

			var aggregate = await _h.PermitsService.GetAsync(Dept, Member, permit.RmsPermitId);
			aggregate.PlanReviews.Should().HaveCount(2);
			aggregate.Type.Code.Should().Be("TENT");
			aggregate.Occupancy.RmsOccupancyId.Should().Be(occupancy.RmsOccupancyId);
		}

		[Test]
		public async Task Denial_and_revocation_need_a_reason_and_hot_work_skips_review()
		{
			var permit = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "Welder" });
			permit.State.Should().Be((int)RmsPermitState.Applied);
			permit.Conditions.Should().Contain("Fire watch");
			permit.FeeAmount.Should().Be(75m);
			Func<Task> deny = () => _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Denied, "", null, null);
			await deny.Should().ThrowAsync<ArgumentException>();
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Issued, null, DateTime.UtcNow, DateTime.UtcNow.AddDays(5));
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Revoked, "Unsafe practice observed", null, null);
			permit.DecisionReason.Should().Be("Unsafe practice observed");
			Func<Task> member = () => _h.PermitsService.ApplyAsync(Dept, Member, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId });
			await member.Should().ThrowAsync<UnauthorizedAccessException>();
		}

		[Test]
		public async Task The_expiry_sweep_notifies_once_inside_the_window_and_expires_past_due_permits()
		{
			var now = DateTime.UtcNow;
			var soon = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "A" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, soon.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, soon.RmsPermitId, RmsPermitState.Issued, null, now.AddDays(-20), now.AddDays(10));
			var past = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "B" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, past.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, past.RmsPermitId, RmsPermitState.Issued, null, now.AddDays(-40), now.AddDays(-1));
			var far = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "C" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, far.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, far.RmsPermitId, RmsPermitState.Issued, null, now, now.AddDays(200));

			var (expired, notified) = await _h.PermitsService.SweepExpiryAsync(Dept, now, 30);
			expired.Should().Be(1);
			notified.Should().Be(1);
			past.State.Should().Be((int)RmsPermitState.Expired);
			soon.ExpiringEmittedOn.Should().NotBeNull();
			far.ExpiringEmittedOn.Should().BeNull();
			var evt = _h.Outbox.Enqueued.Should().ContainSingle().Which.Envelope;
			evt.Trigger.Should().Be(WorkflowTriggerEventType.RecordPermitExpiring);
			var payload = JObject.FromObject(evt.Payload);
			payload["permit"]["type_code"].Value<string>().Should().Be("HW");
			payload["permit"]["days_until_expiry"].Value<int>().Should().Be(10);
			payload.ToString().Should().NotContain("Applicant");

			(await _h.PermitsService.SweepExpiryAsync(Dept, now.AddDays(1), 30)).Should().Be((0, 0), "no repeat notice, nothing else due");
			(await _h.PermitsService.CountAsync(Dept, Member, new RmsPermitQuery { States = new List<int> { (int)RmsPermitState.Issued } })).Should().Be(2);
		}

		private async Task<RmsPermit> IssuedHotWorkAsync()
		{
			var permit = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "Welder", WorkArea = "Bay 4" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Issued, null, DateTime.UtcNow, DateTime.UtcNow.AddDays(5));
			return permit;
		}

		[Test]
		public async Task Work_completion_is_set_once_a_retry_succeeds_unchanged_and_a_different_time_is_refused()
		{
			var permit = await IssuedHotWorkAsync();
			var ended = Minute(DateTime.UtcNow.AddMinutes(-30));
			await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, ended);
			permit.WorkCompletedOn.Should().Be(ended);
			var audits = _h.Audits.Rows.Count; var updates = _h.Permits.Updates;

			(await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, ended.AddSeconds(20))).WorkCompletedOn.Should().Be(ended, "a resubmitted form in the same minute is a retry");
			Func<Task> other = () => _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, ended.AddMinutes(15));
			(await other.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*already recorded*");
			permit.WorkCompletedOn.Should().Be(ended, "the first recorded time is never replaced");
			_h.Audits.Rows.Count.Should().Be(audits); _h.Permits.Updates.Should().Be(updates);
		}

		[Test]
		public async Task Work_completion_accepts_the_same_window_a_post_work_fire_watch_can_start_from()
		{
			var recent = await IssuedHotWorkAsync();
			await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, recent.RmsPermitId, DateTime.UtcNow.AddHours(-(WorkWindowHours - 1)));
			recent.WorkCompletedOn.Should().NotBeNull();

			var old = await IssuedHotWorkAsync();
			Func<Task> stale = () => _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, old.RmsPermitId, DateTime.UtcNow.AddHours(-(WorkWindowHours + 1)));
			(await stale.Should().ThrowAsync<ArgumentException>()).WithMessage("*24 hours*");
			old.WorkCompletedOn.Should().BeNull();
		}

		private const int WorkWindowHours = Resgrid.Services.Records.RecordsPermitsService.WorkCompletedBackdateHours;

		private static DateTime Minute(DateTime value) => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMinute, value.Kind);

		[Test]
		public async Task Work_completion_is_kept_to_the_minute_and_a_retry_is_judged_by_its_minute()
		{
			// PR #595: 12:00:30 stored and 12:01:00 submitted were 30 s apart, so the different minute was accepted as a retry.
			var permit = await IssuedHotWorkAsync();
			var minute = Minute(DateTime.UtcNow.AddMinutes(-30));
			await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, minute.AddSeconds(30));
			permit.WorkCompletedOn.Should().Be(minute, "the completion is stored at the form's minute precision");

			(await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, minute.AddSeconds(59))).WorkCompletedOn.Should().Be(minute);
			Func<Task> next = () => _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, minute.AddMinutes(1));
			(await next.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*already recorded*");

			// A completion stored with seconds (before times were kept to the minute) still matches only its own minute.
			permit.WorkCompletedOn = minute.AddSeconds(30);
			(await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, minute)).WorkCompletedOn.Should().Be(minute.AddSeconds(30));
			await next.Should().ThrowAsync<InvalidOperationException>("12:00:30 stored and 12:01 submitted are different minutes");
		}

		[Test]
		public async Task The_expiry_sweep_skips_a_permit_changed_since_its_batch_was_read()
		{
			// PR #595: the sweep wrote whole permits from its batch read without claiming their version, so a renewal or completion
			// committed meanwhile was put back. A permit whose claim fails is left for the next sweep, which reads it fresh.
			var now = DateTime.UtcNow;
			var expiring =await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "Due" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, expiring.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, expiring.RmsPermitId, RmsPermitState.Issued, null, now.AddDays(-30), now.AddDays(-1));
			var soon = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _hotWork.RmsPermitTypeId, ApplicantName = "Soon" });
			await _h.PermitsService.TransitionAsync(Dept, Admin, soon.RmsPermitId, RmsPermitState.Approved, null, null, null);
			await _h.PermitsService.TransitionAsync(Dept, Admin, soon.RmsPermitId, RmsPermitState.Issued, null, now.AddDays(-20), now.AddDays(10));
			var updates = _h.Permits.Updates;

			_h.Permits.OnBump = row => false;
			(await _h.PermitsService.SweepExpiryAsync(Dept, now, 30)).Should().Be((0, 0), "a permit someone else changed is not written from the stale batch copy");
			_h.Permits.Updates.Should().Be(updates);
			_h.Outbox.Enqueued.Should().BeEmpty("no expiring notice without the write that records it");

			_h.Permits.OnBump = null;
			expiring.State = (int)RmsPermitState.Issued; soon.ExpiringEmittedOn = null; // the fake hands out the stored rows: undo the refused in-memory changes
			(await _h.PermitsService.SweepExpiryAsync(Dept, now, 30)).Should().Be((1, 1), "the next sweep reads them fresh and claims them");
		}

		[Test]
		public async Task A_save_without_a_watch_type_field_keeps_the_link_stored_in_the_row_it_loads()
		{
			// PR #595: the v4 save read the link, then saved it back; a link another administrator changed in between was put back.
			var first = new Resgrid.Model.FireProtection.FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Post hot work", IsActive = true };
			var second = new Resgrid.Model.FireProtection.FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Extended", IsActive = true };
			_h.WatchTypes.AddRange(new[] { first, second });
			var type = await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { Name = "Hot work 3", Code = "HW3", IsActive = true, FireWatchTypeId = second.Id });

			var saved = await _h.PermitsService.SaveTypeKeepingWatchLinkAsync(Dept, Admin, new RmsPermitType { RmsPermitTypeId = type.RmsPermitTypeId, Name = "Hot work 3 (v4)", Code = "HW3", IsActive = true, FireWatchTypeId = first.Id });
			saved.FireWatchTypeId.Should().Be(second.Id, "the stale link the caller read is ignored");
			saved.Name.Should().Be("Hot work 3 (v4)");
			(await _h.PermitsService.SaveTypeKeepingWatchLinkAsync(Dept, Admin, new RmsPermitType { Name = "New from v4", Code = "NV4", IsActive = true, FireWatchTypeId = first.Id }))
				.FireWatchTypeId.Should().BeNull("a type created without the field has no link");
		}

		[Test]
		public async Task A_concurrent_completion_that_moved_the_row_on_first_keeps_its_time()
		{
			var permit = await IssuedHotWorkAsync();
			var winner = DateTime.UtcNow.AddMinutes(-40);
			_h.Permits.OnBump = row => { row.WorkCompletedOn = winner; return false; };
			var updates = _h.Permits.Updates;

			Func<Task> loser = () => _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, DateTime.UtcNow.AddMinutes(-10));
			await loser.Should().ThrowAsync<InvalidOperationException>("the other request recorded a different time first");
			permit.WorkCompletedOn.Should().Be(winner);
			_h.Permits.Updates.Should().Be(updates, "the losing request writes nothing");

			permit.WorkCompletedOn = null;
			_h.Permits.OnBump = row => { row.WorkCompletedOn = winner; return false; };
			(await _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, winner)).WorkCompletedOn.Should().Be(winner, "the same time from both requests is one completion");

			permit.WorkCompletedOn = null;
			_h.Permits.OnBump = row => false;
			Func<Task> edited = () => _h.PermitsService.RecordWorkCompletedAsync(Dept, Admin, permit.RmsPermitId, winner);
			(await edited.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*changed since it was loaded*");
		}

		/// <summary>
		/// Fee, transition and edit save the whole permit row they loaded; each claims that row version first, so a completion (or any
		/// change) committed in between is never reset by the stale copy: the late save is refused and writes nothing.
		/// </summary>
		[Test]
		public async Task Whole_row_permit_saves_are_refused_when_the_row_moved_on_after_they_loaded_it()
		{
			var permit = await IssuedHotWorkAsync();
			var version = permit.RowVersion;
			(await _h.PermitsService.RecordFeePaidAsync(Dept, Admin, permit.RmsPermitId, 75m, "INV-1")).RowVersion.Should().Be(version + 1, "a save that wins its claim moves the version on once");

			_h.Permits.OnBump = row => { row.WorkCompletedOn = DateTime.UtcNow.AddMinutes(-15); return false; };
			var updates = _h.Permits.Updates;
			var saves = new Dictionary<string, Func<Task>>
			{
				["fee"] = () => _h.PermitsService.RecordFeePaidAsync(Dept, Admin, permit.RmsPermitId, 80m, "INV-2"),
				// (the fake hands out the stored row itself, so a refused change still shows in memory: keep the edit below legal)
				["transition"] = () => _h.PermitsService.TransitionAsync(Dept, Admin, permit.RmsPermitId, RmsPermitState.Expired, null, null, null),
				["edit"] = () => _h.PermitsService.UpdateAsync(Dept, Admin, new RmsPermit { RmsPermitId = permit.RmsPermitId, ApplicantName = "Edited", WorkArea = permit.WorkArea })
			};
			foreach (var save in saves)
				(await save.Value.Should().ThrowAsync<InvalidOperationException>(save.Key)).WithMessage("*changed since it was loaded*");
			_h.Permits.Updates.Should().Be(updates, "a refused save writes nothing");
		}

		/// <summary>
		/// PR #595 round 5: a plan review decision (approve / reject) wrote the whole permit row it had loaded without claiming its version,
		/// so a transition, edit or fee committed in between was reset. The decision now claims the version first and, when the permit moved
		/// on, writes nothing: no permit update and no orphan review. A review that leaves the state unchanged still records as before.
		/// </summary>
		[Test]
		public async Task A_plan_review_decision_is_refused_when_the_permit_moved_on_and_writes_no_review()
		{
			var occupancy = _h.SeedOccupancy();
			var permit = await _h.PermitsService.ApplyAsync(Dept, Admin, new RmsPermit { RmsPermitTypeId = _tent.RmsPermitTypeId, RmsOccupancyId = occupancy.RmsOccupancyId, ApplicantName = "Sam Applicant", ApplicantPhone = "555-0100", Description = "Festival tent" });
			permit.State.Should().Be((int)RmsPermitState.UnderReview);
			_h.Permits.OnBump = row => false;
			var updates = _h.Permits.Updates;
			var reviews = _h.PlanReviews.Rows.Count;

			// Corrections keep the permit under review: no permit write, so nothing to claim.
			(await _h.PermitsService.RecordPlanReviewAsync(Dept, Admin, permit.RmsPermitId, RmsPlanReviewOutcome.CorrectionsRequired, "Show exit spacing.")).CycleNumber.Should().Be(1);
			_h.PlanReviews.Rows.Count.Should().Be(reviews + 1);
			_h.Permits.Updates.Should().Be(updates);

			Func<Task> approve = () => _h.PermitsService.RecordPlanReviewAsync(Dept, Admin, permit.RmsPermitId, RmsPlanReviewOutcome.Approved, "Exits acceptable.");
			(await approve.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*changed since it was loaded*");
			_h.Permits.Updates.Should().Be(updates, "the stale permit copy is never written");
			_h.PlanReviews.Rows.Count.Should().Be(reviews + 1, "the refused decision leaves no review behind");
			_h.Permits.OnBump = null;
		}

		[Test]
		public async Task A_permit_type_links_only_an_active_watch_type_of_its_department_and_keeps_a_link_that_was_deactivated_later()
		{
			var active = new Resgrid.Model.FireProtection.FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Post hot work", IsActive = true };
			var inactive = new Resgrid.Model.FireProtection.FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Retired", IsActive = false };
			var foreign = new Resgrid.Model.FireProtection.FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept + 1, Name = "Other department", IsActive = true };
			_h.WatchTypes.AddRange(new[] { active, inactive, foreign });

			foreach (var bad in new[] { inactive.Id, foreign.Id, Guid.NewGuid().ToString("D") })
			{
				Func<Task> link = () => _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { Name = "Hot work 2", Code = "HW2", IsActive = true, FireWatchTypeId = bad });
				await link.Should().ThrowAsync<ArgumentException>(bad);
			}
			var type = await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { Name = "Hot work 2", Code = "HW2", IsActive = true, FireWatchTypeId = active.Id.ToUpperInvariant() });
			type.FireWatchTypeId.Should().Be(active.Id);

			active.IsActive = false;
			var resaved = await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { RmsPermitTypeId = type.RmsPermitTypeId, Name = "Hot work (renamed)", Code = "HW2", IsActive = true, FireWatchTypeId = active.Id });
			resaved.FireWatchTypeId.Should().Be(active.Id, "an unchanged link survives its watch type being deactivated");
			Func<Task> relink = () => _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { RmsPermitTypeId = type.RmsPermitTypeId, Name = "Hot work (renamed)", Code = "HW2", IsActive = true, FireWatchTypeId = inactive.Id });
			await relink.Should().ThrowAsync<ArgumentException>();
			(await _h.PermitsService.SaveTypeAsync(Dept, Admin, new RmsPermitType { RmsPermitTypeId = type.RmsPermitTypeId, Name = "Hot work (renamed)", Code = "HW2", IsActive = true, FireWatchTypeId = null }))
				.FireWatchTypeId.Should().BeNull("choosing Not hot work clears the link on purpose");
		}
	}
}
