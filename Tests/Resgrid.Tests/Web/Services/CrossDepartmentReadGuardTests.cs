using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Device;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Ids are sequential across departments, so an action that takes one must compare departments: a calendar export, a unit's
	/// push registration (whoever is registered receives that unit's dispatches) and an admin-only note.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CrossDepartmentReadGuardTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "member";
		private ControllerContext _context;

		[SetUp]
		public void SetUp()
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
			_context = new ControllerContext { HttpContext = httpContext };
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		[TestCase(DepartmentId, true)]
		[TestCase(DepartmentId + 1, false)]
		public async Task A_calendar_export_is_only_for_the_callers_department(int itemDepartmentId, bool exported)
		{
			var calendar = new Mock<ICalendarService>();
			calendar.Setup(x => x.GetCalendarItemByIdAsync(5)).ReturnsAsync(new CalendarItem { CalendarItemId = 5, DepartmentId = itemDepartmentId });
			var export = new Mock<ICalendarExportService>();
			export.Setup(x => x.GenerateICalForItemAsync(5)).ReturnsAsync("BEGIN:VCALENDAR");
			var controller = new CalendarExportController(export.Object, calendar.Object, null, null, null, null, null) { ControllerContext = _context };

			var result = await controller.ExportICalFile(5);

			(result is FileContentResult).Should().Be(exported);
			export.Verify(x => x.GenerateICalForItemAsync(5), exported ? Times.Once() : Times.Never());
		}

		[Test]
		public async Task A_unit_device_registers_under_the_callers_own_department_code()
		{
			CqrsEvent queued = null;
			var controller = Devices(DepartmentId, e => queued = e);

			await controller.RegisterUnitDevice(new PushRegistrationInput { Platform = 1, Token = "token", Prefix = "VICT", UnitId = "42" });

			var registration = ObjectSerialization.Deserialize<PushRegisterionEvent>(queued.Data);
			registration.PushLocation.Should().Be("MINE");
			registration.UnitId.Should().Be(42);
		}

		[TestCase(DepartmentId + 1, "42")]
		[TestCase(DepartmentId, "not a number")]
		public async Task A_unit_of_another_department_or_a_bad_id_is_not_registered(int unitDepartmentId, string unitId)
		{
			CqrsEvent queued = null;
			var controller = Devices(unitDepartmentId, e => queued = e);

			var result = await controller.RegisterUnitDevice(new PushRegistrationInput { Platform = 1, Token = "token", UnitId = unitId });

			result.Result.Should().BeOfType<BadRequestResult>();
			queued.Should().BeNull();
		}

		[TestCase(true, false)]
		[TestCase(false, true)]
		public async Task An_admin_only_note_is_not_readable_by_id_for_a_member(bool adminOnly, bool readable)
		{
			var notes = new Mock<INotesService>();
			notes.Setup(x => x.GetNoteByIdAsync(3)).ReturnsAsync(new Note { NoteId = 3, DepartmentId = DepartmentId, IsAdminOnly = adminOnly, Title = "t", Body = "b" });

			var result = await Notes(notes).GetNote(3);

			(result.Result is UnauthorizedResult).Should().Be(!readable);
		}

		[Test]
		public async Task Unexpired_notes_are_the_current_ones()
		{
			var now = DateTime.UtcNow;
			var notes = new Mock<INotesService>();
			notes.Setup(x => x.GetNotesForDepartmentFilteredAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<Note>
			{
				new Note { NoteId = 1, DepartmentId = DepartmentId, Title = "always", Body = "" },
				new Note { NoteId = 2, DepartmentId = DepartmentId, Title = "current", Body = "", StartsOn = now.AddDays(-1), ExpiresOn = now.AddDays(1) },
				new Note { NoteId = 3, DepartmentId = DepartmentId, Title = "expired", Body = "", ExpiresOn = now.AddDays(-1) },
				new Note { NoteId = 4, DepartmentId = DepartmentId, Title = "future", Body = "", StartsOn = now.AddDays(1) }
			});

			var result = await Notes(notes).GetAllUnexpiredNotesByCategory(null, true);

			result.Value.Data.Select(x => x.Title).Should().BeEquivalentTo("always", "current");
		}

		[Test]
		public void The_group_audit_entry_leaves_out_the_printer_key()
		{
			var method = typeof(Resgrid.Web.Areas.User.Controllers.GroupsController).GetMethod("AuditJson", BindingFlags.NonPublic | BindingFlags.Static);
			var group = new DepartmentGroup { Name = "Station 1", PrinterData = "{\"PrinterId\":7,\"PrinterName\":\"Desk\",\"ApiKey\":\"stored-secret\"}" };

			var json = (string)method.Invoke(null, new object[] { group });

			json.Should().Contain("Station 1").And.Contain("Desk").And.NotContain("stored-secret");
			group.PrinterData.Should().Contain("stored-secret", "only the audit copy is trimmed");
		}

		private NotesController Notes(Mock<INotesService> notes)
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department
			{
				DepartmentId = DepartmentId, ManagingUserId = "owner", TimeZone = "UTC", AdminUsers = new List<string>()
			});
			return new NotesController(departments.Object, notes.Object, Mock.Of<Resgrid.Model.Services.IAuthorizationService>(), Mock.Of<IEventAggregator>()) { ControllerContext = _context };
		}

		private DevicesController Devices(int unitDepartmentId, Action<CqrsEvent> queued)
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Code = "MINE" });
			var units = new Mock<IUnitsService>();
			units.Setup(x => x.GetUnitByIdAsync(42)).ReturnsAsync(new Unit { UnitId = 42, DepartmentId = unitDepartmentId });
			var queue = new Mock<ICqrsProvider>();
			queue.Setup(x => x.EnqueueCqrsEventAsync(It.IsAny<CqrsEvent>())).Callback(queued).ReturnsAsync(true);
			return new DevicesController(Mock.Of<IPushService>(), queue.Object, departments.Object, units.Object) { ControllerContext = _context };
		}
	}
}
