using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.LaborRules;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Controllers.Version3.Models.Shifts;
using Resgrid.Web.Services.Models.v4.Shifts;
using ShiftsApiController = Resgrid.Web.Services.Controllers.v4.ShiftsController;
using ShiftsWebController = Resgrid.Web.Areas.User.Controllers.ShiftsController;

namespace Resgrid.Tests.Shifts
{
	/// <summary>Shared pieces of the labor rule gate tests: gates with one member's findings.</summary>
	internal static class LaborRuleGates
	{
		public const int DepartmentId = 42;
		public const string Me = "11111111-1111-1111-1111-111111111111";
		public const string Colleague = "22222222-2222-2222-2222-222222222222";

		public static LaborRuleCheckInput Input(string userId, int shiftDayId, LaborRulePoints point) => new LaborRuleCheckInput
		{
			DepartmentId = DepartmentId, UserId = userId, Point = point, ShiftDayId = shiftDayId, SubjectKind = "ShiftDay", SubjectId = shiftDayId.ToString(),
			StartsOnUtc = new DateTime(2030, 1, 10, 11, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2030, 1, 11, 4, 0, 0, DateTimeKind.Utc)
		};

		public static LaborRuleGate Gate(LaborRuleCheckInput input, LaborRuleSeverities severity, LaborRuleGateOutcomes outcome, string reason = null, bool canOverride = false)
		{
			var findings = new List<LaborRuleFinding>
			{
				new LaborRuleFinding
				{
					LaborRuleSetId = 100, RuleSetVersion = 2, LaborRuleId = 500, Kind = (int)LaborRuleKinds.MaxShiftLength, Severity = (int)severity,
					Measured = 17m, Limit = 16m, WindowStartUtc = input.StartsOnUtc, WindowEndUtc = input.EndsOnUtc
				}
			};
			return new LaborRuleGate
			{
				Reason = reason,
				Items = new List<LaborRuleGateItem>
				{
					new LaborRuleGateItem { Input = input, Result = LaborRuleEvaluator.ToResult(findings), Outcome = outcome, CanOverride = canOverride }
				}
			};
		}
	}

