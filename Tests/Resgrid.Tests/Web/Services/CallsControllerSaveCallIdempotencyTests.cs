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
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Mocks;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Calls;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 SaveCall with an Idempotency-Key (the SMTP relay sends the email's Message-Id; M0271 receipts). The relay retries a
	/// message whose answer it never got, and the call row commits before the broadcast, so without the key every retry after a
	/// late failure created another call. With it a repeat returns the first call, a retry after a failure finishes only the
	/// steps that never ran, and a repeat while the first is still running is told to come back.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallsControllerSaveCallIdempotencyTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "dispatcher-1";

		private Mock<ICallsService> _callsService;
		private Mock<IQueueService> _queue;
		private Mock<IEventAggregator> _events;
		private Mock<IWeatherAlertService> _weather;
		private Mock<IDepartmentSettingsService> _departmentSettings;
		private Mock<IUserDefinedFieldsService> _customFields;
		private Mock<IProtocolsService> _protocols;
		private Mock<IContactsService> _contacts;
		private List<IdentityUser> _users;
		private MockInboundEmailReceiptsRepository _receipts;
		private List<Call> _saved;
		private ProtectedWriteResult _protectedCallWrite;
		private int _broadcastFailures;
		private int _broadcasts;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_saved = new List<Call>();
			_protectedCallWrite = new ProtectedWriteResult { Success = true };
			_broadcastFailures = 0;
			_broadcasts = 0;
			_receipts = new MockInboundEmailReceiptsRepository();

			_callsService = new Mock<ICallsService>();
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						_saved.Add(call);
					}

					return call;
				});
			_callsService.Setup(x => x.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int id, bool _) => _saved.Find(c => c.CallId == id));
			_callsService.Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call call, bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, bool i, bool j) => call);

			_queue = new Mock<IQueueService>();
			_queue.Setup(x => x.EnqueueCallBroadcastAsync(It.IsAny<CallQueueItem>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((CallQueueItem item, CancellationToken _) =>
				{
					if (_broadcastFailures > 0)
					{
						_broadcastFailures--;
						throw new InvalidOperationException("Failed to enqueue call broadcast for processing.");
					}

					_broadcasts++;
					return true;
				});

			_events = new Mock<IEventAggregator>();
			_weather = new Mock<IWeatherAlertService>();
			_departmentSettings = new Mock<IDepartmentSettingsService>();
			_customFields = new Mock<IUserDefinedFieldsService>();
			_protocols = new Mock<IProtocolsService>();
			_contacts = new Mock<IContactsService>();
			_users = new List<IdentityUser> { new IdentityUser { Id = "responder-1" } };
			_activity = new Activity(nameof(CallsControllerSaveCallIdempotencyTests)).Start();
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private CallsController Controller(string idempotencyKey)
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

			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(true);

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" });
			departments.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>());
			departments.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(() => _users.ToList());

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetAllRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>());
			var units = new Mock<IUnitsService>();
			units.Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetSelectedUserProfilesAsync(It.IsAny<List<string>>())).ReturnsAsync(new List<UserProfile>());

			var protectedWrite = new Mock<IProtectedWriteService>();
			protectedWrite.Setup(x => x.PreflightWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
			protectedWrite.Setup(x => x.PrepareCallWriteAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<Call>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => _protectedCallWrite);

			return new CallsController(_callsService.Object, departments.Object, profiles.Object, Mock.Of<IGeoLocationProvider>(), authorization.Object,
				_queue.Object, Mock.Of<IUsersService>(), units.Object, Mock.Of<IActionLogsService>(), groups.Object, roles.Object, _protocols.Object,
				_events.Object, Mock.Of<ICustomStateService>(), _departmentSettings.Object, Mock.Of<IShiftsService>(), Mock.Of<IMappingService>(),
				_customFields.Object, Mock.Of<ICommunicationService>(), _weather.Object, Mock.Of<ICallDispatchStatusService>(),
				Mock.Of<IDispatchRecommendationService>(), Mock.Of<IFeatureToggleService>(), Mock.Of<IDepartmentDataProtectionService>(),
				Mock.Of<IProtectedReadService>(), protectedWrite.Object, _contacts.Object, Mock.Of<IDispatchScopeService>(),
				Mock.Of<ICallLocationHistoryService>(), Mock.Of<IPendingCallsService>(), Mock.Of<ICallClosureService>(),
				new InboundEmailReceiptsService(_receipts, TimeProvider.System), Mock.Of<ICallResourceReleaseService>(), Mock.Of<ICallBroadcastOutboxService>(), Mock.Of<ICallRoutesService>(), Mock.Of<IRouteService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		private static NewCallInput Input() => new NewCallInput
		{
			Priority = 1,
			Name = "Structure Fire",
			Nature = "Smoke showing",
			DispatchList = "0",
			ExternalId = "msg-1@cad.example"
		};

		private static string Id(ActionResult<SaveCallResult> result) => ((result.Result as CreatedAtActionResult)?.Value as SaveCallResult)?.Id;

		private int CallAddedEvents() =>
			_events.Invocations.Count(i => i.Method.Name == nameof(IEventAggregator.SendMessage) && i.Arguments[0] is CallAddedEvent);

		private Call AnnouncedCall() =>
			_events.Invocations.Where(i => i.Method.Name == nameof(IEventAggregator.SendMessage) && i.Arguments[0] is CallAddedEvent)
				.Select(i => ((CallAddedEvent)i.Arguments[0]).Call).Last();

		/// <summary>Records, for every save of an existing call from now on, the protocols that rode it (wraps the current setup).</summary>
		private List<List<CallProtocol>> CarriedProtocolsOnResave()
		{
			var carried = new List<List<CallProtocol>>();
			_callsService.Setup(x => x.SaveCallAsync(It.Is<Call>(c => c.CallId > 0), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					carried.Add((call.Protocols ?? new List<CallProtocol>()).ToList());
					return call;
				});
			return carried;
		}

		[Test]
		public async Task A_keyed_call_sent_again_returns_the_first_call_without_saving_or_paging_again()
		{
			var first = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);
			var again = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(first).Should().Be("700");
			Id(again).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task A_retry_after_the_broadcast_failed_pages_the_saved_call_once_and_repeats_nothing_else()
		{
			_broadcastFailures = 1;

			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None))
				.Should().ThrowAsync<InvalidOperationException>();

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			receipt.EntityId.Should().Be(700);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().HaveFlag(InboundEmailPendingSteps.CallBroadcast);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().NotHaveFlag(InboundEmailPendingSteps.CallAddedEvent);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().NotHaveFlag(InboundEmailPendingSteps.WeatherAlerts);
			receipt.ClaimedOn.Should().BeNull("the failed attempt gave its claim back");

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("700");
			_saved.Should().ContainSingle("the retry finished the first call");
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1, "Call Added already went out before the broadcast failed");
			_weather.Verify(x => x.AttachWeatherAlertsToCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Once);
			_receipts.Receipts[0].State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task A_saved_call_closed_before_the_retry_is_not_paged()
		{
			_broadcastFailures = 1;
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			_saved[0].State = (int)CallStates.Closed;

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("700");
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task A_keyed_call_still_in_flight_is_asked_to_come_back()
		{
			_receipts.Seed(new InboundEmailReceipt
			{
				InboundEmailReceiptId = Guid.NewGuid().ToString(),
				ProviderMessageId = InboundEmailReceiptsService.ApiRequestKey(InboundEmailKinds.ApiCall, DepartmentId, "msg-1@cad.example"),
				Kind = (int)InboundEmailKinds.ApiCall,
				State = (int)InboundEmailReceiptStates.Processing,
				Deliveries = 1,
				ReceivedOn = DateTime.UtcNow.AddSeconds(-20),
				ClaimedOn = DateTime.UtcNow.AddSeconds(-20)
			});

			var result = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task Unkeyed_calls_are_created_every_time()
		{
			await Controller(null).SaveCall(Input(), CancellationToken.None);
			await Controller(null).SaveCall(Input(), CancellationToken.None);

			_saved.Should().HaveCount(2);
			_broadcasts.Should().Be(2);
			_receipts.Receipts.Should().BeEmpty();
		}

		private static NewCallInput OutboxInput(string idempotencyKey)
		{
			var input = Input();
			input.IdempotencyKey = idempotencyKey;
			return input;
		}

		[Test]
		public async Task A_call_resent_from_an_app_outbox_with_its_body_key_returns_the_first_call_without_paging_again()
		{
			// Omni's offline outbox sends its event id as the body's IdempotencyKey, not as a header.
			var first = await Controller(null).SaveCall(OutboxInput("6f1c2a7e-outbox-event"), CancellationToken.None);
			var again = await Controller(null).SaveCall(OutboxInput("6f1c2a7e-outbox-event"), CancellationToken.None);

			Id(first).Should().Be("700");
			Id(again).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_receipts.Find(InboundEmailReceiptsService.ApiRequestKey(InboundEmailKinds.ApiCall, DepartmentId, "6f1c2a7e-outbox-event"))
				.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task The_header_key_wins_over_the_body_key()
		{
			await Controller("msg-1@cad.example").SaveCall(OutboxInput("outbox-a"), CancellationToken.None);
			var sameHeader = await Controller("msg-1@cad.example").SaveCall(OutboxInput("outbox-b"), CancellationToken.None);
			var bodyOnly = await Controller(null).SaveCall(OutboxInput("outbox-a"), CancellationToken.None);

			Id(sameHeader).Should().Be("700");
			Id(bodyOnly).Should().Be("701", "the first request was keyed by its header, not by its body");
			_saved.Should().HaveCount(2);
		}

		[Test]
		public async Task A_blank_body_key_is_untracked()
		{
			await Controller(null).SaveCall(OutboxInput("   "), CancellationToken.None);
			await Controller(null).SaveCall(OutboxInput("   "), CancellationToken.None);

			_saved.Should().HaveCount(2);
			_receipts.Receipts.Should().BeEmpty();
		}

		// PR #598: the retry fixes SaveArchivedCall got, on the live call path.

		[Test]
		public async Task A_retry_of_a_finished_call_returns_it_even_when_the_department_now_requires_more()
		{
			var first = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			// An administrator makes the note required after the first save: the retry is not a new call, so it is not refused (the
			// relay would otherwise give up on an email whose call is already out).
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});

			var again = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(first).Should().Be("700");
			Id(again).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);

			var fresh = await Controller("msg-2@cad.example").SaveCall(Input(), CancellationToken.None);
			fresh.Result.Should().BeOfType<BadRequestObjectResult>("a new request is still held to the department's rules");
		}

		[Test]
		public async Task A_keyed_call_is_still_saved_and_paged_while_the_receipt_store_cannot_be_read()
		{
			// Unlike SaveArchivedCall (503): a live call's page is not held up by the receipt store; it is saved untracked.
			_receipts.FailInserts = 1;

			var response = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(response).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().BeEmpty("the call was saved untracked");
		}

		[Test]
		public async Task A_retry_after_a_dispatch_row_failed_adds_the_missing_rows_before_paging_once()
		{
			_users.Add(new IdentityUser { Id = "responder-2" });
			var failDispatchRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failDispatchRows)
						{
							// The call row and its first dispatch row committed; the second did not.
							failDispatchRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.Take(1).ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A dispatch row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().HaveFlag(InboundEmailPendingSteps.DispatchRecords);
			_broadcasts.Should().Be(0);

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("700");
			_saved.Should().ContainSingle("the retry finished the call the first attempt saved");
			stored.Dispatches.Select(x => x.UserId).Should().Equal("responder-1", "responder-2");
			_callsService.Verify(x => x.SaveCallAsync(stored, It.IsAny<CancellationToken>()), Times.Once, "the missing row is written with the call");
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts[0].State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task Refused_custom_fields_name_the_saved_call_and_the_retry_finishes_only_them()
		{
			var refusals = 1;
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => refusals-- > 0
					? new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is not visible to the current caller." } }
					: new Dictionary<string, List<string>>());

			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };

			var response = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			var problem = response.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
			details.Extensions["callId"].Should().Be(700);
			details.Detail.Should().Contain("Call 700 was saved");
			_broadcasts.Should().Be(1, "the call is live: it was paged before its custom fields were written");

			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Saved);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().HaveFlag(InboundEmailPendingSteps.CustomFieldValues);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().NotHaveFlag(InboundEmailPendingSteps.CallBroadcast);
			((InboundEmailPendingSteps)receipt.PendingSteps).Should().NotHaveFlag(InboundEmailPendingSteps.CallAddedEvent);

			var retry = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			Id(retry).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, "700", It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task Call_added_and_the_page_still_go_out_when_the_receipt_cannot_record_them()
		{
			// Unlike SaveArchivedCall (503 before Call Added): a live call is sent and paged, then its steps are checked off.
			_receipts.FailCompleteSteps = 10;

			var response = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(response).Should().Be("700");
			CallAddedEvents().Should().Be(1);
			_broadcasts.Should().Be(1);
		}

		// The resume revalidation gap: a request whose call is saved is finished, not checked against settings changed since.

		[Test]
		public async Task A_resumed_call_is_paged_even_when_the_department_now_requires_more()
		{
			_broadcastFailures = 1;
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

			// An administrator makes the note required before the relay retries: the call is already out, so a 400 would only make
			// the relay give up on it with its page still unsent.
			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(retry).Should().Be("700");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			CallAddedEvents().Should().Be(1);
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);

			var fresh = await Controller("msg-2@cad.example").SaveCall(Input(), CancellationToken.None);
			fresh.Result.Should().BeOfType<BadRequestObjectResult>("a new request is still held to the department's rules");
		}

		[Test]
		public async Task A_resumed_call_is_not_refused_up_front_for_custom_fields_changed_since_its_save()
		{
			_broadcastFailures = 1;
			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };

			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			((InboundEmailPendingSteps)_receipts.Receipts[0].PendingSteps).Should().HaveFlag(InboundEmailPendingSteps.CustomFieldValues);

			// A field the request does not fill in becomes required: a new request is refused before saving, a resumed one is not.
			_customFields.Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, List<string>> { ["field-2"] = new List<string> { "Field is required." } });

			var retry = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			Id(retry).Should().Be("700");
			_broadcasts.Should().Be(1);
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, "700", It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
			_receipts.Receipts.Should().ContainSingle().Which.State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task A_resume_whose_receipt_is_purged_before_the_claim_is_asked_to_come_back_and_saves_nothing()
		{
			_broadcastFailures = 1;
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

			// Read as a resume (settings checks skipped), then the receipt is gone when the claim runs: not saved as a new call unchecked.
			_receipts.PurgeAfterNextLookup = true;

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			retry.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(0);
			var receipt = _receipts.Receipts.Should().ContainSingle("the claim's new receipt").Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Processing);
			receipt.ClaimedOn.Should().BeNull("the claim was given back for the retry");
		}

		// PR #598 round 3.

		[Test]
		public async Task A_resumable_request_saved_untracked_while_the_store_fails_is_held_to_the_current_rules()
		{
			_broadcastFailures = 1;
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(Input(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

			_departmentSettings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy
				{
					Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.Note, Visible = true, Required = true } }
				});

			// The receipt reads as Saved, then the claim fails: the request cannot resume and would be saved untracked as a new call
			// (fail open), so the note the department now requires is checked after all.
			_receipts.FailInserts = 1;

			var retry = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			retry.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().ContainSingle("nothing was saved unchecked");
		}

		[Test]
		public async Task A_resumed_request_with_an_empty_custom_field_list_still_runs_the_refused_step()
		{
			var refusals = 2;
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => refusals-- > 0
					? new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is required." } }
					: new Dictionary<string, List<string>>());

			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };
			(await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None)).Result.Should().BeOfType<ObjectResult>()
				.Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);

			// The same key with an empty list: the refused step is not finished with nothing written; the required field is checked.
			input.UdfValues = new List<UdfFieldValueInput>();
			var retry = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			retry.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, "700", It.Is<List<UdfFieldValue>>(l => l.Count == 0),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
			((InboundEmailPendingSteps)_receipts.Receipts[0].PendingSteps).Should().HaveFlag(InboundEmailPendingSteps.CustomFieldValues);
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
		}

		[Test]
		public async Task A_receipt_that_could_not_record_the_save_still_answers_a_retry_with_the_call()
		{
			// The store fails once right after the insert: the call is finished in this request, and completion records its id.
			_receipts.FailMarkSaved = 1;

			var first = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);
			var again = await Controller("msg-1@cad.example").SaveCall(Input(), CancellationToken.None);

			Id(first).Should().Be("700");
			Id(again).Should().Be("700", "the retry gets the call back instead of a 409");
			_saved.Should().ContainSingle();
			_broadcasts.Should().Be(1);
			var receipt = _receipts.Receipts.Should().ContainSingle().Subject;
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Completed);
			receipt.EntityId.Should().Be(700);
		}

		[Test]
		public async Task Refused_custom_fields_on_an_unkeyed_call_do_not_ask_for_a_retry()
		{
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is required." } });

			var input = Input();
			input.UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } };

			var response = await Controller(null).SaveCall(input, CancellationToken.None);

			var details = response.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
			details.Extensions["callId"].Should().Be(700);
			details.Detail.Should().Contain("Do not send this request again").And.NotContain("with the same Idempotency-Key");
		}

		[Test]
		public async Task A_resume_after_a_failed_dispatch_row_adds_the_linked_call_reference_back()
		{
			await Controller("msg-0@cad.example").SaveCall(Input(), CancellationToken.None);
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							// The call row and its dispatch row committed; the linked-call reference, written after them, did not.
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.LinkedCallId = "700";
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			var retry = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			Id(retry).Should().Be("701");
			stored.Should().NotBeNull("the first attempt's call row was written");
			stored.References.Should().ContainSingle().Which.TargetCallId.Should().Be(700);
			_saved.Should().HaveCount(2, "the retry finished the second call instead of adding a third");
		}

		[Test]
		public async Task A_resume_after_a_failed_dispatch_row_adds_the_protocols_and_contact_links_back()
		{
			// PR #598 round 4 (N4): the save's cascade writes protocols and contact links after the dispatch rows, so the failure that
			// left a dispatch row out left them out too; the resume adds them back, and loads the protocols for the protected re-save.
			_protocols.Setup(x => x.PrepareCallProtocolsAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<IEnumerable<ProtocolAttachRequest>>(), It.IsAny<string>(),
					It.IsAny<IEnumerable<CallProtocol>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new ProtocolAttachResult { Attached = new List<CallProtocol> { new CallProtocol { DispatchProtocolId = 31, Data = "31-A" } } });
			_contacts.Setup(x => x.GetContactByIdAsync("contact-1")).ReturnsAsync(new Contact { ContactId = "contact-1", DepartmentId = DepartmentId });
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Protocols = new List<CallProtocol>(), Contacts = new List<CallContact>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.ContactId = "contact-1";
			input.ProtocolIds = new List<int> { 31 };
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			var retry = await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			Id(retry).Should().Be("700");
			stored.Should().NotBeNull();
			stored.Protocols.Should().ContainSingle().Which.DispatchProtocolId.Should().Be(31);
			var contact = stored.Contacts.Should().ContainSingle().Which;
			contact.ContactId.Should().Be("contact-1");
			contact.CallContactType.Should().Be(0);
			_callsService.Verify(x => x.PopulateCallData(stored, true, false, false, true, true, true, false, false, true, It.IsAny<bool>()), Times.Once,
				"the resume loads the contact links it matches against; the protocols are read on their own");
			_callsService.Verify(x => x.GetCallProtocolsByCallIdAsync(700), Times.Once);
			_saved.Should().ContainSingle("the retry finished the call instead of adding another");
		}

		[Test]
		public async Task A_protected_resume_envelopes_the_stored_protocols_by_column_instead_of_resaving_them()
		{
			// PR #599 round 2 (C33): a stored protocol row the first attempt left in plaintext is enveloped with a column-only write;
			// it never rides the call's save, whose cascade would rewrite a removal a dispatcher made since the read.
			var storedProtocols = new List<CallProtocol> { new CallProtocol { CallProtocolId = 6, DispatchProtocolId = 31, Data = "31-A" } };
			_callsService.Setup(x => x.GetCallProtocolsByCallIdAsync(It.IsAny<int>())).ReturnsAsync(() => storedProtocols);
			_protocols.Setup(x => x.PrepareCallProtocolsAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<IEnumerable<ProtocolAttachRequest>>(), It.IsAny<string>(),
					It.IsAny<IEnumerable<CallProtocol>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new ProtocolAttachResult { Attached = new List<CallProtocol> { new CallProtocol { DispatchProtocolId = 31, Data = "31-A" } } });
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Contacts = new List<CallContact>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.ProtocolIds = new List<int> { 31 };
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();
			_protectedCallWrite = new ProtectedWriteResult { Success = true, IsProtected = true };
			var carried = CarriedProtocolsOnResave();

			await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			carried.Should().NotBeEmpty().And.OnlyContain(rows => rows.Count == 0,
				"the stored protocol is already there, so nothing is added and nothing stored rides a save");
			_callsService.Verify(x => x.ProtectStoredCallProtocolsAsync(DepartmentId, storedProtocols, It.IsAny<CancellationToken>()), Times.Once);
			AnnouncedCall().Protocols.Should().ContainSingle("the call goes out with the protocol it has (PR #600 CR086)")
				.Which.CallProtocolId.Should().Be(6);
		}

		[Test]
		public async Task A_protected_resume_inserts_a_missing_protocol_once_and_announces_the_call_with_every_protocol()
		{
			// PR #600 (CR085/CR086): the protocol the first attempt never wrote is inserted by the resume's first save only, not carried
			// again by the protected re-save, and the announced call has the stored protocol as well as the added one.
			var storedProtocols = new List<CallProtocol> { new CallProtocol { CallProtocolId = 6, DispatchProtocolId = 32, Data = "32-B" } };
			_callsService.Setup(x => x.GetCallProtocolsByCallIdAsync(It.IsAny<int>())).ReturnsAsync(() => storedProtocols);
			_protocols.Setup(x => x.PrepareCallProtocolsAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<IEnumerable<ProtocolAttachRequest>>(), It.IsAny<string>(),
					It.IsAny<IEnumerable<CallProtocol>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new ProtocolAttachResult
				{
					Attached = new List<CallProtocol> { new CallProtocol { DispatchProtocolId = 31, Data = "31-A" }, new CallProtocol { DispatchProtocolId = 32, Data = "32-B" } }
				});
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Contacts = new List<CallContact>()
							};
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.ProtocolIds = new List<int> { 31, 32 };
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();
			_protectedCallWrite = new ProtectedWriteResult { Success = true, IsProtected = true };
			var carried = CarriedProtocolsOnResave();

			await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			carried.Should().HaveCount(2, "the dispatch-record save and the protected re-save");
			carried[0].Should().ContainSingle("only the missing protocol rides the first save").Which.DispatchProtocolId.Should().Be(31);
			carried[1].Should().BeEmpty("the protocol inserted by the first save is not rewritten by the protected re-save");
			AnnouncedCall().Protocols.Select(x => x.DispatchProtocolId).Should().BeEquivalentTo(new[] { 32, 31 });
		}

		[Test]
		public async Task A_resume_keeps_the_protocols_and_contact_links_the_call_already_has()
		{
			var storedProtocols = new List<CallProtocol>();
			var removedProtocol = new CallProtocol { CallProtocolId = 5, DispatchProtocolId = 31, RemovedOn = DateTime.UtcNow };
			_callsService.Setup(x => x.GetCallProtocolsByCallIdAsync(It.IsAny<int>())).ReturnsAsync(() => storedProtocols);
			_protocols.Setup(x => x.PrepareCallProtocolsAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<IEnumerable<ProtocolAttachRequest>>(), It.IsAny<string>(),
					It.IsAny<IEnumerable<CallProtocol>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new ProtocolAttachResult { Attached = new List<CallProtocol> { new CallProtocol { DispatchProtocolId = 31, Data = "31-A" } } });
			_contacts.Setup(x => x.GetContactByIdAsync("contact-1")).ReturnsAsync(new Contact { ContactId = "contact-1", DepartmentId = DepartmentId });
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							// Everything but the unit dispatch row was written; a dispatcher has since removed the protocol.
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Contacts = new List<CallContact> { new CallContact { CallContactId = "cc-1", ContactId = "CONTACT-1", CallContactType = 0 } }
							};
							storedProtocols.Add(removedProtocol);
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.ContactId = "contact-1";
			input.ProtocolIds = new List<int> { 31 };
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			var carried = CarriedProtocolsOnResave();
			await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			// PR #599 round 2 (C33): the stored row is matched, not carried: the save cascade would rewrite its removal from this read.
			carried.Should().OnlyContain(rows => rows.Count == 0, "a removed protocol stays removed, and the stored row never rides the save");
			removedProtocol.RemovedOn.Should().NotBeNull();
			stored.Protocols.Should().ContainSingle("the announced call still has the removed row, as a loaded call does").Which.Should().BeSameAs(removedProtocol);
			stored.Contacts.Should().ContainSingle().Which.CallContactId.Should().Be("cc-1");
		}

		[Test]
		public async Task A_resume_keeps_the_primary_contact_a_dispatcher_set_instead_of_adding_a_second_primary()
		{
			_contacts.Setup(x => x.GetContactByIdAsync("contact-1")).ReturnsAsync(new Contact { ContactId = "contact-1", DepartmentId = DepartmentId });
			var failChildRows = true;
			Call stored = null;
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 700 + _saved.Count;
						if (failChildRows)
						{
							// The unit dispatch row was not written; a dispatcher has since replaced the primary contact.
							failChildRows = false;
							stored = new Call
							{
								CallId = call.CallId, DepartmentId = call.DepartmentId, State = call.State,
								Dispatches = call.Dispatches.ToList(), GroupDispatches = new List<CallDispatchGroup>(),
								RoleDispatches = new List<CallDispatchRole>(), UnitDispatches = new List<CallDispatchUnit>(),
								Protocols = new List<CallProtocol>(),
								Contacts = new List<CallContact> { new CallContact { CallContactId = "cc-2", ContactId = "contact-2", CallContactType = 0 } }
							};
							_saved.Add(stored);
							throw new TimeoutException("A child row could not be written.");
						}

						_saved.Add(call);
					}

					return call;
				});

			var input = Input();
			input.ContactId = "contact-1";
			await Controller("msg-1@cad.example").Awaiting(c => c.SaveCall(input, CancellationToken.None)).Should().ThrowAsync<TimeoutException>();

			await Controller("msg-1@cad.example").SaveCall(input, CancellationToken.None);

			stored.Contacts.Where(x => x.CallContactType == 0).Should().ContainSingle("a call has one primary contact")
				.Which.ContactId.Should().Be("contact-2", "the dispatcher's replacement stands");
			_saved.Should().ContainSingle("the retry finished the call instead of adding another");
		}
	}
}
