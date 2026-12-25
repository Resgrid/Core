using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Twilio.TwiML.Voice;

namespace Resgrid.Services
{
	public class CalendarService : ICalendarService
	{
		private readonly ICalendarItemsRepository _calendarItemRepository;
		private readonly Lazy<IProtectedWriteService> _protectedWriteService;
		private readonly ICalendarItemTypeRepository _calendarItemTypeRepository;
		private readonly ICalendarItemAttendeeRepository _calendarItemAttendeeRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICommunicationService _communicationService;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IEncryptionService _encryptionService;
		private readonly ICalendarItemCheckInRepository _calendarItemCheckInRepository;
		private readonly ITextResponsePromptService _textResponsePromptService;
		private readonly IMessageRecipientRepository _messageRecipientRepository;
		private readonly IUnitOfWork _unitOfWork;
		private readonly Lazy<ISearchProjectionService> _searchProjections;

		private readonly Lazy<ILearningRecordWriter> _learningRecords;

		/// <summary>
		/// Training T1 (R-T9): attendance on a calendar item whose type counts as training goes on the attendee's transcript (a
		/// check-in without a check-out waits as Pending). Never fails the check-in itself.
		/// </summary>
		private async System.Threading.Tasks.Task WriteAttendanceAsync(CalendarItemCheckIn checkIn, bool removed, string actingUserId, CancellationToken cancellationToken)
		{
			if (_learningRecords == null || checkIn == null)
				return;

			try
			{
				if (removed)
					await _learningRecords.Value.RemoveCalendarCheckInAsync(checkIn, actingUserId, cancellationToken);
				else
					await _learningRecords.Value.WriteCalendarCheckInAsync(checkIn, actingUserId, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, $"Transcript record for check-in {checkIn.CalendarItemCheckInId} was not written");
			}
		}

		public CalendarService(ICalendarItemsRepository calendarItemRepository, ICalendarItemTypeRepository calendarItemTypeRepository,
			ICalendarItemAttendeeRepository calendarItemAttendeeRepository, IDepartmentsService departmentsService, ICommunicationService communicationService,
			IUserProfileService userProfileService, IDepartmentGroupsService departmentGroupsService, IDepartmentSettingsService departmentSettingsService,
			IEncryptionService encryptionService, ICalendarItemCheckInRepository calendarItemCheckInRepository,
			IMessageRecipientRepository messageRecipientRepository, IUnitOfWork unitOfWork,
			Lazy<IProtectedWriteService> protectedWriteService,
			ITextResponsePromptService textResponsePromptService = null, Lazy<ISearchProjectionService> searchProjections = null,
			Lazy<ILearningRecordWriter> learningRecords = null)
		{
			_learningRecords = learningRecords;
			_searchProjections = searchProjections;
			_protectedWriteService = protectedWriteService;
			_calendarItemRepository = calendarItemRepository;
			_calendarItemTypeRepository = calendarItemTypeRepository;
			_calendarItemAttendeeRepository = calendarItemAttendeeRepository;
			_departmentsService = departmentsService;
			_communicationService = communicationService;
			_userProfileService = userProfileService;
			_departmentGroupsService = departmentGroupsService;
			_departmentSettingsService = departmentSettingsService;
			_encryptionService = encryptionService;
			_calendarItemCheckInRepository = calendarItemCheckInRepository;
			_messageRecipientRepository = messageRecipientRepository;
			_unitOfWork = unitOfWork;
			_textResponsePromptService = textResponsePromptService;
		}

		public async Task<List<CalendarItem>> GetAllCalendarItemsForDepartmentAsync(int departmentId)
		{
			return (from ci in await _calendarItemRepository.GetAllCalendarItemsByDepartmentIdAsync(departmentId)
										where ci.IsV2Schedule
										select ci).ToList();
		}

		public async Task<List<CalendarItem>> GetAllCalendarItemsForDepartmentAsync(int departmentId, DateTime startDate)
		{
			return (from ci in await GetAllCalendarItemsForDepartmentAsync(departmentId)
				where ci.Start >= startDate
				select ci).ToList();
		}

		public async Task<List<CalendarItem>> GetAllCalendarItemsForDepartmentInRangeAsync(int departmentId, DateTime startDate, DateTime endDate)
		{
			return (from ci in await GetAllCalendarItemsForDepartmentAsync(departmentId)
				where ci.Start < endDate && ci.End >= startDate
				select ci).ToList();
		}

