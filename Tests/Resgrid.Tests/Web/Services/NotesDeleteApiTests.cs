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
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Notes;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 DeleteNote and the CanDelete flag the apps show their Delete button from: administrators any note, everyone else the
	/// notes they wrote, and never a note of another department.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class NotesDeleteApiTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "member";

		private Mock<INotesService> _notes;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IEventAggregator> _events;

		[SetUp]
		public void SetUp()
		{
			_notes = new Mock<INotesService>();
			_authorization = new Mock<IAuthorizationService>();
			_events = new Mock<IEventAggregator>();
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private NotesController Build(bool deleteClaim = true, bool admin = false)
		{
			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) };
			if (deleteClaim)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department
			{
				DepartmentId = DepartmentId, ManagingUserId = admin ? UserId : "owner", TimeZone = "UTC", AdminUsers = new List<string>()
			});

			return new NotesController(departments.Object, _notes.Object, _authorization.Object, _events.Object) { ControllerContext = new ControllerContext { HttpContext = http } };
		}

		[TestCase(UserId, false, false, true)]
		[TestCase("MEMBER", false, false, true)]
		[TestCase("other", false, false, false)]
		[TestCase(null, false, false, false)]
		[TestCase(UserId, true, false, false)]
		[TestCase("other", true, true, true)]
		public void Administrators_delete_any_note_and_a_member_their_own_visible_one(string author, bool adminOnly, bool isAdmin, bool allowed)
		{
			new Note { UserId = author, IsAdminOnly = adminOnly }.CanBeDeletedBy(UserId, isAdmin).Should().Be(allowed);
		}

		[Test]
		public async Task Deleting_a_note_removes_it_and_writes_the_audit_event()
		{
			var note = new Note { NoteId = 3, DepartmentId = DepartmentId, UserId = UserId, Title = "BW", Body = "b" };
			_notes.Setup(x => x.GetNoteByIdAsync(3)).ReturnsAsync(note);
			_authorization.Setup(x => x.CanUserDeleteNoteAsync(UserId, 3, DepartmentId)).ReturnsAsync(true);

			var result = (await Build().DeleteNote(3, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<DeleteNoteResult>().Subject;

			result.Id.Should().Be("3");
			result.Status.Should().Be(ResponseHelper.Deleted);
			_notes.Verify(x => x.DeleteAsync(note, It.IsAny<CancellationToken>()), Times.Once);
			_events.Verify(x => x.SendMessage(It.Is<AuditEvent>(e => e.Type == AuditLogTypes.NoteRemoved && e.UserId == UserId && e.DepartmentId == DepartmentId && e.Before.Contains("BW"))), Times.Once);
		}

		[Test]
		public async Task A_note_the_caller_may_not_delete_stays()
		{
			_notes.Setup(x => x.GetNoteByIdAsync(3)).ReturnsAsync(new Note { NoteId = 3, DepartmentId = DepartmentId + 1 });

			(await Build().DeleteNote(3, CancellationToken.None)).Result.Should().BeOfType<UnauthorizedResult>();

			_notes.Verify(x => x.DeleteAsync(It.IsAny<Note>(), It.IsAny<CancellationToken>()), Times.Never);
			_events.Verify(x => x.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task A_note_that_is_already_gone_is_not_found()
		{
			var result = (await Build().DeleteNote(3, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<DeleteNoteResult>().Subject;

			result.Status.Should().Be(ResponseHelper.NotFound);
		}

		[TestCase(true, false, new[] { "mine" })]
		[TestCase(true, true, new[] { "mine", "theirs" })]
		[TestCase(false, false, new string[0])]
		public async Task The_list_says_which_notes_the_caller_can_delete(bool deleteClaim, bool admin, string[] deletable)
		{
			_notes.Setup(x => x.GetNotesForDepartmentFilteredAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<Note>
			{
				new Note { NoteId = 1, DepartmentId = DepartmentId, UserId = UserId, Title = "mine", Body = "" },
				new Note { NoteId = 2, DepartmentId = DepartmentId, UserId = "other", Title = "theirs", Body = "" }
			});

			var controller = Build(deleteClaim, admin);

			(await controller.GetAllNotes()).Value.Data.Where(x => x.CanDelete).Select(x => x.Title).Should().BeEquivalentTo(deletable);
			(await controller.GetAllUnexpiredNotesByCategory(null, true)).Value.Data.Where(x => x.CanDelete).Select(x => x.Title).Should().BeEquivalentTo(deletable);
		}
	}
}
