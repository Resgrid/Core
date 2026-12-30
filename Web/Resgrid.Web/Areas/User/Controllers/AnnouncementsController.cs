using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Announcements;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Department announcements for their publishers (Publish Announcements, 157, or a department admin): the list, the form, and who has
	/// closed one. Members read and close announcements in the apps, not here. The service checks the permission on every call.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Department_View)]
	[DepartmentLocalTime]
	public class AnnouncementsController : SecureBaseController
	{
		private const string MessageKey = "AnnouncementsMessage";
		private const string ErrorKey = "AnnouncementsError";

		private readonly IDepartmentAnnouncementsService _announcements;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IShiftsService _shifts;
		private readonly IUnitsService _units;
		private readonly ICertificationService _certifications;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Announcements.Announcements> _text;

		public AnnouncementsController(IDepartmentAnnouncementsService announcements, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IShiftsService shifts, IUnitsService units, ICertificationService certifications,
			IStringLocalizer<Resgrid.Localization.Areas.User.Announcements.Announcements> text)
		{
			_announcements = announcements;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_shifts = shifts;
			_units = units;
			_certifications = certifications;
			_text = text;
		}

		[HttpGet]
		public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
		{
			var all = await _announcements.GetAllAsync(DepartmentId, UserId, cancellationToken);
			if (all == null)
				return Forbid();

			var counts = await _announcements.GetAckCountsAsync(DepartmentId, UserId, cancellationToken);
			var lists = await ListsAsync();
			return View(new AnnouncementsIndexView
			{
				// What members see now, then what is coming, then the past.
				Rows = all.Select(a => Row(a, lists, counts.TryGetValue(a.DepartmentAnnouncementId, out var count) ? count : 0))
					.OrderBy(r => r.State == DepartmentAnnouncementStates.Active ? 0 : r.State == DepartmentAnnouncementStates.Scheduled ? 1 : 2).ToList(),
				Message = TempData[MessageKey] as string,
				Error = TempData[ErrorKey] as string
			});
		}

		[HttpGet]
		public async Task<IActionResult> Details(int id, CancellationToken cancellationToken = default)
		{
			if (!await _announcements.CanPublishAsync(DepartmentId, UserId))
				return Forbid();

			var receipts = await _announcements.GetReceiptsAsync(DepartmentId, UserId, id, cancellationToken);
			if (receipts == null)
				return NotFound();

			var publisher = receipts.Announcement.CreatedByUserId;
			return View(new AnnouncementDetailsView
			{
				Row = Row(receipts.Announcement, await ListsAsync(), receipts.Acknowledged.Count),
				Receipts = receipts,
				PublishedBy = (await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
					.FirstOrDefault(n => string.Equals(n?.UserId, publisher, StringComparison.OrdinalIgnoreCase))?.Name,
				Message = TempData[MessageKey] as string,
				Error = TempData[ErrorKey] as string
			});
		}

		/// <summary>The form: a new announcement without an id, else one that is scheduled or showing.</summary>
		[HttpGet]
		public async Task<IActionResult> Edit(int? id, CancellationToken cancellationToken = default)
		{
			if (!await _announcements.CanPublishAsync(DepartmentId, UserId))
				return Forbid();
			if (!id.HasValue)
				return View(new AnnouncementEditorView { Lists = await ListsAsync() });

			var announcement = await FindAsync(id.Value, cancellationToken);
			if (announcement == null)
				return NotFound();
			if (announcement.StateAt(DateTime.UtcNow) is DepartmentAnnouncementStates.Ended or DepartmentAnnouncementStates.Withdrawn)
			{
				TempData[ErrorKey] = _text["Error.Closed"].Value;
				return RedirectToAction("Details", new { id });
			}

			var time = DepartmentTime.From(ViewData);
			List<int> Ids(ContentAudienceKinds kind) => announcement.Audience.Where(r => r.Kind == (int)kind)
				.Select(r => ContentAudienceMatcher.TryId(r, out var refId) ? refId : 0).Where(refId => refId > 0).ToList();
			return View(new AnnouncementEditorView
			{
				Lists = await ListsAsync(),
				PushedOn = announcement.PushedOn,
				Input = new AnnouncementEditorInput
				{
					Id = announcement.DepartmentAnnouncementId,
					Title = announcement.Title,
					Body = announcement.Body,
					StartsLocal = InputTime(time.Local(announcement.StartsOn)),
					EndsLocal = InputTime(time.Local(announcement.EndsOn)),
					AudienceEveryone = announcement.Audience.Any(r => r.Kind == (int)ContentAudienceKinds.Everyone),
					AudienceGroups = Ids(ContentAudienceKinds.Group),
					AudienceRoles = Ids(ContentAudienceKinds.Role),
					AudienceShifts = Ids(ContentAudienceKinds.Shift),
					AudienceUnitTypes = Ids(ContentAudienceKinds.UnitType),
					AudienceCertificationTypes = Ids(ContentAudienceKinds.CertificationType),
					// Ticked while the push asked for is still to go out; once sent, ticking it asks for another.
					SendPush = announcement.SendPush && !announcement.PushedOn.HasValue
				}
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Edit(AnnouncementEditorInput input, CancellationToken cancellationToken = default)
		{
			if (!await _announcements.CanPublishAsync(DepartmentId, UserId))
				return Forbid();

			input ??= new AnnouncementEditorInput();
			var time = DepartmentTime.From(ViewData);
			var startsOn = time.Parse(input.StartsLocal);
			var endsOn = time.Parse(input.EndsLocal);
			// An empty time means something (now, until withdrawn), so one that cannot be read is refused rather than taken as empty.
			if ((!startsOn.HasValue && !string.IsNullOrWhiteSpace(input.StartsLocal)) || (!endsOn.HasValue && !string.IsNullOrWhiteSpace(input.EndsLocal)))
				return await RefusedAsync(input, "Error.Time", cancellationToken);

			var outcome = await _announcements.SaveAsync(DepartmentId, new DepartmentAnnouncementInput
			{
				DepartmentAnnouncementId = input.Id,
				Title = input.Title,
				Body = input.Body,
				StartsOn = startsOn,
				EndsOn = endsOn,
				Audience = AudienceRules(input),
				SendPush = input.SendPush,
				ShowAgain = input.Id != 0 && input.ShowAgain
			}, Actor(), cancellationToken);

			switch (outcome.Error)
			{
				case DepartmentAnnouncementErrors.None:
					TempData[MessageKey] = _text[input.Id == 0 ? "PublishedMessage" : "SavedMessage"].Value;
					return RedirectToAction("Details", new { id = outcome.Announcement.DepartmentAnnouncementId });
				case DepartmentAnnouncementErrors.NotAllowed:
					return Forbid();
				case DepartmentAnnouncementErrors.NotFound:
					return NotFound();
				default:
					return await RefusedAsync(input, "Error." + outcome.Error, cancellationToken);
			}
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Withdraw(int id, CancellationToken cancellationToken = default)
		{
			var outcome = await _announcements.WithdrawAsync(DepartmentId, id, Actor(), cancellationToken);
			if (outcome.Error == DepartmentAnnouncementErrors.NotAllowed)
				return Forbid();
			if (outcome.Error == DepartmentAnnouncementErrors.NotFound)
				return NotFound();

			if (outcome.Success) TempData[MessageKey] = _text["WithdrawnMessage"].Value;
			else TempData[ErrorKey] = _text["Error." + outcome.Error].Value;
			return RedirectToAction("Index");
		}

		private DepartmentAnnouncementActor Actor() => new DepartmentAnnouncementActor
		{
			UserId = UserId,
			IpAddress = IpAddressHelper.GetRequestIP(Request, true),
			UserAgent = Request.Headers["User-Agent"].ToString()
		};

		private async Task<DepartmentAnnouncement> FindAsync(int id, CancellationToken cancellationToken) =>
			(await _announcements.GetAllAsync(DepartmentId, UserId, cancellationToken))?.FirstOrDefault(a => a.DepartmentAnnouncementId == id);

		/// <summary>The form again with what was typed and why it was refused.</summary>
		private async Task<IActionResult> RefusedAsync(AnnouncementEditorInput input, string errorKey, CancellationToken cancellationToken)
		{
			return View("Edit", new AnnouncementEditorView
			{
				Input = input,
				Lists = await ListsAsync(),
				PushedOn = input.Id == 0 ? null : (await FindAsync(input.Id, cancellationToken))?.PushedOn,
				Error = _text[errorKey].Value
			});
		}

		private static string InputTime(DateTime? local) => local?.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

		private static List<ContentAudienceRule> AudienceRules(AnnouncementEditorInput input)
		{
			if (input.AudienceEveryone)
				return new List<ContentAudienceRule> { new ContentAudienceRule(ContentAudienceKinds.Everyone) };

			static IEnumerable<ContentAudienceRule> Rules(List<int> ids, ContentAudienceKinds kind) =>
				(ids ?? new List<int>()).Distinct().Select(id => new ContentAudienceRule(kind, id.ToString(CultureInfo.InvariantCulture)));
			return Rules(input.AudienceGroups, ContentAudienceKinds.Group)
				.Concat(Rules(input.AudienceRoles, ContentAudienceKinds.Role))
				.Concat(Rules(input.AudienceShifts, ContentAudienceKinds.Shift))
				.Concat(Rules(input.AudienceUnitTypes, ContentAudienceKinds.UnitType))
				.Concat(Rules(input.AudienceCertificationTypes, ContentAudienceKinds.CertificationType)).ToList();
		}

		private async Task<AnnouncementAudienceLists> ListsAsync()
		{
			var lists = new AnnouncementAudienceLists();
			foreach (var g in await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				lists.Groups[g.DepartmentGroupId] = g.Name;
			foreach (var r in await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
				lists.Roles[r.PersonnelRoleId] = r.Name;
			foreach (var s in await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				lists.Shifts[s.ShiftId] = s.Name;
			foreach (var u in await _units.GetUnitTypesForDepartmentAsync(DepartmentId) ?? new List<UnitType>())
				lists.UnitTypes[u.UnitTypeId] = u.Type;
			foreach (var c in await _certifications.GetAllCertificationTypesByDepartmentAsync(DepartmentId) ?? new List<DepartmentCertificationType>())
				if (!c.IsDeleted)
					lists.CertificationTypes[c.DepartmentCertificationTypeId] = c.Type;
			return lists;
		}

		private AnnouncementRow Row(DepartmentAnnouncement announcement, AnnouncementAudienceLists lists, int closed) => new AnnouncementRow
		{
			Announcement = announcement,
			State = announcement.StateAt(DateTime.UtcNow),
			ClosedCount = closed,
			Audience = string.Join(", ", announcement.Audience.Select(rule =>
			{
				var kind = (ContentAudienceKinds)rule.Kind;
				if (kind == ContentAudienceKinds.Everyone)
					return _text["Everyone"].Value;

				ContentAudienceMatcher.TryId(rule, out var id);
				var names = kind switch
				{
					ContentAudienceKinds.Group => lists.Groups,
					ContentAudienceKinds.Role => lists.Roles,
					ContentAudienceKinds.Shift => lists.Shifts,
					ContentAudienceKinds.UnitType => lists.UnitTypes,
					_ => lists.CertificationTypes
				};
				return _text["Audience." + kind].Value + ": " + (names.TryGetValue(id, out var name) ? name : _text["Deleted"].Value);
			}))
		};
	}
}
