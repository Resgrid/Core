using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Reports.Shifts;
using Resgrid.Web.Areas.User.Models.Security;
using Resgrid.Web.Areas.User.Models.ShiftSharing;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts sharing on the website (shifts plan SM1 VS49, SM2 VS5/VS7/VS42): a linked department's roster only over a Department Link whose
	/// other side shares Roster toward the viewer (re-checked on every read), the Roster share kind's flags, the one-time token page (no-store,
	/// never TempData), permission 152 on the Security screen (0, 1, 2, 4 with the group lock; Everyone never offered) and the on-shift hours
	/// workbook.
	/// </summary>
	[TestFixture]
	public class ShiftSharingWebTests
	{
		private const int Viewer = 10;
		private const int Sharer = 9;
		private const string Me = "viewer-user";

		private IHttpContextAccessor _previousAccessor;
		private Mock<IRosterShareService> _shares;
		private Mock<IShiftRosterPublishingService> _publishing;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentLinksService> _links;
		private Mock<IDepartmentSettingsService> _settings;
		private DepartmentLink _link;
		private bool _sharerShiftsOff;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_link = new DepartmentLink { DepartmentLinkId = 3, DepartmentId = Sharer, LinkedDepartmentId = Viewer, LinkEnabled = true, DepartmentShareRoster = true };
			_sharerShiftsOff = false;

			_shares = new Mock<IRosterShareService>();
			_publishing = new Mock<IShiftRosterPublishingService>();
			_publishing.Setup(p => p.GetSharedRosterAsync(It.IsAny<Department>(), It.IsAny<RosterShareScope>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Department d, RosterShareScope _, DateTime __, CancellationToken ___) => new SharedRosterView { DepartmentName = d.Name });
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Sharer, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Sharer, Name = "Metro Fire", TimeZone = "UTC" });
			_departments.Setup(d => d.GetDepartmentByIdAsync(Viewer, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Viewer, Name = "County EMS", TimeZone = "UTC" });
			_links = new Mock<IDepartmentLinksService>();
			_links.Setup(l => l.GetLinkByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => _link != null && _link.DepartmentLinkId == id ? _link : null);
			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Sharer, It.IsAny<bool>())).ReturnsAsync(() => new DepartmentModuleSettings { ShiftsDisabled = _sharerShiftsOff });
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private ShiftSharingController Build()
		{
			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, Me), new Claim(ClaimTypes.PrimaryGroupSid, Viewer.ToString()) };
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var text = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftSharing.ShiftSharing>>();
			text.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			return new ShiftSharingController(_shares.Object, _publishing.Object, _departments.Object, Mock.Of<IDepartmentGroupsService>(), Mock.Of<IShiftsService>(),
				Mock.Of<IUserProfileService>(), _links.Object, _settings.Object, Mock.Of<IPdfProvider>(), Mock.Of<ICompositeViewEngine>(), text.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		private void NeverRead() =>
			_publishing.Verify(p => p.GetSharedRosterAsync(It.IsAny<Department>(), It.IsAny<RosterShareScope>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);

		// ---------------------------------------------------------------- Department Links roster

		[Test]
		public async Task A_linked_roster_is_read_from_the_other_department_when_it_shares_roster_toward_the_viewer()
		{
			var view = (await Build().LinkedRoster(3, CancellationToken.None)).Should().BeOfType<ViewResult>().Subject;

			var model = view.Model.Should().BeOfType<LinkedRosterView>().Subject;
			model.DepartmentName.Should().Be("Metro Fire");
			_publishing.Verify(p => p.GetSharedRosterAsync(It.Is<Department>(d => d.DepartmentId == Sharer),
				It.Is<RosterShareScope>(s => s.IncludeNames && s.DaysAhead == ShiftSharingController.LinkedRosterDaysAhead && s.GroupIds.Count == 0), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_linked_roster_is_refused_without_the_roster_share_toward_the_viewer()
		{
			_link.DepartmentShareRoster = false;
			_link.DepartmentSharePersonnel = true;
			_link.LinkedDepartmentShareRoster = true;
			(await Build().LinkedRoster(3, CancellationToken.None)).Should().BeOfType<NotFoundResult>("personnel sharing, or the viewer's own roster share, is not the other side's roster");

			_link.DepartmentShareRoster = true;
			_link.LinkEnabled = false;
			(await Build().LinkedRoster(3, CancellationToken.None)).Should().BeOfType<NotFoundResult>("a disabled link");

			_link = new DepartmentLink { DepartmentLinkId = 3, DepartmentId = Sharer, LinkedDepartmentId = 11, LinkEnabled = true, DepartmentShareRoster = true };
			(await Build().LinkedRoster(3, CancellationToken.None)).Should().BeOfType<NotFoundResult>("the viewer is not a party to the link");

			(await Build().LinkedRoster(99, CancellationToken.None)).Should().BeOfType<NotFoundResult>("no such link");

			_link = new DepartmentLink { DepartmentLinkId = 3, DepartmentId = Sharer, LinkedDepartmentId = Viewer, LinkEnabled = true, DepartmentShareRoster = true };
			_sharerShiftsOff = true;
			(await Build().LinkedRoster(3, CancellationToken.None)).Should().BeOfType<NotFoundResult>("the other department turned Shifts off");

			NeverRead();
		}

		[Test]
		public void The_roster_share_kind_is_its_own_flag_per_side()
		{
			var link = new DepartmentLink { DepartmentLinkId = 1, DepartmentId = Sharer, LinkedDepartmentId = Viewer, LinkEnabled = true, DepartmentShareRoster = true };

			DepartmentLinkSharing.GetSharedDepartmentId(link, Viewer, DepartmentLinkShareTypes.Roster).Should().Be(Sharer);
			DepartmentLinkSharing.GetSharedDepartmentId(link, Sharer, DepartmentLinkShareTypes.Roster).Should().BeNull("the viewer's side does not share its roster");
			DepartmentLinkSharing.GetSharedDepartmentId(link, Viewer, DepartmentLinkShareTypes.Personnel).Should().BeNull();
			DepartmentLinkSharing.SideShares(link, Sharer, DepartmentLinkShareTypes.Roster).Should().BeTrue();
			DepartmentLinkSharing.SideShares(link, Viewer, DepartmentLinkShareTypes.Roster).Should().BeFalse();
			((int)DepartmentLinkShareTypes.Roster).Should().Be(6, "persisted share-type numbers never change");

			// Callers that predate the roster kind leave it alone; the Sharing page sets only its own side.
			DepartmentLinkSharing.SetSideShares(link, Sharer, true, false, false, false, false, false).Should().BeTrue();
			link.DepartmentShareRoster.Should().BeTrue();
			DepartmentLinkSharing.SetSideShares(link, Viewer, false, false, false, false, false, false, roster: true).Should().BeTrue();
			link.LinkedDepartmentShareRoster.Should().BeTrue();
			link.DepartmentShareRoster.Should().BeTrue();
			DepartmentLinkSharing.SetSideShares(link, 11, false, false, false, false, false, false, roster: false).Should().BeFalse();

			var updated = new DepartmentLink
			{
				DepartmentLinkId = 1, DepartmentId = Sharer, LinkedDepartmentId = Viewer, LinkEnabled = true, DepartmentShareCalls = true, DepartmentShareRoster = false,
				LinkedDepartmentShareRoster = true
			};
			DepartmentLinkSharing.ReducesAccess(link, updated).Should().BeTrue("withdrawing the roster share reduces access");
			updated.DepartmentShareRoster = true;
			DepartmentLinkSharing.ReducesAccess(link, updated).Should().BeFalse();
		}

		// ---------------------------------------------------------------- one-time token page

		[Test]
		public async Task A_new_feed_url_is_shown_once_with_no_store_and_never_put_in_temp_data()
		{
			var plain = RosterShareTokens.NewToken();
			_shares.Setup(s => s.IssueAsync(It.Is<RosterShareRequest>(r => r.Kind == RosterShareKinds.MemberCalendar && r.DepartmentId == Viewer), Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(RosterShareOutcome.Ok(new RosterShareToken { RosterShareTokenId = 1, DepartmentId = Viewer, Kind = (int)RosterShareKinds.MemberCalendar }, plain));
			var controller = Build();

			var view = (await controller.CreateMyFeed(CancellationToken.None)).Should().BeOfType<ViewResult>().Subject;

			view.ViewName.Should().Be("Issued");
			var model = view.Model.Should().BeOfType<ShiftSharingIssuedView>().Subject;
			model.Url.Should().EndWith("/api/v4/ShiftCalendarFeed/Member/" + plain + ".ics");
			if (model.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
				model.WebcalUrl.Should().StartWith("webcal://").And.EndWith(plain + ".ics");
			controller.Response.Headers["Cache-Control"].ToString().Should().Be("no-store");
			controller.Response.Headers["Referrer-Policy"].ToString().Should().Be("no-referrer");
			controller.TempData.Values.OfType<string>().Should().NotContain(v => v.Contains(plain));
		}

		[Test]
		public async Task A_refused_share_flashes_the_reason_and_shows_no_url()
		{
			_shares.Setup(s => s.IssueAsync(It.IsAny<RosterShareRequest>(), Me, It.IsAny<CancellationToken>())).ReturnsAsync(RosterShareOutcome.Fail(RosterShareErrors.GroupNotAllowed));

			var controller = Build();
			var result = await controller.Create((int)RosterShareKinds.RosterLink, "Lobby", new List<int> { 4 }, null, 7, true, false, false, null, 30, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData[ShiftSharingController.ErrorKey].Should().Be("ErrorGroupNotAllowed");
			(await Build().Create(1, "Mine", null, null, null, true, false, false, null, null, CancellationToken.None)).Should().BeOfType<BadRequestResult>("a member calendar is not made here");
		}

		// ---------------------------------------------------------------- permission 152

		[Test]
		public void Share_shift_rosters_is_on_the_security_screen_with_the_group_lock_and_no_everyone()
		{
			((int)PermissionTypes.ShareShiftRosters).Should().Be(152);
			var entry = PermissionScreenCatalog.Get(PermissionTypes.ShareShiftRosters);
			entry.Should().NotBeNull();
			entry.Actions.Should().BeEquivalentTo(new[] { 0, 1, 2, 4 });
			entry.NoRowValue.Should().Be((int)PermissionActions.DepartmentAdminsOnly);
			entry.LockToGroupOffered.Should().BeTrue();
			entry.RolesOffered.Should().BeTrue();

			var descriptor = ShiftSharingPermissionCatalog.Get(PermissionTypes.ShareShiftRosters);
			descriptor.NoRowDefault.Should().Be(PermissionActions.DepartmentAdminsOnly);
			descriptor.NoRowLockToGroup.Should().BeFalse();
		}

		// ---------------------------------------------------------------- on-shift hours workbook (VS42)

		[Test]
		public void The_on_shift_hours_workbook_has_the_csv_columns_numeric_hours_and_department_local_times()
		{
			var department = new Department { DepartmentId = Viewer, Name = "County EMS", TimeZone = "UTC" };
			var model = new OnShiftHoursView
			{
				Department = department,
				People = new List<OnShiftHoursPersonRow>
				{
					new OnShiftHoursPersonRow
					{
						ID = "E-12", Name = "Alex <Able> & Co", Group = "Station 1",
						Entries = new List<OnShiftHoursEntryRow>
						{
							new OnShiftHoursEntryRow
							{
								ShiftName = "A Platoon", TypeName = "Shift", Assignment = "Medic", Start = new DateTime(2026, 3, 7, 7, 0, 0), End = new DateTime(2026, 3, 8, 7, 0, 0),
								Hours = 23.5, Source = ShiftStaffingSources.Automatic, TradedFromName = "=HYPERLINK(\"x\")"
							}
						}
					}
				}
			};
			var localizer = new Mock<IStringLocalizer>();
			localizer.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			var bytes = ReportsController.OnShiftHoursWorkbook(model, localizer.Object, source => "source:" + (int)source);

			using var zip = new ZipArchive(new MemoryStream(bytes));
			using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml").Open());
			var sheet = reader.ReadToEnd();
			using var workbookReader = new StreamReader(zip.GetEntry("xl/workbook.xml").Open());
			workbookReader.ReadToEnd().Should().Contain("name=\"ReportName\"");

			foreach (var header in new[] { "IdHeader", "NameHeader", "GroupHeader", "ShiftHeader", "TypeHeader", "AssignmentHeader", "StartHeader", "EndHeader", "HoursHeader", "StaffingHeader", "WorkedForHeader" })
				sheet.Should().Contain("<t>" + header + "</t>");
			sheet.Should().Contain("<t>E-12</t>").And.Contain("Alex &lt;Able&gt; &amp; Co").And.Contain("<t>A Platoon</t>");
			sheet.Should().Contain("<v>23.5</v>", "hours are numeric cells");
			sheet.Should().Contain("source:" + (int)ShiftStaffingSources.Automatic);
			sheet.Should().NotContain("<f>", "no formulas");
			Resgrid.Services.DepartmentTaskReportDocuments.XlsxContentType.Should().Be("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
		}
	}
}
