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
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Messages;
using Resgrid.Web.Services.Models.v4.UnitLocation;
using Resgrid.Web.Services.Models.v4.UnitRoles;
using Resgrid.Web.Services.Models.v4.WeatherAlerts;
using Resgrid.Web.ServicesCore.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// v4 API fixes: View Units and View Personnel on unit location, unit seats and staffing; two-department members; message paging;
	/// the weather key; route contacts; voice sessions; and the interactive lookup budget.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ApiEndpointFixesTests
	{
		private const int DepartmentId = 10;
		private const int OtherDepartmentId = 99;
		private const string UserId = "caller-1";
		private const int UnitId = 7;

		private Dictionary<Type, Mock> _mocks;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_activity = new Activity(nameof(ApiEndpointFixesTests)).Start();
			M<IUnitsService>().Setup(x => x.GetUnitByIdAsync(UnitId)).ReturnsAsync(new Unit { UnitId = UnitId, DepartmentId = DepartmentId, Name = "Engine 7" });
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = "owner" });
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
				_mocks[typeof(T)] = mock = new Mock<T>();

			return (Mock<T>)mock;
		}

		private T Build<T>(params Claim[] claims) where T : ControllerBase
		{
			var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
					_mocks[p.ParameterType] = mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));

				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, UserId),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}.Concat(claims), "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (T)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private void AllowUnit() => M<IAuthorizationService>().Setup(x => x.CanUserViewUnitViaMatrixAsync(UnitId, UserId, DepartmentId)).ReturnsAsync(true);

		private void PassProtectedReads()
		{
			M<IProtectedReadService>().Setup(x => x.ResolveMessagesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<Message>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
		}

		// ---- units ----

		[Test]
		public async Task A_unit_the_member_may_not_see_can_not_be_moved_on_the_map()
		{
			M<IUnitLocationEventProvider>().Setup(x => x.EnqueueUnitLocationEventAsync(It.IsAny<UnitLocationEvent>())).ReturnsAsync(true);
			var input = new UnitLocationInput { UnitId = UnitId.ToString(), Latitude = "47.6", Longitude = "-122.3" };

			(await Build<UnitLocationController>().SetUnitLocation(input)).Result.Should().BeOfType<UnauthorizedResult>();
			M<IUnitLocationEventProvider>().Verify(x => x.EnqueueUnitLocationEventAsync(It.IsAny<UnitLocationEvent>()), Times.Never);

			AllowUnit();
			await Build<UnitLocationController>().SetUnitLocation(input);
			M<IUnitLocationEventProvider>().Verify(x => x.EnqueueUnitLocationEventAsync(It.IsAny<UnitLocationEvent>()), Times.Once);
		}

		[Test]
		public void A_position_time_in_the_future_becomes_now_and_an_offline_one_is_kept()
		{
			var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

			StatusTimestampHelper.ResolveLocationTime(null, now).Should().Be(now);
			StatusTimestampHelper.ResolveLocationTime(now.AddYears(1), now).Should().Be(now);
			StatusTimestampHelper.ResolveLocationTime(now.AddHours(-3), now).Should().Be(now.AddHours(-3));
		}

		[Test]
		public void A_position_time_is_stored_as_utc()
		{
			var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
			var sent = now.AddHours(-3);

			foreach (var timestamp in new[] { sent, sent.ToLocalTime(), DateTime.SpecifyKind(sent, DateTimeKind.Unspecified) })
			{
				var stored = StatusTimestampHelper.ResolveLocationTime(timestamp, now);
				stored.Should().Be(sent);
				stored.Kind.Should().Be(DateTimeKind.Utc);
			}
		}

		[Test]
		public async Task Seats_of_a_unit_the_member_may_not_see_are_neither_read_nor_written()
		{
			M<IDepartmentsService>().Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>());

			await Build<UnitRolesController>().GetRolesForUnit(UnitId.ToString());
			M<IUnitsService>().Verify(x => x.GetRolesForUnitAsync(It.IsAny<int>()), Times.Never);

			var write = await Build<UnitRolesController>().SetRoleAssignmentsForUnit(new SetUnitRolesInput { UnitId = UnitId.ToString(), Roles = new List<SetUnitRolesRoleInput>() }, CancellationToken.None);
			write.Result.Should().BeOfType<UnauthorizedResult>();
		}

		[TestCase("abc")]
		[TestCase("")]
		public async Task A_unit_id_that_is_not_a_number_is_a_bad_request(string unitId)
		{
			(await Build<UnitRolesController>().SetRoleAssignmentsForUnit(new SetUnitRolesInput { UnitId = unitId }, CancellationToken.None)).Result.Should().BeOfType<BadRequestResult>();
		}

		// ---- people ----

		[Test]
		public async Task A_member_of_two_departments_is_found_whichever_one_they_have_active()
		{
			M<IUsersService>().Setup(x => x.GetUserById("both-1", It.IsAny<bool>())).Returns(new IdentityUser { Id = "both-1", UserId = "both-1" });
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByUserIdAsync("both-1", It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = OtherDepartmentId });

			(await Build<PersonnelController>().GetPersonnelInfo("both-1")).Result.Should().BeOfType<UnauthorizedResult>("no membership here yet");

			M<IDepartmentsService>().Setup(x => x.GetDepartmentMemberAsync("both-1", DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { UserId = "both-1", DepartmentId = DepartmentId });
			// View Personnel still decides: refused by the matrix it reads as not found, no longer as another department's member.
			(await Build<PersonnelController>().GetPersonnelInfo("both-1")).Value.Should().NotBeNull();
			M<IAuthorizationService>().Verify(x => x.CanUserViewPersonViaMatrixAsync("both-1", UserId, DepartmentId), Times.Once);
		}

		private void ArrangeStaffing(int stateDepartmentId)
		{
			M<IDepartmentsService>().Setup(x => x.GetDepartmentMemberAsync("other-1", DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { UserId = "other-1", DepartmentId = DepartmentId });
			M<IUserStateService>().Setup(x => x.GetLastUserStateByUserIdAsync("other-1"))
				.ReturnsAsync(new UserState { UserId = "other-1", DepartmentId = stateDepartmentId, State = 3, Timestamp = DateTime.UtcNow });
			M<IUserStateService>().Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, true)).ReturnsAsync(new List<UserState>
			{
				new UserState { UserId = "other-1", DepartmentId = DepartmentId, State = 2, Timestamp = DateTime.UtcNow }
			});
			M<IProtectedReadService>().Setup(x => x.ResolveUserStatesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<UserState>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
		}

		[Test]
		public async Task Staffing_of_a_person_the_caller_may_not_see_reads_as_not_found()
		{
			ArrangeStaffing(DepartmentId);

			(await Build<PersonnelStaffingController>().GetCurrentStatffing("other-1")).Value.Data.Should().BeNull();

			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonViaMatrixAsync("other-1", UserId, DepartmentId)).ReturnsAsync(true);
			(await Build<PersonnelStaffingController>().GetCurrentStatffing("other-1")).Value.Data.StaffingType.Should().Be(3);
		}

		[Test]
		public async Task Staffing_set_in_another_department_is_not_shown_as_this_ones()
		{
			ArrangeStaffing(OtherDepartmentId);
			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonViaMatrixAsync("other-1", UserId, DepartmentId)).ReturnsAsync(true);

			(await Build<PersonnelStaffingController>().GetCurrentStatffing("other-1")).Value.Data.StaffingType.Should().Be(2);
		}

		// ---- messages ----

		private static List<Message> Messages(int count) => Enumerable.Range(1, count)
			.Select(i => new Message { MessageId = i, Subject = "S" + i, Body = "B", SentOn = new DateTime(2026, 1, 1).AddMinutes(i), MessageRecipients = new List<MessageRecipient>() }).ToList();

		[Test]
		public async Task Only_the_requested_inbox_page_is_decrypted()
		{
			PassProtectedReads();
			M<IMessageService>().Setup(x => x.GetInboxMessagesByUserIdAsync(UserId)).ReturnsAsync(Messages(30));

			var page = (await Build<MessagesController>().GetInboxMessages(1, 10)).Value;

			page.Data.Select(m => m.MessageId).Should().Equal(Enumerable.Range(11, 10).Reverse().Select(i => i.ToString()), "newest first, the second ten");
			M<IProtectedReadService>().Verify(x => x.ResolveMessagesForReadAsync(DepartmentId, It.Is<IReadOnlyList<Message>>(l => l.Count == 10), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_client_that_sends_no_paging_headers_still_gets_every_message()
		{
			PassProtectedReads();
			M<IMessageService>().Setup(x => x.GetInboxMessagesByUserIdAsync(UserId)).ReturnsAsync(Messages(600));

			(await Build<MessagesController>().GetInboxMessages(null, null)).Value.Data.Should().HaveCount(600);
			(await Build<MessagesController>().GetInboxMessages(-1, 0)).Value.Data.Should().HaveCount(1, "a page size under one is one, and a negative page is the first");
		}

		private async Task<List<string>> SendToAsync(MessageRecipientInput recipient)
		{
			Message saved = null;
			M<IDepartmentAbuseLimiter>().Setup(x => x.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			M<IDepartmentsService>().Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "active-1" },
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "disabled-1", IsDisabled = true },
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "elsewhere-1" }
			});
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 5, DepartmentId = DepartmentId, Name = "Everyone" } });
			M<IDepartmentGroupsService>().Setup(x => x.GetAllMembersForGroupAsync(5)).ReturnsAsync(new List<DepartmentGroupMember>
			{
				new DepartmentGroupMember { DepartmentGroupId = 5, UserId = "active-1" },
				new DepartmentGroupMember { DepartmentGroupId = 5, UserId = "disabled-1" }
			});
			M<IPersonnelRolesService>().Setup(x => x.GetAllRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>());
			M<IMessageService>().Setup(x => x.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
				.Callback<Message, CancellationToken>((message, _) => saved = message).ReturnsAsync(new Message { MessageId = 1 });

			await Build<MessagesController>().SendMessage(new NewMessageInput { Title = "T", Body = "B", Recipients = new List<MessageRecipientInput> { recipient } }, CancellationToken.None);

			return saved.GetRecipients().ToList();
		}

		[Test]
		public async Task A_group_that_is_named_Everyone_is_that_group_and_leaves_out_its_disabled_members()
		{
			(await SendToAsync(new MessageRecipientInput { Id = "G:5", Type = 2, Name = "Everyone" })).Should().Equal("active-1");
		}

		[Test]
		public async Task The_Everyone_row_still_reaches_every_active_member()
		{
			(await SendToAsync(new MessageRecipientInput { Id = "0", Type = 2, Name = "Everyone" })).Should().BeEquivalentTo("active-1", "elsewhere-1");
		}

		// ---- weather ----

		private WeatherAlertSource ArrangeSource()
		{
			var source = new WeatherAlertSource { WeatherAlertSourceId = Guid.NewGuid(), DepartmentId = DepartmentId, SourceType = 1, ApiKey = "stored" };
			M<IWeatherAlertService>().Setup(x => x.GetSourceByIdAsync(source.WeatherAlertSourceId)).ReturnsAsync(source);
			M<IWeatherAlertService>().Setup(x => x.GetSourcesByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<WeatherAlertSource>());
			return source;
		}

		private static readonly Claim WeatherUpdate = new Claim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Update);

		[TestCase(1, null, "stored")]
		[TestCase(1, "new", "new")]
		[TestCase(2, null, null, TestName = "A_key_never_follows_the_source_to_another_service")]
		public async Task A_blank_weather_key_keeps_the_stored_one(int sourceType, string posted, string expected)
		{
			var source = ArrangeSource();

			await Build<WeatherAlertsController>(WeatherUpdate).SaveSource(new SaveWeatherAlertSourceInput
			{
				WeatherAlertSourceId = source.WeatherAlertSourceId.ToString(), Name = "Weather", SourceType = sourceType, ApiKey = posted, PollIntervalMinutes = 15
			});

			source.ApiKey.Should().Be(expected);
			M<IWeatherAlertService>().Verify(x => x.SaveSourceAsync(source, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_weather_endpoint_that_is_refused_is_said_not_dropped()
		{
			var source = ArrangeSource();

			await Build<WeatherAlertsController>(WeatherUpdate).SaveSource(new SaveWeatherAlertSourceInput
			{
				WeatherAlertSourceId = source.WeatherAlertSourceId.ToString(), Name = "Weather", SourceType = 1, CustomEndpoint = "http://10.0.0.1/", PollIntervalMinutes = 15
			});

			M<IWeatherAlertService>().Verify(x => x.SaveSourceAsync(It.IsAny<WeatherAlertSource>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---- route contacts ----

		[Test]
		public async Task A_driver_without_View_Contacts_gets_the_name_and_the_stops_own_phone_only()
		{
			M<IRouteService>().Setup(x => x.GetRouteStopByIdAsync("stop-1")).ReturnsAsync(new RouteStop { RouteStopId = "stop-1", RoutePlanId = "plan-1", Name = "Mill", ContactId = "c-1", ContactNumber = "555-0100" });
			M<IRouteService>().Setup(x => x.GetRoutePlanByIdAsync("plan-1")).ReturnsAsync(new RoutePlan { RoutePlanId = "plan-1", DepartmentId = DepartmentId });
			M<IContactsService>().Setup(x => x.GetContactByIdAsync("c-1")).ReturnsAsync(new Contact
			{
				ContactId = "c-1", DepartmentId = DepartmentId, FirstName = "Pat", LastName = "Lee", Email = "pat@example.test", CellPhoneNumber = "555-0199", HomePhoneNumber = "555-0198"
			});
			M<IProtectedReadService>().Setup(x => x.ResolveContactsForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<Contact>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());

			var limited = ((Resgrid.Web.Services.Models.v4.Routes.GetStopContactResult)((ObjectResult)(await Build<RoutesController>().GetStopContact("stop-1")).Result).Value).Data;
			limited.FirstName.Should().Be("Pat");
			limited.CellPhoneNumber.Should().Be("555-0100");
			limited.Email.Should().BeNull();
			limited.HomePhoneNumber.Should().BeNull();

			var full = ((Resgrid.Web.Services.Models.v4.Routes.GetStopContactResult)((ObjectResult)(await Build<RoutesController>(
				new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View)).GetStopContact("stop-1")).Result).Value).Data;
			full.Email.Should().Be("pat@example.test");
			full.CellPhoneNumber.Should().Be("555-0199");
		}

		// ---- voice ----

		[Test]
		public async Task A_voice_session_of_another_department_gives_no_token()
		{
			var provider = SystemBehaviorConfig.VoipProviderType;
			SystemBehaviorConfig.VoipProviderType = VoipProviderTypes.OpenVidu;
			try
			{
				M<IVoiceService>().Setup(x => x.GetVoiceSettingsForDepartmentAsync(DepartmentId)).ReturnsAsync(new DepartmentVoice
				{
					Channels = new List<DepartmentVoiceChannel> { new DepartmentVoiceChannel { DepartmentVoiceChannelId = "ours" } }
				});
				M<IVoiceService>().Setup(x => x.GetOpenViduSessionToken(It.IsAny<string>())).ReturnsAsync("token");

				(await Build<VoiceController>().ConnectToSession("theirs")).Value.Data?.Token.Should().BeNull();
				M<IVoiceService>().Verify(x => x.GetOpenViduSessionToken("theirs"), Times.Never);
				(await Build<VoiceController>().ConnectToSession("ours")).Value.Data.Token.Should().Be("token");
			}
			finally
			{
				SystemBehaviorConfig.VoipProviderType = provider;
			}
		}

		// ---- geocoding ----

		[Test]
		public async Task A_lookup_past_the_budget_calls_no_provider_and_reads_as_a_failed_lookup()
		{
			M<IGeoLocationProvider>().Setup(x => x.GetLatLonFromAddress("1 Main St")).ReturnsAsync("47.6,-122.3");

			var refused = (Resgrid.Web.Services.Models.v4.Geocoding.ForwardGeocodeResult)((OkObjectResult)(await Build<GeocodingController>().ForwardGeocode("1 Main St")).Result).Value;
			refused.Data.LookupSucceeded.Should().BeFalse();
			M<IGeoLocationProvider>().Verify(x => x.GetLatLonFromAddress(It.IsAny<string>()), Times.Never);

			M<IDepartmentAbuseLimiter>().Setup(x => x.TryAcquireInteractiveLookupAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var allowed = (Resgrid.Web.Services.Models.v4.Geocoding.ForwardGeocodeResult)((OkObjectResult)(await Build<GeocodingController>().ForwardGeocode("1 Main St")).Result).Value;
			allowed.Data.LookupSucceeded.Should().BeTrue();
			allowed.Data.Latitude.Should().Be(47.6);
		}
	}
}
