using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.CallbackLists;
using Resgrid.Web.Services.Models.v4.Vacancies;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant v4 surface: refusals map to the Workforce Pro HTTP codes, the member routes return the caller's own
	/// rows only (never another member's place or charges, never an offer token), the metrics routes check the list read right first, a
	/// posting bid answers as a success, the member's offers carry their campaign's mode and batch, and the rights fail closed.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallbackListsApiControllerTests
	{
		private const int DepartmentId = 41;
		private const string UserId = "member-1";
		private const string OtherUserId = "member-2";

		private DefaultHttpContext _httpContext;

		[SetUp]
		public void SetUp()
		{
			_httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			// Write actions stamp the caller's IP on the actor; production requests always carry one.
			_httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _httpContext };
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private CallbackListsController Lists(Mock<ICallbackListService> lists, Mock<IHiringMetricsService> metrics = null) =>
			new CallbackListsController(lists.Object, (metrics ?? new Mock<IHiringMetricsService>()).Object, Mock.Of<IShiftsService>(),
				Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};

		private static Mock<ICallbackListService> Offered(bool offered = true, bool permission = false)
		{
			var lists = new Mock<ICallbackListService>();
			lists.Setup(x => x.GetAccessAsync(DepartmentId, It.IsAny<string>()))
				.ReturnsAsync((int _, string user) => new CallbackListAccess
				{
					Offered = offered,
					Licensed = offered,
					IsMember = user != null,
					HoldsSeat = user != null,
					HasPermission = user != null && permission
				});
			return lists;
		}

		private static int StatusOf(IActionResult result) => result is ObjectResult o ? o.StatusCode ?? 200 : result is StatusCodeResult s ? s.StatusCode : 200;

		private static string CodeOf(IActionResult result) =>
			(result as ObjectResult)?.Value is ProblemDetails problem && problem.Extensions.TryGetValue("code", out var code) ? code as string : null;

		[TestCase(HiringErrors.Unavailable, StatusCodes.Status404NotFound, "unavailable")]
		[TestCase(HiringErrors.NotFound, StatusCodes.Status404NotFound, "not_found")]
		[TestCase(HiringErrors.WorkforceProRequired, StatusCodes.Status402PaymentRequired, "workforce_pro_required")]
		[TestCase(HiringErrors.SeatRequired, StatusCodes.Status403Forbidden, "seat_required")]
		[TestCase(HiringErrors.NotAllowed, StatusCodes.Status403Forbidden, "not_allowed")]
		[TestCase(HiringErrors.Conflict, StatusCodes.Status409Conflict, "conflict")]
		[TestCase(HiringErrors.InvalidName, StatusCodes.Status400BadRequest, "invalid_name")]
		public async Task SaveList_refusals_map_to_the_workforce_pro_http_codes(HiringErrors error, int status, string code)
		{
			var lists = Offered();
			lists.Setup(x => x.SaveListAsync(DepartmentId, It.IsAny<CallbackListInput>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(HiringOutcome<CallbackList>.Fail(error));

			var result = (await Lists(lists).SaveList(new SaveCallbackListInput { Name = "Overtime" }, CancellationToken.None)).Result;

			StatusOf(result).Should().Be(status);
			CodeOf(result).Should().Be(code);
		}

		[Test]
		public async Task SaveList_invalid_policy_carries_the_policy_error_names()
		{
			var lists = Offered();
			lists.Setup(x => x.SaveListAsync(DepartmentId, It.IsAny<CallbackListInput>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(HiringOutcome<CallbackList>.Invalid(new[] { CallbackPolicyErrors.NoFillKind, CallbackPolicyErrors.ResetMonthOutOfRange }));

			var result = (await Lists(lists).SaveList(new SaveCallbackListInput { Name = "Overtime", Policy = new CallbackListPolicyData() }, CancellationToken.None)).Result;

			StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
			var problem = (ProblemDetails)((ObjectResult)result).Value;
			problem.Extensions["code"].Should().Be("invalid_policy");
			((IEnumerable<string>)problem.Extensions["errors"]).Should().BeEquivalentTo("NoFillKind", "ResetMonthOutOfRange");
		}

		[Test]
		public async Task GetMyLists_is_not_found_while_the_hiring_assistant_is_not_offered()
		{
			var lists = Offered(offered: false);

			var result = (await Lists(lists).GetMyLists(CancellationToken.None)).Result;

			StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
			lists.Verify(x => x.GetMyListsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task GetMyLists_returns_only_the_callers_own_rows_and_marks_voided_charges()
		{
			var lists = Offered();
			lists.Setup(x => x.GetMyListsAsync(DepartmentId, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(new List<MyCallbackPosition>
			{
				new MyCallbackPosition
				{
					CallbackListId = 7,
					ListName = "Voluntary OT",
					Style = (int)CallbackListStyles.HoursBased,
					Position = 3,
					RankedMembers = 12,
					Hours = 16m,
					Charges = new List<CallbackListCharge>
					{
						new CallbackListCharge { CallbackListChargeId = 102, DepartmentId = DepartmentId, CallbackListId = 7, UserId = UserId, Kind = (int)CallbackChargeKinds.Correction,
							Flags = (int)CallbackChargeFlags.Void, CorrectsChargeId = 101, OccurredUtc = DateTime.UtcNow },
						new CallbackListCharge { CallbackListChargeId = 101, DepartmentId = DepartmentId, CallbackListId = 7, UserId = UserId, Kind = (int)CallbackChargeKinds.Declined,
							Hours = 12m, Moves = true, OccurredUtc = DateTime.UtcNow.AddDays(-1) },
						// Never shown, whatever the service hands back: another member's row, and a row of another department.
						new CallbackListCharge { CallbackListChargeId = 103, DepartmentId = DepartmentId, CallbackListId = 7, UserId = OtherUserId, Kind = (int)CallbackChargeKinds.Accepted,
							Hours = 24m, OccurredUtc = DateTime.UtcNow },
						new CallbackListCharge { CallbackListChargeId = 104, DepartmentId = DepartmentId + 1, CallbackListId = 7, UserId = UserId, Kind = (int)CallbackChargeKinds.Accepted,
							Hours = 24m, OccurredUtc = DateTime.UtcNow }
					}
				}
			});

			var result = (await Lists(lists).GetMyLists(CancellationToken.None)).Result;

			var data = ((CallbackListsApiResult<List<MyCallbackPositionData>>)((OkObjectResult)result).Value).Data;
			data.Should().ContainSingle();
			data[0].Position.Should().Be(3);
			data[0].RankedMembers.Should().Be(12);
			data[0].StyleName.Should().Be("HoursBased");
			data[0].Charges.Select(c => c.CallbackListChargeId).Should().BeEquivalentTo(new[] { 102, 101 });
			var declined = data[0].Charges.Single(c => c.CallbackListChargeId == 101);
			declined.IsVoided.Should().BeTrue();
			declined.IsCorrected.Should().BeTrue();
			declined.KindName.Should().Be("Declined");
			typeof(MyCallbackChargeData).GetProperty("ActorUserId").Should().BeNull("a member's charge view carries no actor");
			typeof(MyCallbackPositionData).GetProperties().Select(p => p.Name).Should().NotContain(new[] { "Ranking", "Others", "Members" });
		}

		[Test]
		public async Task GetMyOfferHistory_drops_rows_and_offers_that_are_not_the_callers()
		{
			var lists = Offered();
			var vacancy = new StaffingVacancy { StaffingVacancyId = 5, DepartmentId = DepartmentId, StartsOnUtc = DateTime.UtcNow.AddDays(2), EndsOnUtc = DateTime.UtcNow.AddDays(2).AddHours(12) };
			lists.Setup(x => x.GetMyOfferHistoryAsync(DepartmentId, UserId, 50)).ReturnsAsync(new List<MyOfferHistoryItem>
			{
				new MyOfferHistoryItem
				{
					ListName = "Voluntary OT",
					Vacancy = vacancy,
					Offer = new VacancyOffer { VacancyOfferId = 9, DepartmentId = DepartmentId, UserId = UserId, Status = (int)VacancyOfferStatuses.Declined, ListRank = 2, Token = "secret" },
					Charge = new CallbackListCharge { CallbackListChargeId = 11, DepartmentId = DepartmentId, CallbackListId = 7, UserId = UserId, Kind = (int)CallbackChargeKinds.Declined, Hours = 12m }
				},
				new MyOfferHistoryItem
				{
					ListName = "Voluntary OT",
					Vacancy = vacancy,
					Offer = new VacancyOffer { VacancyOfferId = 10, DepartmentId = DepartmentId, UserId = OtherUserId, Status = (int)VacancyOfferStatuses.Accepted, ListRank = 1 },
					Charge = new CallbackListCharge { CallbackListChargeId = 12, DepartmentId = DepartmentId, CallbackListId = 7, UserId = OtherUserId, Kind = (int)CallbackChargeKinds.Accepted }
				},
				// The caller's own charge with someone else's offer attached: the charge shows, the offer does not.
				new MyOfferHistoryItem
				{
					ListName = "Voluntary OT",
					Vacancy = vacancy,
					Offer = new VacancyOffer { VacancyOfferId = 13, DepartmentId = DepartmentId, UserId = OtherUserId, Status = (int)VacancyOfferStatuses.Accepted, ListRank = 1 },
					Charge = new CallbackListCharge { CallbackListChargeId = 14, DepartmentId = DepartmentId, CallbackListId = 7, UserId = UserId, Kind = (int)CallbackChargeKinds.Skipped }
				}
			});

			var result = (await Lists(lists).GetMyOfferHistory()).Result;

			var data = ((CallbackListsApiResult<List<MyOfferHistoryData>>)((OkObjectResult)result).Value).Data;
			data.Select(d => d.CallbackListChargeId).Should().BeEquivalentTo(new[] { 11, 14 });
			data.Single(d => d.CallbackListChargeId == 11).ListRank.Should().Be(2);
			data.Single(d => d.CallbackListChargeId == 11).OfferStatusName.Should().Be("Declined");
			var foreign = data.Single(d => d.CallbackListChargeId == 14);
			foreign.VacancyOfferId.Should().BeNull();
			foreign.ListRank.Should().BeNull();
			typeof(MyOfferHistoryData).GetProperty("Token").Should().BeNull("an offer history row never carries an offer token");
		}

		[Test]
		public async Task Metrics_check_the_list_read_right_before_reading()
		{
			var lists = Offered(permission: false);
			var metrics = new Mock<IHiringMetricsService>();

			var fill = (await Lists(lists, metrics).GetFillMetrics()).Result;
			var equalization = (await Lists(lists, metrics).GetEqualization(7)).Result;

			StatusOf(fill).Should().Be(StatusCodes.Status403Forbidden);
			StatusOf(equalization).Should().Be(StatusCodes.Status403Forbidden);
			metrics.Verify(x => x.GetFillMetricsAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
			metrics.Verify(x => x.GetEqualizationAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Metrics_are_read_for_a_list_manager()
		{
			var lists = Offered(permission: true);
			var metrics = new Mock<IHiringMetricsService>();
			metrics.Setup(x => x.GetFillMetricsAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new HiringFillMetrics { Filled = 3, Unfilled = 1, FillRate = 0.75m });

			var result = (await Lists(lists, metrics).GetFillMetrics()).Result;

			var data = ((CallbackListsApiResult<HiringFillMetricsData>)((OkObjectResult)result).Value).Data;
			data.Filled.Should().Be(3);
			data.FillRate.Should().Be(0.75m);
		}

		private VacanciesController Vacancies(Mock<IVacancyService> vacancies) =>
			new VacanciesController(vacancies.Object, Mock.Of<IShiftsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>(),
				Mock.Of<IDepartmentsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};

		[Test]
		public async Task RespondToOffer_a_posting_bid_answers_as_a_success()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			vacancies.Setup(x => x.RespondAsync(DepartmentId, 9, UserId, true, OutreachResponseChannels.Api, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new OfferResponseResult { Outcome = OfferResponseOutcomes.BidRecorded, StaffingVacancyId = 5 });

			var result = (await Vacancies(vacancies).RespondToOffer(new RespondToOfferInput { VacancyOfferId = 9, Accept = true }, CancellationToken.None)).Result;

			var body = (RespondToOfferResult)((OkObjectResult)result).Value;
			body.Data.Outcome.Should().Be("bid_recorded");
			body.Status.Should().Be("success");
		}

		[Test]
		public async Task GetMyOffers_carries_the_campaign_mode_batch_and_the_callers_own_list_place()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			var close = DateTime.UtcNow.AddHours(4);
			var campaign = new VacancyCampaign
			{
				VacancyCampaignId = 3,
				DepartmentId = DepartmentId,
				Mode = (int)VacancyCampaignModes.Posting,
				BatchKey = "batch-1",
				PostingClosesOnUtc = close
			};
			vacancies.Setup(x => x.GetMyOffersAsync(DepartmentId, UserId)).ReturnsAsync(new List<MyVacancyOffer>
			{
				new MyVacancyOffer
				{
					Offer = new VacancyOffer { VacancyOfferId = 9, VacancyCampaignId = 3, DepartmentId = DepartmentId, UserId = UserId, Status = (int)VacancyOfferStatuses.Bid, ListRank = 4,
						Token = "0123456789abcdef0123456789abcdef" },
					Vacancy = new StaffingVacancy { StaffingVacancyId = 5, DepartmentId = DepartmentId },
					Campaign = campaign
				},
				new MyVacancyOffer
				{
					Offer = new VacancyOffer { VacancyOfferId = 10, VacancyCampaignId = 3, DepartmentId = DepartmentId, UserId = OtherUserId, Status = (int)VacancyOfferStatuses.Sent },
					Vacancy = new StaffingVacancy { StaffingVacancyId = 5, DepartmentId = DepartmentId }
				}
			});
			var result = (await Vacancies(vacancies).GetMyOffers()).Result;

			var data = ((GetMyOffersResult)((OkObjectResult)result).Value).Data;
			data.Should().ContainSingle();
			data[0].Status.Should().Be((int)VacancyOfferStatuses.Bid);
			data[0].Mode.Should().Be((int)VacancyCampaignModes.Posting);
			data[0].BatchKey.Should().Be("batch-1");
			data[0].PostingClosesOnUtc.Should().Be(close);
			data[0].ListRank.Should().Be(4);
		}

		[Test]
		public async Task ForceHire_refusal_answers_the_hiring_code_in_the_envelope()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			vacancies.Setup(x => x.ForceHireAsync(It.Is<ForcedHireRequest>(r => r.DepartmentId == DepartmentId && r.StaffingVacancyId == 5), It.IsAny<VacancyActor>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(HiringOutcome<Resgrid.Model.Hiring.ForcedHireResult>.Fail(HiringErrors.NotAllowed));

			var result = (await Vacancies(vacancies).ForceHire(new ForcedHireInput { StaffingVacancyId = 5 }, CancellationToken.None)).Result;

			var body = (ForcedHireActionResult)((OkObjectResult)result).Value;
			body.Data.Success.Should().BeFalse();
			body.Data.Error.Should().Be("not_allowed");
			body.Status.Should().Be("failure");
		}

		[Test]
		public async Task Rights_carry_the_hiring_assistant_flags_and_fail_closed()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, Code = "ABCD", Name = "Station 9" });
			departments.Setup(x => x.GetDepartmentMemberAsync(UserId, DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { UserId = UserId, DepartmentId = DepartmentId });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetRolesForUserAsync(UserId, DepartmentId)).ReturnsAsync(new List<PersonnelRole>());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = UserId, FirstName = "Kelly", LastName = "Severide" });

			SecurityController Security(ICallbackListService hiring) =>
				new SecurityController(departments.Object, Mock.Of<IDepartmentGroupsService>(), Mock.Of<IPermissionsService>(), roles.Object, profiles.Object,
					Mock.Of<INovuProvider>(), Mock.Of<IDepartmentTasksService>(), Mock.Of<ITimeOffService>(), Mock.Of<IShiftTradeLedgerService>(), Mock.Of<IRecallService>(),
					Mock.Of<IVacancyService>(), null, hiring)
				{
					ControllerContext = new ControllerContext { HttpContext = _httpContext }
				};

			var lapsed = new Mock<ICallbackListService>();
			lapsed.Setup(x => x.GetAccessAsync(DepartmentId, UserId)).ReturnsAsync(new CallbackListAccess { Offered = true, Licensed = false, HoldsSeat = true, HasPermission = true });
			var rights = (await Security(lapsed.Object).GetCurrentUsersRights()).Value.Data;
			rights.HiringAssistantOffered.Should().BeTrue();
			rights.HiringAssistantLicensed.Should().BeFalse();
			rights.CanViewCallbackLists.Should().BeTrue("lists stay readable after a lapse");
			rights.CanManageCallbackLists.Should().BeFalse("writes need the add-on in force");

			var failing = new Mock<ICallbackListService>();
			failing.Setup(x => x.GetAccessAsync(DepartmentId, UserId)).ThrowsAsync(new InvalidOperationException("boom"));
			var closed = (await Security(failing.Object).GetCurrentUsersRights()).Value.Data;
			closed.HiringAssistantOffered.Should().BeFalse();
			closed.CanViewCallbackLists.Should().BeFalse();
			closed.CanManageCallbackLists.Should().BeFalse();
		}
	}
}
