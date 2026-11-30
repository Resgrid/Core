using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Security;

namespace Resgrid.Tests.Web.User
{
	[TestFixture]
	[NonParallelizable]
	public class SecurityControllerTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "audit-admin";
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IAuditService> _auditService;
		private Mock<IPermissionsService> _permissionsService;
		private Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Security.Security>> _secLocalizer;
		private SecurityController _controller;

		[SetUp]
		public void SetUp()
		{
			_departmentsService = new Mock<IDepartmentsService>();
			_auditService = new Mock<IAuditService>();
			_permissionsService = new Mock<IPermissionsService>();
			// Like ASP.NET's localizer, an unknown key comes back as its own name with ResourceNotFound set.
			_secLocalizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Security.Security>>();
			_secLocalizer.Setup(l => l[It.IsAny<string>()])
				.Returns((string name) => new LocalizedString(name, name, resourceNotFound: true));

			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(
						ResgridClaimTypes.Resources.Department,
						ResgridClaimTypes.Actions.Update)
				}, "test"))
			};
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor =
				new HttpContextAccessor { HttpContext = httpContext };

			_controller = new SecurityController(
				_departmentsService.Object,
				_auditService.Object,
				_permissionsService.Object,
				Mock.Of<IEventAggregator>(),
				Mock.Of<IDepartmentSettingsService>(),
				Mock.Of<ISystemAuditsService>(),
				null,
				_secLocalizer.Object,
				Mock.Of<IDepartmentSsoService>(),
				Mock.Of<IEncryptionService>(),
				Mock.Of<IRecordsCutoverService>(),
				Mock.Of<IPasskeyFeatureGates>(),
				Mock.Of<IMfaEvidenceService>(),
				Mock.Of<IMfaPolicyService>(),
				Mock.Of<IDepartmentApiKeysService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		[Test]
		public async Task GetAuditLogsList_ProvidesChronologicalSortKeyAndDecisionColumns()
		{
			var older = new AuditLog
			{
				AuditLogId = 1,
				DepartmentId = DepartmentId,
				UserId = "actor-1",
				LoggedOn = new DateTime(2025, 12, 31, 23, 59, 59, DateTimeKind.Utc),
				Successful = false,
				LogType = (int)AuditLogTypes.UserRemoved,
				Message = "Older"
			};
			var newer = new AuditLog
			{
				AuditLogId = 2,
				DepartmentId = DepartmentId,
				UserId = "actor-1",
				LoggedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
				Successful = true,
				LogType = (int)AuditLogTypes.UserAdded,
				Message = "Newer"
			};
			var unknownTime = new AuditLog
			{
				AuditLogId = 3,
				DepartmentId = DepartmentId,
				LogType = (int)AuditLogTypes.PermissionsChanged,
				Message = "Unknown time"
			};

			Page(older, newer, unknownTime);
			_auditService.Setup(x => x.GetAuditLogTypeString(It.IsAny<AuditLogTypes>()))
				.Returns((AuditLogTypes type) => type.ToString());
			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false))
				.ReturnsAsync(new Department
				{
					DepartmentId = DepartmentId,
					TimeZone = "UTC",
					Use24HourTime = true
				});
			_departmentsService.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<PersonName>
				{
					new PersonName { UserId = "actor-1", FirstName = "Alex", LastName = "Morgan" }
				});
			_departmentsService.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, true, false))
				.ReturnsAsync(new List<IdentityUser>
				{
					new IdentityUser
					{
						UserId = "actor-1",
						UserName = "alex.morgan",
						Email = "alex.morgan@example.com"
					}
				});

			var entries = await ListAsync();
			entries.OrderByDescending(x => x.TimestampSort ?? -1).Select(x => x.AuditLogId)
				.Should().Equal(2, 1, 3);
			entries.Single(x => x.AuditLogId == 2).Name.Should().Be("Alex Morgan");
			entries.Single(x => x.AuditLogId == 2).Successful.Should().BeTrue();
			entries.Single(x => x.AuditLogId == 2).SearchTerms.Should().ContainAll(
				"Alex Morgan",
				"actor-1",
				"alex.morgan",
				"alex.morgan@example.com",
				"2",
				"2026-01-01 00:00:00",
				AuditLogTypes.UserAdded.ToString());
			entries.Single(x => x.AuditLogId == 3).TimestampSort.Should().BeNull();
		}

		[TestCase(PermissionTypes.TransferInventory)]
		[TestCase(PermissionTypes.IssueInventory)]
		public async Task GetRolesForPermission_MissingInventoryRule_DisplaysInheritedAdjustmentRoles(PermissionTypes permission)
		{
			_permissionsService.Setup(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, permission)).ReturnsAsync((Permission)null);
			_permissionsService.Setup(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.AdjustInventory))
				.ReturnsAsync(new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.AdjustInventory, Data = "3,7" });

			var result = await _controller.GetRolesForPermission((int)permission);

			result.Should().BeOfType<JsonResult>().Subject.Value.Should().Be("3,7");
			_permissionsService.Verify(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.AdjustInventory), Times.Once);
		}

		[TestCase(PermissionTypes.TransferInventory)]
		[TestCase(PermissionTypes.IssueInventory)]
		public async Task GetRolesForPermission_ExplicitEmptyInventoryRule_DoesNotInheritAdjustmentRoles(PermissionTypes permission)
		{
			_permissionsService.Setup(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, permission))
				.ReturnsAsync(new Permission { DepartmentId = DepartmentId, PermissionType = (int)permission, Data = "" });
			_permissionsService.Setup(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.AdjustInventory))
				.ReturnsAsync(new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.AdjustInventory, Data = "3,7" });

			var result = await _controller.GetRolesForPermission((int)permission);

			result.Should().BeOfType<JsonResult>().Subject.Value.Should().Be("");
			_permissionsService.Verify(s => s.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.AdjustInventory), Times.Never);
		}

		[Test]
		public async Task GetAuditLogsList_UsesLocalizedTypeNamesAndFallsBackToTheAuditServiceName()
		{
			var localizedType = new AuditLog { AuditLogId = 1, DepartmentId = DepartmentId, UserId = "actor-1", LoggedOn = DateTime.UtcNow, LogType = (int)AuditLogTypes.UserAdded };
			var untranslatedType = new AuditLog { AuditLogId = 2, DepartmentId = DepartmentId, LogType = (int)AuditLogTypes.UserRemoved };
			Page(localizedType, untranslatedType);
			_auditService.Setup(x => x.GetAuditLogTypeString(AuditLogTypes.UserRemoved)).Returns("User Removed");
			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			_departmentsService.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>());
			_departmentsService.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, true, false)).ReturnsAsync(new List<IdentityUser>());
			_secLocalizer.Setup(l => l["AuditLogTypeUserAdded"]).Returns(new LocalizedString("AuditLogTypeUserAdded", "Benutzer hinzugefügt"));
			_secLocalizer.Setup(l => l["AuditLogsSystemActor"]).Returns(new LocalizedString("AuditLogsSystemActor", "System (de)"));
			_secLocalizer.Setup(l => l["AuditLogsUnknownTime"]).Returns(new LocalizedString("AuditLogsUnknownTime", "Unbekannt"));

			var entries = await ListAsync();
			var translated = entries.Single(x => x.AuditLogId == 1);
			translated.Type.Should().Be("Benutzer hinzugefügt");
			translated.SearchTerms.Should().Contain("Benutzer hinzugefügt").And.Contain(AuditLogTypes.UserAdded.ToString());
			_auditService.Verify(x => x.GetAuditLogTypeString(AuditLogTypes.UserAdded), Times.Never);

			var fallback = entries.Single(x => x.AuditLogId == 2);
			fallback.Type.Should().Be("User Removed", "a type without a Security resource falls back to the audit service's English name");
			fallback.Name.Should().Be("System (de)");
			fallback.Timestamp.Should().Be("Unbekannt");
		}

		[Test]
		public async Task ViewAudit_ReturnsCompleteAuditEntryAndFriendlyTypeName()
		{
			var auditLog = new AuditLog
			{
				AuditLogId = 42,
				DepartmentId = DepartmentId,
				UserId = "actor-1",
				LoggedOn = DateTime.UtcNow,
				Successful = true,
				LogType = (int)AuditLogTypes.UserAdded,
				Message = "User added",
				Data = "{\"userId\":\"new-user\"}",
				IpAddress = "192.0.2.10",
				ServerName = "web-1",
				ObjectId = "new-user",
				ObjectDepartmentId = DepartmentId,
				UserAgent = "Test Agent"
			};
			_auditService.Setup(x => x.GetAuditLogByIdAsync(42)).ReturnsAsync(auditLog);
			_auditService.Setup(x => x.GetAuditLogTypeString(AuditLogTypes.UserAdded))
				.Returns("User Added");
			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId });

			var result = await _controller.ViewAudit(42);

			var model = result.Should().BeOfType<ViewResult>().Subject.Model
				.Should().BeOfType<ViewAuditLogView>().Subject;
			model.AuditLog.Should().BeSameAs(auditLog);
			model.Type.Should().Be(AuditLogTypes.UserAdded);
			model.TypeName.Should().Be("User Added");
		}

		[Test]
		public async Task ViewAudit_UsesLocalizedTypeName()
		{
			_auditService.Setup(x => x.GetAuditLogByIdAsync(43))
				.ReturnsAsync(new AuditLog { AuditLogId = 43, DepartmentId = DepartmentId, LogType = (int)AuditLogTypes.UserAdded });
			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId });
			_secLocalizer.Setup(l => l["AuditLogTypeUserAdded"]).Returns(new LocalizedString("AuditLogTypeUserAdded", "Utente aggiunto"));

			var result = await _controller.ViewAudit(43);

			var model = result.Should().BeOfType<ViewResult>().Subject.Model.Should().BeOfType<ViewAuditLogView>().Subject;
			model.Type.Should().Be(AuditLogTypes.UserAdded, "the raw type stays available as an identifier");
			model.TypeName.Should().Be("Utente aggiunto");
			_auditService.Verify(x => x.GetAuditLogTypeString(It.IsAny<AuditLogTypes>()), Times.Never);
		}

		[Test]
		public async Task ViewAudit_MissingEntry_ReturnsNotFound()
		{
			_auditService.Setup(x => x.GetAuditLogByIdAsync(404)).ReturnsAsync((AuditLog)null);

			var result = await _controller.ViewAudit(404);

			result.Should().BeOfType<NotFoundResult>();
			_departmentsService.Verify(
				x => x.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>()),
				Times.Never);
		}

		// ── Audits page: server-side paging, type and date filters, CSV export (shifts plan §12.3) ─────────────────────────

		[Test]
		public async Task GetAuditLogsList_pages_on_the_server_and_reports_the_filtered_total()
		{
			Department("UTC");
			Names();
			_auditService.Setup(x => x.GetAuditLogsCountForDepartmentAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null)).ReturnsAsync(120);
			_auditService.Setup(x => x.GetAuditLogsForDepartmentPagedAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 3, 25))
				.ReturnsAsync(new List<AuditLog> { new AuditLog { AuditLogId = 51, DepartmentId = DepartmentId, LogType = (int)AuditLogTypes.UserAdded, LoggedOn = DateTime.UtcNow } });

			var page = await PageAsync(await _controller.GetAuditLogsList(draw: 7, start: 50, length: 25));

			page.Draw.Should().Be(7, "DataTables matches responses to requests by draw");
			page.RecordsTotal.Should().Be(120);
			page.RecordsFiltered.Should().Be(120);
			page.Data.Should().ContainSingle().Which.AuditLogId.Should().Be(51);
			_auditService.Verify(x => x.GetAllAuditLogsForDepartmentAsync(It.IsAny<int>()), Times.Never, "the page never loads every row");
		}

		[Test]
		public async Task GetAuditLogsList_caps_the_page_size_and_skips_the_page_query_when_nothing_matches()
		{
			Department("UTC");
			Names();
			_auditService.Setup(x => x.GetAuditLogsCountForDepartmentAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>())).ReturnsAsync(500);
			_auditService.Setup(x => x.GetAuditLogsForDepartmentPagedAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync(new List<AuditLog>());

			await _controller.GetAuditLogsList(start: 0, length: 5000);
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 1, SecurityController.AuditLogsMaxPageSize), Times.Once);

			_auditService.Invocations.Clear();
			_auditService.Setup(x => x.GetAuditLogsCountForDepartmentAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>())).ReturnsAsync(0);
			(await PageAsync(await _controller.GetAuditLogsList())).Data.Should().BeEmpty();
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task GetAuditLogsList_filters_by_type_and_by_inclusive_department_local_days()
		{
			Department("Eastern Standard Time");
			Names();
			Page(new AuditLog { AuditLogId = 1, DepartmentId = DepartmentId, LogType = (int)AuditLogTypes.UserAdded, LoggedOn = new DateTime(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc) });

			await _controller.GetAuditLogsList(type: ((int)AuditLogTypes.UserAdded).ToString(), from: "2026-03-01", to: "2026-03-31");

			// 1 March 00:00 EST is 05:00 UTC; the end is 1 April 00:00 EDT (after the DST change), 04:00 UTC, exclusive.
			_auditService.Verify(x => x.GetAuditLogsCountForDepartmentAsync(DepartmentId, new DateTime(2026, 3, 1, 5, 0, 0, DateTimeKind.Utc),
				new DateTime(2026, 4, 1, 4, 0, 0, DateTimeKind.Utc), AuditLogTypes.UserAdded), Times.Once);
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsync(DepartmentId, new DateTime(2026, 3, 1, 5, 0, 0, DateTimeKind.Utc),
				new DateTime(2026, 4, 1, 4, 0, 0, DateTimeKind.Utc), AuditLogTypes.UserAdded, 1, 50), Times.Once);
		}

		[Test]
		public void The_audit_filter_swaps_reversed_days_ignores_unknown_types_and_leaves_open_bounds_open()
		{
			var utc = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };

			var reversed = SecurityController.AuditLogFilter.Parse("abc", "2026-05-10", "2026-05-01", utc);
			reversed.Type.Should().BeNull();
			reversed.StartUtc.Should().Be(new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc));
			reversed.EndUtc.Should().Be(new DateTime(2026, 5, 11, 0, 0, 0, DateTimeKind.Utc));

			SecurityController.AuditLogFilter.Parse("999999", null, null, utc).Type.Should().BeNull("only defined AuditLogTypes values filter");
			SecurityController.AuditLogFilter.Parse("-1", null, null, utc).Type.Should().BeNull();

			var open = SecurityController.AuditLogFilter.Parse(null, "not-a-date", "", utc);
			open.StartUtc.Should().Be(DateTime.MinValue, "the audit service floors an open start at the earliest SQL date");
			open.EndUtc.Should().BeAfter(DateTime.UtcNow, "an open end includes everything logged so far");
		}

		[Test]
		public async Task Audits_lists_every_audit_type_by_its_localized_name()
		{
			_auditService.Setup(x => x.GetAuditLogTypeString(It.IsAny<AuditLogTypes>())).Returns((AuditLogTypes type) => type.ToString());
			_secLocalizer.Setup(l => l["AuditLogTypeUserAdded"]).Returns(new LocalizedString("AuditLogTypeUserAdded", "Benutzer hinzugefügt"));

			var model = (await _controller.Audits()).Should().BeOfType<ViewResult>().Subject.Model.Should().BeOfType<AuditLogsView>().Subject;

			model.Types.Should().HaveCount(Enum.GetValues<AuditLogTypes>().Length);
			model.Types.Single(t => t.Value == ((int)AuditLogTypes.UserAdded).ToString()).Text.Should().Be("Benutzer hinzugefügt");
			model.Types.Single(t => t.Value == ((int)AuditLogTypes.WorkforceProSeatsChanged).ToString()).Text.Should().Be(nameof(AuditLogTypes.WorkforceProSeatsChanged));
		}

		[Test]
		public async Task ExportAuditLogs_writes_the_filtered_rows_as_csv_and_neutralizes_formulas()
		{
			Department("UTC");
			Names();
			_auditService.Setup(x => x.GetAuditLogTypeString(It.IsAny<AuditLogTypes>())).Returns((AuditLogTypes type) => type.ToString());
			_auditService.Setup(x => x.GetMaxAuditLogIdAsync()).ReturnsAsync(12);
			_auditService.Setup(x => x.GetAuditLogsForDepartmentPagedAsOfAsync(DepartmentId, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
					new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), AuditLogTypes.UserRemoved, 12, 1, 1000))
				.ReturnsAsync(new List<AuditLog>
				{
					new AuditLog
					{
						AuditLogId = 9, DepartmentId = DepartmentId, UserId = "actor-1", LogType = (int)AuditLogTypes.UserRemoved, Successful = true,
						LoggedOn = new DateTime(2026, 1, 1, 8, 30, 0, DateTimeKind.Utc), Message = "=HYPERLINK(\"x\")", IpAddress = "192.0.2.4",
						ObjectId = "gone-user", Data = "UserId: gone-user"
					}
				});

			var result = await _controller.ExportAuditLogs(((int)AuditLogTypes.UserRemoved).ToString(), "2026-01-01", "2026-01-01");

			var file = result.Should().BeOfType<FileContentResult>().Subject;
			file.ContentType.Should().Be("text/csv");
			file.FileDownloadName.Should().StartWith("audit-logs-").And.EndWith(".csv");
			var csv = System.Text.Encoding.UTF8.GetString(file.FileContents).TrimStart((char)0xFEFF);
			var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
			lines.Should().HaveCount(2);
			lines[0].Should().StartWith("\"AuditLogsColumnId\",\"AuditLogsColumnTimestamp\",\"AuditLogsColumnTimestampUtc\"");
			lines[1].Should().Contain("\"9\"").And.Contain("\"2026-01-01 08:30:00\"").And.Contain("\"Alex Morgan\"").And.Contain("\"gone-user\"")
				.And.Contain("\"192.0.2.4\"").And.Contain("\"'=HYPERLINK(\"\"x\"\")\"", "a message can never run as a spreadsheet formula");
		}

		// ---------------------------------------------------------------- PR #596 CR45 / CR83

		[Test]
		public async Task ExportAuditLogs_pages_one_snapshot_and_writes_each_row_once()
		{
			Department("UTC");
			Names();
			_auditService.Setup(x => x.GetAuditLogTypeString(It.IsAny<AuditLogTypes>())).Returns((AuditLogTypes type) => type.ToString());
			_auditService.Setup(x => x.GetMaxAuditLogIdAsync()).ReturnsAsync(5000);
			static AuditLog Row(int id) => new AuditLog { AuditLogId = id, DepartmentId = DepartmentId, UserId = "actor-1", LogType = (int)AuditLogTypes.UserAdded, Successful = true, LoggedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(id) };
			// Page 2 starts with page 1's last row, as an OFFSET page does when a row commits late below the snapshot; page 3 is the short last page.
			var pages = new Dictionary<int, List<AuditLog>>
			{
				[1] = Enumerable.Range(0, 1000).Select(i => Row(3000 - i)).ToList(),
				[2] = Enumerable.Range(0, 1000).Select(i => Row(2001 - i)).ToList(),
				[3] = Enumerable.Range(0, 10).Select(i => Row(1001 - i)).ToList()
			};
			_auditService.Setup(x => x.GetAuditLogsForDepartmentPagedAsOfAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 5000, It.IsAny<int>(), 1000))
				.ReturnsAsync((int _, DateTime _, DateTime _, AuditLogTypes? _, int _, int page, int _) => pages.TryGetValue(page, out var rows) ? rows : new List<AuditLog>());

			var file = (await _controller.ExportAuditLogs()).Should().BeOfType<FileContentResult>().Subject;

			var ids = System.Text.Encoding.UTF8.GetString(file.FileContents).TrimStart((char)0xFEFF).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1)
				.Select(line => int.Parse(line.Split(',')[0].Trim('"'))).ToList();
			ids.Should().OnlyHaveUniqueItems("a row is written at most once");
			ids.Should().HaveCount(2009).And.BeInDescendingOrder();
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsOfAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.Is<int>(m => m != 5000), It.IsAny<int>(), It.IsAny<int>()), Times.Never,
				"every page reads the snapshot taken before the first one");
			_auditService.Verify(x => x.GetMaxAuditLogIdAsync(), Times.Once);
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never,
				"the live (unbounded) pages shift when rows arrive mid-export");
		}

		[Test]
		public async Task ExportAuditLogs_with_no_audit_rows_reads_no_pages()
		{
			Department("UTC");
			Names();
			_auditService.Setup(x => x.GetMaxAuditLogIdAsync()).ReturnsAsync(0);

			var file = (await _controller.ExportAuditLogs()).Should().BeOfType<FileContentResult>().Subject;

			System.Text.Encoding.UTF8.GetString(file.FileContents).TrimStart((char)0xFEFF).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Should().ContainSingle("the header only");
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsOfAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task The_last_representable_day_ends_the_window_without_overflowing()
		{
			var utc = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };

			var filter = SecurityController.AuditLogFilter.Parse(null, "9999-12-30", "9999-12-31", utc);
			filter.StartUtc.Should().Be(new DateTime(9999, 12, 30, 0, 0, 0, DateTimeKind.Utc));
			filter.EndUtc.Should().Be(DateTime.MaxValue, "there is no next day to stop before");
			SecurityController.AuditLogFilter.Parse(null, null, "2026-05-01", utc).EndUtc.Should().Be(new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc), "ordinary days keep the next-day exclusive end");

			// The list and the export take the same filter.
			Department("UTC");
			Names();
			Page();
			(await _controller.GetAuditLogsList(to: "9999-12-31")).Should().BeOfType<JsonResult>();
			_auditService.Setup(x => x.GetMaxAuditLogIdAsync()).ReturnsAsync(0);
			(await _controller.ExportAuditLogs(to: "9999-12-31")).Should().BeOfType<FileContentResult>();
		}

		[Test]
		public async Task Non_admins_get_neither_the_page_the_rows_nor_the_export()
		{
			var member = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, "member"),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = member };
			_controller.ControllerContext = new ControllerContext { HttpContext = member };

			// SecureBaseController.Unauthorized sends the member to the Unauthorized page.
			foreach (var result in new[] { await _controller.Audits(), await _controller.GetAuditLogsList(), await _controller.ExportAuditLogs() })
				result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			_auditService.Verify(x => x.GetAuditLogsForDepartmentPagedAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
			_auditService.Verify(x => x.GetMaxAuditLogIdAsync(), Times.Never);
			_auditService.Verify(x => x.GetAuditLogsCountForDepartmentAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>()), Times.Never);
		}

		private void Page(params AuditLog[] logs)
		{
			_auditService.Setup(x => x.GetAuditLogsCountForDepartmentAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>()))
				.ReturnsAsync(logs.Length);
			_auditService.Setup(x => x.GetAuditLogsForDepartmentPagedAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<AuditLogTypes?>(), It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync(logs.ToList());
		}

		private void Department(string timeZone) =>
			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, false))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = timeZone, Use24HourTime = true });

		private void Names()
		{
			_departmentsService.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<PersonName> { new PersonName { UserId = "actor-1", FirstName = "Alex", LastName = "Morgan" } });
			_departmentsService.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, true, false)).ReturnsAsync(new List<IdentityUser>());
		}

		private async Task<List<AuditLogJson>> ListAsync() => (await PageAsync(await _controller.GetAuditLogsList())).Data;

		private static Task<AuditLogsPageJson> PageAsync(IActionResult result) =>
			Task.FromResult(result.Should().BeOfType<JsonResult>().Subject.Value.Should().BeOfType<AuditLogsPageJson>().Subject);
	}
}
