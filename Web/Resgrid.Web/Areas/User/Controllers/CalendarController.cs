using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Resgrid.Web.Areas.User.Models.Calendar;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.Helpers;
using Resgrid.WebCore.Areas.User.Models.Calendar;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	[DepartmentLocalTime]
	public class CalendarController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IChecklistsService _checklists;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly ICalendarService _calendarService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IEventAggregator _eventAggregator;
		private readonly IAuthorizationService _authorizationService;
		private readonly IUserProfileService _userProfileService;
		private readonly IPermissionsService _permissionsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly ILearningRecordService _learningRecordService;
		/// <summary>Workforce Pro SM10b: the member's due tasks as a virtual layer, like checklist occurrences.</summary>
		private readonly IDepartmentTasksService _tasks;

		public CalendarController(IDepartmentsService departmentsService, IUsersService usersService, ICalendarService calendarService,
			IDepartmentGroupsService departmentGroupsService, IGeoLocationProvider geoLocationProvider, IEventAggregator eventAggregator,
			IAuthorizationService authorizationService, IUserProfileService userProfileService,
			IPermissionsService permissionsService, IPersonnelRolesService personnelRolesService,
			IProtectedReadService protectedReadService, IChecklistsService checklists = null, ILearningRecordService learningRecordService = null,
			IDepartmentTasksService tasks = null)
		{
			_tasks = tasks;
			_protectedReadService = protectedReadService; _checklists = checklists;
			_learningRecordService = learningRecordService;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_calendarService = calendarService;
			_departmentGroupsService = departmentGroupsService;
			_geoLocationProvider = geoLocationProvider;
			_eventAggregator = eventAggregator;
			_authorizationService = authorizationService;
			_userProfileService = userProfileService;
			_permissionsService = permissionsService;
			_personnelRolesService = personnelRolesService;
		}
		#endregion Private Members and Constructors

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> Index()
		{
			var model = new IndexView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			if (!String.IsNullOrWhiteSpace(model.Department.TimeZone))
				model.TimeZone = DateTimeHelpers.WindowsToIana(model.Department.TimeZone);
			else
				model.TimeZone = "Etc/UTC";

			model.Types = new List<CalendarItemType>();
			model.Types = await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId);

			model.UpcomingItems = new List<CalendarItem>();
			model.UpcomingItems = await _calendarService.GetUpcomingCalendarItemsAsync(DepartmentId, DateTime.UtcNow);

			// ADP (catalog v9): titles, descriptions and locations render as REDACTED on the server.
			// The scheduling columns are never encrypted, so the calendar still lays out.
			await _protectedReadService.ResolveCalendarItemsForReadAsync(DepartmentId, model.UpcomingItems, null, UserId);

			model.TasksOffered = await TasksOfferedAsync();

			// Check calendar sync permission
			var calSyncPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.UseCalendarSync);
			var department = model.Department;
			var isAdmin = department.IsUserAnAdmin(UserId);
			var group = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);
			var isGroupAdmin = group != null && group.IsUserGroupAdmin(UserId);
			var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId);
			model.CanUseCalendarSync = _permissionsService.IsUserAllowed(calSyncPermission, isAdmin, isGroupAdmin, roles);

			// Populate calendar sync token for the subscribe panel.
			if (model.CanUseCalendarSync)
			{
				var profile = await _userProfileService.GetProfileByUserIdAsync(UserId);
				if (profile != null && !String.IsNullOrWhiteSpace(profile.CalendarSyncToken))
				{
					model.CalendarSyncToken = profile.CalendarSyncToken;
					var feedToken = await _calendarService.GetCalendarFeedTokenAsync(DepartmentId, UserId);
					model.CalendarSubscriptionUrl = $"{SystemBehaviorConfig.ResgridApiBaseUrl}/api/v4/CalendarExport/CalendarFeed/{feedToken}";
				}
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> New()
		{
			var model = new NewCalendarEntry();
			model.Item = new CalendarItem();
			model.Types = new List<CalendarItemType>();
			model.Types.Add(new CalendarItemType() {CalendarItemTypeId = 0, Name = ScreenTexts.Get("Lists.NoType")});
			model.Types.AddRange(await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId));

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var currentTime = DateTime.UtcNow.TimeConverter(department);

			model.Item.Start = currentTime.AddHours(3);
			model.Item.End = currentTime.AddHours(4);

			ViewBag.Types = new SelectList(model.Types, "CalendarItemTypeId", "Name");

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> New(NewCalendarEntry model, CancellationToken cancellationToken)
		{
			// A new entry is always a new row: a posted id would make the save update another row by key.
			model.Item.CalendarItemId = 0;
			// The form has no attendee rows either; posted ones would be saved by their own key.
			model.Item.Attendees = null;

			if (model.Item.Start > model.Item.End)
			{
				ModelState.AddModelError("Item_End", ScreenTexts.Get("Calendar.EndBeforeStart"));
			}

			if ((model.Item.RecurrenceType == (int) RecurrenceTypes.Weekly
			    || model.Item.RecurrenceType == (int) RecurrenceTypes.Monthly
			    || model.Item.RecurrenceType == (int) RecurrenceTypes.Yearly) &&
			    (model.Item.RecurrenceEnd.HasValue && (model.Item.RecurrenceEnd.Value <= model.Item.Start || model.Item.RecurrenceEnd.Value <= model.Item.End)))
			{
				ModelState.AddModelError("Item_End", ScreenTexts.Get("Calendar.EndBeforeStart"));
			}

			model.Types = new List<CalendarItemType>();
			model.Types.Add(new CalendarItemType() {CalendarItemTypeId = 0, Name = ScreenTexts.Get("Lists.NoType")});
			model.Types.AddRange(await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId));
			ViewBag.Types = new SelectList(model.Types, "CalendarItemTypeId", "Name");

			if (ModelState.IsValid)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

				model.Item.DepartmentId = DepartmentId;
				model.Item.CreatorUserId = UserId;
				model.Item.Entities = model.entities;

				if (model.Item.RecurrenceType == 2)
				{
					model.Item.RepeatOnWeek = model.WeekdayOccurrence;
					model.Item.RepeatOnDay = model.WeekdayDayOfWeek;
				}

				var calendarItem = await _calendarService.AddNewCalendarItemAsync(model.Item, department.TimeZone, cancellationToken);

				if (calendarItem != null)
				{
					if (model.Item.SignupType == (int)CalendarItemSignupTypes.None && !string.IsNullOrWhiteSpace(model.entities))
					{
						// None signup: add selected entities as direct attendees and notify only them
						var newUserIds = await AddEntitiesAsAttendeesAsync(calendarItem, model.entities, new HashSet<string>(), cancellationToken);
						if (newUserIds.Any())
						{
							try { await _calendarService.NotifyUsersAboutCalendarItemAsync(calendarItem, newUserIds); } catch { }
						}
					}
					else
					{
						// RSVP mode: notify entities (groups/department) via existing mechanism
						try { await _calendarService.NotifyNewCalendarItemAsync(calendarItem); } catch { }
					}
				}

				return RedirectToAction("Index");
			}

			model.Item.Description = StringHelpers.StripHtmlTagsCharArray(model.Item.Description);

			return View(model);
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2) for a calendar entry's title, description and location.
		/// The subject is authorized exactly as the page hosting the reveal authorizes it.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> RevealCalendarItem([FromForm] int calendarItemId)
		{
			var item = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);

			if (item == null || item.DepartmentId != DepartmentId)
				return NotFound();

			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];
			var resolved = await _protectedReadService.ResolveCalendarItemsForReadAsync(DepartmentId,
				new[] { item }, grantToken, UserId);

			if (resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			var fields = Resgrid.Services.ProtectedReadService.CalendarItemFieldAccessors
				.ToDictionary(a => a.Key, a => a.Value.Get(item));

			return Json(new { success = true, fields });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_Update)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> Edit(int id)
		{
			var model = new EditCalendarEntry();

			if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, id))
				return Unauthorized();

			model.Item = await _calendarService.GetCalendarItemByIdAsync(id);

			// ADP: the edit form renders protected values as the REDACTED sentinel; a field posted
			// back unchanged is restored to its stored envelope by the write safety net.
			var protectedRead = await _protectedReadService.ResolveCalendarItemsForReadAsync(DepartmentId,
				new[] { model.Item }, null, UserId);
			model.IsProtectedItem = protectedRead.IsProtected;
			model.Types = new List<CalendarItemType>();
			model.Types.Add(new CalendarItemType() { CalendarItemTypeId = 0, Name = ScreenTexts.Get("Lists.NoType") });
			model.Types.AddRange(await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId));

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			// All-day events are stored as UTC (00:00:00 ? 23:59:59 local converted to UTC).
			// Convert back to local time first, then take just the date for the date-only picker.
			if (model.Item.IsAllDay)
			{
				model.StartTime = model.Item.Start.TimeConverter(department).Date;
				model.EndTime   = model.Item.End.TimeConverter(department).Date;
			}
			else
			{
				model.StartTime = model.Item.Start.TimeConverter(department);
				model.EndTime   = model.Item.End.TimeConverter(department);
			}

			if (model.Item.RecurrenceEnd.HasValue)
				model.RecurrenceEndLocal = model.Item.RecurrenceEnd.Value.TimeConverter(department);

			var recurrences = await _calendarService.GetAllCalendarItemRecurrencesAsync(model.Item.CalendarItemId);
			if (recurrences != null && recurrences.Any())
				model.IsRecurrenceParent = true;

			ViewBag.Types = new SelectList(model.Types, "CalendarItemTypeId", "Name");
			model.Item.Description = StringHelpers.StripHtmlTagsCharArray(model.Item.Description);

			if (model.Item.RecurrenceType == 2 && model.Item.RepeatOnWeek > 0)
			{
				model.WeekdayOccurrence = model.Item.RepeatOnWeek;
				model.WeekdayDayOfWeek = model.Item.RepeatOnDay;
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Update)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> Edit(EditCalendarEntry model, CancellationToken cancellationToken)
		{
			if (model.StartTime > model.EndTime)
			{
				ModelState.AddModelError("Item_End", ScreenTexts.Get("Calendar.EndBeforeStart"));
			}

			if ((model.Item.RecurrenceType == (int)RecurrenceTypes.Weekly
			     || model.Item.RecurrenceType == (int)RecurrenceTypes.Monthly
			     || model.Item.RecurrenceType == (int)RecurrenceTypes.Yearly) &&
			    (model.RecurrenceEndLocal.HasValue && (model.RecurrenceEndLocal.Value <= model.StartTime || model.RecurrenceEndLocal.Value <= model.EndTime)))
			{
				ModelState.AddModelError("Item_End", ScreenTexts.Get("Calendar.EndBeforeStart"));
			}

			if (ModelState.IsValid)
			{
				if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, model.Item.CalendarItemId))
					return Unauthorized();

				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

				// Snapshot existing attendees before update so we can diff for notifications
				var existingItem = await _calendarService.GetCalendarItemByIdAsync(model.Item.CalendarItemId);
				var existingAttendeeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				if (existingItem?.Attendees != null)
				{
					foreach (var a in existingItem.Attendees)
						existingAttendeeIds.Add(a.UserId);
				}

				model.Item.Start = model.StartTime;
				model.Item.End = model.EndTime;
				model.Item.RecurrenceEnd = model.RecurrenceEndLocal;
				model.Item.DepartmentId = DepartmentId;
				// Editing does not transfer ownership: the creator keeps the creator's check-in and edit rights.
				model.Item.CreatorUserId = !string.IsNullOrWhiteSpace(existingItem?.CreatorUserId) ? existingItem.CreatorUserId : UserId;
				model.Item.Entities = model.entities;

				if (model.Item.RecurrenceType == 2)
				{
					model.Item.RepeatOnWeek = model.WeekdayOccurrence;
					model.Item.RepeatOnDay = model.WeekdayDayOfWeek;
				}

				await _calendarService.UpdateCalendarItemAsync(model.Item, department.TimeZone, cancellationToken);

				// Add new attendees from entities and notify only the newly added ones
				// Skip notifications for past events (bookkeeping after the fact)
				if (model.Item.SignupType == (int)CalendarItemSignupTypes.None && !string.IsNullOrWhiteSpace(model.entities))
				{
					var updatedItem = await _calendarService.GetCalendarItemByIdAsync(model.Item.CalendarItemId);
					var newUserIds = await AddEntitiesAsAttendeesAsync(updatedItem, model.entities, existingAttendeeIds, cancellationToken);
					if (newUserIds.Any() && updatedItem.End > DateTime.UtcNow)
					{
						try { await _calendarService.NotifyUsersAboutCalendarItemAsync(updatedItem, newUserIds); } catch { }
					}
				}

				return RedirectToAction("Index");
			}

			model.Types = new List<CalendarItemType>();
			model.Types.Add(new CalendarItemType() { CalendarItemTypeId = 0, Name = ScreenTexts.Get("Lists.NoType") });
			model.Types.AddRange(await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId));
			ViewBag.Types = new SelectList(model.Types, "CalendarItemTypeId", "Name");

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<JsonResult> CreateCalendarItem([FromBody]CalendarItemJson item, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				if (item.CalendarItemId != 0 && !await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, item.CalendarItemId))
					return Json(new { success = false, message = ScreenTexts.Get("Calendar.NotAuthorizedToModify") });

				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

				var timeZone = "Etc/UTC";
				if (!String.IsNullOrWhiteSpace(department.TimeZone))
					timeZone = DateTimeHelpers.WindowsToIana(department.TimeZone);

				var stored = item.CalendarItemId != 0 ? await _calendarService.GetCalendarItemByIdAsync(item.CalendarItemId) : null;

				CalendarItem calendarItem = new CalendarItem();
				calendarItem.DepartmentId = DepartmentId;
				calendarItem.CalendarItemId = item.CalendarItemId;
				calendarItem.Title = item.Title;

				//if (item.Start.Kind == DateTimeKind.Utc)
				//	calendarItem.Start = item.Start.TimeConverter(department);
				//else
				//	calendarItem.Start = item.Start;

				//if (item.End.Kind == DateTimeKind.Utc)
				//	calendarItem.End = item.End.TimeConverter(department);
				//else
				//	calendarItem.End = item.End;

				if (!String.IsNullOrWhiteSpace(item.Start))
					calendarItem.Start = DateTimeHelpers.ConvertToUtc(DateTime.Parse(item.Start), timeZone);
				else
					calendarItem.Start = DateTimeHelpers.ConvertToUtc(new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 0, 0, 0), timeZone);

				if (!String.IsNullOrWhiteSpace(item.End))
					calendarItem.End = DateTimeHelpers.ConvertToUtc(DateTime.Parse(item.End), timeZone);
				else
					calendarItem.End = DateTimeHelpers.ConvertToUtc(new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 23, 59, 59), timeZone);

				if (!String.IsNullOrWhiteSpace(item.StartTimezone))
					calendarItem.StartTimezone = item.StartTimezone;
				else
					calendarItem.StartTimezone = timeZone;

				if (!String.IsNullOrWhiteSpace(item.EndTimezone))
					calendarItem.EndTimezone = item.EndTimezone;
				else
					calendarItem.EndTimezone = timeZone;

				calendarItem.Description = item.Description;
				calendarItem.RecurrenceId = item.RecurrenceId;
				calendarItem.RecurrenceRule = item.RecurrenceRule;
				calendarItem.RecurrenceException = item.RecurrenceException;
				calendarItem.IsAllDay = item.IsAllDay;
				calendarItem.Location = item.Location;
				calendarItem.SignupType = item.SignupType;
				calendarItem.Reminder = item.Reminder;
				calendarItem.LockEditing = item.LockEditing;
				calendarItem.Entities = item.Entities;
				calendarItem.RequiredAttendes = item.RequiredAttendes;
				calendarItem.OptionalAttendes = item.OptionalAttendes;
				calendarItem.Public = item.Public;
				// Editing does not transfer ownership, as in Edit.
				calendarItem.CreatorUserId = !string.IsNullOrWhiteSpace(stored?.CreatorUserId) ? stored.CreatorUserId : UserId;

				calendarItem.StartTimezone = DateTimeHelpers.WindowsToIana(department.TimeZone);
				calendarItem.EndTimezone = DateTimeHelpers.WindowsToIana(department.TimeZone);

				if (item.ItemType.HasValue)
					calendarItem.ItemType = item.ItemType.Value;

				calendarItem = await _calendarService.SaveCalendarItemAsync(calendarItem, cancellationToken);

				_eventAggregator.SendMessage<CalendarEventAddedEvent>(new CalendarEventAddedEvent() { DepartmentId = DepartmentId, Item = calendarItem});

				return Json(item);
			}

			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Update)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<JsonResult> UpdateCalendarItem(CalendarItemJson item, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

				var calendarItem = await _calendarService.GetCalendarItemByIdAsync(item.CalendarItemId);

				// Same gate as the Edit page: an item id from another department (or one this user can't modify)
				// must not be overwritten and pulled into the caller's department.
				if (calendarItem != null && (calendarItem.DepartmentId != DepartmentId ||
					!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, item.CalendarItemId)))
					return null;

				if (calendarItem != null)
				{
					calendarItem.DepartmentId = DepartmentId;
					calendarItem.CalendarItemId = item.CalendarItemId;
					calendarItem.Title = item.Title;

					//if (item.Start.Kind == DateTimeKind.Utc)
					//	calendarItem.Start = item.Start.TimeConverter(department);
					//else
					//	calendarItem.Start = item.Start;

					//if (item.End.Kind == DateTimeKind.Utc)
					//	calendarItem.End = item.End.TimeConverter(department);
					//else
					//	calendarItem.End = item.End;

					var updateTimeZone = "Etc/UTC";
					if (!String.IsNullOrWhiteSpace(department.TimeZone))
						updateTimeZone = DateTimeHelpers.WindowsToIana(department.TimeZone);

					calendarItem.Start = DateTimeHelpers.ConvertToUtc(DateTime.Parse(item.Start), updateTimeZone);
					calendarItem.End = DateTimeHelpers.ConvertToUtc(DateTime.Parse(item.End), updateTimeZone);

					calendarItem.StartTimezone = item.StartTimezone;
					calendarItem.EndTimezone = item.EndTimezone;
					calendarItem.Description = item.Description;
					calendarItem.RecurrenceId = item.RecurrenceId;
					calendarItem.RecurrenceRule = item.RecurrenceRule;
					calendarItem.RecurrenceException = item.RecurrenceException;
					calendarItem.IsAllDay = item.IsAllDay;
					calendarItem.Location = item.Location;
					calendarItem.SignupType = item.SignupType;
					calendarItem.Reminder = item.Reminder;
					calendarItem.LockEditing = item.LockEditing;
					calendarItem.Entities = item.Entities;
					calendarItem.RequiredAttendes = item.RequiredAttendes;
					calendarItem.OptionalAttendes = item.OptionalAttendes;
					if (string.IsNullOrWhiteSpace(calendarItem.CreatorUserId))
						calendarItem.CreatorUserId = UserId;
					calendarItem.Public = item.Public;

					calendarItem.StartTimezone = DateTimeHelpers.WindowsToIana(department.TimeZone);
					calendarItem.EndTimezone = DateTimeHelpers.WindowsToIana(department.TimeZone);

					if (item.ItemType.HasValue)
						calendarItem.ItemType = item.ItemType.Value;

					calendarItem = await _calendarService.SaveCalendarItemAsync(calendarItem, cancellationToken);

					_eventAggregator.SendMessage<CalendarEventUpdatedEvent>(new CalendarEventUpdatedEvent() { DepartmentId = DepartmentId, Item = calendarItem });

					return Json(item);
				}
			}

			return null;
		}

		// JSON body variant; [Consumes] keeps it apart from the form post below, which shares the name and verb.
		[HttpPost]
		[Consumes("application/json")]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Delete)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> DeleteCalendarItem([FromBody]CalendarItemJson item, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				var calandarItem = await _calendarService.GetCalendarItemByIdAsync(item.CalendarItemId);

				if (calandarItem == null || calandarItem.DepartmentId != DepartmentId)
					return Unauthorized();

				// The same rule as editing the entry: its creator or a department admin.
				if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, item.CalendarItemId))
					return Unauthorized();

				await _calendarService.DeleteCalendarItemByIdAsync(item.CalendarItemId, cancellationToken);
			}

			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Delete)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> DeleteCalendarItem(int itemId, CancellationToken cancellationToken)
		{
			var calandarItem = await _calendarService.GetCalendarItemByIdAsync(itemId);

			if (calandarItem == null || calandarItem.DepartmentId != DepartmentId)
				return Unauthorized();

			// The same rule as editing the entry: its creator or a department admin.
			if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, itemId))
				return Unauthorized();

			await _calendarService.DeleteCalendarItemByIdAsync(itemId, cancellationToken);

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Delete)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> DeleteAllCalendarItems(int itemId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, itemId))
				return Unauthorized();

			await _calendarService.DeleteCalendarItemAndRecurrences(itemId, cancellationToken);

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]

		public async Task<IActionResult> GetDepartmentCalendarItems()
		{
			List<CalendarItemJson> jsonItems = new List<CalendarItemJson>();
			var items = await _calendarService.GetAllCalendarItemsForDepartmentAsync(DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			foreach (var item in items)
			{
				CalendarItemJson calendarItem = new CalendarItemJson();
				calendarItem.CalendarItemId = item.CalendarItemId;
				calendarItem.Title = item.Title;
				//calendarItem.Start = item.Start;
				//calendarItem.End = item.End;

				calendarItem.Start = item.Start.TimeConverter(department).ToString("O");
				calendarItem.End = item.End.TimeConverter(department).ToString("O");

				calendarItem.StartTimezone = item.StartTimezone;
				calendarItem.EndTimezone = item.EndTimezone;
				calendarItem.Description = item.Description;
				calendarItem.RecurrenceId = item.RecurrenceId;
				calendarItem.RecurrenceRule = item.RecurrenceRule;
				calendarItem.RecurrenceException = item.RecurrenceException;
				calendarItem.IsAllDay = item.IsAllDay;
				calendarItem.ItemType = item.ItemType;
				calendarItem.Location = item.Location;
				calendarItem.SignupType = item.SignupType;
				calendarItem.Reminder = item.Reminder;
				calendarItem.LockEditing = item.LockEditing;
				calendarItem.Entities = item.Entities;
				calendarItem.RequiredAttendes = item.RequiredAttendes;
				calendarItem.OptionalAttendes = item.OptionalAttendes;
				calendarItem.Public = item.Public;

				if (!String.IsNullOrWhiteSpace(item.RecurrenceId))
				{
					var parent = await _calendarService.GetCalendarItemByIdAsync(int.Parse(item.RecurrenceId));

					if (parent == null)
					{
						calendarItem.RecurrenceId = null;
						calendarItem.RecurrenceRule = null;
						calendarItem.RecurrenceException = null;
					}
				}

				if (!String.IsNullOrWhiteSpace(item.CreatorUserId))
					calendarItem.CreatorUserId = item.CreatorUserId.ToString();

				if (department.IsUserAnAdmin(UserId))
					calendarItem.IsAdminOrCreator = true;
				else if (!String.IsNullOrWhiteSpace(item.CreatorUserId) && string.Equals(item.CreatorUserId, UserId, StringComparison.OrdinalIgnoreCase))
					calendarItem.IsAdminOrCreator = true;
				else
					calendarItem.IsAdminOrCreator = false;


				jsonItems.Add(calendarItem);
			}

			return Json(jsonItems);
		}

		private Resgrid.Model.DepartmentTasks.DepartmentTaskActor TaskActor => new Resgrid.Model.DepartmentTasks.DepartmentTaskActor { DepartmentId = DepartmentId, UserId = UserId };

		private async Task<bool> TasksOfferedAsync()
		{
			if (_tasks == null) return false;
			try { return (await _tasks.GetAccessAsync(TaskActor))?.Offered == true; }
			catch (Exception ex) { Logging.LogException(ex, "Task calendar access could not be read."); return false; }
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> GetV2CalendarEntriesForCal(string start, string end, bool includeChecklists = false, bool includeTasks = false)
		{
			var jsonItems = new List<object>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var items = await _calendarService.GetAllCalendarItemsForDepartmentAsync(DepartmentId, DateTime.UtcNow.AddMonths(-6));
			await _protectedReadService.ResolveCalendarItemsForReadAsync(DepartmentId, items, null, UserId);
			var itemTypes = await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId);

			foreach (var item in items)
			{
				var jsonItem = new CalendarItemV2Json();
				jsonItem.id = item.CalendarItemId;
				jsonItem.title = item.Title;
				jsonItem.allDay = item.IsAllDay;

				if (item.IsAllDay)
				{
					// All-day events are stored as UTC. Convert back to the department's local time,
					// then use date-only strings. FullCalendar requires an exclusive end date so add 1 day.
					var localStart = item.Start.TimeConverter(department);
					var localEnd   = item.End.TimeConverter(department);
					jsonItem.start = localStart.ToString("yyyy-MM-dd");
					jsonItem.end   = localEnd.Date.AddDays(1).ToString("yyyy-MM-dd");
				}
				else
				{
					jsonItem.start = item.Start.TimeConverter(department).ToString("O");
					jsonItem.end = item.End.TimeConverter(department).ToString("O");
				}

				jsonItem.url = $"{GetBaseUrl()}/User/Calendar/View?calendarItemId={item.CalendarItemId}";

				if (item.ItemType != 0)
				{
					var type = itemTypes.FirstOrDefault(x => x.CalendarItemTypeId == item.ItemType);

					if (type != null)
						jsonItem.backgroundColor = type.Color;
				}

				jsonItems.Add(jsonItem);
			}

			if (includeChecklists && _checklists != null)
			{
				if (!DateTimeOffset.TryParse(start, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var from) || !DateTimeOffset.TryParse(end, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var until)) return BadRequest();
				try
				{
					foreach (var entry in await _checklists.CalendarAsync(new Resgrid.Model.Checklists.ChecklistActor { DepartmentId = DepartmentId, UserId = UserId, GrantToken = Request.Headers[Resgrid.Web.Helpers.HttpProtectedGrantContext.HeaderName].ToString() }, from.UtcDateTime, until.UtcDateTime))
						jsonItems.Add(new { id = entry.Id, title = entry.Title, start = entry.StartUtc.ToString("O"), end = entry.EndUtc.ToString("O"), allDay = false, backgroundColor = entry.State == 4 ? "#c0392b" : entry.State == 2 ? "#247a42" : "#6a4c93", checklistState = entry.State, url = Url.Action("Occurrence", "Checklists", new { area = "User", id = entry.OccurrenceId }), isVirtual = true, isRedacted = entry.IsRedacted });
				}
				catch (Resgrid.Model.Checklists.ChecklistException ex) { Logging.LogError($"Checklist calendar unavailable for department {DepartmentId}: status {ex.StatusCode}."); }
			}
			// Workforce Pro SM10b: the member's open tasks by due time (empty while Workforce Pro or Workforce.Tasks is off). Titles are plaintext metadata.
			if (includeTasks && _tasks != null)
			{
				if (!DateTimeOffset.TryParse(start, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var from) || !DateTimeOffset.TryParse(end, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var until)) return BadRequest();
				try
				{
					foreach (var entry in await _tasks.GetCalendarAsync(TaskActor, from.UtcDateTime, until.UtcDateTime))
						jsonItems.Add(new { id = entry.Id, title = string.Join(" ", new[] { entry.DisplayNumber, entry.Title }.Where(s => !string.IsNullOrWhiteSpace(s))), start = entry.DueUtc.ToString("O"), end = entry.DueUtc.AddMinutes(30).ToString("O"), allDay = false, backgroundColor = entry.Overdue ? "#c0392b" : "#1c84c6", taskState = entry.State, url = Url.Action("View", "Tasks", new { area = "User", id = entry.TaskId }), isVirtual = true });
				}
				catch (Resgrid.Model.DepartmentTasks.DepartmentTaskException ex) { Logging.LogError($"Task calendar unavailable for department {DepartmentId}: status {ex.StatusCode}."); }
			}
			Response.Headers["Cache-Control"] = "no-store";
			return Json(jsonItems);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> RemoveFromEvent(int id, CancellationToken cancellationToken)
		{
			var attendee = await _calendarService.GetCalendarAttendeeByIdAsync(id);

			if (attendee == null)
				return Unauthorized();

			// The event page offers this to the attendee ("Remove me") and to admins: the attendee row must belong to one of this
			// department's events, and the caller must be that attendee or someone who can modify the event.
			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(attendee.CalendarItemId);

			if (calendarItem == null || calendarItem.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!String.Equals(attendee.UserId, UserId, StringComparison.OrdinalIgnoreCase) &&
				!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, attendee.CalendarItemId))
				return Unauthorized();

			await _calendarService.DeleteCalendarAttendeeByIdAsync(id, cancellationToken);

			return RedirectToAction("View", new { calendarItemId = attendee.CalendarItemId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]

		public async Task<IActionResult> View(int calendarItemId)
		{
			var model = new CalendarItemView();
			model.CalendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);

			if (model.CalendarItem == null)
				return Unauthorized();

			if (model.CalendarItem.DepartmentId != DepartmentId)
				return Unauthorized();

			model.CalendarItem.Description = StringHelpers.SanitizeHtmlInString(model.CalendarItem.Description);

			model.UserId = UserId;
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			var recurrences = await _calendarService.GetAllCalendarItemRecurrencesAsync(calendarItemId);
			if (recurrences != null && recurrences.Any())
				model.IsRecurrenceParent = true;

			model.CanEdit = await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, calendarItemId);

			model.ExportIcsUrl = $"{SystemBehaviorConfig.ResgridApiBaseUrl}/api/v4/CalendarExport/ExportICalFile?calendarItemId={calendarItemId}";

			// Check-in attendance data
			model.UserCheckIn = await _calendarService.GetCheckInByCalendarItemAndUserAsync(calendarItemId, UserId);
			model.CheckIns = await _calendarService.GetCheckInsByCalendarItemAsync(calendarItemId);
			model.PersonnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			// Check if user is event creator or group admin (for admin check-in buttons)
			var isDepartmentAdminOrCreator = model.Department.IsUserAnAdmin(UserId)
				|| (!string.IsNullOrWhiteSpace(model.CalendarItem.CreatorUserId) && string.Equals(model.CalendarItem.CreatorUserId, UserId, StringComparison.OrdinalIgnoreCase));
			DepartmentGroup adminGroup = null;
			if (!isDepartmentAdminOrCreator)
			{
				var group = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);
				if (group != null && group.IsUserGroupAdmin(UserId))
					adminGroup = group;
			}
			model.IsAdmin = isDepartmentAdminOrCreator || adminGroup != null;

			if (model.IsAdmin && model.CalendarItem.CheckInType != (int)CalendarItemCheckInTypes.Disabled)
				ViewBag.AdminCheckInCandidates = await GetAdminCheckInCandidatesAsync(model, adminGroup);

			return View(model);
		}

		[Authorize(Policy = ResgridResources.Schedule_View)]
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Signup(CalendarItemView model, CancellationToken cancellationToken)
		{
			// The posted id names the event; only this department's events can be signed up for.
			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(model.CalendarItem.CalendarItemId);

			if (calendarItem == null || calendarItem.DepartmentId != DepartmentId)
				return Unauthorized();

			await _calendarService.SignupForEvent(model.CalendarItem.CalendarItemId, UserId, model.Note, (int)CalendarItemAttendeeTypes.RSVP, cancellationToken);

			return RedirectToAction("View", new { calendarItemId = model.CalendarItem.CalendarItemId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> SignupSheet(int calendarItemId, int rows = 0)
		{
			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
			if (calendarItem == null || calendarItem.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!await _authorizationService.CanUserModifyCalendarEntryAsync(UserId, calendarItemId))
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			var model = new SignupSheetView();
			model.CalendarItem = calendarItem;
			model.Department = department;
			model.PersonnelNames = personnelNames;
			model.TotalRows = rows > 0 ? rows : 25;

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]

		public async Task<IActionResult> GetDepartmentCalendarItemTypes()
		{
			var jsonItems = new List<CalendarItemTypeJson>();
			var items = await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId);

			jsonItems.Add(new CalendarItemTypeJson()
			{
				CalendarItemTypeId = "0",
				Color = "#FFF",
				Name = "None"
			});

			foreach (var item in items)
			{
				var calendarItemType = new CalendarItemTypeJson();
				calendarItemType.CalendarItemTypeId = item.CalendarItemTypeId.ToString();
				calendarItemType.Name = item.Name;
				calendarItemType.Color = item.Color;

				jsonItems.Add(calendarItemType);
			}

			return Json(jsonItems);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> Types()
		{
			TypesView model = new TypesView();
			model.Types = await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		public async Task<IActionResult> NewType()
		{
			NewTypeView model = new NewTypeView();
			model.Type = new CalendarItemType();
			await FillTrainingCategoriesAsync(model);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		public async Task<IActionResult> NewType(NewTypeView model, CancellationToken cancellationToken)
		{
			// A new type is always a new row: a posted id would make the save update another row by key.
			model.Type.CalendarItemTypeId = 0;

			if ((await _calendarService.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId)).Any(x => x.Name == model.Type.Name))
				ModelState.AddModelError("", ScreenTexts.Get("Calendar.TypeNameExists"));

			model.Type.DefaultCategoryId = await ValidTrainingCategoryAsync(model.Type.DefaultCategoryId, null);

			if (ModelState.IsValid)
			{
				model.Type.DepartmentId = DepartmentId;
				await _calendarService.SaveCalendarItemTypeAsync(model.Type, cancellationToken);

				return RedirectToAction("Types", "Calendar", new { Area = "User" });
			}

			await FillTrainingCategoriesAsync(model);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		public async Task<IActionResult> EditType(string id)
		{
			if (String.IsNullOrWhiteSpace(id))
				return BadRequest();

			if (!int.TryParse(id, out int parsedId))
				return BadRequest();

			var calendarItemType = await _calendarService.GetCalendarItemTypeByIdAsync(parsedId);

			if (calendarItemType == null)
				return NotFound();

			if (calendarItemType.DepartmentId != DepartmentId)
				return Unauthorized();

			NewTypeView model = new NewTypeView();
			model.Type = calendarItemType;
			await FillTrainingCategoriesAsync(model);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		public async Task<IActionResult> EditType(NewTypeView model, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				var savedType = await _calendarService.GetCalendarItemTypeByIdAsync(model.Type.CalendarItemTypeId);

				if (savedType == null)
					return Unauthorized();

				if (savedType.DepartmentId != DepartmentId)
					return Unauthorized();

				savedType.Name = model.Type.Name;
				savedType.Color = model.Type.Color;
				// Training T1 (R-T9): check-in/out on items of this type becomes training hours on the attendees' transcripts.
				savedType.CountsAsTraining = model.Type.CountsAsTraining;
				savedType.DefaultCategoryId = await ValidTrainingCategoryAsync(model.Type.DefaultCategoryId, savedType.DefaultCategoryId);

				if (ModelState.IsValid)
				{
					await _calendarService.SaveCalendarItemTypeAsync(savedType, cancellationToken);

					return RedirectToAction("Types", "Calendar", new { Area = "User" });
				}
			}

			await FillTrainingCategoriesAsync(model);
			return View(model);
		}

		/// <summary>The training categories the type form offers (a removed one only while it is the stored value).</summary>
		private async Task FillTrainingCategoriesAsync(NewTypeView model)
		{
			if (_learningRecordService == null || model == null)
				return;

			var stored = model.Type?.DefaultCategoryId;
			try
			{
				model.TrainingCategories = (await _learningRecordService.GetCategoriesAsync(DepartmentId, true) ?? new List<TrainingCategory>())
					.Where(c => c.DepartmentId == DepartmentId && (!c.IsDeleted || c.TrainingCategoryId == stored))
					.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				model.TrainingCategories = new List<TrainingCategory>();
			}
		}

		/// <summary>A posted training category is kept only when it is one of the department's (or the one already stored).</summary>
		private async Task<int?> ValidTrainingCategoryAsync(int? categoryId, int? storedCategoryId)
		{
			if (!categoryId.HasValue || categoryId.Value <= 0)
				return null;
			if (categoryId == storedCategoryId)
				return categoryId;
			if (_learningRecordService == null)
				return storedCategoryId;

			var categories = await _learningRecordService.GetCategoriesAsync(DepartmentId) ?? new List<TrainingCategory>();
			if (categories.Any(c => c.TrainingCategoryId == categoryId.Value && c.DepartmentId == DepartmentId && !c.IsDeleted))
				return categoryId;

			// Only a tampered post names another category (the form offers the department's): keep what is stored.
			return storedCategoryId;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Schedule_Create)]
		public async Task<IActionResult> DeleteType(int typeId, CancellationToken cancellationToken)
		{
			var type = await _calendarService.GetCalendarItemTypeByIdAsync(typeId);

			if (type is null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			await _calendarService.DeleteCalendarItemTypeAsync(type, cancellationToken);

			return RedirectToAction("Types");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> GetDepartmentEnitites()
		{
			List<DepartmentEntitiesJson> items = new List<DepartmentEntitiesJson>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			items.Add(new DepartmentEntitiesJson()
			{
				Id = $"D:{DepartmentId}",
				Type = -1,
				Name = department.Name
			});

			foreach (var group in groups)
			{
				items.Add(new DepartmentEntitiesJson()
				{
					Id = $"G:{group.DepartmentGroupId}",
					Type = group.Type.GetValueOrDefault(),
					Name = group.Name
				});
			}

			return Json(items);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		public async Task<IActionResult> GetMapDataForItem(int calendarItemId)
		{
			dynamic result = new ExpandoObject();

			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);

			if (calendarItem != null && calendarItem.DepartmentId == DepartmentId && !String.IsNullOrWhiteSpace(calendarItem.Location))
			{
				string locationResult = null;
				try
				{
					locationResult = await _geoLocationProvider.GetLatLonFromAddress(calendarItem.Location);
				}
				catch { }

				if (!String.IsNullOrWhiteSpace(locationResult))
				{
					result.wasSuccess = true;
					var latLon = locationResult.Split(char.Parse(","));

					result.centerLat = latLon[0];
					result.centerLon = latLon[1];
				}
				else
				{
					result.wasSuccess = false;
				}
			}
			else
			{
				result.wasSuccess = false;
			}

			return Json(result);
		}

		/// <summary>
		/// Activates external calendar sync for the current user. Generates a new CalendarSyncToken
		/// on their profile and redirects back to the Index view where the subscription URL is shown.
		/// </summary>
		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ActivateCalendarSync(CancellationToken cancellationToken)
		{
			var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.UseCalendarSync);
			var dept = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var grp = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);
			var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId);
			if (!_permissionsService.IsUserAllowed(permission, dept.IsUserAnAdmin(UserId), grp != null && grp.IsUserGroupAdmin(UserId), roles))
				return Unauthorized();

			await _calendarService.ActivateCalendarSyncAsync(DepartmentId, UserId, cancellationToken);
			return RedirectToAction("Index");
		}

		/// <summary>
		/// Regenerates the external calendar sync token, invalidating any previously issued
		/// subscription URLs, then redirects back to the Index view.
		/// </summary>
		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RegenerateCalendarSync(CancellationToken cancellationToken)
		{
			var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.UseCalendarSync);
			var dept = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var grp = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);
			var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId);
			if (!_permissionsService.IsUserAllowed(permission, dept.IsUserAnAdmin(UserId), grp != null && grp.IsUserGroupAdmin(UserId), roles))
				return Unauthorized();

			await _calendarService.RegenerateCalendarSyncAsync(DepartmentId, UserId, cancellationToken);
			return RedirectToAction("Index");
		}

		/// <summary>
		/// Admin action: regenerates calendar sync tokens for ALL users in the department who have one provisioned.
		/// </summary>
		[HttpPost]
		[Authorize(Policy = ResgridResources.Department_Update)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RegenerateAllCalendarSyncTokens(CancellationToken cancellationToken)
		{
			var members = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId);
			if (members != null)
			{
				foreach (var member in members)
				{
					var profile = await _userProfileService.GetProfileByUserIdAsync(member.UserId);
					if (profile != null && !string.IsNullOrWhiteSpace(profile.CalendarSyncToken))
					{
						await _calendarService.RegenerateCalendarSyncAsync(DepartmentId, member.UserId, cancellationToken);
					}
				}
			}

			return RedirectToAction("Api", "Department");
		}

		// -- Check-In Attendance -------------------------------------------------------

		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> CheckIn(int calendarItemId, string checkInNote, CancellationToken cancellationToken)
		{
			if (!await IsCalendarItemInActiveDepartmentAsync(calendarItemId)
				|| !await _authorizationService.CanUserCheckInToCalendarEventAsync(UserId, calendarItemId))
				return Unauthorized();

			var checkIn = await _calendarService.CheckInToEventAsync(calendarItemId, UserId, checkInNote, cancellationToken: cancellationToken);

			if (checkIn != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CalendarCheckInPerformed;
				auditEvent.After = checkIn.CloneJsonToString();
				auditEvent.Successful = true;
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}

			return RedirectToAction("View", new { calendarItemId = calendarItemId });
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> CheckOut(int calendarItemId, string checkOutNote, CancellationToken cancellationToken)
		{
			if (!await IsCalendarItemInActiveDepartmentAsync(calendarItemId)
				|| !await _authorizationService.CanUserCheckInToCalendarEventAsync(UserId, calendarItemId))
				return Unauthorized();

			var checkIn = await _calendarService.CheckOutFromEventAsync(calendarItemId, UserId, checkOutNote, cancellationToken: cancellationToken);

			if (checkIn != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CalendarCheckOutPerformed;
				auditEvent.After = checkIn.CloneJsonToString();
				auditEvent.Successful = true;
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}

			return RedirectToAction("View", new { calendarItemId = calendarItemId });
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> AdminCheckIn(int calendarItemId, string userId, CancellationToken cancellationToken)
		{
			// The target need not be an attendee; the authorization check requires a current member of the event's department.
			if (!await IsCalendarItemInActiveDepartmentAsync(calendarItemId)
				|| !await _authorizationService.CanUserAdminCheckInCalendarEventAsync(UserId, calendarItemId, userId))
				return Unauthorized();

			var checkIn = await _calendarService.CheckInToEventAsync(calendarItemId, userId, null, UserId, cancellationToken: cancellationToken);

			if (checkIn != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CalendarAdminCheckInPerformed;
				auditEvent.After = checkIn.CloneJsonToString();
				auditEvent.Successful = true;
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}

			return RedirectToAction("View", new { calendarItemId = calendarItemId });
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> AdminCheckOut(int calendarItemId, string userId, CancellationToken cancellationToken)
		{
			if (!await IsCalendarItemInActiveDepartmentAsync(calendarItemId)
				|| !await _authorizationService.CanUserAdminCheckInCalendarEventAsync(UserId, calendarItemId, userId))
				return Unauthorized();

			var checkIn = await _calendarService.CheckOutFromEventAsync(calendarItemId, userId, null, UserId, cancellationToken: cancellationToken);

			if (checkIn != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CalendarCheckOutPerformed;
				auditEvent.After = checkIn.CloneJsonToString();
				auditEvent.Successful = true;
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}

			return RedirectToAction("View", new { calendarItemId = calendarItemId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Schedule_Update)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> EditCheckIn(string checkInId)
		{
			if (!await _authorizationService.CanUserEditCalendarCheckInAsync(UserId, checkInId))
				return Unauthorized();

			var checkIn = await _calendarService.GetCheckInByIdAsync(checkInId);
			if (checkIn == null)
				return NotFound();

			if (checkIn.DepartmentId != DepartmentId)
				return Unauthorized();

			var model = new EditCalendarCheckInView();
			model.CheckIn = checkIn;

			return View(model);
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Schedule_Update)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EditCheckIn(EditCalendarCheckInView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCalendarCheckInAsync(UserId, model.CheckIn.CalendarItemCheckInId))
				return Unauthorized();

			var existing = await _calendarService.GetCheckInByIdAsync(model.CheckIn.CalendarItemCheckInId);
			if (existing != null && existing.DepartmentId != DepartmentId)
				return Unauthorized();

			var beforeJson = existing?.CloneJsonToString();

			// The form shows and posts department-local times; the check-in is stored in UTC.
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var checkInTime = PostedCheckInTimeToUtc(model.CheckIn.CheckInTime, existing?.CheckInTime, department);
			var checkOutTime = model.CheckIn.CheckOutTime.HasValue
				? PostedCheckInTimeToUtc(model.CheckIn.CheckOutTime.Value, existing?.CheckOutTime, department)
				: (DateTime?)null;

			var updated = await _calendarService.UpdateCheckInTimesAsync(
				model.CheckIn.CalendarItemCheckInId,
				checkInTime,
				checkOutTime,
				model.CheckIn.CheckInNote,
				model.CheckIn.CheckOutNote,
				cancellationToken);

			if (updated != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CalendarCheckInUpdated;
				auditEvent.Before = beforeJson;
				auditEvent.After = updated.CloneJsonToString();
				auditEvent.Successful = true;
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				return RedirectToAction("View", new { calendarItemId = updated.CalendarItemId });
			}

			return NotFound();
		}

		// -- Helpers ------------------------------------------------------------------

		/// <summary>
		/// A time posted by the check-in form as UTC. The form shows minutes only, so a time nobody changed keeps its stored value:
		/// its seconds, and which of the two repeated hours it was in when daylight saving time ended.
		/// </summary>
		private static DateTime PostedCheckInTimeToUtc(DateTime posted, DateTime? storedUtc, Department department)
		{
			if (storedUtc.HasValue)
			{
				var shown = storedUtc.Value.TimeConverter(department);
				if (shown.AddTicks(-(shown.Ticks % TimeSpan.TicksPerMinute)) == posted)
					return storedUtc.Value;
			}

			return posted.DepartmentLocalToUtc(department);
		}

		/// <summary>
		/// The check-in authorization resolves the event's own department, which admits a member of several departments
		/// to an event in any of them; the web session acts in its active department only.
		/// </summary>
		private async Task<bool> IsCalendarItemInActiveDepartmentAsync(int calendarItemId)
		{
			var item = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
			return item != null && item.DepartmentId == DepartmentId;
		}

		/// <summary>
		/// The people an admin, creator or group admin may check in on behalf of: the department's active members (or, for
		/// a group admin, the members of their group and its child groups, matching CanUserAdminCheckInCalendarEventAsync)
		/// not yet checked in. Attendance is not required, so nobody has to be invited (and notified) first. Values carry
		/// the member row's id casing: PersonName upper-cases its UserId and the group test compares ids as stored.
		/// </summary>
		private async Task<List<SelectListItem>> GetAdminCheckInCandidatesAsync(CalendarItemView model, DepartmentGroup adminGroup)
		{
			var activeUserIds = await _departmentsService.GetActiveMemberUserIdsAsync(model.CalendarItem.DepartmentId)
				?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			HashSet<string> groupScope = null;
			if (adminGroup != null)
			{
				var groups = new List<DepartmentGroup> { adminGroup };
				var childGroups = await _departmentGroupsService.GetAllChildDepartmentGroupsAsync(adminGroup.DepartmentGroupId);
				if (childGroups != null)
					groups.AddRange(childGroups);

				groupScope = new HashSet<string>(groups.Where(g => g?.Members != null).SelectMany(g => g.Members)
					.Select(m => m.UserId).Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
			}

			var checkedIn = new HashSet<string>((model.CheckIns ?? new List<CalendarItemCheckIn>())
				.Select(c => c.UserId).Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);

			return (model.PersonnelNames ?? new List<PersonName>())
				.Where(n => n != null && activeUserIds.Contains(n.UserId) && !checkedIn.Contains(n.UserId)
					&& (groupScope == null || groupScope.Contains(n.UserId)))
				.GroupBy(n => n.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				.OrderBy(n => n.LastName, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n.FirstName, StringComparer.CurrentCultureIgnoreCase)
				.Select(n => new SelectListItem(n.Name, activeUserIds.TryGetValue(n.UserId, out var storedId) ? storedId : n.UserId))
				.ToList();
		}

		/// <summary>
		/// Resolves entity strings (D: for department, G:123 for groups) into individual users,
		/// creates attendee records for any user not already attending, and returns the list of
		/// newly added user IDs (so only they can be notified). Only active members are added:
		/// removed, disabled and hidden members are neither attached nor notified.
		/// </summary>
		private async Task<List<string>> AddEntitiesAsAttendeesAsync(CalendarItem calendarItem, string entities,
			HashSet<string> existingAttendeeUserIds, CancellationToken cancellationToken)
		{
			var newlyAdded = new List<string>();
			if (string.IsNullOrWhiteSpace(entities))
				return newlyAdded;

			var items = entities.Split(',');
			var processedUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var existingUserIds = new HashSet<string>(existingAttendeeUserIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
			var activeUserIds = await _departmentsService.GetActiveMemberUserIdsAsync(calendarItem.DepartmentId)
				?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var val in items)
			{
				if (val.StartsWith("D:"))
				{
					// The active member ids carry the stored casing (PersonName upper-cases its UserId).
					foreach (var userId in activeUserIds)
					{
						if (processedUserIds.Add(userId) && !existingUserIds.Contains(userId))
						{
							await _calendarService.SignupForEvent(calendarItem.CalendarItemId, userId, null,
								(int)CalendarItemAttendeeTypes.Required, cancellationToken);
							newlyAdded.Add(userId);
						}
					}
				}
				else if (val.StartsWith("G:"))
				{
					int groupId;
					if (int.TryParse(val.Replace("G:", ""), out groupId))
					{
						var group = await _departmentGroupsService.GetGroupByIdAsync(groupId);
						if (group != null && group.DepartmentId == calendarItem.DepartmentId && group.Members != null)
						{
							foreach (var member in group.Members)
							{
								if (string.IsNullOrWhiteSpace(member.UserId) || !activeUserIds.Contains(member.UserId))
									continue;

								if (processedUserIds.Add(member.UserId) && !existingUserIds.Contains(member.UserId))
								{
									await _calendarService.SignupForEvent(calendarItem.CalendarItemId, member.UserId, null,
										(int)CalendarItemAttendeeTypes.Required, cancellationToken);
									newlyAdded.Add(member.UserId);
								}
							}
						}
					}
				}
			}

			return newlyAdded;
		}
	}
}
