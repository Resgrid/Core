using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.Calendar;
using Resgrid.Web.Areas.User.Models.Command;
using Resgrid.Web.Areas.User.Models.CommunicationTests;
using Resgrid.Web.Areas.User.Models.CustomMaps;
using Resgrid.Web.Areas.User.Models.Logs;
using Resgrid.Web.Areas.User.Models.Mapping;
using Resgrid.Web.Areas.User.Models.Orders;
using Resgrid.Web.Areas.User.Models.Routes;
using Resgrid.Web.Areas.User.Models.Types;
using Resgrid.Web.Helpers;
using Resgrid.WebCore.Areas.User.Models.Calendar;
using Resgrid.WebCore.Areas.User.Models.Links;
using StripeSubscription = Stripe.Subscription;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// MVC create forms always save a new row (a posted primary key would make the save update that row, whichever department owns it),
	/// ids posted next to them must belong to the member's department, and state-changing actions are antiforgery POSTs.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class MvcFormAndTenantFixesTests
	{
		private const int DepartmentId = 12;
		private const int OtherDepartmentId = 99;
		private const string UserId = "admin-1";

		private Dictionary<Type, Mock> _mocks;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();

			Localizer<Resgrid.Localization.Common>();
			Localizer<Resgrid.Localization.Areas.User.Orders.Orders>();
			Localizer<Resgrid.Localization.Areas.User.Messages.Messages>();
			Localizer<Resgrid.Localization.Areas.User.Approvals.Approvals>();

			var department = new Department { DepartmentId = DepartmentId, ManagingUserId = UserId, TimeZone = "Eastern Standard Time" };
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartment(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<IdentityUser>());
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<IdentityUser>());
			M<IDepartmentGroupsService>().Setup(x => x.GetAllStationGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			M<ICallsService>().Setup(x => x.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());
			M<IWorkLogsService>().Setup(x => x.SaveLogAsync(It.IsAny<Log>(), It.IsAny<CancellationToken>())).ReturnsAsync((Log l, CancellationToken _) => l);
			M<IDepartmentAbuseLimiter>().Setup(x => x.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private void Localizer<T>() =>
			M<IStringLocalizer<T>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

		private static Claim DepartmentAdmin => new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update);

		/// <summary>Builds a controller from loose mocks (the configured ones where a test set them up) and a signed-in member.</summary>
		private T Build<T>(params Claim[] claims) where T : Controller
		{
			var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, UserId),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}.Concat(claims), "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (T)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			controller.TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		private static IFormCollection Form(Dictionary<string, StringValues> values = null) => new FormCollection(values ?? new Dictionary<string, StringValues>());

		private static void ShouldBeRefused(IActionResult result) =>
			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");

		#region Create forms ignore posted keys

		[Test]
		public async Task Command_New_saves_a_new_row_whatever_id_is_posted()
		{
			CommandDefinition saved = null;
			M<ICommandsService>().Setup(x => x.Save(It.IsAny<CommandDefinition>(), It.IsAny<CancellationToken>()))
				.Callback((CommandDefinition c, CancellationToken _) => saved = c).ReturnsAsync((CommandDefinition c, CancellationToken _) => c);

			await Build<CommandController>().New(new NewCommandView { Command = new CommandDefinition { CommandDefinitionId = 501, Name = "Structure fire" } }, Form(), CancellationToken.None);

			saved.Should().NotBeNull();
			saved.CommandDefinitionId.Should().Be(0);
			saved.DepartmentId.Should().Be(DepartmentId);
		}

		[Test]
		public async Task Calendar_New_saves_a_new_row_without_posted_attendees()
		{
			CalendarItem saved = null;
			M<ICalendarService>().Setup(x => x.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CalendarItemType>());
			M<ICalendarService>().Setup(x => x.AddNewCalendarItemAsync(It.IsAny<CalendarItem>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((CalendarItem i, string _, CancellationToken _) => saved = i).ReturnsAsync((CalendarItem)null);
			var posted = new CalendarItem
			{
				CalendarItemId = 501, Title = "Drill", Start = new DateTime(2026, 1, 10, 9, 0, 0), End = new DateTime(2026, 1, 10, 10, 0, 0),
				Attendees = new List<CalendarItemAttendee> { new CalendarItemAttendee { CalendarItemAttendeeId = 77 } }
			};

			await Build<CalendarController>().New(new NewCalendarEntry { Item = posted }, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.CalendarItemId.Should().Be(0);
			saved.Attendees.Should().BeNull("the save cascades attendee rows by their own key");
		}

		[Test]
		public async Task Mapping_AddPOIType_saves_a_new_row_without_posted_pois()
		{
			PoiType saved = null;
			M<IMappingService>().Setup(x => x.SavePOITypeAsync(It.IsAny<PoiType>(), It.IsAny<CancellationToken>()))
				.Callback((PoiType t, CancellationToken _) => saved = t).ReturnsAsync((PoiType t, CancellationToken _) => t);

			await Build<MappingController>(DepartmentAdmin).AddPOIType(new AddPOITypeView
			{
				Type = new PoiType { PoiTypeId = 501, Name = "Hydrants", Pois = new List<Poi> { new Poi { PoiId = 77 } } }
			}, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.PoiTypeId.Should().Be(0);
			saved.Pois.Should().BeNull();
			saved.DepartmentId.Should().Be(DepartmentId);
		}

		[Test]
		public async Task CustomMaps_New_saves_a_new_row_whatever_id_is_posted()
		{
			IndoorMap saved = null;
			M<ICustomMapService>().Setup(x => x.SaveCustomMapAsync(It.IsAny<IndoorMap>(), It.IsAny<CancellationToken>()))
				.Callback((IndoorMap m, CancellationToken _) => saved = m).ReturnsAsync((IndoorMap m, CancellationToken _) => m);

			await Build<CustomMapsController>(DepartmentAdmin).New(new CustomMapNewView { Map = new IndoorMap { IndoorMapId = "foreign", Name = "Mall" } }, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.IndoorMapId.Should().BeNull();
			saved.DepartmentId.Should().Be(DepartmentId);
		}

		[Test]
		public async Task CommunicationTest_New_saves_a_new_row_whatever_id_is_posted()
		{
			CommunicationTest saved = null;
			M<ICommunicationTestService>().Setup(x => x.CanCreateScheduledTestAsync(DepartmentId, It.IsAny<int>(), It.IsAny<Guid?>())).ReturnsAsync(true);
			M<ICommunicationTestService>().Setup(x => x.SaveTestWithTargetsAsync(It.IsAny<CommunicationTest>(), DepartmentId, It.IsAny<IEnumerable<CommunicationTestTarget>>(), It.IsAny<CancellationToken>()))
				.Callback((CommunicationTest t, int _, IEnumerable<CommunicationTestTarget> _, CancellationToken _) => saved = t)
				.ReturnsAsync((CommunicationTest t, int _, IEnumerable<CommunicationTestTarget> _, CancellationToken _) => t);

			await Build<CommunicationTestController>(DepartmentAdmin).New(new NewCommunicationTestView
			{
				Test = new CommunicationTest { CommunicationTestId = Guid.NewGuid(), Name = "Weekly" }
			}, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.CommunicationTestId.Should().Be(Guid.Empty);
			saved.DepartmentId.Should().Be(DepartmentId);
		}

		[Test]
		public async Task Routes_New_saves_a_new_row_whatever_id_is_posted()
		{
			RoutePlan saved = null;
			string idAtSave = "not saved";
			M<IRouteService>().Setup(x => x.SaveRoutePlanAsync(It.IsAny<RoutePlan>(), It.IsAny<CancellationToken>()))
				.Callback((RoutePlan p, CancellationToken _) => { saved = p; idAtSave = p.RoutePlanId; }).ReturnsAsync((RoutePlan p, CancellationToken _) => p);

			await Build<RoutesController>().New(new RouteNewView { Plan = new RoutePlan { RoutePlanId = "foreign", Name = "Morning round" } }, CancellationToken.None);

			saved.Should().NotBeNull();
			idAtSave.Should().BeNull();
			saved.DepartmentId.Should().Be(DepartmentId);
		}

		#endregion Create forms ignore posted keys

		#region Messages

		[Test]
		public async Task Compose_sends_a_new_message_only_to_the_departments_own_groups_and_roles()
		{
			Message saved = null;
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 3 } });
			M<IPersonnelRolesService>().Setup(x => x.GetAllRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5 } });
			M<IDepartmentGroupsService>().Setup(x => x.GetAllMembersForGroupAsync(3)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "own-group" } });
			M<IDepartmentGroupsService>().Setup(x => x.GetAllMembersForGroupAsync(33)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "foreign-group" } });
			M<IPersonnelRolesService>().Setup(x => x.GetAllMembersOfRoleAsync(5)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { UserId = "own-role" } });
			M<IPersonnelRolesService>().Setup(x => x.GetAllMembersOfRoleAsync(55)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { UserId = "foreign-role" } });
			M<IMessageService>().Setup(x => x.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
				.Callback((Message m, CancellationToken _) => saved = m).ReturnsAsync((Message m, CancellationToken _) => m);
			var posted = new Message { MessageId = 501, Subject = "Hello", Body = "Text", MessageRecipients = new List<MessageRecipient> { new MessageRecipient { MessageRecipientId = 77, UserId = "posted-row" } } };

			await Build<MessagesController>().Compose(new ComposeMessageModel { Message = posted },
				Form(new Dictionary<string, StringValues> { ["groups"] = "3,33", ["roles"] = "5,55" }), CancellationToken.None);

			saved.Should().NotBeNull();
			saved.MessageId.Should().Be(0);
			saved.Subject.Should().Be("Hello");
			saved.GetRecipients().Should().BeEquivalentTo("own-group", "own-role");
		}

		[TestCase(UserId, true)]
		[TestCase("someone-else", false)]
		public async Task Only_the_sender_deletes_a_sent_message(string sender, bool allowed)
		{
			M<IMessageService>().Setup(x => x.GetMessageByIdAsync(501)).ReturnsAsync(new Message { MessageId = 501, SendingUserId = sender });

			var single = await Build<MessagesController>().DeleteOutboxMessage(501, CancellationToken.None);
			var bulk = await Build<MessagesController>().DeleteOutboxMessages("501", CancellationToken.None);

			if (allowed)
			{
				single.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Outbox");
				bulk.Should().BeOfType<OkResult>();
			}
			else
			{
				ShouldBeRefused(single);
				ShouldBeRefused(bulk);
			}

			M<IMessageService>().Verify(x => x.MarkMessageAsDeletedAsync(501, It.IsAny<CancellationToken>()), allowed ? Times.Exactly(2) : Times.Never());
		}

		[TestCase("501,502", true)]
		[TestCase("501,,x,502,501", true)]
		[TestCase(null, false)]
		[TestCase("x", false)]
		public async Task Bulk_inbox_actions_answer_their_script_and_skip_what_is_not_an_id(string messageIds, bool acts)
		{
			M<Resgrid.Model.Services.IAuthorizationService>().Setup(x => x.CanUserViewMessageAsync(UserId, It.IsAny<int>())).ReturnsAsync(true);

			(await Build<MessagesController>().DeleteMessages(messageIds, CancellationToken.None)).Should().BeOfType<OkResult>("a redirect is followed with the same method");
			(await Build<MessagesController>().MarkMessagesAsRead(messageIds, CancellationToken.None)).Should().BeOfType<OkResult>();

			var times = acts ? Times.Once() : Times.Never();
			M<IMessageService>().Verify(x => x.MarkMessagesAsDeletedAsync(UserId, It.Is<List<string>>(i => string.Join(",", i) == "501,502"), It.IsAny<CancellationToken>()), times);
			M<IMessageService>().Verify(x => x.MarkMessagesAsReadAsync(UserId, It.Is<List<string>>(i => string.Join(",", i) == "501,502"), It.IsAny<CancellationToken>()), times);
			if (!acts)
				M<IMessageService>().Verify(x => x.MarkMessagesAsDeletedAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		#endregion Messages

		#region Antiforgery

		/// <summary>Every POST overload validates the token; an action that used to change state on GET answers no GET at all.</summary>
		[TestCase(typeof(MessagesController), "MessageResponse", true)]
		[TestCase(typeof(MessagesController), "DeleteMessage", true)]
		[TestCase(typeof(MessagesController), "DeleteOutboxMessage", true)]
		[TestCase(typeof(VoiceController), "Resync", true)]
		[TestCase(typeof(VoiceController), "Delete", true)]
		[TestCase(typeof(VoiceController), "DeleteAudio", true)]
		[TestCase(typeof(VoiceController), "New", false)]
		[TestCase(typeof(VoiceController), "Edit", false)]
		[TestCase(typeof(VoiceController), "NewAudio", false)]
		[TestCase(typeof(VoiceController), "EditAudio", false)]
		public void State_changing_actions_are_antiforgery_posts(Type controller, string action, bool wasStateChangingGet)
		{
			var overloads = controller.GetMethods().Where(m => m.Name == action).ToList();
			var posts = overloads.Where(m => m.GetCustomAttribute<HttpPostAttribute>() != null).ToList();

			posts.Should().NotBeEmpty();
			posts.Should().OnlyContain(m => m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null);

			if (wasStateChangingGet)
				overloads.Should().HaveCount(posts.Count, "no overload may answer GET");
		}

		[TestCase("DeleteMessages")]
		[TestCase("MarkMessagesAsRead")]
		[TestCase("DeleteOutboxMessages")]
		public void Bulk_message_actions_validate_the_antiforgery_token(string action)
		{
			typeof(MessagesController).GetMethods().Where(m => m.Name == action).Should().NotBeEmpty()
				.And.OnlyContain(m => m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() != null);
		}

		#endregion Antiforgery

		#region Orders

		[Test]
		public void Orders_needs_a_signed_in_member() =>
			typeof(OrdersController).GetCustomAttributes<AuthorizeAttribute>(false).Should().NotBeEmpty();

		[Test]
		public async Task Orders_New_refuses_an_order_without_items()
		{
			var controller = Build<OrdersController>();

			var result = await controller.New(new NewOrderView { Order = new ResourceOrder { Title = "Need help" } }, Form(), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState.IsValid.Should().BeFalse();
			M<IResourceOrdersService>().Verify(x => x.CreateOrderAsync(It.IsAny<ResourceOrder>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Orders_FillItem_refuses_another_departments_unit()
		{
			M<IResourceOrdersService>().Setup(x => x.GetOrderItemByIdAsync(4)).ReturnsAsync(new ResourceOrderItem { ResourceOrderItemId = 4, ResourceOrderId = 3 });
			M<IResourceOrdersService>().Setup(x => x.GetOrderByIdAsync(3)).ReturnsAsync(new ResourceOrder { ResourceOrderId = 3, DepartmentId = DepartmentId });
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<Unit> { new Unit { UnitId = 7, DepartmentId = DepartmentId } });

			ShouldBeRefused(await Build<OrdersController>().FillItem(new FillItemInput { Id = 4, Units = new[] { 7, 900 } }, CancellationToken.None));

			M<IResourceOrdersService>().Verify(x => x.CreateFillAsync(It.IsAny<ResourceOrderFill>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase(DepartmentId, true)]
		[TestCase(OtherDepartmentId, false)]
		public async Task Orders_AcceptFill_finds_the_order_of_the_fill(int orderDepartmentId, bool allowed)
		{
			// As the repository returns it: no item and no order on the fill.
			M<IResourceOrdersService>().Setup(x => x.GetOrderFillByIdAsync(9)).ReturnsAsync(new ResourceOrderFill { ResourceOrderFillId = 9, ResourceOrderItemId = 4 });
			M<IResourceOrdersService>().Setup(x => x.GetOrderItemByIdAsync(4)).ReturnsAsync(new ResourceOrderItem { ResourceOrderItemId = 4, ResourceOrderId = 3 });
			M<IResourceOrdersService>().Setup(x => x.GetOrderByIdAsync(3)).ReturnsAsync(new ResourceOrder { ResourceOrderId = 3, DepartmentId = orderDepartmentId });

			var result = await Build<OrdersController>().AcceptFill(9);

			if (allowed)
				result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("View");
			else
				ShouldBeRefused(result);

			M<IResourceOrdersService>().Verify(x => x.SetFillStatusAsync(9, UserId, true, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
		}

		[Test]
		public void Order_items_without_a_fill_are_still_read()
		{
			new SqlServerConfiguration().SelectItemsByResourceOrderIdQuery.Should().Contain("LEFT JOIN");
			new PostgreSqlConfiguration().SelectItemsByResourceOrderIdQuery.Should().Contain("LEFT JOIN");
		}

		#endregion Orders

		#region Custom maps

		private void CustomMapWithForeignRows()
		{
			M<ICustomMapService>().Setup(x => x.GetCustomMapByIdAsync("map-1")).ReturnsAsync(new IndoorMap { IndoorMapId = "map-1", DepartmentId = DepartmentId });
			M<ICustomMapService>().Setup(x => x.GetLayerByIdAsync("layer-1")).ReturnsAsync(new IndoorMapFloor { IndoorMapFloorId = "layer-1", IndoorMapId = "map-1" });
			M<ICustomMapService>().Setup(x => x.GetLayerByIdAsync("layer-x")).ReturnsAsync(new IndoorMapFloor { IndoorMapFloorId = "layer-x", IndoorMapId = "map-x" });
			M<ICustomMapService>().Setup(x => x.GetRegionByIdAsync("own")).ReturnsAsync(new IndoorMapZone { IndoorMapZoneId = "own", IndoorMapFloorId = "layer-1" });
			M<ICustomMapService>().Setup(x => x.GetRegionByIdAsync("foreign")).ReturnsAsync(new IndoorMapZone { IndoorMapZoneId = "foreign", IndoorMapFloorId = "layer-x" });
			M<ICustomMapService>().Setup(x => x.SaveRegionAsync(It.IsAny<IndoorMapZone>(), It.IsAny<CancellationToken>())).ReturnsAsync((IndoorMapZone z, CancellationToken _) => z);
		}

		[TestCase("own", true)]
		[TestCase("foreign", false)]
		[TestCase("unknown", false)]
		public async Task CustomMaps_SaveRegion_updates_only_a_region_of_the_same_map(string regionId, bool saved)
		{
			CustomMapWithForeignRows();

			await Build<CustomMapsController>(DepartmentAdmin).SaveRegion(new IndoorMapZone { IndoorMapZoneId = regionId, IndoorMapFloorId = "layer-1", Name = "Lobby" }, CancellationToken.None);

			M<ICustomMapService>().Verify(x => x.SaveRegionAsync(It.IsAny<IndoorMapZone>(), It.IsAny<CancellationToken>()), saved ? Times.Once() : Times.Never());
		}

		[TestCase("layer-1", true)]
		[TestCase("layer-x", false)]
		public async Task CustomMaps_ImportUpload_writes_only_to_a_layer_of_the_map(string layerId, bool imported)
		{
			CustomMapWithForeignRows();
			var file = new FormFile(new System.IO.MemoryStream(new byte[] { 123, 125 }), 0, 2, "importFile", "regions.geojson");

			await Build<CustomMapsController>(DepartmentAdmin).ImportUpload("map-1", layerId, file, CancellationToken.None);

			M<ICustomMapService>().Verify(x => x.ImportGeoJsonAsync("map-1", layerId, It.IsAny<string>(), UserId, It.IsAny<CancellationToken>()), imported ? Times.Once() : Times.Never());
		}

		#endregion Custom maps

		#region Calendar, routing, route contacts

		[Test]
		public async Task Calendar_edit_from_the_scheduler_keeps_the_creator()
		{
			CalendarItem saved = null;
			M<Resgrid.Model.Services.IAuthorizationService>().Setup(x => x.CanUserModifyCalendarEntryAsync(UserId, 40)).ReturnsAsync(true);
			M<ICalendarService>().Setup(x => x.GetCalendarItemByIdAsync(40)).ReturnsAsync(new CalendarItem { CalendarItemId = 40, DepartmentId = DepartmentId, CreatorUserId = "creator" });
			M<ICalendarService>().Setup(x => x.SaveCalendarItemAsync(It.IsAny<CalendarItem>(), It.IsAny<CancellationToken>()))
				.Callback((CalendarItem i, CancellationToken _) => saved = i).ReturnsAsync((CalendarItem i, CancellationToken _) => i);

			await Build<CalendarController>().CreateCalendarItem(new CalendarItemJson { CalendarItemId = 40, Title = "Drill", Start = "2026-01-10 09:00", End = "2026-01-10 10:00" }, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.CreatorUserId.Should().Be("creator");
			saved.Start.Should().Be(new DateTime(2026, 1, 10, 14, 0, 0), "09:00 in the department's zone is stored as UTC");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task Call_routing_pages_follow_the_dispatch_scope(bool inScope)
		{
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(42, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 42, DepartmentId = DepartmentId });
			M<IDepartmentGroupsService>().Setup(x => x.GetGroupByIdAsync(3, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 3, DepartmentId = DepartmentId, Latitude = "1", Longitude = "2" });
			M<IDispatchScopeService>().Setup(x => x.CanUserAccessCallAsync(DepartmentId, UserId, It.IsAny<Call>())).ReturnsAsync(inScope);

			var results = new[] { await Build<MappingController>().LiveRouting(42), await Build<MappingController>().StationRouting(3, 42) };

			foreach (var result in results)
			{
				if (inScope)
					result.Should().NotBeOfType<RedirectResult>();
				else
					ShouldBeRefused(result);
			}
		}

		[Test]
		public void Route_stop_contacts_need_the_contacts_view_policy() =>
			typeof(RoutesController).GetMethods().Single(m => m.Name == "GetContactsForStop").GetCustomAttributes<AuthorizeAttribute>()
				.Should().Contain(a => a.Policy == ResgridResources.Contacts_View);

		#endregion Calendar, routing, route contacts

		#region Logs, approvals, types, distribution lists, links

		[Test]
		public async Task A_new_log_drops_another_departments_units_and_people_and_an_unchecked_call()
		{
			Log saved = null;
			M<IWorkLogsService>().Setup(x => x.SaveLogAsync(It.IsAny<Log>(), It.IsAny<CancellationToken>()))
				.Callback((Log l, CancellationToken _) => saved = l).ReturnsAsync((Log l, CancellationToken _) => l);
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId)).ReturnsAsync(new List<Unit> { new Unit { UnitId = 7, DepartmentId = DepartmentId } });
			M<IDepartmentsService>().Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName> { new PersonName { UserId = "own" } });
			M<IDepartmentGroupsService>().Setup(x => x.GetGroupByIdAsync(88, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 88, DepartmentId = OtherDepartmentId });
			var model = new NewLogView { LogType = LogTypes.Callback, Log = new Log { Narrative = "Called back", CallId = 500, StationGroupId = 88, OfficerUserId = "foreign" } };

			await Build<LogsController>().NewLog(model, Form(new Dictionary<string, StringValues>
			{
				["unit_personnel_7"] = "own,foreign",
				["unit_personnel_900"] = "own",
				["nonUnitPersonnel"] = "foreign"
			}), null, CancellationToken.None);

			saved.Should().NotBeNull();
			saved.CallId.Should().BeNull("no call was chosen, so the posted Log.CallId was never checked");
			saved.StationGroupId.Should().BeNull();
			saved.OfficerUserId.Should().BeNull();
			saved.Units.Select(u => u.UnitId).Should().Equal(7);
			saved.Users.Select(u => u.UserId).Should().Equal("own");
		}

		[Test]
		public async Task Approval_delegate_dates_are_days_of_the_department()
		{
			await Build<ApprovalsController>().SaveDelegate(null, "deputy", new DateTime(2026, 1, 10), new DateTime(2026, 1, 12), CancellationToken.None);

			// Midnight in the department (Eastern, UTC-5 in January).
			M<IApprovalChainService>().Verify(x => x.SaveDelegateAsync(DepartmentId, UserId, "deputy",
				new DateTime(2026, 1, 10, 5, 0, 0), new DateTime(2026, 1, 12, 5, 0, 0), UserId, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Contact_note_type_colour_changes_while_its_name_stays()
		{
			var type = new ContactNoteType { ContactNoteTypeId = "t1", DepartmentId = DepartmentId, Name = "General", Color = "#000000" };
			M<Resgrid.Model.Services.IAuthorizationService>().Setup(x => x.CanUserEditContactNoteTypeAsync(UserId, "t1")).ReturnsAsync(true);
			M<IContactsService>().Setup(x => x.GetContactNoteTypesByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<ContactNoteType> { type, new ContactNoteType { ContactNoteTypeId = "t2", Name = "Access" } });
			M<IContactsService>().Setup(x => x.GetContactNoteTypeByIdAsync("t1")).ReturnsAsync(type);

			await Build<TypesController>().EditContactNoteType(new NewContactNoteCategoryView { TypeId = "t1", Name = "General", Color = "#ffffff" }, CancellationToken.None);
			M<IContactsService>().Verify(x => x.SaveContactNoteTypeAsync(It.Is<ContactNoteType>(t => t.Color == "#ffffff"), It.IsAny<CancellationToken>()), Times.Once);

			// Another type's name is still taken.
			(await Build<TypesController>().EditContactNoteType(new NewContactNoteCategoryView { TypeId = "t1", Name = "Access", Color = "#ffffff" }, CancellationToken.None)).Should().BeOfType<ViewResult>();
			M<IContactsService>().Verify(x => x.SaveContactNoteTypeAsync(It.IsAny<ContactNoteType>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task An_unknown_distribution_list_is_refused() =>
			ShouldBeRefused(await Build<DistributionListsController>().GetMembersForList(404));

		[TestCase(200, false)]
		[TestCase(300, true)]
		public async Task A_department_links_another_department_once(int alreadyLinkedTo, bool saved)
		{
			M<ILimitsService>().Setup(x => x.CanDepartmentUseLinksAsync(It.IsAny<int>())).ReturnsAsync(true);
			M<IDepartmentLinksService>().Setup(x => x.GetDepartmentByLinkCodeAsync("CODE")).ReturnsAsync(new Department { DepartmentId = 200 });
			M<IDepartmentLinksService>().Setup(x => x.GetAllLinksForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentLink> { new DepartmentLink { DepartmentId = DepartmentId, LinkedDepartmentId = alreadyLinkedTo } });

			await Build<LinksController>().New(new NewLinksView { LinkCode = "CODE" }, CancellationToken.None);

			M<IDepartmentLinksService>().Verify(x => x.SaveAsync(It.IsAny<DepartmentLink>(), It.IsAny<CancellationToken>()), saved ? Times.Once() : Times.Never());
			M<IEmailService>().Verify(x => x.SendNewDepartmentLinkMailAsync(It.IsAny<DepartmentLink>()), saved ? Times.Once() : Times.Never());
		}

		[Test]
		public async Task A_link_past_the_message_cap_is_saved_without_its_email()
		{
			M<ILimitsService>().Setup(x => x.CanDepartmentUseLinksAsync(It.IsAny<int>())).ReturnsAsync(true);
			M<IDepartmentLinksService>().Setup(x => x.GetDepartmentByLinkCodeAsync("CODE")).ReturnsAsync(new Department { DepartmentId = 200 });
			M<IDepartmentAbuseLimiter>().Setup(x => x.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			await Build<LinksController>().New(new NewLinksView { LinkCode = "CODE" }, CancellationToken.None);

			M<IDepartmentLinksService>().Verify(x => x.SaveAsync(It.IsAny<DepartmentLink>(), It.IsAny<CancellationToken>()), Times.Once);
			M<IEmailService>().Verify(x => x.SendNewDepartmentLinkMailAsync(It.IsAny<DepartmentLink>()), Times.Never);
		}

		#endregion Logs, approvals, types, distribution lists, links

		#region Subscription and chatbot limits

		[Test]
		public void A_plan_cancellation_never_picks_an_add_on_subscription()
		{
			var addon = new StripeSubscription { Id = "sub_addon" };
			var plan = new StripeSubscription { Id = "sub_plan" };
			var ended = new StripeSubscription { Id = "sub_ended", EndedAt = new DateTime(2026, 1, 1) };
			var all = new[] { addon, ended, plan };

			SubscriptionController.PickPlanSubscription(all, "sub_plan", null).Should().BeSameAs(plan);
			SubscriptionController.PickPlanSubscription(all, "sub_ended", "sub_plan").Should().BeSameAs(plan);
			SubscriptionController.PickPlanSubscription(all, null, "").Should().BeNull("an unknown plan subscription must not end an add-on");
			SubscriptionController.PickPlanSubscription(null, "sub_plan").Should().BeNull();
		}

		[TestCase(null, 30, 30)]
		[TestCase(0, 30, 30)]
		[TestCase(-5, 30, 30)]
		[TestCase(10, 30, 10)]
		[TestCase(5000, 30, 30)]
		[TestCase(10, 0, 10)]
		public void Chatbot_limits_never_exceed_the_operators(int? configured, int operatorMaximum, int expected) =>
			ChatbotDepartmentConfig.EffectiveRateLimit(configured, operatorMaximum).Should().Be(expected);

		#endregion Subscription and chatbot limits
	}
}
