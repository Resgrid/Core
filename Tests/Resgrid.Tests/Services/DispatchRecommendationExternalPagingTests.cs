using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// External resources that are not paged (Page external resources off, the default): a run card still proposes them, and an
	/// automatic dispatch leaves them off the call, short, with a note asking a dispatcher to request them.
	/// </summary>
	public partial class DispatchRecommendationServiceTests
	{
		private void PageExternal() =>
			_departmentSettingsService.Setup(x => x.GetPageExternalResourcesAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(true);

		private static Call SavedCall() => new Call
		{
			CallId = 700,
			DepartmentId = DepartmentId,
			Name = "Cardiac arrest",
			ReportingUserId = "reporter",
			GeoLocationData = "39.75,-104.95",
			State = (int)CallStates.Active,
			UnitDispatches = new List<CallDispatchUnit>(),
			Dispatches = new List<CallDispatch>()
		};

		private void UseEngineCard(int engines)
		{
			var card = BuildCard(engineCount: engines);
			card.AutoDispatchOverride = 1;
			UseClosestUnitMode();
			MakeStationOneExternal();
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));
		}

		[Test]
		public async Task a_proposed_external_unit_says_it_is_not_paged()
		{
			UseEngineCard(2);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Single(u => u.UnitId == 1).Should().Match<UnitRecommendation>(u => u.IsExternal && u.NotPaged);
			result.Units.Single(u => u.UnitId == 2).Should().Match<UnitRecommendation>(u => !u.IsExternal && !u.NotPaged);
			result.Notes.Should().ContainSingle(n => n.Contains("not paged") && n.Contains("Engine 1") && !n.Contains("Engine 2"));
			result.HasWithheldResources.Should().BeFalse("a proposal is only shown; nothing has been put on a call");
		}

		[Test]
		public async Task a_paged_external_unit_is_external_and_nothing_else()
		{
			UseEngineCard(2);
			PageExternal();

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Single(u => u.UnitId == 1).Should().Match<UnitRecommendation>(u => u.IsExternal && !u.NotPaged);
			result.Notes.Should().NotContain(n => n.Contains("not paged"));
		}

		[Test]
		public async Task applying_the_card_leaves_an_unpaged_external_unit_off_the_call_and_counts_it_short()
		{
			UseEngineCard(2);
			var call = SavedCall();

			var result = await _service.EnrichCallForDispatchAsync(call, 1);

			call.UnitDispatches.Select(d => d.UnitId).Should().Equal(2);
			result.Units.Select(u => u.UnitId).Should().Equal(2);
			result.WithheldUnits.Select(u => u.UnitId).Should().Equal(1);
			result.Shortfalls.Should().ContainSingle(s => s.IsUnitRequirement && s.TypeOrRoleId == EngineTypeId && s.RequiredCount == 1 && s.FilledCount == 0
				&& s.Reason == RequirementShortfallReasons.ExternalNotPaged);
		}

		[Test]
		public async Task applying_the_card_puts_an_external_unit_on_the_call_when_they_are_paged()
		{
			UseEngineCard(2);
			PageExternal();
			var call = SavedCall();

			var result = await _service.EnrichCallForDispatchAsync(call, 1);

			call.UnitDispatches.Select(d => d.UnitId).Should().BeEquivalentTo(new[] { 1, 2 });
			result.HasWithheldResources.Should().BeFalse();
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task a_call_only_external_units_fit_still_records_the_card_and_notes_what_to_request()
		{
			UseEngineCard(1);
			var units = await _unitsService.Object.GetUnitsForDepartmentUnlimitedAsync(DepartmentId);
			_unitsService.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(units.Where(u => u.UnitId != 2).ToList());
			CallNote note = null;
			_callsService.Setup(x => x.SaveCallNoteAsync(It.IsAny<CallNote>(), It.IsAny<CancellationToken>()))
				.Callback<CallNote, CancellationToken>((n, _) => note = n).ReturnsAsync((CallNote n, CancellationToken _) => n);
			var call = SavedCall();

			var result = await _service.EnrichCallForDispatchAsync(call, 1);

			call.UnitDispatches.Should().BeEmpty();
			result.HasRecommendations.Should().BeTrue("callers record the card only when it picked something");

			await _service.RecordActivationAsync(call, result, null);

			note.Should().NotBeNull();
			note.CallId.Should().Be(700);
			note.UserId.Should().Be("reporter", "an automatic dispatch has no user of its own");
			note.Note.Should().Contain("Engine 1").And.Contain("Not added to the call");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<DispatchShortfallEvent>(e => e.CallId == 700)), Times.Once);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<RunCardActivatedEvent>(e => !e.UnitIds.Any())), Times.Once);
		}

		[Test]
		public async Task a_card_with_nothing_withheld_adds_no_note()
		{
			UseEngineCard(1);
			var call = SavedCall();

			var result = await _service.EnrichCallForDispatchAsync(call, 1);
			await _service.RecordActivationAsync(call, result, "dispatcher");

			call.UnitDispatches.Select(d => d.UnitId).Should().Equal(2);
			_callsService.Verify(x => x.SaveCallNoteAsync(It.IsAny<CallNote>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task a_keep_outstanding_row_keeps_waiting_for_what_was_withheld(bool asSubstitute)
		{
			// The engine row has only external engines to choose from; or none at all, with an external one in its substitute.
			var card = BuildCard();
			card.AlarmLevels.First().ResponsePackageId = EnginePackageId;
			var row = PackageRow(9002, "Engine", 1, UnitTypeTarget(asSubstitute ? 999 : EngineTypeId));
			row.KeepOutstanding = true;
			if (asSubstitute)
			{
				row.SubstitutePackageId = 41;
				EnableConditions(Package(EnginePackageId, "Engine", row), Package(41, "Partners", PackageRow(9100, "Partner engine", 1, UnitTypeTarget(EngineTypeId))));
			}
			else
				EnableConditions(Package(EnginePackageId, "Engine", row));
			_stationA.IsExternal = _stationB.IsExternal = true;
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));
			var call = SavedCall();

			var result = await _service.EnrichCallForDispatchAsync(call, 1);

			call.UnitDispatches.Should().BeEmpty();
			result.WithheldUnits.Should().ContainSingle();
			result.Decision.Fallbacks.Should().ContainSingle(f => f.RequirementId == 9002 && f.Outstanding && f.RequiredCount - f.FilledCount == 1 && f.SentInstead == null);
		}
	}
}
