using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.CallFiles;
using Resgrid.Web.Services.Models.v4.CallNotes;
using Resgrid.Web.Services.Models.v4.Calls;
using Resgrid.Web.Services.Models.v4.Contacts;
using Resgrid.Web.ServicesCore.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 call notes, files and lists: reads follow the call's view rule (group-scoped dispatch) with the system API key as the
	/// one exception, the lists count attachments without loading them, a new dispatch time is taken only by a call that still
	/// waits for one, and values an app sends are read the same in every culture and never lose the note or file.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallContentApiScopeTests
	{
		private const int DepartmentId = 10;
		private const int CallId = 42;
		private const string UserId = "responder-1";

		private Dictionary<Type, Mock> _mocks;
		private Call _call;
		private CallNote _savedNote;
		private CallAttachment _savedFile;
		private Activity _activity;
		private CultureInfo _culture;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentCulture;
			_mocks = new Dictionary<Type, Mock>();
			_savedNote = null;
			_savedFile = null;
			_call = new Call { CallId = CallId, DepartmentId = DepartmentId, State = (int)CallStates.Active, Name = "Structure fire", LoggedOn = DateTime.UtcNow };
			_activity = new Activity(nameof(CallContentApiScopeTests)).Start();

			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(() => _call);
			M<ICallsService>().Setup(x => x.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());
			M<ICallsService>().Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>())).ReturnsAsync((Call c, CancellationToken _) => c);
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			M<ICallsService>().Setup(x => x.SaveCallNoteAsync(It.IsAny<CallNote>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((CallNote n, CancellationToken _) => { n.CallNoteId = 5; _savedNote = n; return n; });
			M<ICallsService>().Setup(x => x.SaveCallAttachmentAsync(It.IsAny<CallAttachment>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((CallAttachment a, CancellationToken _) => { a.CallAttachmentId = 6; _savedFile = a; return a; });

			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(true);
			Authorization.Setup(x => x.CanUserAddCallDataAsync(UserId, CallId, DepartmentId)).ReturnsAsync(true);
			Authorization.Setup(x => x.CanUserEditCallAsync(UserId, CallId)).ReturnsAsync(true);
			Authorization.Setup(x => x.CanUserDeleteCallAsync(UserId, CallId, DepartmentId)).ReturnsAsync(true);

			M<IDispatchScopeService>().Setup(x => x.FilterCallsForUserAsync(DepartmentId, UserId, It.IsAny<List<Call>>())).ReturnsAsync((int _, string __, List<Call> calls) => calls);
			M<IProtectedReadService>().Setup(x => x.ResolveForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<Call>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Returns<int, IReadOnlyList<Call>, string, string, CancellationToken>((_, calls, __, ___, ____) =>
					Task.FromResult<IReadOnlyList<ProtectedReadResult>>(calls.Select(c => new ProtectedReadResult { Call = c }).ToList()));
			M<IProtectedReadService>().Setup(x => x.ResolveNotesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<CallNote>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
			M<IProtectedReadService>().Setup(x => x.ResolveAttachmentsForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<CallAttachment>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());

			M<IProtectedWriteService>().Setup(x => x.PreflightWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
			M<IProtectedWriteService>().Setup(x => x.PrepareCallNoteWriteAsync(It.IsAny<int>(), It.IsAny<CallNote>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
			M<IProtectedWriteService>().Setup(x => x.PrepareCallAttachmentWriteAsync(It.IsAny<int>(), It.IsAny<CallAttachment>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedWriteResult { Success = true });
		}

		[TearDown]
		public void TearDown()
		{
			CultureInfo.CurrentCulture = _culture;
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private Mock<IAuthorizationService> Authorization => M<IAuthorizationService>();

		private T Build<T>(bool systemKey = false) where T : ControllerBase
		{
			var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				// The real one, over an empty store: an unkeyed request is always a first attempt.
				if (p.ParameterType == typeof(IInboundEmailReceiptsService))
					return new Resgrid.Services.InboundEmailReceiptsService(new Resgrid.Tests.Mocks.MockInboundEmailReceiptsRepository(), TimeProvider.System);

				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var identity = systemKey
				? new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()), new Claim(ResgridClaimTypes.Data.ServiceAccount, "true") }, "SystemApiKey")
				: new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (T)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private static TValue Ok<TValue>(ActionResult<TValue> result) => (TValue)result.Result.Should().BeOfType<OkObjectResult>().Which.Value;

		#region Notes and files

		private void ArrangeContent()
		{
			_call.CallNotes = new List<CallNote> { new CallNote { CallNoteId = 1, CallId = CallId, Note = "On scene", UserId = UserId, Timestamp = DateTime.UtcNow } };
			_call.Attachments = new List<CallAttachment>
			{
				new CallAttachment { CallAttachmentId = 1, CallId = CallId, FileName = "kept.pdf", CallAttachmentType = (int)CallAttachmentTypes.File },
				new CallAttachment { CallAttachmentId = 2, CallId = CallId, FileName = "removed.pdf", CallAttachmentType = (int)CallAttachmentTypes.File, IsDeleted = true }
			};
		}

		[Test]
		public async Task A_member_who_may_not_see_the_call_gets_neither_its_notes_nor_its_files()
		{
			ArrangeContent();
			Authorization.Setup(x => x.CanUserViewCallAsync(UserId, CallId)).ReturnsAsync(false);

			(await Build<CallNotesController>().GetCallNotes(CallId.ToString())).Result.Should().BeOfType<UnauthorizedResult>();
			(await Build<CallFilesController>().GetFilesForCall(CallId, false, 0)).Result.Should().BeOfType<UnauthorizedResult>();
		}

		[Test]
		public async Task A_member_who_may_see_the_call_gets_its_files_without_the_deleted_ones()
		{
			ArrangeContent();

			var result = Ok(await Build<CallFilesController>().GetFilesForCall(CallId, false, 0));

			result.Data.Select(x => x.FileName).Should().Equal("kept.pdf");
		}

		[Test]
		public async Task The_system_key_reads_files_without_a_member_check()
		{
			ArrangeContent();
			Authorization.Setup(x => x.CanUserViewCallAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(false);

			var result = Ok(await Build<CallFilesController>(systemKey: true).GetFilesForCall(CallId, false, 0));

			result.Data.Should().ContainSingle();
		}

		[Test]
		public async Task A_call_id_that_is_not_a_number_is_a_bad_request()
		{
			(await Build<CallNotesController>().GetCallNotes("abc")).Result.Should().BeOfType<BadRequestResult>();
			(await Build<CallNotesController>().SaveCallNote(new SaveCallNoteInput { CallId = "abc", Note = "x" }, CancellationToken.None)).Result.Should().BeOfType<BadRequestResult>();
			(await Build<CallFilesController>().SaveCallFile(new SaveCallFileInput { CallId = "abc", Data = "AQID" }, CancellationToken.None)).Result.Should().BeOfType<BadRequestResult>();
			(await Build<CallsController>().DeleteCall("abc")).Result.Should().BeOfType<BadRequestResult>();
		}

		[TestCase("39.5296", "-119.8138", true)]
		[TestCase("39.5296", "unknown", false)]
		public async Task A_note_keeps_a_readable_point_and_is_saved_without_an_unreadable_one(string latitude, string longitude, bool hasPoint)
		{
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

			await Build<CallNotesController>().SaveCallNote(new SaveCallNoteInput { CallId = CallId.ToString(), Note = "Hydrant", Latitude = latitude, Longitude = longitude }, CancellationToken.None);

			_savedNote.Should().NotBeNull();
			_savedNote.Latitude.Should().Be(hasPoint ? 39.5296m : (decimal?)null);
			_savedNote.Longitude.Should().Be(hasPoint ? -119.8138m : (decimal?)null);
		}

		[TestCase((int)CallAttachmentTypes.Image, (int)CallAttachmentTypes.Image)]
		[TestCase(0, (int)CallAttachmentTypes.File)]
		[TestCase(99, (int)CallAttachmentTypes.File)]
		public async Task A_file_of_an_unknown_type_is_kept_as_a_plain_file(int sent, int stored)
		{
			CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

			await Build<CallFilesController>().SaveCallFile(new SaveCallFileInput
			{
				CallId = CallId.ToString(), Type = sent, Name = "scene.png", Data = "AQID", Latitude = "39.5296", Longitude = "n/a"
			}, CancellationToken.None);

			_savedFile.Should().NotBeNull();
			_savedFile.CallAttachmentType.Should().Be(stored);
			_savedFile.Latitude.Should().Be(39.5296m);
			_savedFile.Longitude.Should().BeNull();
		}

		#endregion Notes and files

		#region Lists

		private static readonly CallContentCounts Counts = new CallContentCounts { CallId = CallId, NoteCount = 2, AudioCount = 1, ImageCount = 3, FileCount = 4 };

		[Test]
		public async Task The_active_calls_list_counts_attachments_without_loading_any()
		{
			M<ICallsService>().Setup(x => x.GetActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call> { _call });
			M<ICallsService>().Setup(x => x.GetCallContentCountsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<int, CallContentCounts> { [CallId] = Counts });

			ShouldBeCountedWithoutAttachments(Ok(await Build<CallsController>().GetActiveCalls()));
		}

		[Test]
		public async Task The_call_list_of_a_date_range_counts_attachments_without_loading_any()
		{
			M<ICallsService>().Setup(x => x.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<Call> { _call });
			M<ICallsService>().Setup(x => x.GetCallContentCountsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<int, CallContentCounts> { [CallId] = Counts });

			ShouldBeCountedWithoutAttachments(Ok(await Build<CallsController>().GetCalls(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow)));
		}

		private void ShouldBeCountedWithoutAttachments(ActiveCallsResult result)
		{
			var row = result.Data.Should().ContainSingle().Which;
			row.NotesCount.Should().Be(2);
			row.AudioCount.Should().Be(1);
			row.ImgagesCount.Should().Be(3);
			row.FileCount.Should().Be(4);

			_call.Attachments.Should().BeNull("an attachment list without the files must never sit on a call that can be saved");
			M<ICallsService>().Verify(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), true, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
				It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
		}

		#endregion Lists

		#region Dispatch time and delete

		private Task<ActionResult<UpdateScheduledDispatchTimeResult>> Reschedule(DateTime date) =>
			Build<CallsController>().UpdateScheduledDispatchTime(new UpdateDispatchTimeInput { Id = CallId.ToString(), Date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified) });

		private void ShouldNotHaveSaved() => M<ICallsService>().Verify(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Never);

		[TestCase(CallStates.Closed)]
		[TestCase(CallStates.Cancelled)]
		[TestCase(CallStates.Active)]
		public async Task A_closed_or_already_live_call_takes_no_dispatch_time(CallStates state)
		{
			_call.State = (int)state;

			(await Reschedule(DateTime.UtcNow.AddHours(2))).Result.Should().BeOfType<BadRequestObjectResult>();

			ShouldNotHaveSaved();
		}

		[Test]
		public async Task A_scheduled_call_moves_to_its_new_time()
		{
			_call.DispatchOn = DateTime.UtcNow.AddHours(1);
			_call.HasBeenDispatched = false;
			var date = DateTime.UtcNow.AddHours(5);

			Ok(await Reschedule(date));

			_call.State.Should().Be((int)CallStates.Active);
			_call.DispatchOn.Should().BeCloseTo(date, TimeSpan.FromSeconds(1));
			_call.HasBeenDispatched.Should().BeFalse();
		}

		[Test]
		public async Task A_pending_call_given_a_time_becomes_a_scheduled_call()
		{
			_call.State = (int)CallStates.Pending;

			Ok(await Reschedule(DateTime.UtcNow.AddHours(5)));

			_call.State.Should().Be((int)CallStates.Active, "the scheduled-calls worker skips pending calls");
			_call.DispatchOn.Should().NotBeNull();
			_call.HasBeenDispatched.Should().BeFalse();
		}

		[Test]
		public async Task A_pending_call_takes_no_time_in_the_past()
		{
			_call.State = (int)CallStates.Pending;

			(await Reschedule(DateTime.UtcNow.AddHours(-1))).Result.Should().BeOfType<BadRequestObjectResult>();

			ShouldNotHaveSaved();
			_call.State.Should().Be((int)CallStates.Pending);
		}

		[Test]
		public async Task A_deleted_call_records_who_deleted_it_and_when()
		{
			Ok(await Build<CallsController>().DeleteCall(CallId.ToString()));

			_call.IsDeleted.Should().BeTrue();
			_call.DeletedByUserId.Should().Be(UserId);
			_call.DeletedOn.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
		}

		#endregion Dispatch time and delete

		[Test]
		public async Task A_contact_category_names_its_editor_and_survives_a_creator_without_a_profile()
		{
			M<IContactsService>().Setup(x => x.GetContactCategoriesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<ContactCategory>
			{
				new ContactCategory { ContactCategoryId = "c1", DepartmentId = DepartmentId, Name = "Vendors", AddedByUserId = "gone", AddedOn = DateTime.UtcNow, EditedByUserId = "editor", EditedOn = DateTime.UtcNow }
			});
			M<IUserProfileService>().Setup(x => x.GetProfileByUserIdAsync("editor", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "editor", FirstName = "Erin", LastName = "Editor" });

			var result = (await Build<ContactsController>().GetAllContactCategories()).Value;

			var category = result.Data.Should().ContainSingle().Which;
			category.AddedByUserName.Should().BeNull();
			category.EditedByUserName.Should().Be("Erin Editor");
		}
	}
}
