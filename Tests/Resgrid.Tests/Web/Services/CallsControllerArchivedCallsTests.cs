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
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Mocks;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Calls;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 SaveArchivedCall, for the Dispatch app: adding a call that already happened after the fact (the web app's Add
	/// Archived Call). An archived call is saved closed and its dispatch list is a record only: nobody is paged. Also the
	/// closed time and closer on a converted call, which the archive list shows.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallsControllerArchivedCallsTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "dispatcher-1";
		private const string TimeZoneName = "Eastern Standard Time";

		private Mock<ICallsService> _callsService;
		private Mock<IAuthorizationService> _authorizationService;
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IDepartmentGroupsService> _groupsService;
		private Mock<IPersonnelRolesService> _rolesService;
		private Mock<IUnitsService> _unitsService;
		private Mock<IQueueService> _queueService;
		private Mock<IEventAggregator> _events;
		private Mock<IWeatherAlertService> _weather;
		private Mock<ICallDispatchStatusService> _dispatchStatuses;
		private Mock<IDispatchRecommendationService> _recommendations;
		private Mock<IUserDefinedFieldsService> _customFields;
		private Mock<IProtectedWriteService> _protectedWriteService;
		private Mock<IDepartmentSettingsService> _departmentSettings;
		private Mock<IProtocolsService> _protocols;
		private Mock<IContactsService> _contacts;
		private MockInboundEmailReceiptsRepository _receipts;
		private List<Call> _saved;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_saved = new List<Call>();
			_receipts = new MockInboundEmailReceiptsRepository();

			_callsService = new Mock<ICallsService>();
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 900 + _saved.Count;
						_saved.Add(call);
					}

					return call;
				});
			_callsService.Setup(x => x.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int id, bool _) => _saved.Find(c => c.CallId == id));
			_callsService.Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call call, bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, bool i, bool j) => call);
			_callsService.Setup(x => x.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());

			_authorizationService = new Mock<IAuthorizationService>();
			_authorizationService.Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(true);

			_departmentsService = new Mock<IDepartmentsService>();
			_departmentsService.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "responder-1" },
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "responder-2" },
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "disabled-1", IsDisabled = true }
			});

			_groupsService = new Mock<IDepartmentGroupsService>();
			_groupsService.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 5, DepartmentId = DepartmentId, Name = "Station 1" } });
			_rolesService = new Mock<IPersonnelRolesService>();
			_rolesService.Setup(x => x.GetAllRolesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 7, DepartmentId = DepartmentId, Name = "Medic" } });
			_unitsService = new Mock<IUnitsService>();
			_unitsService.Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<Unit> { new Unit { UnitId = 3, DepartmentId = DepartmentId, Name = "Engine 1" } });

			_queueService = new Mock<IQueueService>();
			_events = new Mock<IEventAggregator>();
			_weather = new Mock<IWeatherAlertService>();
			_dispatchStatuses = new Mock<ICallDispatchStatusService>();
			_recommendations = new Mock<IDispatchRecommendationService>();
			_customFields = new Mock<IUserDefinedFieldsService>();
			_departmentSettings = new Mock<IDepartmentSettingsService>();
			_protocols = new Mock<IProtocolsService>();
			_contacts = new Mock<IContactsService>();

			// Unprotected department: every write goes through unchanged.
			_protectedWriteService = new Mock<IProtectedWriteService>();
			_protectedWriteService.Setup(x => x.PreflightWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
			_protectedWriteService.Setup(x => x.PrepareCallWriteAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<Call>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });

			_activity = new Activity(nameof(CallsControllerArchivedCallsTests)).Start();
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private CallsController Controller(string idempotencyKey = null)
		{
			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			if (idempotencyKey != null)
				httpContext.Request.Headers[CallsController.IdempotencyKeyHeader] = idempotencyKey;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			return new CallsController(_callsService.Object, _departmentsService.Object, Mock.Of<IUserProfileService>(), Mock.Of<IGeoLocationProvider>(),
				_authorizationService.Object, _queueService.Object, Mock.Of<IUsersService>(), _unitsService.Object, Mock.Of<IActionLogsService>(),
				_groupsService.Object, _rolesService.Object, _protocols.Object, _events.Object, Mock.Of<ICustomStateService>(),
				_departmentSettings.Object, Mock.Of<IShiftsService>(), Mock.Of<IMappingService>(), _customFields.Object,
				Mock.Of<ICommunicationService>(), _weather.Object, _dispatchStatuses.Object, _recommendations.Object, Mock.Of<IFeatureToggleService>(),
				Mock.Of<IDepartmentDataProtectionService>(), Mock.Of<IProtectedReadService>(), _protectedWriteService.Object, _contacts.Object,
				Mock.Of<IDispatchScopeService>(), Mock.Of<ICallLocationHistoryService>(), Mock.Of<IPendingCallsService>(), Mock.Of<ICallClosureService>(),
				new InboundEmailReceiptsService(_receipts, TimeProvider.System), Mock.Of<ICallResourceReleaseService>(), Mock.Of<ICallBroadcastOutboxService>(),
				Mock.Of<ICallRoutesService>(), Mock.Of<IRouteService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		private static NewArchivedCallInput Input() => new NewArchivedCallInput
		{
			Name = "Structure Fire",
			Nature = "Smoke showing from the garage",
			Priority = 2,
			LoggedOnUtc = DateTime.UtcNow.AddDays(-3),
			ClosedOnUtc = DateTime.UtcNow.AddDays(-3).AddHours(2),
			State = (int)CallStates.Closed
		};

		private static string Id(ActionResult<SaveCallResult> result) => ((result.Result as OkObjectResult)?.Value as SaveCallResult)?.Id;

		private int CallAddedEvents() =>
			_events.Invocations.Count(i => i.Method.Name == nameof(IEventAggregator.SendMessage) && i.Arguments[0] is CallAddedEvent);

		#region SaveArchivedCall

		[TestCase((int)CallStates.Active)]
		[TestCase((int)CallStates.Pending)]
		[TestCase(9)]
		[TestCase(-1)]
		public async Task SaveArchivedCall_RefusesAStateThatIsNotAClosedState(int state)
		{
			var input = Input();
			input.State = state;

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_RefusesALoggedOnTimeInTheFuture()
		{
			var input = Input();
			input.LoggedOnUtc = DateTime.UtcNow.AddHours(1);
			input.ClosedOnUtc = null;

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_RefusesAMissingLoggedOnTime()
		{
			var input = Input();
			input.LoggedOnUtc = default(DateTime);

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_RefusesAClosedOnTimeBeforeTheLoggedOnTime()
		{
			var input = Input();
			input.ClosedOnUtc = input.LoggedOnUtc.AddMinutes(-1);

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_RefusesAClosedOnTimeInTheFuture()
		{
			var input = Input();
			input.ClosedOnUtc = DateTime.UtcNow.AddHours(1);

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_SavesAClosedCall_AndRecordsTheDispatchList_WithoutNotifyingAnyone()
		{
			var input = Input();
			input.State = (int)CallStates.Founded;
			input.ClosedNotes = "Extinguished, overhaul complete";
			input.DispatchList = "P:responder-1|P:not-a-member|P:disabled-1|G:5|G:99|R:7|U:3|U:404";

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			var result = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SaveCallResult>().Subject;
			result.Id.Should().Be("900");
			result.Status.Should().Be(ResponseHelper.Success);

			var call = _saved.Should().ContainSingle().Subject;
			call.DepartmentId.Should().Be(DepartmentId);
			call.ReportingUserId.Should().Be(UserId);
			call.CallSource.Should().Be((int)CallSources.User);
			call.State.Should().Be((int)CallStates.Founded);
			call.LoggedOn.Should().Be(input.LoggedOnUtc);
			call.ClosedOn.Should().Be(input.ClosedOnUtc);
			call.ClosedByUserId.Should().Be(UserId);
			call.CompletedNotes.Should().Be("Extinguished, overhaul complete");
			call.DispatchOn.Should().BeNull();

			// Only this department's active members, groups, roles and units are recorded.
			call.Dispatches.Select(x => x.UserId).Should().Equal("responder-1");
			call.GroupDispatches.Select(x => x.DepartmentGroupId).Should().Equal(5);
			call.RoleDispatches.Select(x => x.RoleId).Should().Equal(7);
			call.UnitDispatches.Select(x => x.UnitId).Should().Equal(3);

			// A record only: nobody is paged, no statuses are set, no run card or weather alert is attached.
			_queueService.Verify(x => x.EnqueueCallBroadcastAsync(It.IsAny<CallQueueItem>(), It.IsAny<CancellationToken>()), Times.Never);
			_queueService.VerifyNoOtherCalls();
			_dispatchStatuses.VerifyNoOtherCalls();
			_recommendations.VerifyNoOtherCalls();
			_weather.VerifyNoOtherCalls();

			// Call Added still goes out, as on the web form.
			CallAddedEvents().Should().Be(1);
		}

		[Test]
		public async Task SaveArchivedCall_RecordsEveryActiveMember_ForADispatchListOfZero()
		{
			var input = Input();
			input.DispatchList = "0";

			await Controller().SaveArchivedCall(input, CancellationToken.None);

			_saved.Should().ContainSingle().Which.Dispatches.Select(x => x.UserId).Should().BeEquivalentTo("responder-1", "responder-2");
			_queueService.VerifyNoOtherCalls();
		}

		[Test]
		public async Task SaveArchivedCall_RecordsNobody_ForAnEmptyDispatchList()
		{
			var input = Input();
			input.DispatchList = null;

			await Controller().SaveArchivedCall(input, CancellationToken.None);

			var call = _saved.Should().ContainSingle().Subject;
			call.Dispatches.Should().BeEmpty();
			call.GroupDispatches.Should().BeEmpty();
			call.RoleDispatches.Should().BeEmpty();
			call.UnitDispatches.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_ClosesTheCallNow_WhenNoClosedOnTimeIsGiven()
		{
			var input = Input();
			input.ClosedOnUtc = null;
			var before = DateTime.UtcNow;

			await Controller().SaveArchivedCall(input, CancellationToken.None);

			_saved.Should().ContainSingle().Which.ClosedOn.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task SaveArchivedCall_RegeneratesTheCallNumbers_OnlyWhenAsked(bool recalculate)
		{
			var input = Input();
			input.RecalculateCallNumbers = recalculate;

			await Controller().SaveArchivedCall(input, CancellationToken.None);

			_callsService.Verify(x => x.RegenerateCallNumbersAsync(DepartmentId, input.LoggedOnUtc, It.IsAny<CancellationToken>()),
				recalculate ? Times.Once() : Times.Never());
		}

		[Test]
		public async Task SaveArchivedCall_SendsTheClosingNotesThroughTheProtectedWritePass()
		{
			var input = Input();
			input.ClosedNotes = "Patient transported";
			_protectedWriteService.Setup(x => x.PrepareCallWriteAsync(DepartmentId, It.IsAny<Call>(), null, It.IsAny<string>(), UserId,
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true, IsProtected = true });

			await Controller().SaveArchivedCall(input, CancellationToken.None);

			_protectedWriteService.Verify(x => x.PrepareCallWriteAsync(DepartmentId, It.Is<Call>(c => c.CallId == 900 && c.CompletedNotes == "Patient transported"),
				null, It.IsAny<string>(), UserId, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
			_callsService.Verify(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Exactly(2),
				"a protected department's enveloped row is persisted after the insert");
		}

		[Test]
		public async Task SaveArchivedCall_SavesNothing_WhenTheProtectedWritePreflightIsRefused()
		{
			_protectedWriteService.Setup(x => x.PreflightWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = false, Reason = "step_up_required" });

			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			response.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
			_saved.Should().BeEmpty();
			CallAddedEvents().Should().Be(0);
		}

		[Test]
		public async Task SaveArchivedCall_IsRefused_WhenTheCallerMayNotCreateCalls()
		{
			_authorizationService.Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(false);

			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			response.Result.Should().BeOfType<UnauthorizedResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_SentAgainWithTheSameKey_ReturnsTheFirstCall_WithoutSavingOrAnnouncingAgain()
		{
			var first = await Controller("outbox-event-1").SaveArchivedCall(Input(), CancellationToken.None);
			var again = await Controller("outbox-event-1").SaveArchivedCall(Input(), CancellationToken.None);

			Id(first).Should().Be("900");
			Id(again).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.Kind.Should().Be((int)InboundEmailKinds.ApiArchivedCall);
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task SaveArchivedCall_RetriedAfterALateFailure_FinishesTheSavedCall_WithoutASecondCallOrCallAdded()
		{
			var renumberFailures = 1;
			_callsService.Setup(x => x.RegenerateCallNumbersAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() =>
				{
					if (renumberFailures-- > 0)
						throw new InvalidOperationException("Renumbering failed.");

					return true;
				});

			var input = Input();
			input.RecalculateCallNumbers = true;
			input.IdempotencyKey = "outbox-event-2";

			await Controller().Awaiting(c => c.SaveArchivedCall(input, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			receipt.EntityId.Should().Be(900);

			var retry = await Controller().SaveArchivedCall(input, CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle("the retry finished the call the first attempt saved");
			CallAddedEvents().Should().Be(1);
			_callsService.Verify(x => x.RegenerateCallNumbersAsync(DepartmentId, input.LoggedOnUtc, It.IsAny<CancellationToken>()), Times.Exactly(2));
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task SaveArchivedCall_IsNotHeldToAMapPageRequirement_ItCannotCollect()
		{
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.MapPage, Visible = true, Required = true } }
				});

			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			response.Result.Should().BeOfType<OkObjectResult>();
			_saved.Should().ContainSingle();
		}

		[Test]
		public async Task SaveArchivedCall_IsRefusedBeforeSaving_WhenTheDepartmentRequiresANoteAndNoneIsSent()
		{
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});

			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().Be("Required call fields are missing: " + NewCallFieldKeys.Note);
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveArchivedCall_IsRefusedBeforeSaving_WhenARequiredCustomFieldIsLeftBlank()
		{
			var field = new UdfField { UdfFieldId = "field-1", Name = "permit", Label = "Permit Number", IsRequired = true, IsEnabled = true };
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Permit Number is required." } });
			_customFields.Setup(x => x.GetFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call)).ReturnsAsync(new List<UdfField> { field });

			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = " " } };

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().Be("Required call fields are missing: Permit Number");
			_saved.Should().BeEmpty();
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task SaveArchivedCall_DropsCustomFieldValuesWithNoFieldId_AndSavesTheRest()
		{
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>>());

			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput>
			{
				null,
				new UdfFieldValueInput { UdfFieldId = null, Value = "orphan" },
				new UdfFieldValueInput { UdfFieldId = "", Value = "orphan" },
				new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" }
			};

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			response.Result.Should().BeOfType<OkObjectResult>();
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, "900",
				It.Is<List<UdfFieldValue>>(v => v.Count == 1 && v[0].UdfFieldId == "field-1" && v[0].Value == "P-1234"),
				UserId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task SaveArchivedCall_DoesNotCheckCustomFields_WhenTheClientSendsNone()
		{
			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			response.Result.Should().BeOfType<OkObjectResult>();
			_customFields.Verify(x => x.ValidateFieldValuesForEntityAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()),
				Times.Never);
		}

		[Test]
		public async Task SaveArchivedCall_RetryOfAFinishedSave_ReturnsTheCall_EvenWhenTheDepartmentNowRequiresMore()
		{
			var first = await Controller("archive-key-1").SaveArchivedCall(Input(), CancellationToken.None);

			// An administrator makes the note required after the first save: the retry is not a new call, so it is not refused.
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});

			var again = await Controller("archive-key-1").SaveArchivedCall(Input(), CancellationToken.None);

			Id(first).Should().Be("900");
			Id(again).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);

			var fresh = await Controller("archive-key-2").SaveArchivedCall(Input(), CancellationToken.None);
			fresh.Result.Should().BeOfType<BadRequestObjectResult>("a new request is still held to the department's rules");
		}

		[Test]
		public async Task SaveArchivedCall_WithAKey_SavesNothing_WhenTheReceiptStoreCannotBeRead()
		{
			_receipts.FailInserts = 1;
			var controller = Controller("archive-key-3");

			var response = await controller.SaveArchivedCall(Input(), CancellationToken.None);

			var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			controller.HttpContext.Response.Headers["Retry-After"].ToString().Should().NotBeEmpty();
			_saved.Should().BeEmpty("it may be the retry of a call already saved");
			CallAddedEvents().Should().Be(0);

			var retry = await Controller("archive-key-3").SaveArchivedCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle();
		}

		[Test]
		public async Task SaveArchivedCall_RetriedAfterADispatchRowFailed_AddsTheMissingRecords_WithoutPagingOrDuplicating()
		{
			var failDispatchRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 900 + _saved.Count;
						if (failDispatchRows)
						{
							// The call row and its person, group and role rows committed; the unit row did not.
							failDispatchRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State, LoggedOn = call.LoggedOn,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = call.GroupDispatches.ToList(),
								RoleDispatches = call.RoleDispatches.ToList(), UnitDispatches = new List<CallDispatchUnit>()
							};
							_saved.Add(stored);
							throw new TimeoutException("The unit dispatch row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.IdempotencyKey = "archive-key-4";
			input.DispatchList = "P:responder-1|G:5|R:7|U:3";

			await Controller().Awaiting(c => c.SaveArchivedCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			((InboundEmailPendingSteps)receipt.PendingSteps).HasFlag(InboundEmailPendingSteps.DispatchRecords).Should().BeTrue();

			var retry = await Controller().SaveArchivedCall(input, CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle("the retry finished the call the first attempt saved");
			stored.UnitDispatches.Select(x => x.UnitId).Should().Equal(3);
			stored.Dispatches.Select(x => x.UserId).Should().Equal("responder-1");
			stored.GroupDispatches.Select(x => x.DepartmentGroupId).Should().Equal(5);
			stored.RoleDispatches.Select(x => x.RoleId).Should().Equal(7);
			_callsService.Verify(x => x.SaveCallAsync(stored, It.IsAny<CancellationToken>()), Times.Once, "the missing row is written with the call");
			_callsService.Verify(x => x.PopulateCallData(stored, true, false, false, true, true, true, false, false, true, It.IsAny<bool>()), Times.Once,
				"the resume loads the contact links (PR #598 round 4, N3/N4); protocols are read on their own so the cascade never rewrites one (PR #599 round 2)");
			_callsService.Verify(x => x.GetCallProtocolsByCallIdAsync(900), Times.Once, "the stored protocols are matched without riding the save");
			_queueService.VerifyNoOtherCalls();
			_dispatchStatuses.VerifyNoOtherCalls();
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task SaveArchivedCall_RetriedAfterADispatchRowFailed_AddsTheMissingProtocolsAndContactLinks()
		{
			_protocols.Setup(x => x.PrepareCallProtocolsAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<IEnumerable<ProtocolAttachRequest>>(), It.IsAny<string>(),
					It.IsAny<IEnumerable<CallProtocol>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new ProtocolAttachResult { Attached = new List<CallProtocol> { new CallProtocol { DispatchProtocolId = 31, Data = "31-A" } } });
			_contacts.Setup(x => x.GetContactByIdAsync("contact-1")).ReturnsAsync(new Contact { ContactId = "contact-1", DepartmentId = DepartmentId });
			var failDispatchRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 900 + _saved.Count;
						if (failDispatchRows)
						{
							// The call row committed; its dispatch, protocol and contact rows did not.
							failDispatchRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State, LoggedOn = call.LoggedOn,
								Dispatches = new List<CallDispatch>(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Protocols = new List<CallProtocol>(), Contacts = new List<CallContact>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A dispatch row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.IdempotencyKey = "archive-key-protocols";
			input.ContactId = "contact-1";
			input.ProtocolIds = new List<int> { 31 };

			await Controller().Awaiting(c => c.SaveArchivedCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();
			var retry = await Controller().SaveArchivedCall(input, CancellationToken.None);

			Id(retry).Should().Be("900");
			stored.Protocols.Should().ContainSingle().Which.DispatchProtocolId.Should().Be(31);
			stored.Contacts.Should().ContainSingle().Which.ContactId.Should().Be("contact-1");
			_saved.Should().ContainSingle();
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task SaveArchivedCall_RefusedCustomFields_NameTheSavedCall_AndTheRetryFinishesThem()
		{
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>>());
			var refusals = 1;
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => refusals-- > 0
					? new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is not visible to the current caller." } }
					: new Dictionary<string, List<string>>());

			var input = Input();
			input.IdempotencyKey = "archive-key-5";
			input.RecalculateCallNumbers = true;
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);

			var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
			details.Extensions["callId"].Should().Be(900);
			details.Detail.Should().Contain("Call 900 was saved");
			_saved.Should().ContainSingle();
			_callsService.Verify(x => x.RegenerateCallNumbersAsync(DepartmentId, input.LoggedOnUtc, It.IsAny<CancellationToken>()), Times.Once,
				"the call's other steps still finish");

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().Be(InboundEmailPendingSteps.CustomFieldValues);

			var retry = await Controller().SaveArchivedCall(input, CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, "900", It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task SaveArchivedCall_IsRefused_WhenARequiredDispatchListNamesNobody()
		{
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.DispatchList, Visible = true, Required = true } }
				});

			// Text was sent, but no entry names anyone in this department: the required list is empty once resolved.
			var input = Input();
			input.DispatchList = "U:404|G:99";

			(await Controller().SaveArchivedCall(input, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();

			input.DispatchList = "U:404|U:3";
			Id(await Controller().SaveArchivedCall(input, CancellationToken.None)).Should().Be("900", "one entry that resolves is enough");
		}

		[Test]
		public async Task SaveArchivedCall_MarksItsCallAddedEventArchived()
		{
			await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			_events.Invocations.Where(i => i.Method.Name == nameof(IEventAggregator.SendMessage)).Select(i => i.Arguments[0]).OfType<CallAddedEvent>()
				.Should().ContainSingle().Which.IsArchived.Should().BeTrue("a Call Added workflow must not start for it, whatever the call's state later");
		}

		[Test]
		public async Task SaveArchivedCall_ResumedSave_IsNotRefused_WhenTheDepartmentNowRequiresMore()
		{
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>>());
			var refusals = 1;
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => refusals-- > 0
					? new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is not visible to the current caller." } }
					: new Dictionary<string, List<string>>());

			var input = Input();
			input.IdempotencyKey = "archive-key-6";
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };

			var response = await Controller().SaveArchivedCall(input, CancellationToken.None);
			response.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);

			// Before the retry the note becomes required and another custom field too: the call is saved, so neither refuses it.
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>> { ["field-2"] = new List<string> { "Field is required." } });

			var retry = await Controller().SaveArchivedCall(input, CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);

			var fresh = Input();
			fresh.IdempotencyKey = "archive-key-7";
			(await Controller().SaveArchivedCall(fresh, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>(
				"a new request is still held to the department's rules");
		}

		[Test]
		public async Task SaveArchivedCall_ProtectedStorageFailingAfterTheInsert_NamesTheSavedCall_AndTheRetryFinishesIt()
		{
			var brokerDown = true;
			_protectedWriteService.Setup(x => x.PrepareCallWriteAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<Call>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => brokerDown
					? new ProtectedWriteResult { Success = false, Reason = "broker_unavailable" }
					: new ProtectedWriteResult { Success = true });

			var response = await Controller("archive-key-6").SaveArchivedCall(Input(), CancellationToken.None);

			var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
			details.Title.Should().NotContain("not saved", "the call row exists");
			details.Extensions["callId"].Should().Be(900);
			CallAddedEvents().Should().Be(0);

			brokerDown = false;
			var retry = await Controller("archive-key-6").SaveArchivedCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);
		}

		[Test]
		public async Task SaveArchivedCall_SendsCallAddedOnce_WhenTheReceiptCannotRecordTheStep()
		{
			_receipts.FailCompleteSteps = 1;

			var response = await Controller("archive-key-7").SaveArchivedCall(Input(), CancellationToken.None);

			var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			problem.Value.Should().BeOfType<ProblemDetails>().Which.Extensions["callId"].Should().Be(900);
			CallAddedEvents().Should().Be(0, "an event the receipt could not check off would be sent again by the retry");

			var retry = await Controller("archive-key-7").SaveArchivedCall(Input(), CancellationToken.None);
			var again = await Controller("archive-key-7").SaveArchivedCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("900");
			Id(again).Should().Be("900");
			_saved.Should().ContainSingle();
			CallAddedEvents().Should().Be(1);
		}

		[Test]
		public async Task SaveArchivedCall_WithoutAKey_SendsCallAdded_AsBefore()
		{
			var response = await Controller().SaveArchivedCall(Input(), CancellationToken.None);

			Id(response).Should().Be("900");
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().BeEmpty();
		}

		#endregion SaveArchivedCall

		#region ConvertCall

		[Test]
		public void ConvertCall_ReturnsTheClosedTimeAndWhoClosedIt()
		{
			var closedOn = new DateTime(2026, 7, 4, 18, 30, 0);
			var call = new Call
			{
				CallId = 12, DepartmentId = DepartmentId, Name = "Brush Fire", State = (int)CallStates.Closed,
				LoggedOn = closedOn.AddHours(-2), ClosedOn = closedOn, ClosedByUserId = "closer-1"
			};

			var result = CallsController.ConvertCall(call, null, null, TimeZoneName);

			result.ClosedOnUtc.Should().Be(closedOn);
			result.ClosedOn.Should().Be(closedOn.TimeConverter(new Department { TimeZone = TimeZoneName }));
			result.ClosedOn.Should().NotBe(closedOn, "the local time is the department's, not UTC");
			result.ClosedByUserId.Should().Be("closer-1");
		}

		[Test]
		public void ConvertCall_LeavesTheClosedFieldsNull_ForACallThatWasNotClosed()
		{
			var call = new Call { CallId = 13, DepartmentId = DepartmentId, Name = "Alarm", State = (int)CallStates.Active, LoggedOn = DateTime.UtcNow };

			var result = CallsController.ConvertCall(call, null, null, TimeZoneName);

			result.ClosedOn.Should().BeNull();
			result.ClosedOnUtc.Should().BeNull();
			result.ClosedByUserId.Should().BeNull();
		}

		#endregion ConvertCall
	}
}