	/// <summary>
	/// Shifts SM4 labor rules in front of the web sign-up, assignment and trade pick: a reason is asked for on the check page (which posts
	/// the action again), a block is refused there, warnings go ahead with the findings in the page's message, and a reason given records
	/// the override after the action succeeded.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class LaborRuleWebGateTests
	{
		private const int DepartmentId = LaborRuleGates.DepartmentId;
		private const string Me = LaborRuleGates.Me;
		private const string Colleague = LaborRuleGates.Colleague;

		private IHttpContextAccessor _previousAccessor;
		private DefaultHttpContext _http;
		private Mock<IShiftsService> _shifts;
		private Mock<IDepartmentsService> _departments;
		private Mock<IAuthorizationService> _authorization;
		private Mock<ILaborRulesService> _labor;
		private ShiftsWebController _controller;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "Test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			_shifts = new Mock<IShiftsService>();
			_departments = new Mock<IDepartmentsService>();
			_authorization = new Mock<IAuthorizationService>();
			_labor = new Mock<ILaborRulesService>();
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(new ShiftManagementScope { AllGroups = true });
			_departments.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = Me, FirstName = "Me", LastName = "Myself" },
				new PersonName { UserId = Colleague, FirstName = "Col", LastName = "League" }
			});

			var shift = new Shift
			{
				ShiftId = 5, DepartmentId = DepartmentId, Name = "A Shift", StartTime = "06:00", EndTime = "23:00",
				Groups = new List<ShiftGroup> { new ShiftGroup { ShiftGroupId = 910, DepartmentGroupId = 10, Roles = new List<ShiftGroupRole>() } },
				Personnel = new List<ShiftPerson>(),
				Days = new List<ShiftDay> { new ShiftDay { ShiftDayId = 70, ShiftId = 5, Day = new DateTime(2030, 1, 10) } }
			};
			_shifts.Setup(x => x.GetShiftByIdAsync(5)).ReturnsAsync(shift);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5, Day = new DateTime(2030, 1, 10) });
			_shifts.Setup(x => x.SignupUserForShiftDayAsync(70, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup { ShiftSignupId = 300 }));
			_shifts.Setup(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup { ShiftSignupId = 301 }));

			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts>>();
			strings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var deskStrings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.DispatcherDesk.DispatcherDesk>>();
			deskStrings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			_controller = new ShiftsWebController(_shifts.Object, Mock.Of<IDepartmentGroupsService>(), _departments.Object, Mock.Of<IPersonnelRolesService>(),
				Mock.Of<IEventAggregator>(), Mock.Of<IDepartmentSettingsService>(), _authorization.Object, Mock.Of<IWorkShiftsService>(), Mock.Of<IShiftStaffingService>(),
				Mock.Of<IUnitsService>(), strings.Object, Mock.Of<IShiftDispatchersService>(), Mock.Of<IDispatchAccessService>(), Mock.Of<IDispatcherPresenceService>(),
				Mock.Of<IDispatcherDeskConfigService>(), deskStrings.Object, _labor.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http },
				TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>()),
				Url = Mock.Of<IUrlHelper>()
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private LaborRuleCheckInput Expect(string userId, LaborRulePoints point, LaborRuleGate gate, string reason = null)
		{
			var input = LaborRuleGates.Input(userId, 70, point);
			var decision = gate ?? LaborRuleGate.Open;
			var result = new ShiftActionResult<ShiftSignup>
			{
				LaborGate = decision, RecordedOverrides = decision.RecordsOverride ? 1 : 0,
				Error = decision.Proceeds ? ShiftActionErrors.None : ShiftActionErrors.NotAllowed,
				Item = decision.Proceeds ? new ShiftSignup { ShiftSignupId = point == LaborRulePoints.SignUp ? 300 : 301 } : null
			};
			if (point == LaborRulePoints.SignUp)
				_shifts.Setup(x => x.SignupUserForShiftDayAsync(70, 10, userId, It.IsAny<CancellationToken>(), reason)).ReturnsAsync(result);
			else
				_shifts.Setup(x => x.AssignUserToShiftDayAsync(70, userId, 10, Me, It.IsAny<CancellationToken>(), reason)).ReturnsAsync(result);
			return input;
		}

		private void PostReason(string reason)
		{
			_http.Request.ContentType = "application/x-www-form-urlencoded";
			_http.Request.Form = new FormCollection(new Dictionary<string, StringValues> { [LaborRuleFormat.ReasonField] = reason });
		}

		private string Message => _controller.TempData["ShiftsMessage"] as string;

		private string MessageType => _controller.TempData["ShiftsMessageType"] as string;

		[Test]
		public async Task A_sign_up_that_needs_a_reason_shows_the_check_page_and_signs_up_nobody()
		{
			var input = LaborRuleGates.Input(Me, 70, LaborRulePoints.SignUp);
			Expect(Me, LaborRulePoints.SignUp, LaborRuleGates.Gate(input, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.ReasonRequired));

			var result = await _controller.ShiftDaySignup(70, 10, CancellationToken.None);

			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("LaborRuleConfirm");
			var model = view.Model.Should().BeOfType<LaborRuleConfirmView>().Subject;
			model.Action.Should().Be("ShiftDaySignup");
			model.Outcome.Should().Be(LaborRuleGateOutcomes.ReasonRequired);
			model.Fields.Should().Contain(new KeyValuePair<string, string>("shiftDayId", "70")).And.Contain(new KeyValuePair<string, string>("groupId", "10"));
			model.Findings.Lines.Should().ContainSingle();
			_shifts.Verify(x => x.SignupUserForShiftDayAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_labor.Verify(x => x.CompleteGateAsync(It.IsAny<LaborRuleGate>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_sign_up_posted_again_with_a_reason_goes_ahead_and_records_the_override()
		{
			PostReason("Covering the storm");
			var input = LaborRuleGates.Input(Me, 70, LaborRulePoints.SignUp);
			var gate = LaborRuleGates.Gate(input, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.Proceed, "Covering the storm");
			Expect(Me, LaborRulePoints.SignUp, gate, "Covering the storm");
			_labor.Setup(x => x.CompleteGateAsync(gate, Me, It.IsAny<CancellationToken>())).ReturnsAsync(1);

			var result = await _controller.ShiftDaySignup(70, 10, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("SignupSuccess");
			_shifts.Verify(x => x.SignupUserForShiftDayAsync(70, 10, Me, It.IsAny<CancellationToken>(), "Covering the storm"), Times.Once);
			_labor.Verify(x => x.CompleteGateAsync(gate, Me, It.IsAny<CancellationToken>()), Times.Never);
			Message.Should().StartWith(Resgrid.Localization.Areas.User.LaborRules.LaborRulesText.Get("FlashOverride"));
			MessageType.Should().Be("warning");
		}

		[Test]
		public async Task A_blocked_assignment_shows_the_refusal_and_assigns_nobody()
		{
			var input = LaborRuleGates.Input(Colleague, 70, LaborRulePoints.Assign);
			Expect(Colleague, LaborRulePoints.Assign, LaborRuleGates.Gate(input, LaborRuleSeverities.Block, LaborRuleGateOutcomes.Blocked));

			var result = await _controller.AssignToShiftDay(70, Colleague, 10, CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<LaborRuleConfirmView>().Subject;
			model.Action.Should().Be("AssignToShiftDay");
			model.Outcome.Should().Be(LaborRuleGateOutcomes.Blocked);
			model.IsOverride.Should().BeFalse();
			model.Fields.Should().Contain(new KeyValuePair<string, string>("userId", Colleague));
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task An_assignment_with_warnings_goes_ahead_and_shows_them()
		{
			var input = LaborRuleGates.Input(Colleague, 70, LaborRulePoints.Assign);
			var gate = LaborRuleGates.Gate(input, LaborRuleSeverities.Warn, LaborRuleGateOutcomes.Proceed);
			Expect(Colleague, LaborRulePoints.Assign, gate);

			var result = await _controller.AssignToShiftDay(70, Colleague, 10, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ViewShift");
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			Message.Should().StartWith("PersonAddedToDay").And.Contain(LaborRuleFormat.Explain(gate.Findings.Single()));
			MessageType.Should().Be("warning");
		}

		[Test]
		public async Task With_labor_rules_off_the_actions_run_as_before()
		{
			// BuildShiftDayInputAsync gives null while the flag is off.
			var result = await _controller.ShiftDaySignup(70, 10, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("SignupSuccess");
			_labor.Verify(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			Message.Should().BeNull();
		}

		[Test]
		public async Task A_trade_pick_that_needs_a_reason_shows_the_check_page_and_picks_nothing()
		{
			var trade = new ShiftSignupTrade
			{
				ShiftSignupTradeId = 60, SourceShiftSignupId = 500,
				SourceShiftSignup = new ShiftSignup
				{
					ShiftSignupId = 500, ShiftId = 5, UserId = Me, ShiftDay = new DateTime(2030, 1, 10),
					Shift = new Shift { ShiftId = 5, DepartmentId = DepartmentId, Name = "A" }
				},
				Users = new List<ShiftSignupTradeUser> { new ShiftSignupTradeUser { UserId = Colleague, Offered = true } }
			};
			_shifts.Setup(x => x.GetShiftTradeByIdAsync(60)).ReturnsAsync(trade);
			var input = LaborRuleGates.Input(Colleague, 70, LaborRulePoints.Trade);
			_labor.Setup(x => x.BuildTradeInputsAsync(trade, Colleague, null, It.IsAny<CancellationToken>())).ReturnsAsync(new List<LaborRuleCheckInput> { input });
			_labor.Setup(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), Me, null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(LaborRuleGates.Gate(input, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.ReasonRequired));

			var result = await _controller.FinishTrade(new FinishTradeView { Trade = new ShiftSignupTrade { ShiftSignupTradeId = 60 } }, Colleague, null, CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<LaborRuleConfirmView>().Subject;
			model.Action.Should().Be("FinishTrade");
			model.Fields.Should().Contain(new KeyValuePair<string, string>("acceptedUserId", Colleague));
			_shifts.Verify(x => x.PickTradeOfferAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}

	/// <summary>
	/// Shifts SM4 labor rules in front of the v4 sign-up and assignment: requires_reason and labor_rule_blocked refuse with the findings,
	/// LaborRuleReason goes ahead, and the findings of a gate that went ahead ride the reply.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class LaborRuleApiGateTests
	{
		private const int DepartmentId = LaborRuleGates.DepartmentId;
		private const string Me = LaborRuleGates.Me;
		private const string Colleague = LaborRuleGates.Colleague;

		private Mock<IShiftsService> _shifts;
		private Mock<ILaborRulesService> _labor;
		private ShiftsApiController _controller;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_shifts = new Mock<IShiftsService>();
			_labor = new Mock<ILaborRulesService>();
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5, Day = new DateTime(2030, 1, 10) });
			_shifts.Setup(x => x.GetShiftByIdAsync(5)).ReturnsAsync(new Shift
			{
				ShiftId = 5, DepartmentId = DepartmentId, Name = "A", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 } }
			});
			_shifts.Setup(x => x.SignupUserForShiftDayAsync(70, It.IsAny<int?>(), Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup { ShiftSignupId = 300 }));
			_shifts.Setup(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup { ShiftSignupId = 301 }));
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(new ShiftManagementScope { AllGroups = true });

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_activity = new Activity("LaborRuleApiGateTests").Start();

			_controller = new ShiftsApiController(_shifts.Object, Mock.Of<IDepartmentsService>(), Mock.Of<IPersonnelRolesService>(),
				Mock.Of<IDepartmentGroupsService>(), authorization.Object, Mock.Of<IShiftStaffingService>(), Mock.Of<IWorkShiftsService>(),
				Mock.Of<IDepartmentSettingsService>(), Mock.Of<IUnitsService>(), Mock.Of<ICertificationService>(), Mock.Of<Resgrid.Model.Services.IRosterService>(), _labor.Object, Mock.Of<Resgrid.Model.Providers.IEventAggregator>(), Mock.Of<Resgrid.Model.Services.IShiftPositionsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private LaborRuleCheckInput Expect(string userId, LaborRulePoints point, Func<LaborRuleCheckInput, LaborRuleGate> gate, string reason = null)
		{
			var input = LaborRuleGates.Input(userId, 70, point);
			var decision = gate(input) ?? LaborRuleGate.Open;
			var result = new ShiftActionResult<ShiftSignup>
			{
				LaborGate = decision, RecordedOverrides = decision.RecordsOverride ? 1 : 0,
				Error = decision.Proceeds ? ShiftActionErrors.None : ShiftActionErrors.NotAllowed,
				Item = decision.Proceeds ? new ShiftSignup { ShiftSignupId = point == LaborRulePoints.SignUp ? 300 : 301 } : null
			};
			if (point == LaborRulePoints.SignUp)
				_shifts.Setup(x => x.SignupUserForShiftDayAsync(70, 10, userId, It.IsAny<CancellationToken>(), reason)).ReturnsAsync(result);
			else
				_shifts.Setup(x => x.AssignUserToShiftDayAsync(70, userId, 10, Me, It.IsAny<CancellationToken>(), reason)).ReturnsAsync(result);
			return input;
		}

		[Test]
		public async Task A_sign_up_needing_a_reason_is_refused_with_requires_reason_and_the_findings()
		{
			Expect(Me, LaborRulePoints.SignUp, i => LaborRuleGates.Gate(i, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.ReasonRequired));

			var reply = (await _controller.SignupForShiftDay(new ShiftDaySignupInput { ShiftDayId = 70, GroupId = 10 }, CancellationToken.None)).Value;

			reply.ErrorCode.Should().Be("requires_reason");
			reply.RequiresReason.Should().BeTrue();
			reply.LaborRuleFindings.Should().ContainSingle().Which.Should().Match<Resgrid.Web.Services.Models.v4.LaborRules.LaborRuleFindingData>(f =>
				f.UserId == Me && f.Kind == (int)LaborRuleKinds.MaxShiftLength && f.Measured == 17m && f.Limit == 16m && !string.IsNullOrEmpty(f.Message));
			_shifts.Verify(x => x.SignupUserForShiftDayAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task A_sign_up_with_the_reason_goes_ahead_and_records_the_override()
		{
			Expect(Me, LaborRulePoints.SignUp, i => LaborRuleGates.Gate(i, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.Proceed, "Storm"), "Storm");

			var reply = (await _controller.SignupForShiftDay(new ShiftDaySignupInput { ShiftDayId = 70, GroupId = 10, LaborRuleReason = "Storm" }, CancellationToken.None)).Value;

			reply.Id.Should().Be("300");
			reply.ErrorCode.Should().BeNullOrEmpty();
			reply.LaborRuleFindings.Should().ContainSingle();
			_shifts.Verify(x => x.SignupUserForShiftDayAsync(70, 10, Me, It.IsAny<CancellationToken>(), "Storm"), Times.Once);
		}

		[Test]
		public async Task A_blocked_assignment_is_refused_with_labor_rule_blocked()
		{
			Expect(Colleague, LaborRulePoints.Assign, i => LaborRuleGates.Gate(i, LaborRuleSeverities.Block, LaborRuleGateOutcomes.Blocked));

			var reply = (await _controller.AssignToShiftDay(new AssignToShiftDayInput { ShiftDayId = 70, UserId = Colleague, GroupId = 10 }, CancellationToken.None)).Value;

			reply.ErrorCode.Should().Be("labor_rule_blocked");
			reply.RequiresReason.Should().BeFalse();
			reply.LaborRuleFindings.Should().ContainSingle().Which.Severity.Should().Be((int)LaborRuleSeverities.Block);
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task An_assignment_with_warnings_goes_ahead_with_the_findings_on_the_reply()
		{
			Expect(Colleague, LaborRulePoints.Assign, i => LaborRuleGates.Gate(i, LaborRuleSeverities.Warn, LaborRuleGateOutcomes.Proceed));

			var reply = (await _controller.AssignToShiftDay(new AssignToShiftDayInput { ShiftDayId = 70, UserId = Colleague, GroupId = 10 }, CancellationToken.None)).Value;

			reply.Id.Should().Be("301");
			reply.ErrorCode.Should().BeNullOrEmpty();
			reply.LaborRuleFindings.Should().ContainSingle().Which.Severity.Should().Be((int)LaborRuleSeverities.Warn);
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public void The_error_codes_name_the_outcome()
		{
			var input = LaborRuleGates.Input(Me, 70, LaborRulePoints.SignUp);
			ShiftsApiController.LaborRuleErrorCode(LaborRuleGates.Gate(input, LaborRuleSeverities.Block, LaborRuleGateOutcomes.Blocked)).Should().Be("labor_rule_blocked");
			ShiftsApiController.LaborRuleErrorCode(LaborRuleGates.Gate(input, LaborRuleSeverities.RequireReason, LaborRuleGateOutcomes.ReasonRequired)).Should().Be("requires_reason");
			ShiftsApiController.LaborRuleErrorCode(LaborRuleGate.Open).Should().BeEmpty();
		}
	}
}
