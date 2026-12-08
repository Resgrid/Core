using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Ai;
using Resgrid.Config;
using Resgrid.Llm;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.AiDispatch;
using Resgrid.Model.Coverage;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Model.Vacancies;
using Resgrid.Services.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 AI (Enhanced AI, VS29): the callback and schedule assistant. The gate fails closed (flag or add-on missing: nothing is read);
	/// the model sees anonymous keys and facts only, never a name or user id; keys it invents are dropped and counted; when it cannot run the
	/// deterministic order is returned with the reason; usage is metered under the ScheduleAssistant feature and failed inference is not
	/// charged; and the assistant never writes: every dependency sees reads only.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class ScheduleAssistantServiceTests
	{
		private const int Dept = 4242;
		private const int VacancyId = 55;
		private const string Manager = "MGR-0001-7f3a";

		// Callback world: three eligible members in campaign order and one the campaign skipped.
		private const string Alpha = "A1B2C3D4-ALPHA-0001", Bravo = "B2C3D4E5-BRAVO-0002", Charlie = "C3D4E5F6-CHARLIE-0003", Delta = "D4E5F6A7-DELTA-0004";

		// Schedule world.
		private const string OnDay = "U-ON-0101", Move = "U-MOVE-0102", Stay = "U-STAY-0103", Swap = "U-SWAP-0104", Other = "U-OTHER-0105",
			Fill = "U-FILL-0106", Leave = "U-LEAVE-0107", NoRole = "U-NOROLE-0108";

		private string _endpoint, _apiKey, _model, _revision, _digest;
		private Mock<IEnhancedAiAccessService> _enhanced;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IVacancyService> _vacancies;
		private Mock<IShiftCoverageService> _coverage;
		private Mock<IRosterService> _roster;
		private Mock<IMemberAvailabilityService> _availability;
		private Mock<ILaborRulesService> _labor;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IShiftPositionsService> _positions;
		private Mock<ICertificationService> _certifications;
		private Mock<IDepartmentsService> _departments;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IAiUsageMeter> _usage;
		private Mock<IAiBackgroundAdmission> _admission;
		private Mock<ILlmClient> _llm;
		private List<LlmRequest> _sent;
		private AiUsageReservation _reservation;
		private ScheduleAssistantService _service;
		private DateTime _now;

		[SetUp]
		public void SetUp()
		{
			(_endpoint, _apiKey, _model, _revision, _digest) = (AiConfig.Endpoint, AiConfig.ApiKey, AiConfig.Model, AiConfig.ModelRevision, AiConfig.RuntimeDigest);
			AiConfig.Endpoint = "https://ai.example.test/v1/chat/completions";
			AiConfig.ApiKey = "test-key";
			AiConfig.Model = "Qwen/Qwen3-8B-AWQ";
			AiConfig.ModelRevision = new string('a', 40);
			AiConfig.RuntimeDigest = "sha256:" + new string('b', 64);
			_now = DateTime.UtcNow;

			_enhanced = new Mock<IEnhancedAiAccessService>();
			_enhanced.Setup(e => e.CanUseAsync(Dept, FeatureFlagKeys.AiScheduleAssistant)).ReturnsAsync(true);
			_flags = new Mock<IFeatureToggleService>();
			_vacancies = new Mock<IVacancyService>();
			_coverage = new Mock<IShiftCoverageService>();
			_roster = new Mock<IRosterService>();
			_availability = new Mock<IMemberAvailabilityService>();
			_labor = new Mock<ILaborRulesService>();
			_leave = new Mock<IMemberLeaveService>();
			_positions = new Mock<IShiftPositionsService>();
			_certifications = new Mock<ICertificationService>();
			_departments = new Mock<IDepartmentsService>();
			_roles = new Mock<IPersonnelRolesService>();

			_reservation = new AiUsageReservation("r1", Dept, "background", ScheduleAssistantService.ReservedTokens, DateTime.UtcNow.AddMinutes(2));
			_usage = new Mock<IAiUsageMeter>();
			_usage.Setup(u => u.RemainingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(1_000_000);
			_admission = new Mock<IAiBackgroundAdmission>();
			_admission.Setup(a => a.ReserveBackgroundAsync(Dept, ScheduleAssistantRules.Feature, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<int>(),
				It.IsAny<CancellationToken>(), It.IsAny<int?>())).ReturnsAsync(_reservation);
			_sent = new List<LlmRequest>();
			_llm = new Mock<ILlmClient>();

			_service = new ScheduleAssistantService(_enhanced.Object, _flags.Object, _vacancies.Object, _coverage.Object, _roster.Object, _availability.Object,
				_labor.Object, _leave.Object, _positions.Object, _certifications.Object, _departments.Object, _roles.Object, _usage.Object, _admission.Object,
				new Lazy<ILlmClient>(() => _llm.Object), TimeProvider.System);
		}

		[TearDown]
		public void TearDown() => (AiConfig.Endpoint, AiConfig.ApiKey, AiConfig.Model, AiConfig.ModelRevision, AiConfig.RuntimeDigest) = (_endpoint, _apiKey, _model, _revision, _digest);

		// ---------------------------------------------------------------- worlds

		private void CallbackWorld()
		{
			_vacancies.Setup(v => v.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_vacancies.Setup(v => v.GetAccessAsync(Dept, Manager)).ReturnsAsync(new VacancyAccess { Enabled = true, IsMember = true, CanManage = true });
			_vacancies.Setup(v => v.GetVacancyAsync(Dept, VacancyId, Manager)).ReturnsAsync(new VacancyDetail
			{
				Vacancy = new StaffingVacancy
				{
					StaffingVacancyId = VacancyId, DepartmentId = Dept, Status = (int)VacancyStatuses.Open,
					StartsOnUtc = _now.AddDays(2), EndsOnUtc = _now.AddDays(2).AddHours(12)
				}
			});
			_vacancies.Setup(v => v.PreviewCampaignAsync(Dept, VacancyId, It.IsAny<CampaignOptions>(), Manager, It.IsAny<CancellationToken>()))
				.ReturnsAsync(VacancyOutcome<CampaignPreview>.Ok(new CampaignPreview
				{
					StaffingVacancyId = VacancyId,
					Candidates = new List<CampaignCandidate>
					{
						new CampaignCandidate { UserId = Alpha, Name = "Alice Anders", ListPosition = 1, Wave = 1, AvailableWholeWindow = true, InVacancyGroup = true },
						new CampaignCandidate { UserId = Bravo, Name = "Bob Brown", ListPosition = 2, Wave = 1 },
						new CampaignCandidate { UserId = Charlie, Name = "Cara Chen", ListPosition = 3, Wave = 2, LaborWarning = true }
					},
					Skipped = new List<CampaignCandidate> { new CampaignCandidate { UserId = Delta, Name = "Dan Doe", SkipReason = VacancySkipReasons.NotQualified } }
				}));
			// Hours on duty over the look-back: Alice 24, Bob 12, Cara none.
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterWindow
				{
					Segments = new List<RosterSegment>
					{
						Segment(Alpha, 1, 1, _now.AddDays(-3), 12), Segment(Alpha, 2, 1, _now.AddDays(-2), 12), Segment(Bravo, 3, 1, _now.AddDays(-1).AddHours(-13), 12)
					}
				});
		}

		private static RosterSegment Segment(string userId, int shiftDayId, int groupId, DateTime startsUtc, int hours, int shiftId = 10) => new RosterSegment
		{
			DepartmentId = Dept, UserId = userId, ShiftDayId = shiftDayId, ShiftId = shiftId, GroupId = groupId,
			StartsOnUtc = startsUtc, EndsOnUtc = startsUtc.AddHours(hours), State = RosterSegmentStates.Confirmed
		};

		private static ShiftDaySchedule Schedule(int shiftDayId, int shiftId, string name, int groupId, int roleId, int required, DateTime startsUtc) => new ShiftDaySchedule
		{
			Day = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = shiftId, Day = startsUtc.Date },
			Shift = new Shift
			{
				ShiftId = shiftId, DepartmentId = Dept, Name = name,
				Groups = new List<ShiftGroup> { new ShiftGroup { ShiftId = shiftId, DepartmentGroupId = groupId, Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = roleId, Required = required } } } }
			},
			StartsOnUtc = startsUtc, EndsOnUtc = startsUtc.AddHours(12)
		};

		private void ScheduleWorld()
		{
			var gapStart = _now.Date.AddDays(3).AddHours(7);
			var swapStart = gapStart.AddDays(2);
			_coverage.Setup(c => c.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftCoverageAccess { Enabled = true, AllGroups = true });
			_coverage.Setup(c => c.GetLookAheadAsync(Dept, Manager, 14, null, It.IsAny<CancellationToken>())).ReturnsAsync(new ShiftCoverageLookAhead
			{
				FromLocal = _now.Date, ToLocal = _now.Date.AddDays(13),
				Needs = new List<ShiftCoverageNeed>
				{
					new ShiftCoverageNeed
					{
						ShiftId = 10, ShiftName = "Engine A", ShiftDayId = 100, Day = gapStart.Date, StartsOnUtc = gapStart, EndsOnUtc = gapStart.AddHours(12),
						Kind = 0, GroupId = 1, GroupName = "Station 1", RoleId = 7, RoleName = "Firefighter", Required = 2, Filled = 1
					}
				},
				RoleNames = new Dictionary<int, string> { { 7, "Firefighter" } }
			});
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterWindow
				{
					Schedules = new List<ShiftDaySchedule>
					{
						Schedule(100, 10, "Engine A", 1, 7, 2, gapStart),
						Schedule(200, 20, "Engine B", 2, 7, 1, gapStart),
						Schedule(300, 10, "Engine A", 1, 7, 1, swapStart)
					},
					Segments = new List<RosterSegment>
					{
						Segment(OnDay, 100, 1, gapStart, 12),
						Segment(Move, 200, 2, gapStart, 12, 20), Segment(Stay, 200, 2, gapStart, 12, 20),
						Segment(Swap, 300, 1, swapStart, 12), Segment(Other, 300, 1, swapStart, 12)
					}
				});
			var everyone = new[] { OnDay, Move, Stay, Swap, Other, Fill, Leave, NoRole };
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string>(everyone, StringComparer.OrdinalIgnoreCase));
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonName>
			{
				Person(OnDay, "Olive", "Onday"), Person(Move, "Mia", "Move"), Person(Stay, "Stan", "Stay"), Person(Swap, "Sam", "Swap"),
				Person(Other, "Oscar", "Other"), Person(Fill, "Fiona", "Fill"), Person(Leave, "Liam", "Leave"), Person(NoRole, "Nora", "Norole")
			});
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(everyone.ToDictionary(u => u,
				u => new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = u == NoRole ? 8 : 7, DepartmentId = Dept, Name = u == NoRole ? "Driver" : "Firefighter" } }));
			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<MemberLeavePeriod> { new MemberLeavePeriod { DepartmentId = Dept, UserId = Leave } });
			_labor.Setup(l => l.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_labor.Setup(l => l.CheckAsync(It.IsAny<LaborRuleCheckInput>(), It.IsAny<CancellationToken>())).ReturnsAsync((LaborRuleCheckInput input, CancellationToken _) =>
				input.UserId == Other ? new LaborRuleCheckResult { IsBlocked = true, Findings = new List<LaborRuleFinding> { new LaborRuleFinding() } }
				: input.UserId == Swap ? new LaborRuleCheckResult { Findings = new List<LaborRuleFinding> { new LaborRuleFinding() } }
				: LaborRuleCheckResult.None);
			_vacancies.Setup(v => v.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_vacancies.Setup(v => v.GetAccessAsync(Dept, Manager)).ReturnsAsync(new VacancyAccess { Enabled = true, IsDepartmentAdmin = true });
			_vacancies.Setup(v => v.GetVacanciesAsync(Dept, Manager, It.IsAny<VacancyFilter>())).ReturnsAsync(new List<StaffingVacancy>
			{
				new StaffingVacancy { StaffingVacancyId = VacancyId, DepartmentId = Dept, ShiftDayId = 100, RoleId = 7, DepartmentGroupId = 1, Status = (int)VacancyStatuses.Open }
			});
		}

		private static PersonName Person(string userId, string first, string last) => new PersonName { UserId = userId, FirstName = first, LastName = last };

		private void ModelAnswers(string tool, object arguments) =>
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
				.Callback((LlmRequest r, CancellationToken _) => _sent.Add(r))
				.ReturnsAsync(new LlmResult(null, new[] { new LlmToolCall("t1", tool, JsonSerializer.Serialize(arguments)) }, 400, 60, "tool_calls"));

		private string Prompt() => string.Join("\n", _sent.SelectMany(r => r.Messages).Select(m => m.Content ?? string.Empty));

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task Gate_closed_when_the_flag_or_add_on_is_missing_and_nothing_is_read()
		{
			_enhanced.Setup(e => e.CanUseAsync(Dept, FeatureFlagKeys.AiScheduleAssistant)).ReturnsAsync(false);
			CallbackWorld();
			ScheduleWorld();

			(await _service.IsEnabledAsync(Dept)).Should().BeFalse();
			(await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en")).Error.Should().Be(ScheduleAssistantErrors.NotEntitled);
			(await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en")).Error.Should().Be(ScheduleAssistantErrors.NotEntitled);

			_vacancies.Verify(v => v.PreviewCampaignAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CampaignOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_coverage.Verify(c => c.GetLookAheadAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
			_admission.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Gate_asks_for_the_schedule_assistant_flag_and_fails_closed_on_error()
		{
			(await _service.IsEnabledAsync(Dept)).Should().BeTrue();
			_enhanced.Verify(e => e.CanUseAsync(Dept, "Ai.ScheduleAssistant"), Times.Once);

			_enhanced.Setup(e => e.CanUseAsync(Dept, FeatureFlagKeys.AiScheduleAssistant)).ThrowsAsync(new InvalidOperationException("billing down"));
			(await _service.IsEnabledAsync(Dept)).Should().BeFalse();
			(await _service.IsEnabledAsync(0)).Should().BeFalse();
		}

		[Test]
		public async Task Callback_needs_manage_vacancies()
		{
			CallbackWorld();
			_vacancies.Setup(v => v.GetAccessAsync(Dept, Manager)).ReturnsAsync(new VacancyAccess { Enabled = true, IsMember = true });

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.Error.Should().Be(ScheduleAssistantErrors.NotAllowed);
			_vacancies.Verify(v => v.PreviewCampaignAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CampaignOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Callback_refuses_a_vacancy_with_a_running_campaign()
		{
			CallbackWorld();
			_vacancies.Setup(v => v.PreviewCampaignAsync(Dept, VacancyId, It.IsAny<CampaignOptions>(), Manager, It.IsAny<CancellationToken>()))
				.ReturnsAsync(VacancyOutcome<CampaignPreview>.Fail(VacancyErrors.CampaignRunning));

			(await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en")).Error.Should().Be(ScheduleAssistantErrors.CampaignRunning);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- callback assistant

		[Test]
		public async Task Callback_prompt_carries_keys_and_facts_but_no_names_or_user_ids()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C1", reason = "Available for the whole window." } } });

			await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			_sent.Should().HaveCount(1);
			var prompt = Prompt();
			prompt.Should().Contain("[C1]").And.Contain("[C2]").And.Contain("[C3]");
			foreach (var name in new[] { "Alice", "Anders", "Bob", "Brown", "Cara", "Chen", "Dan", "Doe" })
				prompt.Should().NotContain(name);
			foreach (var id in new[] { Alpha, Bravo, Charlie, Delta, Manager, "ALPHA", "BRAVO", "CHARLIE", "DELTA" })
				prompt.Should().NotContainEquivalentOf(id);
			_sent[0].Model.Should().Be(AiConfig.Model);
			_sent[0].Tools.Should().ContainSingle(t => t.Name == AiScheduleAssistantPrompt.CallbackTool);
		}

		[Test]
		public async Task Callback_applies_the_model_order_drops_invented_keys_and_maps_reasons_to_names()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new
			{
				order = new object[]
				{
					new { key = "C3", reason = "C3 has 0 hours on duty in the last 14 days." },
					new { key = "C9", reason = "Not shown." },
					new { key = "Z1", reason = "Not a key." },
					new { key = "C1", reason = "Available for the whole window and in the seat's group." },
					new { key = "C3", reason = "Duplicate." }
				},
				message = "An open seat needs cover. Can you work it?"
			});

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.Error.Should().Be(ScheduleAssistantErrors.None);
			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted);
			draft.AiUsed.Should().BeTrue();
			draft.DroppedKeys.Should().Be(2);
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Charlie, Alpha, Bravo);
			draft.Shortlist.Select(c => c.Rank).Should().Equal(1, 2, 3);
			draft.Shortlist[0].AiReason.Should().Be("Cara Chen has 0 hours on duty in the last 14 days.");
			draft.Shortlist[1].AiReason.Should().Be("Available for the whole window and in the seat's group.");
			draft.Shortlist[2].AiReason.Should().BeNull();
			draft.Shortlist.Select(c => c.RecentHours).Should().Equal(0d, 24d, 12d);
			draft.DraftMessage.Should().Be("An open seat needs cover. Can you work it?");
			draft.EligibleCount.Should().Be(3);
			draft.SkippedCount.Should().Be(1);
			draft.Shortlist.Should().NotContain(c => c.UserId == Delta);
		}

		[Test]
		public async Task Callback_rejects_a_reason_with_an_unquoted_number_and_a_message_naming_a_key()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new
			{
				order = new[] { new { key = "C2", reason = "C2 worked 99 hours." } },
				message = "C1 should take this seat."
			});

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted);
			draft.Shortlist[0].UserId.Should().Be(Bravo);
			draft.Shortlist[0].AiReason.Should().BeNull();
			draft.DraftMessage.Should().BeNull();
		}

		[Test]
		public async Task Callback_falls_back_to_the_campaign_order_when_the_model_is_down_and_is_not_charged()
		{
			CallbackWorld();
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.Error.Should().Be(ScheduleAssistantErrors.None);
			draft.AiState.Should().Be(ScheduleAssistantAiStates.Unavailable);
			draft.AiUsed.Should().BeFalse();
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Alpha, Bravo, Charlie);
			draft.Shortlist.Should().OnlyContain(c => c.AiReason == null);
			draft.DraftMessage.Should().BeNull();
			_usage.Verify(u => u.CompleteAsync(_reservation, 0, "Unavailable", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Callback_falls_back_on_invalid_output()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C7", reason = "Invented." } } });

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.InvalidOutput);
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Alpha, Bravo, Charlie);
			_usage.Verify(u => u.CompleteAsync(_reservation, 460, "InvalidOutput", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Callback_without_a_configured_model_neither_meters_nor_calls_it()
		{
			AiConfig.Endpoint = null;
			CallbackWorld();

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Unconfigured);
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Alpha, Bravo, Charlie);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
			_admission.VerifyNoOtherCalls();
			_usage.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Callback_with_no_budget_left_shows_the_standard_order()
		{
			CallbackWorld();
			_usage.Setup(u => u.RemainingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(100);

			var draft = await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.BudgetExhausted);
			draft.Shortlist.Select(c => c.UserId).Should().Equal(Alpha, Bravo, Charlie);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
			_admission.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Callback_meters_the_exchange_under_the_schedule_assistant_feature()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C2", reason = "In the callback order." } } });

			await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			_usage.Verify(u => u.RemainingAsync(Dept, It.IsAny<DateTime>(), AiConfig.MonthlyTokenLimit, It.IsAny<CancellationToken>()), Times.Once);
			_admission.Verify(a => a.ReserveBackgroundAsync(Dept, "ScheduleAssistant", AdminAssistAskTiers.EnhancedAi, It.IsAny<DateTime>(),
				ScheduleAssistantService.ReservedTokens, AiConfig.MonthlyTokenLimit, It.IsAny<CancellationToken>(), It.IsAny<int?>()), Times.Once);
			_usage.Verify(u => u.CompleteAsync(_reservation, 460, "Answered", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Callback_never_commits()
		{
			CallbackWorld();
			ModelAnswers(AiScheduleAssistantPrompt.CallbackTool, new { order = new[] { new { key = "C1", reason = "First in the callback order." } } });

			await _service.DraftCallbackAsync(Dept, VacancyId, Manager, "en");

			_vacancies.Verify(v => v.IsEnabledAsync(Dept));
			_vacancies.Verify(v => v.GetAccessAsync(Dept, Manager));
			_vacancies.Verify(v => v.GetVacancyAsync(Dept, VacancyId, Manager));
			_vacancies.Verify(v => v.PreviewCampaignAsync(Dept, VacancyId, It.IsAny<CampaignOptions>(), Manager, It.IsAny<CancellationToken>()));
			_vacancies.VerifyNoOtherCalls();
			_vacancies.Verify(v => v.FillVacancyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<VacancyReasonCodes>(), It.IsAny<string>(),
				It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()), Times.Never);
			_vacancies.Verify(v => v.StartCampaignAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CampaignOptions>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()), Times.Never);
			_roster.Verify(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()));
			_roster.VerifyNoOtherCalls();
			_labor.VerifyNoOtherCalls();
			_leave.VerifyNoOtherCalls();
			_availability.VerifyNoOtherCalls();
		}

		// ---------------------------------------------------------------- schedule assistant

		[Test]
		public async Task Schedule_proposes_only_members_the_checks_allow_and_never_commits()
		{
			ScheduleWorld();
			ModelAnswers(AiScheduleAssistantPrompt.ScheduleTool, new { order = new[] { new { key = "P1", reason = "C1 is on duty at the same time." } } });

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.Error.Should().Be(ScheduleAssistantErrors.None);
			draft.GapsFound.Should().Be(1);
			draft.Gaps.Should().ContainSingle();
			var gap = draft.Gaps[0];
			gap.VacancyId.Should().Be(VacancyId);
			// Move-ups from the other group on duty at the same time (it stays covered), the swap whose labor check only warns, the qualified
			// off-duty fill. Not: the member already on the day, the blocked swap, the member on leave, the member without the role.
			gap.Proposals.Select(p => (p.Kind, p.UserId)).Should().BeEquivalentTo(new[]
			{
				(ScheduleProposalKinds.MoveUp, Move), (ScheduleProposalKinds.MoveUp, Stay), (ScheduleProposalKinds.Swap, Swap), (ScheduleProposalKinds.Fill, Fill)
			});
			gap.Proposals.Single(p => p.UserId == Swap).LaborWarning.Should().BeTrue();
			gap.Proposals.Single(p => p.UserId == Swap).SourceShiftDayId.Should().Be(300);
			gap.Proposals.Single(p => p.UserId == Move).SourceShiftDayId.Should().Be(200);
			gap.Proposals.Single(p => p.UserId == Fill).LaborWarning.Should().BeFalse();

			_coverage.Verify(c => c.GetAccessAsync(Dept, Manager));
			_coverage.Verify(c => c.GetLookAheadAsync(Dept, Manager, 14, null, It.IsAny<CancellationToken>()));
			_coverage.VerifyNoOtherCalls();
			_vacancies.Verify(v => v.IsEnabledAsync(Dept));
			_vacancies.Verify(v => v.GetAccessAsync(Dept, Manager));
			_vacancies.Verify(v => v.GetVacanciesAsync(Dept, Manager, It.IsAny<VacancyFilter>()));
			_vacancies.VerifyNoOtherCalls();
			_labor.Verify(l => l.IsEnabledAsync(Dept));
			_labor.Verify(l => l.CheckAsync(It.IsAny<LaborRuleCheckInput>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
			_labor.VerifyNoOtherCalls();
			_roster.Verify(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Once);
			_roster.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Schedule_prompt_has_no_names_or_ids_and_the_model_order_is_applied()
		{
			ScheduleWorld();
			ModelAnswers(AiScheduleAssistantPrompt.ScheduleTool, new
			{
				order = new object[]
				{
					new { key = "P4", reason = "C4 is off duty and the seat needs a qualified member." },
					new { key = "P99", reason = "Invented." },
					new { key = "P1", reason = "C1 is on duty at the same time." }
				}
			});

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			var prompt = Prompt();
			prompt.Should().Contain("[P1]").And.Contain("[G1]");
			foreach (var name in new[] { "Olive", "Onday", "Mia", "Stan", "Sam", "Oscar", "Fiona", "Liam", "Nora", "Norole" })
				prompt.Should().NotContain(name);
			foreach (var id in new[] { OnDay, Move, Stay, Swap, Other, Fill, Leave, NoRole, Manager })
				prompt.Should().NotContainEquivalentOf(id);

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Drafted);
			draft.DroppedKeys.Should().Be(1);
			var proposals = draft.Gaps[0].Proposals;
			proposals.Select(p => p.UserId).Should().Equal(Fill, Move, Stay, Swap);
			proposals.Select(p => p.Rank).Should().Equal(1, 2, 3, 4);
			proposals[0].AiReason.Should().Be("Fiona Fill is off duty and the seat needs a qualified member.");
			proposals[1].AiReason.Should().Be("Mia Move is on duty at the same time.");
			proposals[2].AiReason.Should().BeNull();
		}

		[Test]
		public async Task Schedule_falls_back_to_the_deterministic_order_when_the_model_is_down()
		{
			ScheduleWorld();
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new LlmUnavailableException());

			var draft = await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en");

			draft.AiState.Should().Be(ScheduleAssistantAiStates.Unavailable);
			draft.Gaps[0].Proposals.Select(p => p.UserId).Should().Equal(Move, Stay, Swap, Fill);
			draft.Gaps[0].Proposals.Should().OnlyContain(p => p.AiReason == null);
		}

		[Test]
		public async Task Schedule_needs_the_coverage_scope_and_a_readable_roster()
		{
			ScheduleWorld();
			_coverage.Setup(c => c.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftCoverageAccess { Enabled = true });
			(await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en")).Error.Should().Be(ScheduleAssistantErrors.NotAllowed);

			_coverage.Setup(c => c.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftCoverageAccess { Enabled = false });
			(await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en")).Error.Should().Be(ScheduleAssistantErrors.Disabled);

			_coverage.Setup(c => c.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftCoverageAccess { Enabled = true, AllGroups = true });
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(Dept, new TimeoutException()));
			(await _service.DraftScheduleAsync(Dept, Manager, 14, null, "en")).Error.Should().Be(ScheduleAssistantErrors.RosterUnavailable);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- pure rules

		[Test]
		public void CanSpare_needs_a_role_requirement_on_record_and_the_others_to_cover_it()
		{
			var schedule = Schedule(1, 1, "A", 5, 7, 1, DateTime.UtcNow);
			var roles = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase) { { "a", new HashSet<int> { 7 } }, { "b", new HashSet<int> { 7 } }, { "c", new HashSet<int> { 8 } } };

			ScheduleAssistantRules.CanSpare(schedule, 5, "a", new[] { "a", "b" }, roles).Should().BeTrue();
			ScheduleAssistantRules.CanSpare(schedule, 5, "a", new[] { "a", "c" }, roles).Should().BeFalse();
			ScheduleAssistantRules.CanSpare(schedule, 6, "a", new[] { "a", "b" }, roles).Should().BeFalse("a group with no requirement on record never spares anyone");
		}

		[Test]
		public void HoursOnDuty_counts_overlaps_once_clips_to_the_window_and_skips_pending_segments()
		{
			var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
			var to = from.AddDays(14);
			var segments = new List<RosterSegment>
			{
				Segment("a", 1, 1, from.AddHours(-6), 12),
				Segment("a", 2, 1, from.AddDays(1), 12), Segment("a", 3, 1, from.AddDays(1).AddHours(6), 12),
				new RosterSegment { UserId = "b", StartsOnUtc = from.AddDays(2), EndsOnUtc = from.AddDays(2).AddHours(10), State = RosterSegmentStates.Pending }
			};

			var hours = ScheduleAssistantRules.HoursOnDuty(segments, from, to);

			hours["A"].Should().Be(6 + 18);
			hours.ContainsKey("b").Should().BeFalse();
		}

		[Test]
		public void ApplyOrder_puts_named_known_keys_first_and_keeps_the_rest_in_order()
		{
			var items = new[] { "C1", "C2", "C3", "C4" };

			ScheduleAssistantRules.ApplyOrder(items, new[] { "C3", "C9", "C1", "C3" }, x => x).Should().Equal("C3", "C1", "C2", "C4");
			ScheduleAssistantRules.ApplyOrder(items, null, x => x).Should().Equal(items);
		}

		[Test]
		public void ClampDays_bounds_the_look_ahead()
		{
			ScheduleAssistantRules.ClampDays(null).Should().Be(ScheduleAssistantRules.DefaultDays);
			ScheduleAssistantRules.ClampDays(0).Should().Be(1);
			ScheduleAssistantRules.ClampDays(90).Should().Be(ScheduleAssistantRules.MaxDays);
		}
	}
}
