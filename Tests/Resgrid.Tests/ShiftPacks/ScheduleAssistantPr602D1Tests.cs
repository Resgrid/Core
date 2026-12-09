using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Ai;
using Resgrid.Llm;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Coverage;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// PR #602 review fixes for the schedule assistant (fork D1): a move-up covers the whole gap and its group stays covered throughout; a swap's
	/// group stays covered for the whole tour it gives up, and a swap from a shorter tour says how many extra hours it adds; a static crew makes
	/// a member busy; an unreadable availability state proposes no fill or swap and a labor check that could not run leaves the member out; the
	/// admission is bounded and a late reservation is given back unused; the ledger completion is retried on its own deadline; the model writes
	/// no offer message and its answer always fits the client's tool-argument limit.
	/// </summary>
	public partial class ScheduleAssistantServiceTests
	{
		private sealed class ManualClock : TimeProvider
		{
			public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private (DateTime Gap, DateTime Swap) Starts()
		{
			var gapStart = _now.Date.AddDays(3).AddHours(7);
			return (gapStart, gapStart.AddDays(2));
		}

		/// <summary>The schedule world's roster with other segments.</summary>
		private void Roster(params RosterSegment[] segments)
		{
			var (gapStart, swapStart) = Starts();
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterWindow
				{
					Schedules = new List<ShiftDaySchedule>
					{
						Schedule(100, 10, "Engine A", 1, 7, 2, gapStart),
						Schedule(200, 20, "Engine B", 2, 7, 1, gapStart),
						Schedule(300, 10, "Engine A", 1, 7, 1, swapStart)
					},
					Segments = segments.ToList()
				});
		}

		private ScheduleAssistantService ServiceWith(TimeProvider clock) =>
			new ScheduleAssistantService(_enhanced.Object, _flags.Object, _vacancies.Object, _coverage.Object, _roster.Object, _availability.Object,
				_labor.Object, _leave.Object, _positions.Object, _certifications.Object, _departments.Object, _roles.Object, _usage.Object, _admission.Object,
				new Lazy<ILlmClient>(() => _llm.Object), clock);

		// ---------------------------------------------------------------- CR074 extra hours

		[Test]
		public async Task Pr602_a_swap_from_a_shorter_tour_reports_its_extra_hours()
		{
			ScheduleWorld();
			var (gapStart, swapStart) = Starts();
			Roster(Segment(OnDay, 100, 1, gapStart, 12), Segment(Move, 200, 2, gapStart, 12, 20), Segment(Stay, 200, 2, gapStart, 12, 20),
				Segment(Swap, 300, 1, swapStart, 8), Segment(Other, 300, 1, swapStart, 12));
			ModelAnswers(AiScheduleAssistantPrompt.ScheduleTool, new { order = new[] { new { key = "P1", reason = "On duty for the whole gap." } } });

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			var proposals = draft.Gaps[0].Proposals;
			proposals.Single(p => p.UserId == Swap).Kind.Should().Be(ScheduleProposalKinds.Swap);
			proposals.Single(p => p.UserId == Swap).ExtraHours.Should().Be(4);
			proposals.Single(p => p.UserId == Move).ExtraHours.Should().Be(0);
			proposals.Single(p => p.UserId == Fill).ExtraHours.Should().Be(12);
			Prompt().Should().Contain("extra hours: 4").And.Contain("extra hours: 12");
		}

		[Test]
		public void Pr602_proposal_facts_say_no_extra_hours_only_when_none_are_added()
		{
			var source = new DateTime(2026, 12, 20, 7, 0, 0, DateTimeKind.Utc);

			ScheduleAssistantService.ProposalFacts(new ScheduleProposal { Kind = ScheduleProposalKinds.Swap, MemberKey = "C1", SourceStartsOnUtc = source }, null)
				.Should().Contain("extra hours: no");
			ScheduleAssistantService.ProposalFacts(new ScheduleProposal { Kind = ScheduleProposalKinds.Swap, MemberKey = "C1", SourceStartsOnUtc = source, ExtraHours = 4 }, null)
				.Should().Contain("extra hours: 4").And.NotContain("extra hours: no");
			ScheduleAssistantService.ProposalFacts(new ScheduleProposal { Kind = ScheduleProposalKinds.MoveUp, MemberKey = "C2" }, null)
				.Should().Contain("on duty for the whole gap").And.Contain("extra hours: no");
		}

		// ---------------------------------------------------------------- CR157 static crews

		[Test]
		public async Task Pr602_a_member_on_an_overlapping_static_crew_is_not_an_off_duty_fill()
		{
			ScheduleWorld();
			var (gapStart, swapStart) = Starts();
			Roster(Segment(OnDay, 100, 1, gapStart, 12), Segment(Move, 200, 2, gapStart, 12, 20), Segment(Stay, 200, 2, gapStart, 12, 20),
				Segment(Swap, 300, 1, swapStart, 12), Segment(Other, 300, 1, swapStart, 12),
				new RosterSegment
				{
					DepartmentId = Dept, UserId = Fill, WorkshiftId = "ws-1", WorkshiftDayId = "wsd-1", UnitId = 3, Source = RosterSegmentSources.Static,
					StartsOnUtc = gapStart.AddHours(2), EndsOnUtc = gapStart.AddHours(10), State = RosterSegmentStates.Confirmed
				});
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().NotContain(p => p.UserId == Fill);
			draft.Gaps[0].Proposals.Select(p => p.UserId).Should().Contain(new[] { Move, Stay, Swap });
		}

		// ---------------------------------------------------------------- CR159 / CR162 coverage throughout

		[Test]
		public async Task Pr602_a_tour_covering_part_of_the_gap_is_not_a_move_up()
		{
			ScheduleWorld();
			var (gapStart, swapStart) = Starts();
			// Move is on duty 2 of the gap's 12 hours; Stay is on for all of it but cannot leave: after Move goes off, nobody else holds the role.
			Roster(Segment(OnDay, 100, 1, gapStart, 12), Segment(Move, 200, 2, gapStart, 2, 20), Segment(Stay, 200, 2, gapStart, 12, 20),
				Segment(Swap, 300, 1, swapStart, 12), Segment(Other, 300, 1, swapStart, 12));
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().NotContain(p => p.Kind == ScheduleProposalKinds.MoveUp);
			draft.Gaps[0].Proposals.Should().NotContain(p => p.UserId == Move || p.UserId == Stay, "both are on duty during the gap");
		}

		[Test]
		public async Task Pr602_a_swap_needs_the_source_role_covered_for_the_whole_tour()
		{
			ScheduleWorld();
			var (gapStart, swapStart) = Starts();
			// Other, the only other role holder on Swap's day, goes off after 2 of Swap's 12 hours.
			Roster(Segment(OnDay, 100, 1, gapStart, 12), Segment(Move, 200, 2, gapStart, 12, 20), Segment(Stay, 200, 2, gapStart, 12, 20),
				Segment(Swap, 300, 1, swapStart, 12), Segment(Other, 300, 1, swapStart, 2));
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().NotContain(p => p.Kind == ScheduleProposalKinds.Swap);
		}

		[Test]
		public void Pr602_CanSpareThroughout_needs_cover_at_every_moment_of_the_window()
		{
			var from = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
			var schedule = Schedule(1, 1, "A", 5, 7, 1, from);
			var roles = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
			{
				{ "a", new HashSet<int> { 7 } }, { "b", new HashSet<int> { 7 } }, { "c", new HashSet<int> { 7 } }
			};
			RosterSegment On(string user, int startHour, int hours) => Segment(user, 1, 5, from.AddHours(startHour), hours);

			ScheduleAssistantRules.CanSpareThroughout(schedule, 5, "a", new[] { On("a", 0, 8), On("b", 0, 8) }, roles, from, from.AddHours(8)).Should().BeTrue();
			ScheduleAssistantRules.CanSpareThroughout(schedule, 5, "a", new[] { On("a", 0, 8), On("b", 0, 2) }, roles, from, from.AddHours(8))
				.Should().BeFalse("b leaves after two hours");
			ScheduleAssistantRules.CanSpareThroughout(schedule, 5, "a", new[] { On("a", 0, 8), On("b", 0, 4), On("c", 4, 4) }, roles, from, from.AddHours(8))
				.Should().BeTrue("b and c relay");
			ScheduleAssistantRules.CanSpareThroughout(schedule, 5, "a", new[] { On("a", 0, 8), On("b", 0, 3), On("c", 4, 4) }, roles, from, from.AddHours(8))
				.Should().BeFalse("nobody holds the role from the third hour to the fourth");
			ScheduleAssistantRules.CanSpareThroughout(schedule, 6, "a", new[] { On("a", 0, 8), On("b", 0, 8) }, roles, from, from.AddHours(8))
				.Should().BeFalse("a group with no requirement on record never spares anyone");
		}

		[Test]
		public void Pr602_OnDutyThroughout_joins_back_to_back_segments_and_finds_holes()
		{
			var from = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
			RosterSegment On(int startHour, int hours) => Segment("a", 1, 1, from.AddHours(startHour), hours);

			ScheduleAssistantRules.OnDutyThroughout(new[] { On(-2, 12) }, from, from.AddHours(8)).Should().BeTrue();
			ScheduleAssistantRules.OnDutyThroughout(new[] { On(0, 2) }, from, from.AddHours(8)).Should().BeFalse();
			ScheduleAssistantRules.OnDutyThroughout(new[] { On(0, 4), On(4, 4) }, from, from.AddHours(8)).Should().BeTrue();
			ScheduleAssistantRules.OnDutyThroughout(new[] { On(0, 3), On(4, 4) }, from, from.AddHours(8)).Should().BeFalse();
			ScheduleAssistantRules.OnDutyThroughout(new[] { On(1, 8) }, from, from.AddHours(8)).Should().BeFalse("the first hour is uncovered");
		}

		// ---------------------------------------------------------------- CR160 availability state

		[Test]
		public async Task Pr602_an_unreadable_availability_state_proposes_no_fill_or_swap()
		{
			ScheduleWorld();
			_availability.Setup(a => a.GetEnabledStateAsync(Dept)).ReturnsAsync((bool?)null);
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Select(p => p.Kind).Should().OnlyContain(k => k == ScheduleProposalKinds.MoveUp);
			draft.Gaps[0].Proposals.Select(p => p.UserId).Should().BeEquivalentTo(new[] { Move, Stay });
			_availability.Verify(a => a.GetWindowsAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Pr602_an_availability_state_that_throws_is_unknown_too()
		{
			ScheduleWorld();
			_availability.Setup(a => a.GetEnabledStateAsync(Dept)).ThrowsAsync(new InvalidOperationException("settings down"));
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().OnlyContain(p => p.Kind == ScheduleProposalKinds.MoveUp);
		}

		[Test]
		public async Task Pr602_with_availability_on_an_unavailable_window_leaves_the_member_out()
		{
			ScheduleWorld();
			var (gapStart, _) = Starts();
			_availability.Setup(a => a.GetEnabledStateAsync(Dept)).ReturnsAsync(true);
			_availability.Setup(a => a.GetWindowsAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>())).ReturnsAsync(new List<AvailabilityWindow>
			{
				new AvailabilityWindow { UserId = Fill, Kind = (int)MemberAvailabilityKinds.Unavailable, StartsOnUtc = gapStart.AddHours(-1), EndsOnUtc = gapStart.AddHours(13) }
			});
			_availability.Setup(a => a.GetAvailableForAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<AvailabilityWindow>());
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().NotContain(p => p.UserId == Fill);
			draft.Gaps[0].Proposals.Should().Contain(p => p.Kind == ScheduleProposalKinds.Swap);
		}

		// ---------------------------------------------------------------- CR161 labor check failures

		[Test]
		public async Task Pr602_a_labor_check_that_could_not_run_leaves_the_member_out()
		{
			ScheduleWorld();
			_labor.Setup(l => l.CheckAsync(It.Is<LaborRuleCheckInput>(i => i.UserId == Fill), It.IsAny<CancellationToken>())).ReturnsAsync(LaborRuleCheckResult.Failed);
			_labor.Setup(l => l.CheckAsync(It.Is<LaborRuleCheckInput>(i => i.UserId == Move), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("roster slow"));
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Select(p => p.UserId).Should().BeEquivalentTo(new[] { Stay, Swap });
		}

		[Test]
		public async Task Pr602_an_unknown_labor_state_still_checks_every_proposal()
		{
			ScheduleWorld();
			_labor.Setup(l => l.GetEnabledStateAsync(Dept)).ReturnsAsync((bool?)null);
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			// As with labor rules on: Other's blocking finding still leaves them out and Swap's warning is still flagged.
			draft.Gaps[0].Proposals.Select(p => p.UserId).Should().BeEquivalentTo(new[] { Move, Stay, Swap, Fill });
			draft.Gaps[0].Proposals.Single(p => p.UserId == Swap).LaborWarning.Should().BeTrue();
			_labor.Verify(l => l.CheckAsync(It.IsAny<LaborRuleCheckInput>(), It.IsAny<CancellationToken>()), Times.AtLeast(4));
		}

		[Test]
		public async Task Pr602_labor_rules_confirmed_off_are_not_checked()
		{
			ScheduleWorld();
			_labor.Setup(l => l.GetEnabledStateAsync(Dept)).ReturnsAsync(false);
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps[0].Proposals.Should().Contain(p => p.UserId == Other);
			_labor.Verify(l => l.CheckAsync(It.IsAny<LaborRuleCheckInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- CR075 admission deadline

		[Test]
		public async Task Pr602_a_reservation_admitted_after_the_deadline_is_given_back_unused()
		{
			CallbackWorld();
			var clock = new ManualClock();
			_admission.Setup(a => a.ReserveBackgroundAsync(Dept, ScheduleAssistantRules.Feature, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<int>(),
					It.IsAny<CancellationToken>(), It.IsAny<int?>()))
				.Callback(() => clock.Now = clock.Now.AddSeconds(ScheduleAssistantService.AdmissionWaitSeconds + 1))
				.ReturnsAsync(_reservation);

			var draft = await ServiceWith(clock).DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Busy);
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Alpha, Bravo, Charlie);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
			_usage.Verify(u => u.CompleteAsync(_reservation, 0, "Cancelled", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Pr602_a_free_slot_is_taken_at_once()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C2", reason = "In the callback order." } } });

			var draft = await ServiceWith(new ManualClock()).DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted);
			_admission.Verify(a => a.ReserveBackgroundAsync(Dept, ScheduleAssistantRules.Feature, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<int>(),
				It.IsAny<CancellationToken>(), It.IsAny<int?>()), Times.Once);
			_usage.Verify(u => u.CompleteAsync(_reservation, 460, "Answered", It.IsAny<CancellationToken>()), Times.Once);
		}

		// ---------------------------------------------------------------- CR158 ledger completion

		[Test]
		public async Task Pr602_a_failed_usage_completion_is_retried_with_the_same_count()
		{
			CallbackWorld();
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());
			_usage.SetupSequence(u => u.CompleteAsync(_reservation, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("ledger busy"))
				.Returns(Task.CompletedTask);

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Unavailable);
			_usage.Verify(u => u.CompleteAsync(_reservation, 0, "Unavailable", It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task Pr602_an_answered_exchange_keeps_its_token_count_through_retries_and_a_lasting_failure_does_not_fail_the_draft()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C2", reason = "In the callback order." } } });
			_usage.Setup(u => u.CompleteAsync(_reservation, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("ledger down"));

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted);
			_usage.Verify(u => u.CompleteAsync(_reservation, 460, "Answered", It.IsAny<CancellationToken>()), Times.Exactly(ScheduleAssistantService.SettleAttempts));
		}

		[Test]
		public async Task Pr602_a_client_that_goes_away_still_has_its_usage_settled_apart_from_the_request()
		{
			CallbackWorld();
			using var request = new CancellationTokenSource();
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
				.Returns((LlmRequest _, CancellationToken token) =>
				{
					request.Cancel();
					return Task.FromCanceled<LlmResult>(request.Token);
				});
			var settledOnLiveToken = new List<bool>();
			_usage.Setup(u => u.CompleteAsync(_reservation, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((AiUsageReservation _, int _, string _, CancellationToken token) => settledOnLiveToken.Add(!token.IsCancellationRequested))
				.Returns(Task.CompletedTask);

			Func<Task> draft = () => _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en", request.Token);

			await draft.Should().ThrowAsync<OperationCanceledException>();
			settledOnLiveToken.Should().Equal(true);
		}

		// ---------------------------------------------------------------- CR076 no model-written offer message

		[Test]
		public async Task Pr602_the_callback_model_is_not_asked_for_an_offer_message()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new
			{
				order = new[] { new { key = "C1", reason = "Available for the whole window." } },
				message = "Hello Alex, are you available?"
			});

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted, "a message the model writes anyway is ignored, not a reason to discard the order");
			draft.Shortlist[0].UserId.Should().Be(Alpha);
			var schema = _sent[0].Tools.Single().Parameters.GetRawText();
			schema.Should().NotContain("message");
			AiScheduleAssistantPrompt.System(true).Should().NotContainEquivalentOf("offer message");
			typeof(CallbackAssistantDraft).GetProperty("DraftMessage").Should().BeNull("the draft carries no model-written text but reasons");
		}

		// ---------------------------------------------------------------- CR077 answer bounds

		[Test]
		public void Pr602_the_longest_answer_the_tool_allows_fits_the_client_limit()
		{
			AiScheduleAssistantPrompt.MaxAnswerLength(true).Should().BeLessThanOrEqualTo(OpenAiToolClient.MaxToolArgumentsLength);
			AiScheduleAssistantPrompt.MaxAnswerLength(false).Should().BeLessThanOrEqualTo(OpenAiToolClient.MaxToolArgumentsLength);
			ScheduleAssistantRules.MaxCallbackCandidates.Should().BeLessThanOrEqualTo(AiScheduleAssistantPrompt.MaxCandidates);
			ScheduleAssistantRules.MaxGaps.Should().BeLessThanOrEqualTo(AiScheduleAssistantPrompt.MaxProposals, "every gap gets at least one ranked proposal");

			foreach (var (callback, count) in new[] { (true, 15), (false, 24), (false, 64) })
			{
				var schema = AiScheduleAssistantPrompt.Tool(callback, count).Parameters;
				var order = schema.GetProperty("properties").GetProperty("order");
				order.GetProperty("maxItems").GetInt32().Should().Be(Math.Min(count, callback ? AiScheduleAssistantPrompt.MaxCandidates : AiScheduleAssistantPrompt.MaxProposals));
				order.GetProperty("items").GetProperty("properties").GetProperty("reason").GetProperty("maxLength").GetInt32().Should().Be(AiScheduleAssistantPrompt.MaxReasonLength);
			}
		}

		private sealed class CompletionHandler(string body) : HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
				Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
		}

		/// <summary>The arguments as the runtime re-serializes a tool call (Python json.dumps: ", " and ": " separators, no ASCII escaping).</summary>
		private static string Arguments(IEnumerable<string> keys, string reason) =>
			"{\"order\": [" + string.Join(", ", keys.Select(k => "{\"key\": \"" + k + "\", \"reason\": \"" + reason + "\"}")) + "]}";

		private static string CompletionBody(string tool, string arguments) => JsonSerializer.Serialize(new
		{
			choices = new[]
			{
				new
				{
					message = new { content = (string)null, tool_calls = new[] { new { id = "t1", type = "function", function = new { name = tool, arguments } } } },
					finish_reason = "tool_calls"
				}
			},
			usage = new { prompt_tokens = 3000, completion_tokens = 1500 }
		});

		[Test]
		public async Task Pr602_a_full_size_schedule_answer_passes_the_production_client_and_validates()
		{
			var keys = Enumerable.Range(41, AiScheduleAssistantPrompt.MaxProposals).Select(i => "P" + i).ToList();
			var reason = string.Concat(Enumerable.Repeat("Available for the whole window without warnings. ", 5)).Substring(0, AiScheduleAssistantPrompt.MaxReasonLength);
			var arguments = Arguments(keys, reason);
			using var client = new OpenAiToolClient(new HttpClient(new CompletionHandler(CompletionBody(AiScheduleAssistantPrompt.ScheduleTool, arguments))),
				new Uri("https://local.invalid/v1/chat/completions"), "test-key");
			var gaps = new[] { new AiAssistantItem("G1", "starts: Mon 2026-12-21 7:00 AM; short by: 1") };
			var shown = keys.Select(k => new AiAssistantItem(k, "fill by member C1: off duty over the gap; extra hours: 12", "G1")).ToList();

			var result = await client.CompleteAsync(new LlmRequest("m", AiScheduleAssistantPrompt.ScheduleMessages(gaps, shown, "en"),
				new[] { AiScheduleAssistantPrompt.Tool(false, shown.Count) }, ScheduleAssistantService.MaxOutputTokens), CancellationToken.None);
			using var document = AiScheduleAssistantPrompt.Parse(result, false);
			var answer = AiScheduleAssistantPrompt.ValidateSchedule(document, gaps, shown);

			arguments.Length.Should().BeLessThanOrEqualTo(AiScheduleAssistantPrompt.MaxAnswerLength(false));
			answer.Order.Should().HaveCount(AiScheduleAssistantPrompt.MaxProposals);
			answer.Order.Should().OnlyContain(o => o.Reason == reason);
		}

		[Test]
		public async Task Pr602_a_full_size_callback_answer_passes_the_production_client()
		{
			var keys = Enumerable.Range(1, AiScheduleAssistantPrompt.MaxCandidates).Select(i => "C" + i).ToList();
			var reason = new string('x', AiScheduleAssistantPrompt.MaxReasonLength);
			using var client = new OpenAiToolClient(new HttpClient(new CompletionHandler(CompletionBody(AiScheduleAssistantPrompt.CallbackTool, Arguments(keys, reason)))),
				new Uri("https://local.invalid/v1/chat/completions"), "test-key");
			var shown = keys.Select(k => new AiAssistantItem(k, "available for the whole window: yes")).ToList();

			var result = await client.CompleteAsync(new LlmRequest("m", AiScheduleAssistantPrompt.CallbackMessages("seat role: any role", shown, "en"),
				new[] { AiScheduleAssistantPrompt.Tool(true, shown.Count) }, ScheduleAssistantService.MaxOutputTokens), CancellationToken.None);
			using var document = AiScheduleAssistantPrompt.Parse(result, true);

			AiScheduleAssistantPrompt.ValidateCallback(document, "seat role: any role", shown).Order.Should().HaveCount(AiScheduleAssistantPrompt.MaxCandidates);
		}

		[Test]
		public async Task Pr602_the_previous_bound_of_64_proposals_could_not_pass_the_client()
		{
			var keys = Enumerable.Range(1, 64).Select(i => "P" + i);
			using var client = new OpenAiToolClient(new HttpClient(new CompletionHandler(CompletionBody(AiScheduleAssistantPrompt.ScheduleTool, Arguments(keys, new string('x', 50))))),
				new Uri("https://local.invalid/v1/chat/completions"), "test-key");

			Func<Task> act = () => client.CompleteAsync(new LlmRequest("m", new[] { new LlmMessage("system", "s"), new LlmMessage("user", "u") },
				new[] { AiScheduleAssistantPrompt.Tool(false, 24) }, ScheduleAssistantService.MaxOutputTokens), CancellationToken.None);

			await act.Should().ThrowAsync<LlmUnavailableException>("64 short answers are already past the client's tool-argument limit");
		}

		[Test]
		public async Task Pr602_many_gaps_share_the_ranked_proposals_and_the_rest_keep_the_deterministic_order()
		{
			var first = _now.Date.AddDays(2).AddHours(7);
			var members = Enumerable.Range(1, 10).Select(i => "U-F-" + i.ToString("00")).ToList();
			_coverage.Setup(c => c.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftCoverageAccess { Enabled = true, AllGroups = true });
			_coverage.Setup(c => c.GetLookAheadAsync(Dept, Manager, 14, null, It.IsAny<CancellationToken>())).ReturnsAsync(new ShiftCoverageLookAhead
			{
				FromLocal = _now.Date, ToLocal = _now.Date.AddDays(13),
				Needs = Enumerable.Range(0, ScheduleAssistantRules.MaxGaps).Select(i => new ShiftCoverageNeed
				{
					ShiftId = 10, ShiftName = "Engine A", ShiftDayId = 500 + i, Day = first.AddDays(i).Date, StartsOnUtc = first.AddDays(i), EndsOnUtc = first.AddDays(i).AddHours(12),
					Kind = 0, GroupId = 1, GroupName = "Station 1", RoleId = 7, RoleName = "Firefighter", Required = 2, Filled = 1
				}).ToList(),
				RoleNames = new Dictionary<int, string> { { 7, "Firefighter" } }
			});
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterWindow());
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string>(members, StringComparer.OrdinalIgnoreCase));
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(members.Select(m => Person(m, "First", m)).ToList());
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(members.ToDictionary(m => m,
				m => new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 7, DepartmentId = Dept, Name = "Firefighter" } }));
			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<MemberLeavePeriod>());
			_labor.Setup(l => l.GetEnabledStateAsync(Dept)).ReturnsAsync(false);
			_availability.Setup(a => a.GetEnabledStateAsync(Dept)).ReturnsAsync(false);
			ModelAnswers(AiScheduleAssistantPrompt.ScheduleTool, new { order = new[] { new { key = "P2", reason = "Off duty over the gap." } } });

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Gaps.Should().HaveCount(ScheduleAssistantRules.MaxGaps);
			draft.Gaps.Should().OnlyContain(g => g.Proposals.Count == ScheduleAssistantRules.MaxFillsPerGap);
			var user = _sent.Single().Messages.Single(m => m.Role == "user").Content;
			Regex.Matches(user, @"\[P\d+\]").Count.Should().Be(AiScheduleAssistantPrompt.MaxProposals);
			_sent.Single().Tools.Single().Parameters.GetProperty("properties").GetProperty("order").GetProperty("maxItems").GetInt32()
				.Should().Be(AiScheduleAssistantPrompt.MaxProposals);
			draft.Gaps[0].Proposals[0].Key.Should().Be("P2", "the model's order applies inside the ranked head");
		}

		// ---------------------------------------------------------------- CR078 request cancellation

		[Test]
		public void Pr602_both_draft_routes_stop_when_the_client_goes_away()
		{
			foreach (var name in new[] { "DraftCallback", "DraftSchedule" })
				typeof(Resgrid.Web.Services.Controllers.v4.ScheduleAssistantController).GetMethod(name)
					.GetCustomAttribute<Resgrid.Web.Services.Filters.CancelOnClientDisconnectAttribute>().Should().NotBeNull(name);
			foreach (var name in new[] { "Callback", "Schedule" })
				typeof(Resgrid.Web.Areas.User.Controllers.ScheduleAssistantController).GetMethod(name)
					.GetCustomAttribute<Resgrid.Web.Filters.CancelOnClientDisconnectAttribute>().Should().NotBeNull(name);
		}
	}
}
