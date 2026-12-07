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
	/// The DispatchList forms on v4 SaveCall and EditCall. Everyone ("All Call") is only ever explicit: "0". A blank list
	/// (older apps send one when nothing was picked) or a list with no entries ("|") creates a call with nobody dispatched,
	/// and a blank list on an edit keeps the call's recipients. The apps (Omni's DISPATCH_LIST_NOBODY) depend on this, so a
	/// refactor of the list parsing must keep it.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallsControllerDispatchListTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "dispatcher-1";
		private const int CallId = 500;

		private Mock<ICallsService> _callsService;
		private Mock<IQueueService> _queue;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IContactsService> _contacts;
		private Mock<ICallDispatchStatusService> _dispatchStatuses;
		private Mock<ICallResourceReleaseService> _releases;
		private Mock<IUserDefinedFieldsService> _customFields;
		private InMemoryCallBroadcastOutboxRepository _outbox;
		private List<Call> _saved;
		private int _broadcasts;
		private CallQueueItem _lastBroadcast;
		private bool _queueAccepts;
		private Call _stored;
		private Activity _activity;
		// The department's current units (Security > View Units aside): 7 the ambulance, 8 the MUG.
		private List<int> _departmentUnitIds;

		[SetUp]
		public void SetUp()
		{
			_saved = new List<Call>();
			_broadcasts = 0;
			_lastBroadcast = null;
			_queueAccepts = true;
			_stored = null;
			_departmentUnitIds = new List<int> { 7, 8 };

			_callsService = new Mock<ICallsService>();
			_callsService.Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken _) =>
				{
					if (call.CallId <= 0)
						call.CallId = 700 + _saved.Count;

					if (!_saved.Contains(call))
						_saved.Add(call);

					return call;
				});
			_callsService.Setup(x => x.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int id, bool _) => _stored != null && _stored.CallId == id ? _stored : _saved.Find(c => c.CallId == id));
			_callsService.Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call call, bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, bool i, bool j) => call);

			_queue = new Mock<IQueueService>();
			_queue.Setup(x => x.EnqueueCallBroadcastAsync(It.IsAny<CallQueueItem>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((CallQueueItem item, CancellationToken _) =>
				{
					_broadcasts++;
					_lastBroadcast = item;
					return _queueAccepts;
				});

			_settings = new Mock<IDepartmentSettingsService>();
			_contacts = new Mock<IContactsService>();
			_dispatchStatuses = new Mock<ICallDispatchStatusService>();
			_releases = new Mock<ICallResourceReleaseService>();
			_customFields = new Mock<IUserDefinedFieldsService>();
			_outbox = new InMemoryCallBroadcastOutboxRepository();
			_activity = new Activity(nameof(CallsControllerDispatchListTests)).Start();
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private void RequireDispatchList() =>
			_settings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.DispatchList, Visible = true, Required = true } } });

		private CallsController Controller()
		{
			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(true);
			authorization.Setup(x => x.CanUserEditCallAsync(UserId, CallId)).ReturnsAsync(true);

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" });
			departments.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentMember>
				{
					new DepartmentMember { UserId = "responder-1", IsDisabled = false },
					new DepartmentMember { UserId = "responder-2", IsDisabled = false }
				});
			departments.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "responder-1" }, new IdentityUser { Id = "responder-2" } });

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 3 } });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetAllRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 4 } });
			var units = new Mock<IUnitsService>();
			units.Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(() => _departmentUnitIds.Select(id => new Unit { UnitId = id }).ToList());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetSelectedUserProfilesAsync(It.IsAny<List<string>>())).ReturnsAsync(new List<UserProfile>());
			profiles.Setup(x => x.GetAllProfilesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());

			var protectedWrite = new Mock<IProtectedWriteService>();
			protectedWrite.Setup(x => x.PreflightWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
			protectedWrite.Setup(x => x.PrepareCallWriteAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<Call>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });

			return new CallsController(_callsService.Object, departments.Object, profiles.Object, Mock.Of<IGeoLocationProvider>(), authorization.Object,
				_queue.Object, Mock.Of<IUsersService>(), units.Object, Mock.Of<IActionLogsService>(), groups.Object, roles.Object, Mock.Of<IProtocolsService>(),
				Mock.Of<IEventAggregator>(), Mock.Of<ICustomStateService>(), _settings.Object, Mock.Of<IShiftsService>(), Mock.Of<IMappingService>(),
				_customFields.Object, Mock.Of<ICommunicationService>(), Mock.Of<IWeatherAlertService>(), _dispatchStatuses.Object,
				Mock.Of<IDispatchRecommendationService>(), Mock.Of<IFeatureToggleService>(), Mock.Of<IDepartmentDataProtectionService>(),
				Mock.Of<IProtectedReadService>(), protectedWrite.Object, _contacts.Object, Mock.Of<IDispatchScopeService>(),
				Mock.Of<ICallLocationHistoryService>(), Mock.Of<IPendingCallsService>(), Mock.Of<ICallClosureService>(),
				new InboundEmailReceiptsService(new MockInboundEmailReceiptsRepository(), TimeProvider.System), _releases.Object,
				new CallBroadcastOutboxService(_outbox, _callsService.Object, profiles.Object, _queue.Object), Mock.Of<ICallRoutesService>(), Mock.Of<IRouteService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		private static NewCallInput NewCall(string dispatchList, bool pending = false) => new NewCallInput
		{
			Priority = 1,
			Name = "Fuel spill",
			Nature = "Logged for the record",
			DispatchList = dispatchList,
			IsPending = pending ? true : null
		};

		private static int DispatchCount(Call call) =>
			(call.Dispatches?.Count ?? 0) + (call.GroupDispatches?.Count ?? 0) + (call.RoleDispatches?.Count ?? 0) + (call.UnitDispatches?.Count ?? 0);

		[TestCase("0")]
		[TestCase(" 0 ")]
		public async Task SaveCall_pages_everyone_only_for_zero(string dispatchList)
		{
			await Controller().SaveCall(NewCall(dispatchList), CancellationToken.None);

			_saved.Should().ContainSingle().Which.Dispatches.Select(x => x.UserId).Should().BeEquivalentTo("responder-1", "responder-2");
			_broadcasts.Should().Be(1);
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		public async Task SaveCall_with_a_blank_list_dispatches_nobody(string dispatchList)
		{
			// Older apps send a blank list when nothing was picked; it used to page the whole department.
			var result = await Controller().SaveCall(NewCall(dispatchList), CancellationToken.None);

			// The broadcast is still queued, as for "|": with no dispatches on the call it pages no one.
			result.Result.Should().BeOfType<CreatedAtActionResult>();
			DispatchCount(_saved.Should().ContainSingle().Subject).Should().Be(0);
		}

		[Test]
		public async Task EditCall_refuses_a_null_custom_field_entry_instead_of_clearing_the_stored_values()
		{
			StoreActiveCall();

			var result = await Controller().EditCall(new EditCallInput
			{
				Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "",
				UdfValues = new List<UdfFieldValueInput> { null }
			}, CancellationToken.None);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task EditCall_names_the_call_when_its_custom_field_values_are_refused_at_save()
		{
			StoreActiveCall();
			// The definition changed between the check and the save: the save refuses them and writes none.
			_customFields.Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, CallId.ToString(), It.IsAny<List<UdfFieldValue>>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<string, List<string>> { ["field-1"] = new List<string> { "Field is not visible to the current caller." } });

			var result = await Controller().EditCall(new EditCallInput
			{
				Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "",
				UdfValues = new List<UdfFieldValueInput> { new UdfFieldValueInput { UdfFieldId = "field-1", Value = "P-1234" } }
			}, CancellationToken.None);

			var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
			problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
			var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
			details.Type.Should().Be("custom_fields_refused");
			details.Extensions["callId"].Should().Be(CallId);
		}

		[Test]
		public async Task EditCall_with_a_blank_list_keeps_the_recipients_and_pages_nobody_new()
		{
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch> { new CallDispatch { CallId = CallId, UserId = "responder-1" } },
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = CallId, UnitId = 7 } }
			};

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "" },
				CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_stored.Dispatches.Select(x => x.UserId).Should().Equal("responder-1");
			_stored.UnitDispatches.Select(x => x.UnitId).Should().Equal(7);
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task EditCall_with_zero_adds_everyone_without_duplicating_who_is_already_on_the_call()
		{
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch> { new CallDispatch { CallId = CallId, UserId = "responder-1" } },
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>()
			};

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "0" },
				CancellationToken.None);

			_stored.Dispatches.Select(x => x.UserId).Should().BeEquivalentTo("responder-1", "responder-2");
		}

		[Test]
		public async Task SaveCall_with_a_list_that_has_no_entries_creates_the_call_with_nobody_dispatched()
		{
			var result = await Controller().SaveCall(NewCall("|"), CancellationToken.None);

			result.Result.Should().BeOfType<CreatedAtActionResult>();
			var call = _saved.Should().ContainSingle().Subject;
			call.State.Should().Be((int)CallStates.Active);
			DispatchCount(call).Should().Be(0);
		}

		[Test]
		public async Task SaveCall_of_a_pending_call_with_a_list_that_has_no_entries_proposes_nobody()
		{
			await Controller().SaveCall(NewCall("|", pending: true), CancellationToken.None);

			var call = _saved.Should().ContainSingle().Subject;
			call.State.Should().Be((int)CallStates.Pending);
			DispatchCount(call).Should().Be(0);
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task SaveCall_still_dispatches_an_explicit_list()
		{
			await Controller().SaveCall(NewCall("P:responder-2|G:3|R:4|U:7|"), CancellationToken.None);

			var call = _saved.Should().ContainSingle().Subject;
			call.Dispatches.Select(x => x.UserId).Should().Equal("responder-2");
			call.GroupDispatches.Select(x => x.DepartmentGroupId).Should().Equal(3);
			call.RoleDispatches.Select(x => x.RoleId).Should().Equal(4);
			call.UnitDispatches.Select(x => x.UnitId).Should().Equal(7);
		}

		[Test]
		public async Task SaveCall_refuses_a_list_with_no_entries_when_the_department_requires_a_dispatch_list()
		{
			RequireDispatchList();

			var result = await Controller().SaveCall(NewCall("|"), CancellationToken.None);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task SaveCall_accepts_a_named_list_when_the_department_requires_a_dispatch_list()
		{
			RequireDispatchList();

			var result = await Controller().SaveCall(NewCall("U:7"), CancellationToken.None);

			result.Result.Should().BeOfType<CreatedAtActionResult>();
			_saved.Should().ContainSingle();
		}

		[Test]
		public async Task EditCall_with_a_list_that_has_no_entries_removes_every_dispatch()
		{
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch> { new CallDispatch { CallId = CallId, UserId = "responder-1" } },
				GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { CallId = CallId, DepartmentGroupId = 3 } },
				RoleDispatches = new List<CallDispatchRole> { new CallDispatchRole { CallId = CallId, RoleId = 4 } },
				UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = CallId, UnitId = 7 } }
			};

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "|" },
				CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			DispatchCount(_stored).Should().Be(0);
			_broadcasts.Should().Be(0);
		}

		private void HideDispatchLists(params string[] keys) =>
			_settings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = keys.Select(k => new NewCallFieldRule { Key = k, Visible = false }).ToList() });

		[Test]
		public async Task EditCall_keeps_the_dispatches_of_a_list_the_department_hides()
		{
			// The client's edit form has no personnel list, so the list it sends names none: a run card's (or another
			// surface's) personnel dispatch stays. A shown list is still replaced by what was sent.
			HideDispatchLists(NewCallFieldKeys.DispatchPersonnel);
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch> { new CallDispatch { CallId = CallId, UserId = "responder-1" } },
				GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { CallId = CallId, DepartmentGroupId = 3 } },
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>()
			};

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "U:7" },
				CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_stored.Dispatches.Select(x => x.UserId).Should().Equal("responder-1");
			_stored.GroupDispatches.Should().BeEmpty();
			_stored.UnitDispatches.Select(x => x.UnitId).Should().Equal(7);
		}

		[Test]
		public async Task EditCall_with_every_list_hidden_and_a_list_with_no_entries_keeps_every_dispatch()
		{
			HideDispatchLists(NewCallFieldKeys.DispatchPersonnel, NewCallFieldKeys.DispatchGroups, NewCallFieldKeys.DispatchRoles, NewCallFieldKeys.DispatchUnits);
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch> { new CallDispatch { CallId = CallId, UserId = "responder-1" } },
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = CallId, UnitId = 7 } }
			};

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "|" },
				CancellationToken.None);

			DispatchCount(_stored).Should().Be(2);
		}

		[Test]
		public async Task EditCall_keeps_the_contacts_of_a_hidden_picker_as_they_are_even_one_deleted_since()
		{
			// Additional contacts are hidden, so the client sends none: the stored ones stay, unchecked. Checking them like a new
			// pick refused every edit once one of them had been deleted.
			HideDispatchLists(NewCallFieldKeys.AdditionalContacts);
			_contacts.Setup(x => x.GetContactByIdAsync("c-new")).ReturnsAsync(new Contact { ContactId = "c-new", DepartmentId = DepartmentId });
			_contacts.Setup(x => x.GetContactByIdAsync("c-gone")).ReturnsAsync(new Contact { ContactId = "c-gone", DepartmentId = DepartmentId, IsDeleted = true });
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch>(),
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>(),
				Contacts = new List<CallContact>
				{
					new CallContact { CallId = CallId, DepartmentId = DepartmentId, ContactId = "c-old", CallContactType = 0 },
					new CallContact { CallId = CallId, DepartmentId = DepartmentId, ContactId = "c-gone", CallContactType = 1 }
				}
			};

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "", ContactId = "c-new" },
				CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_stored.Contacts.Select(x => (x.ContactId, x.CallContactType)).Should().Equal(("c-new", 0), ("c-gone", 1));
		}

		[Test]
		public async Task EditCall_still_refuses_a_deleted_contact_it_was_sent()
		{
			_contacts.Setup(x => x.GetContactByIdAsync("c-gone")).ReturnsAsync(new Contact { ContactId = "c-gone", DepartmentId = DepartmentId, IsDeleted = true });
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch>(),
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>(),
				Contacts = new List<CallContact>()
			};

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record", DispatchList = "",
				AdditionalContactIds = new List<string> { "c-gone" } }, CancellationToken.None);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
		}

		[Test]
		public async Task SaveCall_holds_an_app_that_sends_a_map_page_to_a_required_one_but_not_an_app_that_has_no_input()
		{
			_settings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.MapPage, Visible = true, Required = true } } });

			var blank = NewCall("|");
			blank.MapPage = "";
			(await Controller().SaveCall(blank, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();

			(await Controller().SaveCall(NewCall("|"), CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>();

			var withPage = NewCall("|");
			withPage.MapPage = "12-C4";
			(await Controller().SaveCall(withPage, CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>();
			_saved.Last().MapPage.Should().Be("12-C4");
		}

		[Test]
		public async Task GetNewCallFieldPolicy_reports_each_list_a_section_hidden_before_still_hides()
		{
			// Clients read keys as they are: a list with no rule of its own would read as shown.
			_settings.Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.DispatchList, Visible = false } } });

			var result = (await Controller().GetNewCallFieldPolicy()).Result.Should().BeOfType<OkObjectResult>().Subject.Value
				.Should().BeOfType<NewCallFieldPolicyResult>().Subject;

			result.Data.Rules.Where(x => !x.Visible).Select(x => x.Key).Should().BeEquivalentTo(
				NewCallFieldKeys.DispatchList,
				NewCallFieldKeys.DispatchPersonnel,
				NewCallFieldKeys.DispatchGroups,
				NewCallFieldKeys.DispatchRoles,
				NewCallFieldKeys.DispatchUnits);
		}

		private Call StoredCallWithReleasedUnit()
		{
			return new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Snoring respirations",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch>(),
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>
				{
					new CallDispatchUnit { CallDispatchUnitId = 1, CallId = CallId, UnitId = 7, DispatchedOn = new DateTime(2026, 11, 16, 14, 39, 0) },
					new CallDispatchUnit
					{
						CallDispatchUnitId = 2, CallId = CallId, UnitId = 8, DispatchedOn = new DateTime(2026, 11, 16, 14, 39, 0),
						ReleasedOn = new DateTime(2026, 11, 16, 14, 41, 0), ReleasedByUserId = UserId
					}
				}
			};
		}

		[Test]
		public async Task EditCall_keeps_a_released_unit_on_the_record_when_the_list_leaves_it_out()
		{
			// The MUG (8) was stood down; an unrelated edit from a client that lists only the ambulance (7) still on the call.
			_stored = StoredCallWithReleasedUnit();

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "U:7" },
				CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_stored.UnitDispatches.Select(x => x.UnitId).Should().BeEquivalentTo(new[] { 7, 8 });
			_stored.UnitDispatches.Single(x => x.UnitId == 8).IsReleased.Should().BeTrue();
			_dispatchStatuses.Verify(x => x.ApplyReleaseStatusesAsync(It.IsAny<Call>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()), Times.Never);
			_dispatchStatuses.Verify(x => x.ApplyDispatchStatusesAsync(It.IsAny<Call>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()), Times.Never);
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task EditCall_sends_a_released_unit_back_to_the_call_when_the_list_names_it()
		{
			_stored = StoredCallWithReleasedUnit();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "U:7|U:8" },
				CancellationToken.None);

			var mug = _stored.UnitDispatches.Where(x => x.UnitId == 8).Should().ContainSingle().Subject;
			mug.IsReleased.Should().BeFalse();
			mug.ReleasedByUserId.Should().BeNull();
			mug.LastDispatchedOn.Should().NotBeNull();
			_dispatchStatuses.Verify(x => x.ApplyDispatchStatusesAsync(It.IsAny<Call>(), It.IsAny<IEnumerable<int>>(),
				It.Is<IEnumerable<int>>(u => u.SequenceEqual(new[] { 8 })), It.IsAny<CancellationToken>()), Times.Once);
			_broadcasts.Should().Be(1);
		}

		[Test]
		public async Task EditCall_leaves_a_released_unit_that_is_no_longer_a_department_unit_released()
		{
			_stored = StoredCallWithReleasedUnit();
			// The MUG was deleted after its stand-down: the department's unit list no longer has it.
			_departmentUnitIds = new List<int> { 7 };

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "U:7|U:8" },
				CancellationToken.None);

			_stored.UnitDispatches.Single(x => x.UnitId == 8).IsReleased.Should().BeTrue();
			_dispatchStatuses.Verify(x => x.ApplyDispatchStatusesAsync(It.IsAny<Call>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()), Times.Never);
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task EditCall_removing_every_unit_releases_the_live_one_and_keeps_the_released_record()
		{
			_stored = StoredCallWithReleasedUnit();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "|" },
				CancellationToken.None);

			_stored.UnitDispatches.Select(x => x.UnitId).Should().Equal(8);
			_dispatchStatuses.Verify(x => x.ApplyReleaseStatusesAsync(It.IsAny<Call>(), It.IsAny<IEnumerable<int>>(),
				It.Is<IEnumerable<int>>(u => u.SequenceEqual(new[] { 7 })), It.IsAny<CancellationToken>()), Times.Once);
		}

		private Call StoredCallWithReleasedMember()
		{
			var call = StoredCallWithReleasedUnit();
			call.Dispatches = new List<CallDispatch>
			{
				new CallDispatch { CallId = CallId, UserId = "responder-1" },
				new CallDispatch { CallId = CallId, UserId = "responder-2" }
			};
			call.PersonnelReleases = new List<CallPersonnelRelease>
			{
				new CallPersonnelRelease { CallId = CallId, UserId = "responder-2", ReleasedOn = new DateTime(2026, 11, 16, 14, 41, 0) }
			};
			return call;
		}

		[Test]
		public async Task EditCall_keeps_a_released_member_on_the_record_and_does_not_page_them()
		{
			_stored = StoredCallWithReleasedMember();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "P:responder-1|U:7" },
				CancellationToken.None);

			_stored.Dispatches.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "responder-1", "responder-2" });
			_releases.Verify(x => x.ClearPersonnelReleasesAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never);
			_broadcasts.Should().Be(0);
		}

		[Test]
		public async Task EditCall_naming_a_released_member_again_sends_them_back()
		{
			_stored = StoredCallWithReleasedMember();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "P:responder-1|P:responder-2|U:7" },
				CancellationToken.None);

			_releases.Verify(x => x.ClearPersonnelReleasesAsync(CallId, It.Is<IEnumerable<string>>(u => u.SequenceEqual(new[] { "responder-2" })), It.IsAny<CancellationToken>()), Times.Once);
			_stored.IsUserReleased("responder-2").Should().BeFalse();
			_broadcasts.Should().Be(1);
			_lastBroadcast.BroadcastUserIds.Should().Equal(new[] { "responder-2" });
			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Sent);
		}

		[Test]
		public async Task EditCall_keeps_a_refused_redispatch_page_and_the_same_edit_again_sends_it()
		{
			_stored = StoredCallWithReleasedMember();
			var edit = new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "P:responder-1|P:responder-2|U:7" };

			// The queue refuses the page: the release is already cleared, so the member is back on the call but nobody told them.
			_queueAccepts = false;
			await Controller().EditCall(edit, CancellationToken.None);

			_stored.IsUserReleased("responder-2").Should().BeFalse();
			_broadcasts.Should().Be(1);
			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Pending);
			_outbox.Single().GetUserIds().Should().Equal(new[] { "responder-2" });

			// The same edit again: nothing on it is new any more, but the page it still owes goes out now.
			_queueAccepts = true;
			await Controller().EditCall(edit, CancellationToken.None);

			_broadcasts.Should().Be(2);
			_lastBroadcast.BroadcastUserIds.Should().Equal(new[] { "responder-2" });
			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Sent);
		}

		[Test]
		public void EditCall_records_the_page_it_owes_before_the_save_so_a_failure_after_it_keeps_the_page()
		{
			_stored = StoredCallWithReleasedMember();
			_releases.Setup(x => x.ClearPersonnelReleasesAsync(CallId, It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("database went away"));

			Assert.ThrowsAsync<InvalidOperationException>(() => Controller().EditCall(
				new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record", DispatchList = "P:responder-1|P:responder-2|U:7" },
				CancellationToken.None));

			// The call saved, the request failed: the page is still owed, for the worker (who checks the member is still owed it).
			_broadcasts.Should().Be(0);
			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Pending);
			_outbox.Single().GetUserIds().Should().Equal(new[] { "responder-2" });
		}

		[Test]
		public async Task EditCall_with_a_full_rebroadcast_the_queue_refuses_still_keeps_the_page_for_who_it_added()
		{
			_stored = StoredCallWithReleasedMember();
			_queueAccepts = false;

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record",
				DispatchList = "P:responder-1|P:responder-2|U:7", RebroadcastCall = true }, CancellationToken.None);

			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Pending);
			_outbox.Single().GetUserIds().Should().Equal(new[] { "responder-2" });
		}

		[Test]
		public async Task EditCall_with_a_full_rebroadcast_the_queue_accepts_covers_the_page_for_who_it_added()
		{
			_stored = StoredCallWithReleasedMember();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Snoring respirations", Nature = "Logged for the record",
				DispatchList = "P:responder-1|P:responder-2|U:7", RebroadcastCall = true }, CancellationToken.None);

			_broadcasts.Should().Be(1, "the full broadcast pages everyone; the added member is not paged twice");
			_outbox.Single().State.Should().Be((int)CallBroadcastOutboxStates.Superseded);
		}

		// The indoor location (a room on a custom/indoor map) on EditCall: a client without an indoor picker sends null and
		// leaves it; "" clears it; a value sets the room and its floor.
		private Call StoredCallInRoom() => new Call
		{
			CallId = CallId,
			DepartmentId = DepartmentId,
			State = (int)CallStates.Active,
			Name = "Fall from height",
			NatureOfCall = "Ironworker suspended",
			IndoorMapZoneId = "zone-14",
			IndoorMapFloorId = "floor-1",
			Dispatches = new List<CallDispatch>(),
			GroupDispatches = new List<CallDispatchGroup>(),
			RoleDispatches = new List<CallDispatchRole>(),
			UnitDispatches = new List<CallDispatchUnit>()
		};

		[Test]
		public async Task EditCall_without_an_indoor_location_keeps_the_calls_room()
		{
			_stored = StoredCallInRoom();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fall from height", Nature = "Ironworker suspended", DispatchList = "" },
				CancellationToken.None);

			_stored.IndoorMapZoneId.Should().Be("zone-14");
			_stored.IndoorMapFloorId.Should().Be("floor-1");
		}

		[Test]
		public async Task EditCall_with_an_empty_indoor_location_clears_the_room_and_floor()
		{
			_stored = StoredCallInRoom();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fall from height", Nature = "Ironworker suspended", DispatchList = "",
				IndoorMapZoneId = "", IndoorMapFloorId = "" }, CancellationToken.None);

			_stored.IndoorMapZoneId.Should().BeNull();
			_stored.IndoorMapFloorId.Should().BeNull();
		}

		[Test]
		public async Task EditCall_with_an_indoor_location_moves_the_call_to_that_room()
		{
			_stored = StoredCallInRoom();

			await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fall from height", Nature = "Ironworker suspended", DispatchList = "",
				IndoorMapZoneId = "zone-20", IndoorMapFloorId = "floor-2" }, CancellationToken.None);

			_stored.IndoorMapZoneId.Should().Be("zone-20");
			_stored.IndoorMapFloorId.Should().Be("floor-2");
		}

		[Test]
		public void A_call_result_carries_the_indoor_location()
		{
			var result = CallsController.ConvertCall(StoredCallInRoom(), null, null, "Eastern Standard Time");

			result.IndoorMapZoneId.Should().Be("zone-14");
			result.IndoorMapFloorId.Should().Be("floor-1");
		}

		private void StoreActiveCall() =>
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Fuel spill",
				NatureOfCall = "Logged for the record",
				HasBeenDispatched = true,
				Dispatches = new List<CallDispatch>(),
				GroupDispatches = new List<CallDispatchGroup>(),
				RoleDispatches = new List<CallDispatchRole>(),
				UnitDispatches = new List<CallDispatchUnit>()
			};

		[Test]
		public async Task EditCall_with_an_empty_custom_field_list_clears_the_values_the_caller_can_see()
		{
			StoreActiveCall();

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record",
				DispatchList = "", UdfValues = new List<UdfFieldValueInput>() }, CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, CallId.ToString(),
				It.Is<List<UdfFieldValue>>(v => v.Count == 0), UserId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once,
				"the list replaces what the caller can see, so an empty one clears it");
		}

		[Test]
		public async Task EditCall_without_a_custom_field_list_keeps_the_stored_values()
		{
			StoreActiveCall();

			var result = await Controller().EditCall(new EditCallInput { Id = CallId.ToString(), Priority = 1, Name = "Fuel spill", Nature = "Logged for the record",
				DispatchList = "" }, CancellationToken.None);

			result.Result.Should().BeOfType<OkObjectResult>();
			_customFields.Verify(x => x.SaveFieldValuesForEntityAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