		public async Task<List<CalendarItemType>> GetAllCalendarItemTypesForDepartmentAsync(int departmentId)
		{
			var items = await _calendarItemTypeRepository.GetAllByDepartmentIdAsync(departmentId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<CalendarItemType>();
		}

		public async Task<List<CalendarItem>> GetUpcomingCalendarItemsAsync(int departmentId, DateTime start)
		{
			return await GetAllCalendarItemsForDepartmentInRangeAsync(departmentId, start, start.AddDays(14));
		}

		public async Task<CalendarItem> SaveCalendarItemAsync(CalendarItem calendarItem, CancellationToken cancellationToken = default(CancellationToken))
		{
			// The stored row backs REDACTED-sentinel restoration: an editor without a grant posts
			// placeholders back from the form, and those must not overwrite the real values.
			// The add and update paths sanitize the description; this path (the calendar's JSON create/update) did not.
			if (calendarItem != null)
				calendarItem.Description = StringHelpers.SanitizeHtmlForStorage(calendarItem.Description);

			CalendarItem existing = null;
			if (calendarItem != null && calendarItem.CalendarItemId > 0)
				existing = await _calendarItemRepository.GetCalendarItemByIdAsync(calendarItem.CalendarItemId);

			// ADP write safety net (plan 4.2/19.2, catalog v9).
			// An UPDATE already has its identity, so it is enveloped BEFORE the save and no plaintext
			// version of a cataloged field ever reaches the table - the same split CertificationService
			// uses. Only an INSERT has to be persisted first, because the AAD row key IS the identity
			// pk and cannot be bound until the database assigns it (plan 4.2/19.2). Fails closed
			// either way.
			var isExistingRow = calendarItem != null && calendarItem.CalendarItemId > 0;

			if (isExistingRow)
			{
				var preSaveWrite = await _protectedWriteService.Value.PrepareCalendarItemWriteAsync(
					calendarItem.DepartmentId, calendarItem, existing, null, null, workloadCaller: true, cancellationToken);
				if (!preSaveWrite.Success)
					throw new InvalidOperationException($"Protected write blocked ({preSaveWrite.Reason}); calendar item {calendarItem.CalendarItemId} was NOT saved.");
			}

			var saved = await _calendarItemRepository.SaveOrUpdateAsync(calendarItem, cancellationToken);

			if (!isExistingRow)
			{
				var protectedWrite = await _protectedWriteService.Value.PrepareCalendarItemWriteAsync(saved.DepartmentId,
					saved, existing, null, null, workloadCaller: true, cancellationToken);
				if (!protectedWrite.Success)
					throw new InvalidOperationException($"Protected write blocked ({protectedWrite.Reason}); calendar item {saved.CalendarItemId} has transient plaintext pending re-encryption.");
				if (protectedWrite.Changed)
					saved = await _calendarItemRepository.SaveOrUpdateAsync(saved, cancellationToken);
			}

			// Occurrences of a recurring series repeat the parent's text; only the parent is indexed.
			if (_searchProjections != null && saved != null && string.IsNullOrWhiteSpace(saved.RecurrenceId))
				await _searchProjections.Value.ProjectCalendarItemAsync(saved, cancellationToken);
			return saved;
		}

		public async Task<CalendarItem> GetCalendarItemByIdAsync(int calendarItemId)
		{
			return await _calendarItemRepository.GetCalendarItemByIdAsync(calendarItemId);
		}

		public async Task<CalendarItemAttendee> GetCalendarAttendeeByIdAsync(int calendarAttendeeId)
		{
			return await _calendarItemAttendeeRepository.GetByIdAsync(calendarAttendeeId);
		}

		public async Task<bool> DeleteCalendarItemByIdAsync(int calendarItemId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var item = await GetCalendarItemByIdAsync(calendarItemId);

			if (item != null)
			{
				var deleted = await _calendarItemRepository.DeleteAsync(item, cancellationToken);
				if (deleted && _searchProjections != null)
					await _searchProjections.Value.RemoveAsync(item.DepartmentId, SearchEntityTypes.CalendarEvent, item.CalendarItemId.ToString(), cancellationToken);
				return deleted;
			}

			return false;
		}

		public async Task<bool> DeleteCalendarAttendeeByIdAsync(int calendarAttendeeId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var item = await GetCalendarAttendeeByIdAsync(calendarAttendeeId);

			if (item != null)
				return await _calendarItemAttendeeRepository.DeleteAsync(item, cancellationToken);

			return false;
		}

		public async Task<CalendarItemType> SaveCalendarItemTypeAsync(CalendarItemType type, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _calendarItemTypeRepository.SaveOrUpdateAsync(type, cancellationToken);
		}

		public async Task<CalendarItemType> GetCalendarItemTypeByIdAsync(int calendarItemTypeId)
		{
			return await _calendarItemTypeRepository.GetByIdAsync(calendarItemTypeId);
		}

		public async Task<bool> DeleteCalendarItemTypeAsync(CalendarItemType type, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (type != null)
				return await _calendarItemTypeRepository.DeleteAsync(type, cancellationToken);

			return false;
		}

		public async Task<CalendarItem> AddNewCalendarItemAsync(CalendarItem item, string timeZone, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (item.CalendarItemId == 0) // We haven't saved yet, thus this isn't UTC
			{
				if (item.IsAllDay)
				{
					// For all-day events pin start to 00:00:00 and end to 23:59:59 in the department
					// timezone before converting to UTC. This ensures the correct calendar date is
					// preserved regardless of the department's UTC offset.
					var startOfDay = new DateTime(item.Start.Year, item.Start.Month, item.Start.Day, 0, 0, 0);
					var endOfDay   = new DateTime(item.End.Year,   item.End.Month,   item.End.Day,   23, 59, 59);
					item.Start = DateTimeHelpers.ConvertToUtc(startOfDay, timeZone);
					item.End   = DateTimeHelpers.ConvertToUtc(endOfDay,   timeZone);
				}
				else
				{
					item.Start = DateTimeHelpers.ConvertToUtc(item.Start, timeZone);
					item.End   = DateTimeHelpers.ConvertToUtc(item.End,   timeZone);
				}

				if (item.RecurrenceEnd.HasValue)
					item.RecurrenceEnd = DateTimeHelpers.ConvertToUtc(item.RecurrenceEnd.Value, timeZone);
			}


			item.IsV2Schedule = true;
			item.Description = StringHelpers.SanitizeHtmlInString(item.Description);

			// Built before anything is saved, so a repeat rule that cannot be worked out does not leave a first event with no series.
			var recurrenceItems = await CreateRecurrenceCalendarItemsAsync(item, DateTime.UtcNow);
			var saved = await SaveCalendarItemAsync(item, cancellationToken);

			if (recurrenceItems != null && recurrenceItems.Count > 0)
			{
				foreach (var recurrenceItem in recurrenceItems)
				{
					recurrenceItem.RecurrenceId = saved.CalendarItemId.ToString();
					await SaveCalendarItemAsync(recurrenceItem, cancellationToken);
				}
			}

			return item;
		}

		public async Task<CalendarItem> UpdateCalendarItemAsync(CalendarItem item, string timeZone, CancellationToken cancellationToken = default(CancellationToken))
		{
			var calendarItem = await GetCalendarItemByIdAsync(item.CalendarItemId);

			if (calendarItem == null)
				return null;

			if (item.IsAllDay)
			{
				// For all-day events pin start to 00:00:00 and end to 23:59:59 in the department
				// timezone before converting to UTC so the correct calendar date is always preserved.
				var startOfDay = new DateTime(item.Start.Year, item.Start.Month, item.Start.Day, 0, 0, 0);
				var endOfDay   = new DateTime(item.End.Year,   item.End.Month,   item.End.Day,   23, 59, 59);
				calendarItem.Start = DateTimeHelpers.ConvertToUtc(startOfDay, timeZone);
				calendarItem.End   = DateTimeHelpers.ConvertToUtc(endOfDay,   timeZone);
			}
			else
			{
				calendarItem.Start = DateTimeHelpers.ConvertToUtc(item.Start, timeZone);
				calendarItem.End   = DateTimeHelpers.ConvertToUtc(item.End,   timeZone);
			}

			if (item.RecurrenceEnd.HasValue)
				calendarItem.RecurrenceEnd = DateTimeHelpers.ConvertToUtc(item.RecurrenceEnd.Value, timeZone);
			else
				calendarItem.RecurrenceEnd = null;


			calendarItem.RecurrenceId = item.RecurrenceId;
			calendarItem.Title = item.Title;
			calendarItem.IsV2Schedule = true;
			calendarItem.Reminder = item.Reminder;
			calendarItem.Location = item.Location;
			calendarItem.LockEditing = item.LockEditing;
			calendarItem.Entities = item.Entities;
			calendarItem.Description = StringHelpers.SanitizeHtmlInString(item.Description);
			calendarItem.RequiredAttendes = item.RequiredAttendes;
			calendarItem.OptionalAttendes = item.OptionalAttendes;
			calendarItem.CreatorUserId = item.CreatorUserId;
			calendarItem.IsAllDay = item.IsAllDay;
			calendarItem.ItemType = item.ItemType;
			calendarItem.SignupType = item.SignupType;
			calendarItem.CheckInType = item.CheckInType;
			calendarItem.Public = item.Public;
			calendarItem.StartTimezone = timeZone;
			calendarItem.EndTimezone = timeZone;

			var saved = await SaveCalendarItemAsync(calendarItem, cancellationToken);

			var calendarItems = await _calendarItemRepository.GetCalendarItemsByRecurrenceIdAsync(calendarItem.CalendarItemId);

			if (calendarItems != null && calendarItems.Any())
			{
				foreach (var calItem in calendarItems)
				{
					//calItem.Start = new DateTime(calItem.Start.Year, calItem.Start.Month, calItem.Start.Day, saved.Start.Hour, saved.Start.Minute, 0).ToUniversalTime();

					/* DateTime is stored as UTC in the database. So we need to do the following:
					 * 					 * 1. Convert the start time to the departments time zone
					 * 					 * 2. Adjust the date time with a NEW local date time with the update times from the edited item
					 * 					 * 3. Set the start time to the new UTC time
					 */
					var startDateLocal = DateTimeHelpers.GetLocalDateTime(calItem.Start, timeZone);
					var startDate = DateTimeHelpers.GetLocalDateTime(
										DateTimeHelpers.ConvertToUtc(
											new DateTime(startDateLocal.Year, startDateLocal.Month, startDateLocal.Day, item.Start.Hour, item.Start.Minute, 0), timeZone), timeZone);

					calItem.Start = DateTimeHelpers.ConvertToUtc(startDate, timeZone);

					//calItem.End = new DateTime(calItem.End.Year, calItem.End.Month, calItem.End.Day, saved.End.Hour, saved.End.Minute, 0).ToUniversalTime();

					var endDateLocal = DateTimeHelpers.GetLocalDateTime(calItem.End, timeZone);
					var endDate = DateTimeHelpers.GetLocalDateTime(
										DateTimeHelpers.ConvertToUtc(
											new DateTime(endDateLocal.Year, endDateLocal.Month, endDateLocal.Day, item.End.Hour, item.End.Minute, 0), timeZone), timeZone);

					calItem.End = DateTimeHelpers.ConvertToUtc(endDate, timeZone);

					calItem.RecurrenceId = saved.CalendarItemId.ToString();
					calItem.Title = saved.Title;
					calItem.IsV2Schedule = true;
					calItem.Reminder = saved.Reminder;
					calItem.Location = saved.Location;
					calItem.LockEditing = saved.LockEditing;
					calItem.Entities = saved.Entities;
					calItem.Description = saved.Description;
					calItem.RequiredAttendes = saved.RequiredAttendes;
					calItem.OptionalAttendes = saved.OptionalAttendes;
					calItem.CreatorUserId = saved.CreatorUserId;
					calItem.IsAllDay = saved.IsAllDay;
					calItem.ItemType = saved.ItemType;
					calItem.SignupType = saved.SignupType;
					calItem.CheckInType = saved.CheckInType;
					calItem.Public = saved.Public;
					calItem.StartTimezone = timeZone;
					calItem.EndTimezone = timeZone;

					var saved2 = await SaveCalendarItemAsync(calItem, cancellationToken);
				}
			}

			return calendarItem;
		}

		public async Task<List<CalendarItem>> GetAllCalendarItemRecurrencesAsync(int calendarItemId)
		{
			var items = await _calendarItemRepository.GetCalendarItemsByRecurrenceIdAsync(calendarItemId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<CalendarItem>();
		}

		public async Task<bool> DeleteCalendarItemAndRecurrences(int calendarItemId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var item = _searchProjections != null ? await GetCalendarItemByIdAsync(calendarItemId) : null;
			var deleted = await _calendarItemRepository.DeleteCalendarItemAndRecurrencesAsync(calendarItemId, cancellationToken);
			if (deleted && item != null)
				await _searchProjections.Value.RemoveAsync(item.DepartmentId, SearchEntityTypes.CalendarEvent, item.CalendarItemId.ToString(), cancellationToken);
			return deleted;
		}

		public async Task<List<CalendarItem>> CreateRecurrenceCalendarItemsAsync(CalendarItem item, DateTime start)
		{
			var calendarItems = new List<CalendarItem>();

			if (!item.RecurrenceEnd.HasValue || item.RecurrenceEnd > DateTime.UtcNow && item.Start >= start)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(item.DepartmentId, false);

				/* We need to convert the start time to the departments time zone so we can properly calculate the recurrences */
				DateTime startTimeConverted = item.Start.TimeConverter(department);

				var length = item.IsAllDay
					? item.End.TimeConverter(department).Date - startTimeConverted.Date
					: item.GetDifferenceBetweenStartAndEnd();

				if (item.RecurrenceType == (int)RecurrenceTypes.Weekly)
				{ // Day of week (i.e. every Tuesday and Thursday)
					DateTime weekWorkingDate = startTimeConverted;
					int weekProcssed = 1;

					var nextWeek = GetNextWeekValues(item, weekWorkingDate);
					while (weekProcssed <= 52)
					{
						foreach (var day in nextWeek)
						{
							if (day != null)
							{
								if (calendarItems.All(x => x.Start.TimeConverter(department).Date != day.Value.Date))
								{
									/* Yea seems strange, but we need to try and retain the original time zone of the start time
									 * so the time is correct when we convert it back to UTC */
									var startDate = DateTimeHelpers.GetLocalDateTime(
										DateTimeHelpers.ConvertToUtc(
											new DateTime(day.Value.Year, day.Value.Month, day.Value.Day, startTimeConverted.Hour, startTimeConverted.Minute, 0), department.TimeZone), department.TimeZone);

									var endDate = startDate.Add(length);

									if (!item.RecurrenceEnd.HasValue || DateTimeHelpers.ConvertToUtc(startDate, department.TimeZone) < item.RecurrenceEnd)
										calendarItems.Add(item.CreateRecurranceItem(startDate, endDate, department.TimeZone));
								}
							}
						}

						weekWorkingDate = weekWorkingDate.AddDays(7);
						nextWeek = GetNextWeekValues(item, weekWorkingDate);
						weekProcssed++;
					}
				}
				else if (item.RecurrenceType == (int)RecurrenceTypes.Monthly && item.RepeatOnWeek == 0)
				{ // This is a repeat on every 15th of the month
					DateTime monthWorkingDate = startTimeConverted;
					int monthProcessed = 1;

					while (monthProcessed <= 12)
					{
						var monthDate = monthWorkingDate.AddMonths(monthProcessed);

						// Day 29 to 31 is the last day of a shorter month, as for recurring calls.
						var dayOfMonth = Math.Min(Math.Max(item.RepeatOnDay, 1), DateTime.DaysInMonth(monthDate.Year, monthDate.Month));

						var startDate = DateTimeHelpers.GetLocalDateTime(
							DateTimeHelpers.ConvertToUtc(new DateTime(monthDate.Year, monthDate.Month, dayOfMonth,
								startTimeConverted.Hour, startTimeConverted.Minute, 0), department.TimeZone), department.TimeZone);

						var endDate = startDate.Add(length);

						if (!item.RecurrenceEnd.HasValue || DateTimeHelpers.ConvertToUtc(startDate, department.TimeZone) < item.RecurrenceEnd)
							calendarItems.Add(item.CreateRecurranceItem(startDate, endDate, department.TimeZone));

						monthProcessed++;
					}
				}
				else if (item.RecurrenceType == (int)RecurrenceTypes.Monthly && item.RepeatOnWeek > 0)
				{ // This is a repeat on every nth friday of the month
					DateTime monthWorkingDate = startTimeConverted;
					int monthProcessed = 1;

					while (monthProcessed <= 12)
					{
						var monthDate = monthWorkingDate.AddMonths(monthProcessed);

						var startDateDay = DateTimeHelpers.FindDay(monthDate.Year, monthDate.Month, (DayOfWeek)item.RepeatOnDay,
							item.RepeatOnWeek);

						var startDate = DateTimeHelpers.GetLocalDateTime(DateTimeHelpers.ConvertToUtc(new DateTime(monthDate.Year, monthDate.Month, startDateDay,
							startTimeConverted.Hour, startTimeConverted.Minute, 0), department.TimeZone), department.TimeZone);

						var endDate = startDate.Add(length);

						if (!item.RecurrenceEnd.HasValue || DateTimeHelpers.ConvertToUtc(startDate, department.TimeZone) < item.RecurrenceEnd)
							calendarItems.Add(item.CreateRecurranceItem(startDate, endDate, department.TimeZone));

						monthProcessed++;
					}
				}
				else if (item.RecurrenceType == (int)RecurrenceTypes.Yearly)
				{
					// The local month and day (the UTC ones can be a day off); February 29 becomes the 28th.
					DateTime yearlyWorkingDate = startTimeConverted;
					yearlyWorkingDate = yearlyWorkingDate.AddYears(1);

					var startDate = DateTimeHelpers.GetLocalDateTime(DateTimeHelpers.ConvertToUtc(new DateTime(yearlyWorkingDate.Year, yearlyWorkingDate.Month, yearlyWorkingDate.Day,
						startTimeConverted.Hour, startTimeConverted.Minute, 0), department.TimeZone), department.TimeZone);

					var endDate = startDate.Add(length);

					if (!item.RecurrenceEnd.HasValue || DateTimeHelpers.ConvertToUtc(startDate, department.TimeZone) < item.RecurrenceEnd)
						calendarItems.Add(item.CreateRecurranceItem(startDate, endDate, department.TimeZone));
				}
			}

			return calendarItems;
		}

		public DateTime?[] GetNextWeekValues(CalendarItem item, DateTime currentDate)
		{
			DateTime?[] dates = new DateTime?[7];

			if (item.Sunday)
				dates[0] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Sunday);
			else
				dates[0] = null;

			if (item.Monday)
				dates[1] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Monday);
			else
				dates[1] = null;

