using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority on v4 (shifts plan §4.16, SM8; contract sm8-shift-bids-v4-contract.md): real MVC routing, binding
	/// and the controller's exception filter around a mocked <see cref="IShiftBidService"/> (which owns every gate). Each endpoint reaches the
	/// service with the caller as the actor and answers the envelope; a pick carries its idempotency key and the bidder a manager picks for; the
	/// manager commands carry their round, bidder, pick and rank ids; a refusal is its status with type <c>shift_bids_{code}</c> and the code,
	/// and SlotsFull names the full days.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ShiftBidsApiTests
	{
		private const string Route = "/api/v4/ShiftBids/";
		private const int DepartmentId = 77;
		private const string Member = "member-1";
		private const string RoundId = "4c7e2a1b-9d3f-4e60-8a1b-2c3d4e5f6a7b";
		private Mock<IShiftBidService> _bids;

		[SetUp]
		public void SetUp()
		{
			_bids = new Mock<IShiftBidService>();
		}

		private static BidderView Bidder(ShiftBidderStates state, int picksMade = 0) => new BidderView
		{
			BidderId = "bidder-1", UserId = Member, Name = "Pat Member", Position = 3, State = state, PicksMade = picksMade, PicksRemaining = 2 - picksMade, Revision = 4
		};

		private static WorkforceBidRound Round(ShiftBidRoundStatuses status) => new WorkforceBidRound
		{
			Id = RoundId, DepartmentId = DepartmentId, Name = "2027 vacation, round 1", Kind = (int)ShiftBidRoundKinds.Vacation, Status = (int)status, Revision = 2
		};

		[Test]
		public async Task Access_and_my_rounds_reach_the_service_as_the_caller_and_answer_the_envelope()
		{
			var actors = new List<ShiftBidActor>();
			_bids.Setup(s => s.GetAccessAsync(It.IsAny<ShiftBidActor>())).Callback<ShiftBidActor>(actors.Add)
				.ReturnsAsync(new ShiftBidModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HoldsManagePermission = true });
			_bids.Setup(s => s.GetMyRoundsAsync(It.IsAny<ShiftBidActor>())).Callback<ShiftBidActor>(actors.Add).ReturnsAsync(new List<BidRoundSummaryView>
			{
				new BidRoundSummaryView { RoundId = RoundId, Name = "2027 vacation, round 1", Status = ShiftBidRoundStatuses.Running, IsBidder = true, MyTurn = true, MyState = ShiftBidderStates.OnTurn },
				new BidRoundSummaryView { RoundId = "round-2", Name = "2027 shifts", Kind = ShiftBidRoundKinds.ShiftAssignment, IsBidder = true, MyState = ShiftBidderStates.Waiting }
			});

			await WithServer(async client =>
			{
				var access = await client.GetAsync(Route + "GetAccess");
				await Success(access);
				access.Headers.CacheControl?.NoStore.Should().BeTrue();
				var accessBody = await Body(access);
				Prop(accessBody, "ContractVersion").Value<int>().Should().Be(1);
				Prop(accessBody, "Data")["Offered"].Value<bool>().Should().BeTrue();
				Prop(accessBody, "Data")["CanRunRounds"].Value<bool>().Should().BeTrue();

				var mine = await client.GetAsync(Route + "GetMyRounds");
				await Success(mine);
				var mineBody = await Body(mine);
				Prop(mineBody, "PageSize").Value<int>().Should().Be(2);
				var rounds = (JArray)Prop(mineBody, "Data");
				rounds[0]["RoundId"].Value<string>().Should().Be(RoundId);
				rounds[0]["MyTurn"].Value<bool>().Should().BeTrue();
				rounds[0]["MyState"].Value<int>().Should().Be((int)ShiftBidderStates.OnTurn, "enums travel as numbers");
				rounds[1]["Kind"].Value<int>().Should().Be((int)ShiftBidRoundKinds.ShiftAssignment);
			});

			actors.Should().HaveCount(2).And.OnlyContain(a => a.DepartmentId == DepartmentId && a.UserId == Member);
		}

		[Test]
		public async Task The_turn_reaches_the_service_with_its_round()
		{
			_bids.Setup(s => s.GetTurnAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(new BidTurnView
			{
				Round = Round(ShiftBidRoundStatuses.Running), Me = Bidder(ShiftBidderStates.OnTurn), MyTurn = true, AheadOfMe = 0,
				FullDays = new List<DateTime> { new DateTime(2027, 7, 4) }
			});

			await WithServer(async client =>
			{
				var response = await client.GetAsync(Route + "GetTurn/" + RoundId);
				await Success(response);
				var data = Prop(await Body(response), "Data");
				data["MyTurn"].Value<bool>().Should().BeTrue();
				data["Round"]["Id"].Value<string>().Should().Be(RoundId);
				data["Me"]["State"].Value<int>().Should().Be((int)ShiftBidderStates.OnTurn);
				data["FullDays"].Should().HaveCount(1);
			});

			_bids.Verify(s => s.GetTurnAsync(It.Is<ShiftBidActor>(a => a.UserId == Member && a.DepartmentId == DepartmentId), RoundId), Times.Once);
		}

		[Test]
		public async Task A_vacation_pick_carries_its_dates_and_request_id_and_answers_the_pick_result()
		{
			var inputs = new List<BidPickInput>();
			_bids.Setup(s => s.PickAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidPickInput>())).Callback<ShiftBidActor, BidPickInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(new BidPickResult
				{
					Pick = new BidPickView { PickId = "pick-1", Sequence = 1, BidderId = "bidder-1", UserId = Member, Kind = ShiftBidPickKinds.Pick, StartDate = new DateTime(2027, 7, 1), EndDate = new DateTime(2027, 7, 7) },
					Bidder = Bidder(ShiftBidderStates.OnTurn, 1), LaborWarnings = 2
				});

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "Pick", Json(new
				{
					RoundId, StartDate = "2027-07-01", EndDate = "2027-07-07", RequestId = "9f1c0e2a-6b7d-4c3e-8f90-1a2b3c4d5e6f"
				}));
				await Success(response);
				var data = Prop(await Body(response), "Data");
				data["Pick"]["PickId"].Value<string>().Should().Be("pick-1");
				data["Bidder"]["PicksMade"].Value<int>().Should().Be(1);
				data["LaborWarnings"].Value<int>().Should().Be(2);
			});

			inputs.Should().ContainSingle();
			inputs[0].RoundId.Should().Be(RoundId);
			inputs[0].StartDate.Should().Be(new DateTime(2027, 7, 1));
			inputs[0].EndDate.Should().Be(new DateTime(2027, 7, 7));
			inputs[0].OptionId.Should().BeNull();
			inputs[0].OnBehalfOfUserId.Should().BeNull("a member picks for themself");
			inputs[0].RequestId.Should().Be("9f1c0e2a-6b7d-4c3e-8f90-1a2b3c4d5e6f");
		}

		[Test]
		public async Task A_managers_pick_and_finish_on_a_bidders_behalf_carry_the_bidder()
		{
			var picks = new List<BidPickInput>();
			_bids.Setup(s => s.PickAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidPickInput>())).Callback<ShiftBidActor, BidPickInput>((_, input) => picks.Add(input))
				.ReturnsAsync(new BidPickResult { Pick = new BidPickView { PickId = "pick-2", OnBehalf = true }, Bidder = Bidder(ShiftBidderStates.OnTurn, 1) });
			_bids.Setup(s => s.FinishTurnAsync(It.IsAny<ShiftBidActor>(), RoundId, "member-2")).ReturnsAsync(Bidder(ShiftBidderStates.Done, 1));
			_bids.Setup(s => s.FinishTurnAsync(It.IsAny<ShiftBidActor>(), RoundId, null)).ReturnsAsync(Bidder(ShiftBidderStates.Done));

			await WithServer(async client =>
			{
				await Success(await client.PostAsync(Route + "Pick", Json(new { RoundId, OptionId = "option-3", OnBehalfOfUserId = "member-2", RequestId = "req-2" })));
				var finished = await client.PostAsync(Route + "FinishTurn", Json(new { RoundId, OnBehalfOfUserId = "member-2" }));
				await Success(finished);
				Prop(await Body(finished), "Data")["State"].Value<int>().Should().Be((int)ShiftBidderStates.Done);
				await Success(await client.PostAsync(Route + "FinishTurn", Json(new { RoundId, OnBehalfOfUserId = " " })));
			});

			picks.Should().ContainSingle(p => p.RoundId == RoundId && p.OptionId == "option-3" && p.OnBehalfOfUserId == "member-2" && p.RequestId == "req-2"
			                                   && p.StartDate == null && p.EndDate == null);
			_bids.Verify(s => s.FinishTurnAsync(It.Is<ShiftBidActor>(a => a.UserId == Member), RoundId, "member-2"), Times.Once);
			_bids.Verify(s => s.FinishTurnAsync(It.IsAny<ShiftBidActor>(), RoundId, null), Times.Once, "a blank bidder is the caller's own turn");
		}

		[TestCase(404, ShiftBidCodes.Unavailable)]
		[TestCase(402, ShiftBidCodes.WorkforceProRequired)]
		[TestCase(403, ShiftBidCodes.MembershipRequired)]
		[TestCase(409, ShiftBidCodes.NotYourTurn)]
		[TestCase(409, ShiftBidCodes.NoPicksLeft)]
		[TestCase(400, ShiftBidCodes.TooLong)]
		[TestCase(409, ShiftBidCodes.Overlaps)]
		[TestCase(409, ShiftBidCodes.LaborRuleBlocked)]
		public async Task A_refused_pick_is_its_status_with_the_code(int status, string code)
		{
			_bids.Setup(s => s.PickAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidPickInput>())).ThrowsAsync(new ShiftBidException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "Pick", Json(new { RoundId, StartDate = "2027-07-01", EndDate = "2027-07-21" }));

				((int)response.StatusCode).Should().Be(status);
				response.Headers.CacheControl?.NoStore.Should().BeTrue();
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("shift_bids_" + code);
				Prop(body, "title").Value<string>().Should().Be(code);
				Prop(body, "status").Value<int>().Should().Be(status);
				body.GetValue("fullDays", StringComparison.OrdinalIgnoreCase).Should().BeNull("only SlotsFull names full days");
			});
		}

		[Test]
		public async Task Slots_full_names_the_full_days_as_local_dates()
		{
			_bids.Setup(s => s.PickAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidPickInput>()))
				.ThrowsAsync(new ShiftBidException(409, ShiftBidCodes.SlotsFull, new[] { new DateTime(2027, 7, 4), new DateTime(2027, 7, 5) }));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "Pick", Json(new { RoundId, StartDate = "2027-07-01", EndDate = "2027-07-07" }));

				((int)response.StatusCode).Should().Be(409);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(ShiftBidCodes.SlotsFull);
				Prop(body, "type").Value<string>().Should().Be("shift_bids_SlotsFull");
				Prop(body, "fullDays").Values<string>().Should().Equal("2027-07-04", "2027-07-05");
			});
		}

		[TestCase("Pick", "{\"StartDate\":\"2027-07-01\",\"EndDate\":\"2027-07-07\"}")]
		[TestCase("FinishTurn", "{\"OnBehalfOfUserId\":\"member-2\"}")]
		[TestCase("SkipBidder", "{\"RoundId\":\"" + RoundId + "\"}")]
		[TestCase("ExtendTurn", "{\"RoundId\":\"" + RoundId + "\",\"BidderId\":\"bidder-1\"}")]
		[TestCase("VoidPick", "{\"RoundId\":\"" + RoundId + "\"}")]
		[TestCase("SaveSeniority", "{\"ListNumber\":4}")]
		[TestCase("SaveRound", "")]
		[TestCase("Pick", "{\"RoundId\":")]
		public async Task A_command_without_its_ids_or_with_a_broken_body_is_invalid_before_the_service(string action, string body)
		{
			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + action, new StringContent(body, Encoding.UTF8, "application/json"));

				((int)response.StatusCode).Should().Be(400);
				var problem = await Body(response);
				Prop(problem, "code").Value<string>().Should().Be(ShiftBidCodes.InvalidInput);
				Prop(problem, "type").Value<string>().Should().Be("shift_bids_InvalidInput");
			});

			_bids.VerifyNoOtherCalls();
		}

		[Test]
		public async Task The_round_lifecycle_commands_reach_the_service_with_their_round()
		{
			_bids.Setup(s => s.OpenRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(Round(ShiftBidRoundStatuses.Running));
			_bids.Setup(s => s.PauseRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(Round(ShiftBidRoundStatuses.Paused));
			_bids.Setup(s => s.ResumeRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(Round(ShiftBidRoundStatuses.Running));
			_bids.Setup(s => s.CloseRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(Round(ShiftBidRoundStatuses.Closed));
			_bids.Setup(s => s.CancelRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(Round(ShiftBidRoundStatuses.Cancelled));

			await WithServer(async client =>
			{
				foreach (var (action, status) in new[]
				         {
					         ("OpenRound", ShiftBidRoundStatuses.Running), ("PauseRound", ShiftBidRoundStatuses.Paused), ("ResumeRound", ShiftBidRoundStatuses.Running),
					         ("CloseRound", ShiftBidRoundStatuses.Closed), ("CancelRound", ShiftBidRoundStatuses.Cancelled)
				         })
				{
					var response = await client.PostAsync(Route + action + "/" + RoundId, null);
					await Success(response);
					var data = Prop(await Body(response), "Data");
					data["Id"].Value<string>().Should().Be(RoundId);
					data["Status"].Value<int>().Should().Be((int)status, action);
				}
			});

			_bids.Verify(s => s.OpenRoundAsync(It.Is<ShiftBidActor>(a => a.UserId == Member), RoundId), Times.Once);
			_bids.Verify(s => s.PauseRoundAsync(It.IsAny<ShiftBidActor>(), RoundId), Times.Once);
			_bids.Verify(s => s.ResumeRoundAsync(It.IsAny<ShiftBidActor>(), RoundId), Times.Once);
			_bids.Verify(s => s.CloseRoundAsync(It.IsAny<ShiftBidActor>(), RoundId), Times.Once);
			_bids.Verify(s => s.CancelRoundAsync(It.IsAny<ShiftBidActor>(), RoundId), Times.Once);
		}

		[Test]
		public async Task Rounds_round_and_draft_deletion_reach_the_service()
		{
			_bids.Setup(s => s.GetRoundsAsync(It.IsAny<ShiftBidActor>(), It.IsAny<bool>())).ReturnsAsync(new List<BidRoundSummaryView> { new BidRoundSummaryView { RoundId = RoundId } });
			_bids.Setup(s => s.GetRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(new BidRoundView
			{
				Round = Round(ShiftBidRoundStatuses.Draft), OrderIsPreview = true, CanManage = true, Bidders = new List<BidderView> { Bidder(ShiftBidderStates.Waiting) }
			});

			await WithServer(async client =>
			{
				var all = await client.GetAsync(Route + "GetRounds");
				await Success(all);
				Prop(await Body(all), "PageSize").Value<int>().Should().Be(1);
				await Success(await client.GetAsync(Route + "GetRounds?includeFinished=false"));
				var round = await client.GetAsync(Route + "GetRound/" + RoundId);
				await Success(round);
				var data = Prop(await Body(round), "Data");
				data["OrderIsPreview"].Value<bool>().Should().BeTrue();
				data["Bidders"][0]["BidderId"].Value<string>().Should().Be("bidder-1");
				var deleted = await client.PostAsync(Route + "DeleteDraft/" + RoundId, null);
				await Success(deleted);
				Prop(await Body(deleted), "Data").Value<bool>().Should().BeTrue();
			});

			_bids.Verify(s => s.GetRoundsAsync(It.IsAny<ShiftBidActor>(), true), Times.Once, "finished rounds are included by default");
			_bids.Verify(s => s.GetRoundsAsync(It.IsAny<ShiftBidActor>(), false), Times.Once);
			_bids.Verify(s => s.DeleteDraftAsync(It.Is<ShiftBidActor>(a => a.UserId == Member && a.DepartmentId == DepartmentId), RoundId), Times.Once);
		}

		[Test]
		public async Task Saving_a_round_passes_its_setup_through_with_utc_times_and_local_dates()
		{
			var inputs = new List<BidRoundInput>();
			_bids.Setup(s => s.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>())).Callback<ShiftBidActor, BidRoundInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(Round(ShiftBidRoundStatuses.Draft));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "SaveRound", Json(new
				{
					Name = "2027 vacation, round 1", Kind = (int)ShiftBidRoundKinds.Vacation, AudienceKind = (int)ShiftBidAudienceKinds.Groups, AudienceIds = new[] { 12, 14 },
					OpensOn = "2026-12-15T14:00:00Z", ClosesOn = "2026-12-31T23:00:00Z", TurnMinutes = 720, PicksPerMember = 2,
					PeriodStart = "2027-01-01", PeriodEnd = "2027-12-31", TimeOffTypeId = 5, MaxDaysPerPick = 10, SlotLimitPerDay = 2, Options = (object)null
				}));
				await Success(response);
				Prop(await Body(response), "Data")["Id"].Value<string>().Should().Be(RoundId);
			});

			inputs.Should().ContainSingle();
			var saved = inputs[0];
			saved.RoundId.Should().BeNull("an empty round id creates a round");
			saved.Name.Should().Be("2027 vacation, round 1");
			saved.Kind.Should().Be(ShiftBidRoundKinds.Vacation);
			saved.AudienceKind.Should().Be(ShiftBidAudienceKinds.Groups);
			saved.AudienceIds.Should().Equal(12, 14);
			saved.OpensOn.Should().Be(new DateTime(2026, 12, 15, 14, 0, 0, DateTimeKind.Utc));
			saved.OpensOn.Value.Kind.Should().Be(DateTimeKind.Utc);
			saved.ClosesOn.Should().Be(new DateTime(2026, 12, 31, 23, 0, 0, DateTimeKind.Utc));
			saved.TurnMinutes.Should().Be(720);
			saved.PicksPerMember.Should().Be(2);
			saved.PeriodStart.Should().Be(new DateTime(2027, 1, 1));
			saved.PeriodEnd.Should().Be(new DateTime(2027, 12, 31));
			saved.TimeOffTypeId.Should().Be(5);
			saved.MaxDaysPerPick.Should().Be(10);
			saved.SlotLimitPerDay.Should().Be(2);
			saved.Options.Should().NotBeNull().And.BeEmpty("a null option list reaches the service empty");
		}

		[Test]
		public async Task Skip_extend_and_void_reach_the_service_with_their_bidder_and_pick()
		{
			_bids.Setup(s => s.SkipBidderAsync(It.IsAny<ShiftBidActor>(), RoundId, "bidder-1")).ReturnsAsync(Bidder(ShiftBidderStates.Skipped));
			_bids.Setup(s => s.ExtendTurnAsync(It.IsAny<ShiftBidActor>(), RoundId, "bidder-1", 90)).ReturnsAsync(Bidder(ShiftBidderStates.OnTurn));
			_bids.Setup(s => s.VoidPickAsync(It.IsAny<ShiftBidActor>(), RoundId, "pick-1"))
				.ReturnsAsync(new BidPickView { PickId = "pick-9", Kind = ShiftBidPickKinds.Void, Reason = ShiftBidReasons.VoidedByManager, VoidsPickId = "pick-1" });

			await WithServer(async client =>
			{
				var skipped = await client.PostAsync(Route + "SkipBidder", Json(new { RoundId, BidderId = "bidder-1" }));
				await Success(skipped);
				Prop(await Body(skipped), "Data")["State"].Value<int>().Should().Be((int)ShiftBidderStates.Skipped);
				await Success(await client.PostAsync(Route + "ExtendTurn", Json(new { RoundId, BidderId = "bidder-1", Minutes = 90 })));
				var voided = await client.PostAsync(Route + "VoidPick", Json(new { RoundId, PickId = "pick-1" }));
				await Success(voided);
				var data = Prop(await Body(voided), "Data");
				data["VoidsPickId"].Value<string>().Should().Be("pick-1");
				data["Reason"].Value<int>().Should().Be((int)ShiftBidReasons.VoidedByManager);
			});

			_bids.Verify(s => s.SkipBidderAsync(It.Is<ShiftBidActor>(a => a.UserId == Member), RoundId, "bidder-1"), Times.Once);
			_bids.Verify(s => s.ExtendTurnAsync(It.IsAny<ShiftBidActor>(), RoundId, "bidder-1", 90), Times.Once);
			_bids.Verify(s => s.VoidPickAsync(It.IsAny<ShiftBidActor>(), RoundId, "pick-1"), Times.Once);
		}

		[TestCase(403, ShiftBidCodes.SeatRequired)]
		[TestCase(403, ShiftBidCodes.PermissionRequired)]
		[TestCase(409, ShiftBidCodes.CannotVoid)]
		public async Task A_refused_void_is_its_status_with_the_code(int status, string code)
		{
			_bids.Setup(s => s.VoidPickAsync(It.IsAny<ShiftBidActor>(), RoundId, "pick-1")).ThrowsAsync(new ShiftBidException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "VoidPick", Json(new { RoundId, PickId = "pick-1" }));

				((int)response.StatusCode).Should().Be(status);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("shift_bids_" + code);
			});
		}

		[Test]
		public async Task The_seniority_list_and_its_edits_reach_the_service()
		{
			var edits = new List<SeniorityEditInput>();
			var policies = new List<SeniorityPolicyInput>();
			var ranks = new List<RankInput>();
			_bids.Setup(s => s.GetSeniorityListAsync(It.IsAny<ShiftBidActor>())).ReturnsAsync(new SeniorityListView
			{
				DefaultFromEmployment = true, TieBreaks = new List<SeniorityTieBreaks> { SeniorityTieBreaks.EmploymentStart },
				Members = new List<SeniorityMemberView> { new SeniorityMemberView { Name = "Pat Member", Standing = new SeniorityStanding { UserId = Member, Position = 1 } } }
			});
			_bids.Setup(s => s.SaveSeniorityAsync(It.IsAny<ShiftBidActor>(), It.IsAny<SeniorityEditInput>())).Callback<ShiftBidActor, SeniorityEditInput>((_, i) => edits.Add(i))
				.ReturnsAsync(new SeniorityMemberView { Name = "Sam Member", Revision = 3, Standing = new SeniorityStanding { UserId = "member-2", Position = 2 } });
			_bids.Setup(s => s.SaveSeniorityPolicyAsync(It.IsAny<ShiftBidActor>(), It.IsAny<SeniorityPolicyInput>())).Callback<ShiftBidActor, SeniorityPolicyInput>((_, i) => policies.Add(i))
				.Returns(Task.CompletedTask);
			_bids.Setup(s => s.SaveRankAsync(It.IsAny<ShiftBidActor>(), It.IsAny<RankInput>())).Callback<ShiftBidActor, RankInput>((_, i) => ranks.Add(i))
				.ReturnsAsync(new SeniorityRankView { RankId = 8, Name = "Captain", SortOrder = 1 });

			await WithServer(async client =>
			{
				var list = await client.GetAsync(Route + "GetSeniority");
				await Success(list);
				Prop(await Body(list), "Data")["Members"][0]["Standing"]["UserId"].Value<string>().Should().Be(Member);

				var saved = await client.PostAsync(Route + "SaveSeniority", Json(new { UserId = "member-2", SeniorityDate = "2014-03-17", ListNumber = 12, RankId = 0 }));
				await Success(saved);
				Prop(await Body(saved), "Data")["Standing"]["Position"].Value<int>().Should().Be(2);

				var policy = await client.PostAsync(Route + "SaveSeniorityPolicy", Json(new { DefaultFromEmployment = false, TieBreaks = new[] { (int)SeniorityTieBreaks.EmploymentStart, (int)SeniorityTieBreaks.ListNumber } }));
				await Success(policy);
				Prop(await Body(policy), "Data").Value<bool>().Should().BeTrue();

				var rank = await client.PostAsync(Route + "SaveRank", Json(new { Name = "Captain", Code = "CPT", SortOrder = 1 }));
				await Success(rank);
				Prop(await Body(rank), "Data")["RankId"].Value<int>().Should().Be(8);

				var deleted = await client.PostAsync(Route + "DeleteRank/8", null);
				await Success(deleted);
				Prop(await Body(deleted), "Data").Value<bool>().Should().BeTrue();
			});

			edits.Should().ContainSingle(e => e.UserId == "member-2" && e.SeniorityDate == new DateTime(2014, 3, 17) && e.ListNumber == 12 && e.RankId == null);
			policies.Should().ContainSingle(p => !p.DefaultFromEmployment && p.TieBreaks.SequenceEqual(new[] { SeniorityTieBreaks.EmploymentStart, SeniorityTieBreaks.ListNumber }));
			ranks.Should().ContainSingle(r => r.RankId == null && r.Name == "Captain" && r.Code == "CPT" && r.SortOrder == 1);
			_bids.Verify(s => s.DeleteRankAsync(It.Is<ShiftBidActor>(a => a.UserId == Member && a.DepartmentId == DepartmentId), 8), Times.Once);
		}

		[Test]
		public async Task An_unauthenticated_caller_never_reaches_the_service()
		{
			await WithServer(async client =>
			{
				client.DefaultRequestHeaders.Remove("Test-Member");
				var response = await client.GetAsync(Route + "GetMyRounds");

				((int)response.StatusCode).Should().Be(401);
			});

			_bids.VerifyNoOtherCalls();
		}

		private static StringContent Json(object value) => new StringContent(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json");
		private static async Task<JObject> Body(HttpResponseMessage response) => JObject.Parse(await response.Content.ReadAsStringAsync());
		private static JToken Prop(JObject body, string name) => body.GetValue(name, StringComparison.OrdinalIgnoreCase) ?? throw new AssertionException($"'{name}' missing from {body}");
		private static async Task Success(HttpResponseMessage response) => response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

		private async Task WithServer(Func<HttpClient, Task> test)
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor();
			builder.Services.AddLocalization();
			builder.Services.AddApiVersioning();
			const string scheme = OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
			builder.Services.AddAuthentication(scheme).AddScheme<AuthenticationSchemeOptions, TestAuthentication>(scheme, _ => { });
			builder.Services.AddAuthorization(options => options.AddPolicy(ResgridResources.Department_View,
				policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View)));
			builder.Services.AddControllers(options => Resgrid.Web.Services.Filters.MutationCancellationTokenBinderProvider.Register(options))
				.AddApplicationPart(typeof(ShiftBidsController).Assembly)
				.AddNewtonsoftJson(o => o.SerializerSettings.ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver());
			builder.Services.AddSingleton(_bids.Object);

			await using var app = builder.Build();
			var previous = ApiClaims._httpContextAccessor;
			ApiClaims._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.UseRouting();
			app.UseAuthentication();
			app.UseAuthorization();
			app.MapControllers();
			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
				client.DefaultRequestHeaders.Add("Test-Member", Member);
				await test(client);
			}
			finally
			{
				await app.StopAsync();
				ApiClaims._httpContextAccessor = previous;
			}
		}

		private sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
		{
			public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }

			protected override Task<AuthenticateResult> HandleAuthenticateAsync()
			{
				if (!Request.Headers.TryGetValue("Test-Member", out var user))
					return Task.FromResult(AuthenticateResult.NoResult());
				var claims = new List<Claim>
				{
					new Claim(ClaimTypes.PrimarySid, user.ToString()), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View)
				};
				return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
			}
		}
	}
}
