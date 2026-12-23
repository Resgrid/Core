using System;
using System.Collections.Generic;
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
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Calls;
using Resgrid.Web.Areas.User.Models.Dispatch;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The web dispatch pages: a posted call only takes the department's own groups, roles and contacts, every read of one call
	/// follows its view rule, and the call lists ask for their delete and close rights once and show department time.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class DispatchControllerCallAccessTests
	{
		private const int DepartmentId = 12;
		private const int OtherDepartmentId = 99;
		private const string UserId = "dispatcher-1";
		private const int CallId = 42;

		private Dictionary<Type, Mock> _mocks;
		private Call _saved;
		private Call _stored;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_saved = null;
			_stored = new Call { CallId = CallId, DepartmentId = DepartmentId, Name = "Structure fire", State = (int)CallStates.Active, CheckInTimersEnabled = true, LoggedOn = new DateTime(2026, 1, 15, 17, 0, 0) };

			Localizer<Resgrid.Localization.Areas.User.Dispatch.Call>();
			Localizer<Resgrid.Localization.Common>();
			Localizer<Resgrid.Localization.Areas.User.Department.Department>();

			var department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<IdentityUser>());
			M<IUserProfileService>().Setup(x => x.GetAllProfilesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>());
			M<IUnitsService>().Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>());
			M<IContactsService>().Setup(x => x.GetAllContactsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Contact> { new Contact { ContactId = "ours", DepartmentId = DepartmentId, CompanyName = "Acme Plant" } });
			M<ICallsService>().Setup(x => x.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());
			M<ICallsService>().Setup(x => x.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<DepartmentCallPriority> { new DepartmentCallPriority { DepartmentCallPriorityId = 0, Name = "Low", IsDefault = true } });
			M<ICallsService>().Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call c, CancellationToken _) =>
				{
					_saved = c;
					if (c.CallId == 0)
						c.CallId = CallId;
					return c;
				});
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(() => _stored);
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			Authorization.Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(true);
			M<IDispatchScopeService>().Setup(x => x.FilterCallsForUserAsync(DepartmentId, UserId, It.IsAny<List<Call>>())).ReturnsAsync((int _, string __, List<Call> calls) => calls);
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

		private Mock<IAuthorizationService> Authorization => M<IAuthorizationService>();

		private DispatchController Build(params Claim[] claims)
		{
			var constructor = typeof(DispatchController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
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
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (DispatchController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			controller.TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		private static Claim ContactsView => new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View);

		private static void ShouldBeRefused(IActionResult result) =>
			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");

		#region New call

		private static NewCallView NewCallForm() => new NewCallView
		{
			Call = new Call { Name = "Transfer", NatureOfCall = "Dialysis transfer", Address = "1 Main St" },
			Latitude = "39.7392",
			Longitude = "-104.9903"
		};

		[Test]
		public async Task A_new_call_takes_only_the_departments_own_groups_and_roles()
		{
			M<IDepartmentGroupsService>().Setup(x => x.GetGroupByIdAsync(1, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 1, DepartmentId = DepartmentId });
			M<IDepartmentGroupsService>().Setup(x => x.GetGroupByIdAsync(2, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 2, DepartmentId = OtherDepartmentId });
			M<IPersonnelRolesService>().Setup(x => x.GetRoleByIdAsync(3)).ReturnsAsync(new PersonnelRole { PersonnelRoleId = 3, DepartmentId = DepartmentId });
			M<IPersonnelRolesService>().Setup(x => x.GetRoleByIdAsync(4)).ReturnsAsync(new PersonnelRole { PersonnelRoleId = 4, DepartmentId = OtherDepartmentId });
			var form = new FormCollection(new Dictionary<string, StringValues>
			{
				["dispatchGroup_1"] = "on", ["dispatchGroup_2"] = "on", ["dispatchRole_3"] = "on", ["dispatchRole_4"] = "on"
			});

			(await Build().NewCall(NewCallForm(), form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			_saved.GroupDispatches.Select(x => x.DepartmentGroupId).Should().Equal(1);
			_saved.RoleDispatches.Select(x => x.RoleId).Should().Equal(3);
		}

		[TestCase(true, 1)]
		[TestCase(false, 0)]
		public async Task A_new_call_links_only_contacts_its_form_offered(bool mayViewContacts, int expected)
		{
			var model = NewCallForm();
			model.PrimaryContact = "theirs";
			model.AdditionalContacts = new List<string> { "ours", "theirs" };

			(await Build(mayViewContacts ? new[] { ContactsView } : Array.Empty<Claim>()).NewCall(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None))
				.Should().BeOfType<RedirectToActionResult>();

			_saved.Contacts.Select(x => x.ContactId).Should().Equal(Enumerable.Repeat("ours", expected));
		}

		#endregion New call

		#region Reads of one call

		[Test]
		public async Task A_member_who_may_not_see_the_call_gets_none_of_its_content()
		{
			_stored.CallNotes = new List<CallNote>();
			M<ICallsService>().Setup(x => x.GetCallAttachmentAsync(6)).ReturnsAsync(Attachment(6, CallAttachmentTypes.Image));
			var controller = Build();

			ShouldBeRefused(await controller.GetCallNotes(CallId));
			ShouldBeRefused(await controller.GetCheckInTimerStatuses(CallId));
			ShouldBeRefused(await controller.GetCheckInHistory(CallId));
			ShouldBeRefused(await controller.PerformCheckIn(new PerformCheckInInput { CallId = CallId }, CancellationToken.None));
			ShouldBeRefused(await controller.GetCallFile(6));
			ShouldBeRefused(await controller.GetCallImage(CallId, 6, null));
			M<ICheckInTimerService>().Verify(x => x.PerformCheckInAsync(It.IsAny<CheckInRecord>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_call_of_another_department_is_refused_even_when_the_member_belongs_there_too()
		{
			_stored.DepartmentId = OtherDepartmentId;
			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(true);
			var controller = Build();

			ShouldBeRefused(await controller.GetCallNotes(CallId));
			ShouldBeRefused(await controller.GetCallById(CallId));
			ShouldBeRefused(await controller.GetMapDataForCall(CallId));
			ShouldBeRefused(await controller.GetCallDispatchAudio(CallId));
		}

		private CallAttachment Attachment(int id, CallAttachmentTypes type, bool deleted = false) => new CallAttachment
		{
			CallAttachmentId = id, CallId = CallId, Call = _stored, CallAttachmentType = (int)type, FileName = "scene.jpg", Data = new[] { (byte)id }, IsDeleted = deleted
		};

		[Test]
		public async Task A_member_who_may_see_the_call_gets_its_file_and_image()
		{
			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(true);
			M<ICallsService>().Setup(x => x.GetCallAttachmentAsync(6)).ReturnsAsync(Attachment(6, CallAttachmentTypes.Image));

			(await Build().GetCallFile(6)).Should().BeOfType<FileContentResult>().Which.FileContents.Should().Equal(6);
			(await Build().GetCallImage(CallId, 6, null)).Should().BeOfType<FileContentResult>().Which.FileContents.Should().Equal(6);
		}

		[Test]
		public async Task Dispatch_audio_is_the_audio_and_never_another_or_a_deleted_file()
		{
			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(true);
			_stored.Attachments = new List<CallAttachment>
			{
				Attachment(1, CallAttachmentTypes.Image), Attachment(2, CallAttachmentTypes.DispatchAudio, deleted: true), Attachment(3, CallAttachmentTypes.DispatchAudio)
			};

			(await Build().GetCallDispatchAudio(CallId)).Should().BeOfType<FileContentResult>().Which.FileContents.Should().Equal(3);

			_stored.Attachments = new List<CallAttachment> { Attachment(1, CallAttachmentTypes.Image) };
			(await Build().GetCallDispatchAudio(CallId)).Should().BeOfType<RedirectToActionResult>();
		}

		[TestCase(DepartmentId, true)]
		[TestCase(OtherDepartmentId, false)]
		public async Task A_check_in_names_only_a_unit_of_the_department(int unitDepartmentId, bool recorded)
		{
			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(true);
			M<IUnitsService>().Setup(x => x.GetUnitByIdAsync(7)).ReturnsAsync(new Unit { UnitId = 7, DepartmentId = unitDepartmentId });
			M<ICheckInTimerService>().Setup(x => x.PerformCheckInAsync(It.IsAny<CheckInRecord>(), It.IsAny<CancellationToken>())).ReturnsAsync((CheckInRecord r, CancellationToken _) => r);

			var result = await Build().PerformCheckIn(new PerformCheckInInput { CallId = CallId, UnitId = 7 }, CancellationToken.None);

			if (recorded)
				result.Should().BeOfType<JsonResult>();
			else
				result.Should().BeOfType<BadRequestResult>();
			M<ICheckInTimerService>().Verify(x => x.PerformCheckInAsync(It.IsAny<CheckInRecord>(), It.IsAny<CancellationToken>()), recorded ? Times.Once() : Times.Never());
		}

		#endregion Reads of one call

		#region Lists

		private static List<CallListJson> Rows(IActionResult result) => result.Should().BeOfType<JsonResult>().Which.Value.Should().BeOfType<List<CallListJson>>().Which;

		[Test]
		public async Task The_active_list_asks_for_its_rights_once_and_shows_department_time()
		{
			var second = new Call { CallId = 43, DepartmentId = DepartmentId, Name = "Second", LoggedOn = new DateTime(2026, 1, 14, 17, 0, 0) };
			M<ICallsService>().Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call> { _stored, second });
			Authorization.Setup(x => x.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, It.IsAny<IEnumerable<Call>>()))
				.ReturnsAsync(new Dictionary<int, (bool CanDelete, bool CanClose)> { [CallId] = (false, true) });

			var rows = Rows(await Build().GetActiveCallsList());

			rows.Select(x => x.CallId).Should().Equal(CallId, 43);
			rows[0].CanCloseCall.Should().BeTrue();
			rows[0].CanDeleteCall.Should().BeFalse();
			rows[0].Timestamp.Should().Contain("12:00", "17:00 UTC is noon in the department");
			rows[1].CanCloseCall.Should().BeFalse("a call missing from the answer allows neither");
			Authorization.Verify(x => x.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, It.IsAny<IEnumerable<Call>>()), Times.Once);
			Authorization.Verify(x => x.CanUserDeleteCallAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
			Authorization.Verify(x => x.CanUserCloseCallAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task The_active_lists_mark_only_the_calls_the_member_is_on()
		{
			var second = new Call { CallId = 43, DepartmentId = DepartmentId, Name = "Second", LoggedOn = new DateTime(2026, 1, 14, 17, 0, 0) };
			M<ICallsService>().Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call> { _stored, second });
			M<ICallsService>().Setup(x => x.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId)).ReturnsAsync(new HashSet<int> { 43 });
			Authorization.Setup(x => x.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, It.IsAny<IEnumerable<Call>>()))
				.ReturnsAsync(new Dictionary<int, (bool CanDelete, bool CanClose)>());

			Rows(await Build().GetActiveCallsList()).Where(x => x.IsCurrentUserOnCall).Select(x => x.CallId).Should().Equal(43);

			var grid = (await Build().GetActiveCallsForGrid()).Should().BeOfType<JsonResult>().Which.Value.Should().BeOfType<List<CallJson>>().Which;
			grid.Where(x => x.IsCurrentUserOnCall).Select(x => x.CallId).Should().Equal(43);
		}

		[Test]
		public async Task The_archived_list_leaves_out_calls_outside_the_members_area()
		{
			var outside = new Call { CallId = 43, DepartmentId = DepartmentId, Name = "Out of area", LoggedOn = DateTime.UtcNow };
			M<ICallsService>().Setup(x => x.GetClosedCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call> { _stored, outside });
			M<IDispatchScopeService>().Setup(x => x.FilterCallsForUserAsync(DepartmentId, UserId, It.IsAny<List<Call>>()))
				.ReturnsAsync((int _, string __, List<Call> calls) => calls.Where(c => c != outside).ToList());

			Rows(await Build().GetArchivedCallsList(null)).Select(x => x.CallId).Should().Equal(CallId);
		}

		#endregion Lists
	}
}