			if (item.Tuesday)
				dates[2] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Tuesday);
			else
				dates[2] = null;

			if (item.Wednesday)
				dates[3] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Wednesday);
			else
				dates[3] = null;

			if (item.Thursday)
				dates[4] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Thursday);
			else
				dates[4] = null;

			if (item.Friday)
				dates[5] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Friday);
			else
				dates[5] = null;

			if (item.Saturday)
				dates[6] = DateTimeHelpers.GetNextWeekday(currentDate, DayOfWeek.Saturday);
			else
				dates[6] = null;

			return dates;
		}

		public async Task<List<CalendarItem>> GetCalendarItemsForDepartmentInRangeAsync(int departmentId, DateTime start)
		{
			var calendarItems = new List<CalendarItem>();

			var items = await GetAllCalendarItemsForDepartmentAsync(departmentId, start);
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			//var currentDateTime = DateTime.UtcNow.FormatForDepartment()

			foreach (var item in items)
			{
				if (item.RecurrenceType == (int)RecurrenceTypes.Weekly)
				{

				}
			}

			return calendarItems;
		}

		public async Task<CalendarItemAttendee> SignupForEvent(int calendarEventItemId, string userId, string note, int attendeeType, CancellationToken cancellationToken = default(CancellationToken))
		{
			CalendarItemAttendee attendee = await GetCalendarItemAttendeeByUserAsync(calendarEventItemId, userId);

			if (attendee == null)
				attendee = new CalendarItemAttendee();

			attendee.CalendarItemId = calendarEventItemId;
			attendee.UserId = userId;
			attendee.Note = note;
			attendee.AttendeeType = attendeeType;
			attendee.Timestamp = DateTime.UtcNow;

			return await _calendarItemAttendeeRepository.SaveOrUpdateAsync(attendee, cancellationToken);
		}

		public async Task<CalendarItemAttendee> SignupForEventAndUpdateMessageRecipientAsync(int calendarEventItemId,
			string userId, string response, int attendeeType, MessageRecipient messageRecipient,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			if (messageRecipient == null)
				throw new ArgumentNullException(nameof(messageRecipient));

			_unitOfWork.CreateOrGetConnection();

			try
			{
				var attendee = await SignupForEvent(calendarEventItemId, userId, response, attendeeType, cancellationToken);

				messageRecipient.Response = response;
				messageRecipient.ReadOn = DateTime.UtcNow;
				await _messageRecipientRepository.SaveOrUpdateAsync(messageRecipient, cancellationToken);

				_unitOfWork.CommitChanges();
				return attendee;
			}
			catch
			{
				_unitOfWork.DiscardChanges();
				throw;
			}
		}

		public async Task<CalendarItemAttendee> GetCalendarItemAttendeeByUserAsync(int calendarEventItemId, string userId)
		{
			return await _calendarItemAttendeeRepository.GetCalendarItemAttendeeByUserAsync(calendarEventItemId, userId);
		}

		public async Task<bool> NotifyNewCalendarItemAsync(CalendarItem calendarItem)
		{
			if (calendarItem != null && !String.IsNullOrWhiteSpace(calendarItem.Entities))
			{
				var items = calendarItem.Entities.Split(char.Parse(","));

				var message = String.Empty;
				var title = String.Empty;
				var profiles = await _userProfileService.GetAllProfilesForDepartmentAsync(calendarItem.DepartmentId);
				var departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(calendarItem.DepartmentId);
				var department = await _departmentsService.GetDepartmentByIdAsync(calendarItem.DepartmentId, false);

				var adjustedDateTime = calendarItem.Start.TimeConverter(department);
				title = $"New: {calendarItem.Title}";

				if (String.IsNullOrWhiteSpace(calendarItem.Location))
					message = $"on {adjustedDateTime.ToShortDateString()} - {adjustedDateTime.ToShortTimeString()}";
				else
					message = $"on {adjustedDateTime.ToShortDateString()} - {adjustedDateTime.ToShortTimeString()} at {calendarItem.Location}";

				if (calendarItem.SignupType == (int)CalendarItemSignupTypes.RSVP)
					message += CalendarRsvpLinks.TextReplySuffix;

				if (ConfigHelper.CanTransmit(department.DepartmentId))
				{
					// Notifications address active members only: removed, disabled and hidden memberships are skipped.
					var activeUserIds = await GetActiveMemberUserIdsAsync(calendarItem.DepartmentId);

					if (items.Any(x => x.StartsWith("D:")))
					{
						// Notify the entire department
						foreach (var profile in profiles)
						{
							if (!activeUserIds.Contains(profile.Key))
								continue;

							await SendCalendarPromptAsync(calendarItem, profile.Key, message, departmentNumber, title, profile.Value, department);
						}
					}
					else
					{
						var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(calendarItem.DepartmentId);
						foreach (var val in items)
						{
							int groupId = 0;
							if (int.TryParse(val.Replace("G:", ""), out groupId))
							{
								var group = groups.FirstOrDefault(x => x.DepartmentGroupId == groupId);

								if (group != null)
								{
									foreach (var member in group.Members)
									{
										if (!activeUserIds.Contains(member.UserId))
											continue;

										if (profiles.ContainsKey(member.UserId))
											await SendCalendarPromptAsync(calendarItem, member.UserId, message, departmentNumber, title, profiles[member.UserId], department);
										else
											await SendCalendarPromptAsync(calendarItem, member.UserId, message, departmentNumber, title, null, department);
									}
								}
							}
						}
					}
				}


				return true;
			}

			return false;
		}

		public async Task<bool> NotifyUsersAboutCalendarItemAsync(CalendarItem calendarItem, List<string> userIds)
		{
			if (calendarItem == null || userIds == null || !userIds.Any())
				return false;

			var profiles = await _userProfileService.GetAllProfilesForDepartmentAsync(calendarItem.DepartmentId);
			var departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(calendarItem.DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(calendarItem.DepartmentId, false);

			var adjustedDateTime = calendarItem.Start.TimeConverter(department);
			var title = $"New: {calendarItem.Title}";

			var message = String.IsNullOrWhiteSpace(calendarItem.Location)
				? $"on {adjustedDateTime.ToShortDateString()} - {adjustedDateTime.ToShortTimeString()}"
				: $"on {adjustedDateTime.ToShortDateString()} - {adjustedDateTime.ToShortTimeString()} at {calendarItem.Location}";

			if (calendarItem.SignupType == (int)CalendarItemSignupTypes.RSVP)
				message += CalendarRsvpLinks.TextReplySuffix;

			if (ConfigHelper.CanTransmit(department.DepartmentId))
			{
				var activeUserIds = await GetActiveMemberUserIdsAsync(calendarItem.DepartmentId);

				foreach (var userId in userIds)
				{
					// Removed, disabled and hidden members are not notified.
					if (!activeUserIds.Contains(userId))
						continue;

					if (profiles.ContainsKey(userId))
						await SendCalendarPromptAsync(calendarItem, userId, message, departmentNumber, title, profiles[userId], department);
					else
						await SendCalendarPromptAsync(calendarItem, userId, message, departmentNumber, title, null, department);
				}
			}

			return true;
		}

		/// <summary>The department's active member ids (case-insensitive); never null.</summary>
		private async Task<HashSet<string>> GetActiveMemberUserIdsAsync(int departmentId)
		{
			return await _departmentsService.GetActiveMemberUserIdsAsync(departmentId)
				?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}

		private async System.Threading.Tasks.Task SendCalendarPromptAsync(CalendarItem calendarItem, string userId, string message,
			string departmentNumber, string title, UserProfile profile, Department department)
		{
			var sent = calendarItem.SignupType == (int)CalendarItemSignupTypes.RSVP
				? await _communicationService.SendCalendarRsvpAsync(calendarItem, userId, message, departmentNumber, title, profile, department)
				: await _communicationService.SendCalendarAsync(userId, calendarItem.DepartmentId, message,
					departmentNumber, title, profile, department);

			if (!sent
				|| _textResponsePromptService == null
				|| calendarItem.SignupType != (int)CalendarItemSignupTypes.RSVP)
				return;

			try
			{
				await _textResponsePromptService.RecordCalendarRsvpPromptAsync(calendarItem, userId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Unable to record calendar RSVP prompt for item {calendarItem.CalendarItemId} and user {userId}.");
			}
		}

		private static readonly TimeSpan ReminderLookAhead = new TimeSpan(0, 5, 30);

		public async Task<List<CalendarItem>> GetCalendarItemsToNotifyAsync(DateTime timestamp)
		{
			List<CalendarItem> itemsToNotify = new List<CalendarItem>();
			var calendarItems = await _calendarItemRepository.GetAllCalendarItemsToNotifyAsync(timestamp);

			foreach (var calendarItem in calendarItems)
			{
				//var convertedTime = DateTimeHelpers.ConvertToUtc(calendarItem.Start, calendarItem.StartTimezone);
				int minutesToAdjust = calendarItem.GetMinutesForReminder();
				var convertedTime = calendarItem.Start.AddMinutes(-minutesToAdjust);

				//var localizedDate = TimeConverterHelper.TimeConverter(currentTime, training.Department);
				//var setToNotify = new DateTime(localizedDate.Year, localizedDate.Month, localizedDate.Day, 10, 0, 0, 0);

				// Due before the next pass (the worker runs every 5 minutes), or up to 30 minutes ago when a pass was missed. Not up to 30
				// minutes ahead, which made a "5 minutes before" reminder go out more than half an hour early.
				if (convertedTime <= timestamp.Add(ReminderLookAhead) && convertedTime >= timestamp.AddMinutes(-30))
					itemsToNotify.Add(calendarItem);
			}


			return itemsToNotify;
		}

		public async Task<bool> MarkAsNotifiedAsync(int calendarItemId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var calendarItem = await GetCalendarItemByIdAsync(calendarItemId);

			if (calendarItem != null)
			{
				calendarItem.ReminderSent = true;
				await SaveCalendarItemAsync(calendarItem, cancellationToken);
				return true;
			}

			return false;
		}

		public int NotificationTypeToMinutes(int notificationType)
		{
			switch (notificationType)
			{
				case 1:
					return 0;
				case 2:
					return 5;
				case 3:
					return 10;
				case 4:
					return 15;
				case 5:
					return 30;
				case 6:
					return 60;
				case 7:
					return 120;
				case 8:
					return 180;
				case 9:
					return 240;
				case 10:
					return 300;
				case 11:
					return 360;
				case 12:
					return 420;
				case 13:
					return 480;
				case 14:
					return 540;
				case 15:
					return 600;
				case 16:
					return 660;
				case 17:
					return 720;
				case 18:
					return 1080;
				case 19:
					return 1440;
				case 20:
					return 2880;
				case 21:
					return 4320;
				case 22:
					return 5760;
				case 23:
					return 10080;
				case 24:
					return 20160;
			}

			return -1;
		}

		// ── External calendar sync ─────────────────────────────────────────────────

		public async Task<string> GetCalendarFeedTokenAsync(int departmentId, string userId)
		{
			var profile = await _userProfileService.GetProfileByUserIdAsync(userId);
			if (profile == null || string.IsNullOrWhiteSpace(profile.CalendarSyncToken))
				return null;

			return BuildEncryptedToken(departmentId, userId, profile.CalendarSyncToken);
		}

		public async Task<string> ActivateCalendarSyncAsync(int departmentId, string userId,
			CancellationToken cancellationToken = default)
		{
			var profile = await _userProfileService.GetProfileByUserIdAsync(userId);
			if (profile == null)
				return null;

			profile.CalendarSyncToken = Guid.NewGuid().ToString("N");
			await _userProfileService.SaveProfileAsync(departmentId, profile, cancellationToken);

			return BuildEncryptedToken(departmentId, userId, profile.CalendarSyncToken);
		}

		public async Task<string> RegenerateCalendarSyncAsync(int departmentId, string userId,
			CancellationToken cancellationToken = default)
		{
			// Same logic as Activate — overwrites any existing GUID.
			return await ActivateCalendarSyncAsync(departmentId, userId, cancellationToken);
		}

		public async Task<(int DepartmentId, string UserId)?> ValidateCalendarFeedTokenAsync(string encryptedToken)
		{
			if (string.IsNullOrWhiteSpace(encryptedToken))
				return null;

			try
			{
				// Restore URL-safe Base64 to standard Base64.
				var base64 = encryptedToken
					.Replace('-', '+')
					.Replace('_', '/')
					.PadRight(encryptedToken.Length + (4 - encryptedToken.Length % 4) % 4, '=');

				var plain = _encryptionService.Decrypt(base64);
				var parts = plain.Split('|');
				if (parts.Length != 3)
					return null;

				if (!int.TryParse(parts[0], out int deptId))
					return null;

				var userId = parts[1];
				var tokenGuid = parts[2];

				var profile = await _userProfileService.GetProfileByUserIdAsync(userId);
				if (profile == null || profile.CalendarSyncToken != tokenGuid)
					return null;

				// The feed is anonymous, so the URL outlives the membership it was issued under: a member removed from
				// this department (RevokeDepartmentAccessAsync keeps their profile and token for their other departments)
				// or disabled in it must stop receiving its calendar on the next fetch.
				var member = await _departmentsService.GetDepartmentMemberAsync(userId, deptId);
				if (!DepartmentMemberStateHelper.IsCurrentMember(member, deptId))
					return null;

				return (deptId, userId);
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// Builds the URL-safe encrypted token string from the three payload parts.
		/// </summary>
		private string BuildEncryptedToken(int departmentId, string userId, string syncGuid)
		{
			var plain = $"{departmentId}|{userId}|{syncGuid}";
			var encrypted = _encryptionService.Encrypt(plain);

			// Convert to URL-safe Base64 (no padding, + → -, / → _).
			return encrypted
				.Replace('+', '-')
				.Replace('/', '_')
				.TrimEnd('=');
		}

		#region Calendar Check-In Attendance

		public async Task<CalendarItemCheckIn> CheckInToEventAsync(int calendarItemId, string userId, string note,
			string adminUserId = null, string latitude = null, string longitude = null,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var existing = await _calendarItemCheckInRepository.GetCheckInByCalendarItemAndUserAsync(calendarItemId, userId);
			if (existing != null)
				return existing;

			var calendarItem = await _calendarItemRepository.GetByIdAsync(calendarItemId);
			if (calendarItem == null)
				return null;

			// A string-keyed entity with its id already set looks like an existing row to SaveOrUpdateAsync,
			// which then runs an UPDATE that matches nothing and the check-in is silently lost. This is
			// always a new row, so insert it explicitly.
			var checkIn = new CalendarItemCheckIn
			{
				CalendarItemCheckInId = Guid.NewGuid().ToString(),
				DepartmentId = calendarItem.DepartmentId,
				CalendarItemId = calendarItemId,
				UserId = userId,
				CheckInTime = DateTime.UtcNow,
				CheckInByUserId = adminUserId,
				IsManualOverride = false,
				CheckInNote = note,
				CheckInLatitude = latitude,
				CheckInLongitude = longitude,
				Timestamp = DateTime.UtcNow
			};

			var saved = await _calendarItemCheckInRepository.InsertAsync(checkIn, cancellationToken);
			await WriteAttendanceAsync(saved ?? checkIn, false, adminUserId ?? userId, cancellationToken);
			return saved;
		}

		public async Task<CalendarItemCheckIn> CheckOutFromEventAsync(int calendarItemId, string userId,
			string note = null, string adminUserId = null, string latitude = null, string longitude = null,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var existing = await _calendarItemCheckInRepository.GetCheckInByCalendarItemAndUserAsync(calendarItemId, userId);
			if (existing == null)
				return null;

			if (existing.CheckOutTime.HasValue)
				return existing;

			existing.CheckOutTime = DateTime.UtcNow;
			existing.CheckOutByUserId = adminUserId;
			existing.CheckOutNote = note;
			existing.CheckOutLatitude = latitude;
			existing.CheckOutLongitude = longitude;
			var saved = await _calendarItemCheckInRepository.SaveOrUpdateAsync(existing, cancellationToken);
			await WriteAttendanceAsync(saved ?? existing, false, adminUserId ?? userId, cancellationToken);
			return saved;
		}

		public async Task<CalendarItemCheckIn> UpdateCheckInTimesAsync(string checkInId, DateTime checkInTime,
			DateTime? checkOutTime, string checkInNote, string checkOutNote,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var existing = await _calendarItemCheckInRepository.GetByIdAsync(checkInId);
			if (existing == null)
				return null;

			if (checkOutTime.HasValue && checkOutTime.Value < checkInTime)
				throw new ArgumentException("Check-out time cannot be earlier than check-in time.");

			existing.CheckInTime = checkInTime;
			existing.CheckOutTime = checkOutTime;
			existing.IsManualOverride = true;
			existing.CheckInNote = checkInNote;
			existing.CheckOutNote = checkOutNote;

			var saved = await _calendarItemCheckInRepository.SaveOrUpdateAsync(existing, cancellationToken);
			// A corrected check-out supersedes the record with the new hours (R-T4).
			await WriteAttendanceAsync(saved ?? existing, false, null, cancellationToken);
			return saved;
		}

		public async Task<CalendarItemCheckIn> GetCheckInByCalendarItemAndUserAsync(int calendarItemId, string userId)
		{
			return await _calendarItemCheckInRepository.GetCheckInByCalendarItemAndUserAsync(calendarItemId, userId);
		}

		public async Task<CalendarItemCheckIn> GetCheckInByIdAsync(string checkInId)
		{
			return await _calendarItemCheckInRepository.GetByIdAsync(checkInId);
		}

		public async Task<List<CalendarItemCheckIn>> GetCheckInsByCalendarItemAsync(int calendarItemId)
		{
			var items = await _calendarItemCheckInRepository.GetCheckInsByCalendarItemIdAsync(calendarItemId);
			return items?.ToList() ?? new List<CalendarItemCheckIn>();
		}

		public async Task<bool> DeleteCheckInAsync(string checkInId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var checkIn = await _calendarItemCheckInRepository.GetByIdAsync(checkInId);
			if (checkIn == null)
				return false;

			var deleted = await _calendarItemCheckInRepository.DeleteAsync(checkIn, cancellationToken);
			if (deleted)
				await WriteAttendanceAsync(checkIn, true, null, cancellationToken);
			return deleted;
		}

		public async Task<List<CalendarItemCheckIn>> GetCheckInsByDepartmentDateRangeAsync(int departmentId, DateTime start, DateTime end)
		{
			var items = await _calendarItemCheckInRepository.GetCheckInsByDepartmentAndDateRangeAsync(departmentId, start, end);
			return items?.ToList() ?? new List<CalendarItemCheckIn>();
		}

		public async Task<List<CalendarItemCheckIn>> GetCheckInsByUserDateRangeAsync(string userId, int departmentId, DateTime start, DateTime end)
		{
			var items = await _calendarItemCheckInRepository.GetCheckInsByUserAndDateRangeAsync(userId, departmentId, start, end);
			return items?.ToList() ?? new List<CalendarItemCheckIn>();
		}

		#endregion Calendar Check-In Attendance
	}
}
