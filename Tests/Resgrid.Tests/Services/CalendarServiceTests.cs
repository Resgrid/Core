using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using System.Threading;
using NUnit.Framework;
using Resgrid.Framework.Testing;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	namespace CalendarServiceTests
	{
		public class with_the_calendar_service : TestBase
		{
		/// <summary>
		/// The ADP write net runs on every calendar item save (catalog v9). Stubbed to a plain allow
		/// here - a loose mock returns a null Task and NREs at the await.
		/// </summary>
		private static Lazy<IProtectedWriteService> AllowedProtectedWrites()
		{
			var stub = new Mock<IProtectedWriteService>();
			stub.Setup(x => x.PrepareCalendarItemWriteAsync(It.IsAny<int>(), It.IsAny<CalendarItem>(),
					It.IsAny<CalendarItem>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed());

			return new Lazy<IProtectedWriteService>(() => stub.Object);
		}

			protected ICalendarService _calendarService;

			protected Department _testDepartment;

			protected readonly Mock<IDepartmentsService> _departmentsServiceMock;
			protected readonly Mock<ICalendarItemsRepository> _calendarItemRepositoryMock;
			protected readonly Mock<ICalendarItemTypeRepository> _calendarItemTypeRepositoryMock;
			protected readonly Mock<ICalendarItemAttendeeRepository> _calendarItemAttendeeRepositoryMock;
			protected readonly Mock<ICommunicationService> _communicationServiceMock;
			protected readonly Mock<IUserProfileService> _userProfileServiceMock;
			protected readonly Mock<IDepartmentGroupsService> _departmentGroupsServiceMock;
			protected readonly Mock<IDepartmentSettingsService> _departmentSettingsServiceMock;
			protected readonly Mock<IEncryptionService> _encryptionServiceMock;
			protected readonly Mock<ITextResponsePromptService> _textResponsePromptServiceMock;

			protected with_the_calendar_service()
			{
				_departmentsServiceMock = new Mock<IDepartmentsService>();
				_calendarItemRepositoryMock = new Mock<ICalendarItemsRepository>();
				_calendarItemTypeRepositoryMock = new Mock<ICalendarItemTypeRepository>();
				_calendarItemAttendeeRepositoryMock = new Mock<ICalendarItemAttendeeRepository>();
				_communicationServiceMock = new Mock<ICommunicationService>();
				_userProfileServiceMock = new Mock<IUserProfileService>();
				_departmentGroupsServiceMock = new Mock<IDepartmentGroupsService>();
				_departmentSettingsServiceMock = new Mock<IDepartmentSettingsService>();
				_encryptionServiceMock = new Mock<IEncryptionService>();
				_textResponsePromptServiceMock = new Mock<ITextResponsePromptService>();

				#region Departments
				_testDepartment = new Department()
				{
					DepartmentId = 269,
					Name = "Fire Department",
					Code = "XXX",
					DepartmentType = "Fire",
					ManagingUserId = Guid.NewGuid().ToString(),
					TimeZone = "Eastern Standard Time",
					Use24HourTime = true,
					Address = new Address()
					{
						AddressId = 432,
						Address1 = "555 Main St",
						City = "Parump",
						Country = "United States",
						PostalCode = "85471",
						State = "Nevada"
					},
					CreatedOn = DateTime.Now.AddMonths(-3)
				};
				#endregion Departments

				_departmentsServiceMock.Setup(x => x.GetDepartmentByIdAsync(999, false)).ReturnsAsync(_testDepartment);

				_calendarService = new CalendarService(_calendarItemRepositoryMock.Object, _calendarItemTypeRepositoryMock.Object,
					_calendarItemAttendeeRepositoryMock.Object, _departmentsServiceMock.Object, _communicationServiceMock.Object,
					_userProfileServiceMock.Object, _departmentGroupsServiceMock.Object, _departmentSettingsServiceMock.Object,
					_encryptionServiceMock.Object, new Mock<ICalendarItemCheckInRepository>().Object,
					new Mock<IMessageRecipientRepository>().Object, new Mock<IUnitOfWork>().Object,
					AllowedProtectedWrites(), _textResponsePromptServiceMock.Object);
			}
		}

		[TestFixture]
		public class when_sending_calendar_rsvp_prompts : with_the_calendar_service
		{
			private const string UserId = "user-1";

			protected override void Before_all_tests()
			{
				Resgrid.Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Add(_testDepartment.DepartmentId);
				_userProfileServiceMock.Setup(x => x.GetAllProfilesForDepartmentAsync(999, false))
					.ReturnsAsync(new Dictionary<string, UserProfile>());
				_departmentsServiceMock.Setup(x => x.GetActiveMemberUserIdsAsync(999))
					.ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { UserId });

				// The mocks live for the whole fixture; each test verifies only its own calls.
				_communicationServiceMock.Invocations.Clear();
				_textResponsePromptServiceMock.Invocations.Clear();
			}

			protected override void After_all_tests()
			{
				Resgrid.Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Remove(_testDepartment.DepartmentId);
			}

			[Test]
			public async Task should_record_prompt_when_delivery_is_accepted()
			{
				// Arrange
				var calendarItem = CreateRsvpCalendarItem();
				_communicationServiceMock.Setup(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), UserId, It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), null, _testDepartment)).ReturnsAsync(true);

				// Act
				await _calendarService.NotifyUsersAboutCalendarItemAsync(calendarItem, new List<string> { UserId });

				// Assert
				_textResponsePromptServiceMock.Verify(x => x.RecordCalendarRsvpPromptAsync(calendarItem, UserId,
					It.IsAny<System.Threading.CancellationToken>()), Times.Once);
			}

			[Test]
			public async Task should_not_record_prompt_when_delivery_is_rejected()
			{
				// Arrange
				var calendarItem = CreateRsvpCalendarItem();
				_communicationServiceMock.Setup(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), UserId, It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), null, _testDepartment)).ReturnsAsync(false);

				// Act
				await _calendarService.NotifyUsersAboutCalendarItemAsync(calendarItem, new List<string> { UserId });

				// Assert
				_textResponsePromptServiceMock.Verify(x => x.RecordCalendarRsvpPromptAsync(It.IsAny<CalendarItem>(), It.IsAny<string>(),
					It.IsAny<System.Threading.CancellationToken>()), Times.Never);
			}

			[Test]
			public async Task should_not_notify_removed_disabled_or_hidden_members()
			{
				// Arrange: "inactive-1" is not in the active member set (removed, disabled or hidden)
				var calendarItem = CreateRsvpCalendarItem();
				_communicationServiceMock.Setup(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), null, _testDepartment)).ReturnsAsync(true);

				// Act
				await _calendarService.NotifyUsersAboutCalendarItemAsync(calendarItem, new List<string> { "inactive-1", UserId.ToUpperInvariant() });

				// Assert
				_communicationServiceMock.Verify(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), "inactive-1", It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<Department>()), Times.Never);
				_communicationServiceMock.Verify(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), UserId.ToUpperInvariant(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), null, _testDepartment), Times.Once);
			}

			[Test]
			public async Task should_not_notify_inactive_department_or_group_members_of_a_new_item()
			{
				// Arrange
				var calendarItem = CreateRsvpCalendarItem();
				calendarItem.Entities = "G:7";
				_departmentGroupsServiceMock.Setup(x => x.GetAllGroupsForDepartmentAsync(999)).ReturnsAsync(new List<DepartmentGroup>
				{
					new DepartmentGroup
					{
						DepartmentGroupId = 7,
						DepartmentId = 999,
						Members = new List<DepartmentGroupMember>
						{
							new DepartmentGroupMember { DepartmentGroupId = 7, UserId = UserId },
							new DepartmentGroupMember { DepartmentGroupId = 7, UserId = "inactive-2" }
						}
					}
				});
				_communicationServiceMock.Setup(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserProfile>(), _testDepartment)).ReturnsAsync(true);

				// Act
				await _calendarService.NotifyNewCalendarItemAsync(calendarItem);

				// Assert
				_communicationServiceMock.Verify(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), "inactive-2", It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<Department>()), Times.Never);
				_communicationServiceMock.Verify(x => x.SendCalendarRsvpAsync(It.IsAny<CalendarItem>(), UserId, It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserProfile>(), _testDepartment), Times.Once);
			}

			private static CalendarItem CreateRsvpCalendarItem()
			{
				return new CalendarItem
				{
					CalendarItemId = 1,
					DepartmentId = 999,
					Title = "RSVP event",
					Start = new DateTime(2026, 7, 18, 12, 0, 0, DateTimeKind.Utc),
					SignupType = (int)CalendarItemSignupTypes.RSVP
				};
			}
		}

		[TestFixture]
		public class when_generating_recurring_calendar_items : with_the_calendar_service
		{
			[Test]
			public async Task should_return_empty_list_for_no_recurrance()
			{
				CalendarItem item = new CalendarItem();
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 13, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int) RecurrenceTypes.None;

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().BeEmpty();
			}

			[Test]
			public async Task should_return_empty_list_for_expired_recurrance()
			{
				CalendarItem item = new CalendarItem();
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 13, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int)RecurrenceTypes.Weekly;
				item.RecurrenceEnd = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().BeEmpty();
			}
		}

		[TestFixture]
		public class when_getting_next_week_dates : with_the_calendar_service
		{
			[Test]
			public async Task should_return_array_with_nulls_for_no_days()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();
				dates[2].Should().BeNull();
				dates[3].Should().BeNull();
				dates[4].Should().BeNull();
				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_sunday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Sunday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().NotBeNull();
				if (dates[0].HasValue)
				{
					dates[0].Value.Month.Should().Be(4);
					dates[0].Value.Day.Should().Be(24);
					dates[0].Value.Year.Should().Be(2022);
				}

				dates[1].Should().BeNull();
				dates[2].Should().BeNull();
				dates[3].Should().BeNull();
				dates[4].Should().BeNull();
				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_monday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Monday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();

				dates[1].Should().NotBeNull();
				if (dates[1].HasValue)
				{
					dates[1].Value.Month.Should().Be(4);
					dates[1].Value.Day.Should().Be(25);
					dates[1].Value.Year.Should().Be(2022);
				}

				dates[2].Should().BeNull();
				dates[3].Should().BeNull();
				dates[4].Should().BeNull();
				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_tuesday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Tuesday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();

				dates[2].Should().NotBeNull();
				if (dates[2].HasValue)
				{
					dates[2].Value.Month.Should().Be(4);
					dates[2].Value.Day.Should().Be(26);
					dates[2].Value.Year.Should().Be(2022);
				}

				dates[3].Should().BeNull();
				dates[4].Should().BeNull();
				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_wednesday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Wednesday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();
				dates[2].Should().BeNull();

				dates[3].Should().NotBeNull();
				if (dates[3].HasValue)
				{
					dates[3].Value.Month.Should().Be(4);
					dates[3].Value.Day.Should().Be(27);
					dates[3].Value.Year.Should().Be(2022);
				}

				dates[4].Should().BeNull();
				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_thursday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Thursday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();
				dates[2].Should().BeNull();
				dates[3].Should().BeNull();

				dates[4].Should().NotBeNull();
				if (dates[4].HasValue)
				{
					dates[4].Value.Month.Should().Be(4);
					dates[4].Value.Day.Should().Be(21);
					dates[4].Value.Year.Should().Be(2022);
				}

				dates[5].Should().BeNull();
				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_friday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Friday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();
				dates[2].Should().BeNull();
				dates[3].Should().BeNull();
				dates[4].Should().BeNull();

				dates[5].Should().NotBeNull();
				if (dates[5].HasValue)
				{
					dates[5].Value.Month.Should().Be(4);
					dates[5].Value.Day.Should().Be(22);
					dates[5].Value.Year.Should().Be(2022);
				}

				dates[6].Should().BeNull();
			}

			[Test]
			public void should_return_for_saturday()
			{
				CalendarItem item = new CalendarItem();
				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);
				item.Saturday = true;

				var dates = _calendarService.GetNextWeekValues(item, now);

				dates.Should().NotBeNull();
				dates.Length.Should().Be(7);

				dates[0].Should().BeNull();
				dates[1].Should().BeNull();
				dates[2].Should().BeNull();
				dates[3].Should().BeNull();
				dates[4].Should().BeNull();
				dates[5].Should().BeNull();

				dates[6].Should().NotBeNull();
				if (dates[6].HasValue)
				{
					dates[6].Value.Month.Should().Be(4);
					dates[6].Value.Day.Should().Be(23);
					dates[6].Value.Year.Should().Be(2022);
				}
			}
		}

		[TestFixture]
		public class when_generating_recurring_calendar_items_weekly : with_the_calendar_service
		{
			[Test]
			public async Task should_get_full_year_for_biweekly_recurrance()
			{
				CalendarItem item = new CalendarItem();
				item.CalendarItemId = 512;
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 13, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int)RecurrenceTypes.Weekly;
				item.Tuesday = true;
				item.Thursday = true;

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().NotBeEmpty();
				calendarItems.Count.Should().Be(104);
			}
		}

		[TestFixture]
		public class when_generating_recurring_calendar_items_monthly : with_the_calendar_service
		{
			[Test]
			public async Task should_get_full_year_for_day_of_month()
			{
				CalendarItem item = new CalendarItem();
				item.CalendarItemId = 512;
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 21, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int)RecurrenceTypes.Monthly;
				item.RepeatOnDay = 20;

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().NotBeEmpty();
				calendarItems.Count.Should().Be(12);
				calendarItems[6].Start.Day.Should().Be(20);
				calendarItems[6].Start.Month.Should().Be(11);
				calendarItems[6].Start.Year.Should().Be(2022);
				//calendarItems[6].Start.Hour.Should().Be(17);
				//calendarItems[6].Start.Minute.Should().Be(30);

				var start = calendarItems[6].Start.TimeConverter(_testDepartment);
				start.Hour.Should().Be(13);
				start.Minute.Should().Be(30);

				calendarItems[6].End.Day.Should().Be(20);
				calendarItems[6].End.Month.Should().Be(11);
				calendarItems[6].End.Year.Should().Be(2022);
				//calendarItems[6].End.Hour.Should().Be(21);
				//calendarItems[6].End.Minute.Should().Be(30);

				var end = calendarItems[6].End.TimeConverter(_testDepartment);
				end.Hour.Should().Be(17);
				end.Minute.Should().Be(30);
			}

			[Test]
			public async Task should_get_correct_day_of_month()
			{
				CalendarItem item = new CalendarItem();
				item.CalendarItemId = 512;
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 21, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int)RecurrenceTypes.Monthly;
				item.RepeatOnWeek = (int)RepeatOnMonthTypes.Thrid;
				item.RepeatOnDay = (int)DayOfWeek.Thursday;

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().NotBeEmpty();
				calendarItems.Count.Should().Be(12);

				var start = calendarItems[6].Start.TimeConverter(_testDepartment);
				start.Hour.Should().Be(13);
				start.Minute.Should().Be(30);
				start.Day.Should().Be(17);
				start.Month.Should().Be(11);
				start.Year.Should().Be(2022);

				var end = calendarItems[6].End.TimeConverter(_testDepartment);
				end.Hour.Should().Be(17);
				end.Minute.Should().Be(30);
				end.Day.Should().Be(17);
				end.Month.Should().Be(11);
				end.Year.Should().Be(2022);
			}
		}

		[TestFixture]
		public class when_generating_recurring_calendar_items_yearly : with_the_calendar_service
		{
			[Test]
			public async Task should_get_next_year()
			{
				CalendarItem item = new CalendarItem();
				item.CalendarItemId = 512;
				item.DepartmentId = 999;
				item.Start = new DateTime(2022, 4, 20, 17, 30, 00, DateTimeKind.Utc);
				item.End = new DateTime(2022, 4, 20, 21, 30, 00, DateTimeKind.Utc);
				item.RecurrenceType = (int)RecurrenceTypes.Yearly;

				var now = new DateTime(2022, 4, 20, 7, 17, 33, DateTimeKind.Utc);

				var calendarItems = await _calendarService.CreateRecurrenceCalendarItemsAsync(item, now);

				calendarItems.Should().NotBeNull();
				calendarItems.Should().NotBeEmpty();
				calendarItems.Count.Should().Be(1);
				calendarItems[0].Start.Day.Should().Be(20);
				calendarItems[0].Start.Month.Should().Be(4);
				calendarItems[0].Start.Year.Should().Be(2023);

				var start = calendarItems[0].Start.TimeConverter(_testDepartment);
				start.Hour.Should().Be(13);
				start.Minute.Should().Be(30);
			}
		}

		// ── All-day event tests ────────────────────────────────────────────────────

		[TestFixture]
		public class when_handling_all_day_events : with_the_calendar_service
		{
			[Test]
			public async Task should_normalize_start_to_midnight_when_all_day()
			{
				var item = new CalendarItem
				{
					DepartmentId = 999,
					Title = "All Day Event",
					IsAllDay = true,
					Start = new DateTime(2024, 6, 10, 14, 30, 0),
					End = new DateTime(2024, 6, 10, 18, 0, 0)
				};

				_calendarItemRepositoryMock
					.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CalendarItem>(), It.IsAny<System.Threading.CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((CalendarItem ci, System.Threading.CancellationToken _, bool __) => ci);

				var result = await _calendarService.AddNewCalendarItemAsync(item, "UTC");

				result.Start.Hour.Should().Be(0);
				result.Start.Minute.Should().Be(0);
				result.Start.Second.Should().Be(0);
			}

			[Test]
			public async Task should_normalize_end_to_end_of_day_when_all_day()
			{
				var item = new CalendarItem
				{
					DepartmentId = 999,
					Title = "All Day Event",
					IsAllDay = true,
					Start = new DateTime(2024, 6, 10, 14, 30, 0),
					End = new DateTime(2024, 6, 10, 18, 0, 0)
				};

				_calendarItemRepositoryMock
					.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CalendarItem>(), It.IsAny<System.Threading.CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((CalendarItem ci, System.Threading.CancellationToken _, bool __) => ci);

				var result = await _calendarService.AddNewCalendarItemAsync(item, "UTC");

				result.End.Hour.Should().Be(23);
				result.End.Minute.Should().Be(59);
				result.End.Second.Should().Be(59);
			}

			[Test]
			public void should_allow_same_day_start_and_end_for_all_day()
			{
				var item = new CalendarItem
				{
					IsAllDay = true,
					Start = new DateTime(2024, 6, 10, 0, 0, 0),
					End = new DateTime(2024, 6, 10, 23, 59, 59)
				};

				item.IsMultiDay.Should().BeFalse();
			}

			[Test]
			public async Task should_preserve_is_all_day_flag_through_update()
			{
				var existing = new CalendarItem
				{
					CalendarItemId = 100,
					DepartmentId = 999,
					Title = "Test",
					IsAllDay = false,
					Start = new DateTime(2024, 6, 10, 9, 0, 0, DateTimeKind.Utc),
					End = new DateTime(2024, 6, 10, 17, 0, 0, DateTimeKind.Utc)
				};

				var update = new CalendarItem
				{
					CalendarItemId = 100,
					DepartmentId = 999,
					Title = "Test Updated",
					IsAllDay = true,
					Start = new DateTime(2024, 6, 10, 9, 0, 0),
					End = new DateTime(2024, 6, 10, 17, 0, 0)
				};

				_calendarItemRepositoryMock.Setup(x => x.GetCalendarItemByIdAsync(100)).ReturnsAsync(existing);
				_calendarItemRepositoryMock
					.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CalendarItem>(), It.IsAny<System.Threading.CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((CalendarItem ci, System.Threading.CancellationToken _, bool __) => ci);
				_calendarItemRepositoryMock
					.Setup(x => x.GetCalendarItemsByRecurrenceIdAsync(It.IsAny<int>()))
					.ReturnsAsync(new System.Collections.Generic.List<CalendarItem>());

				var result = await _calendarService.UpdateCalendarItemAsync(update, "UTC");

				result.IsAllDay.Should().BeTrue();
			}
		}

		// ── Multi-day event tests ──────────────────────────────────────────────────

		[TestFixture]
		public class when_handling_multi_day_events : with_the_calendar_service
		{
			[Test]
			public async Task should_return_events_that_overlap_requested_range()
			{
				// Arrange
				var windowStart = new DateTime(2026, 7, 17, 0, 0, 0, DateTimeKind.Utc);
				var windowEnd = windowStart.AddDays(3);
				var spansWindow = new CalendarItem
				{
					CalendarItemId = 1,
					DepartmentId = 999,
					IsV2Schedule = true,
					Start = windowStart.AddDays(-2),
					End = windowEnd.AddDays(2)
				};
				var endsAtWindowStart = new CalendarItem
				{
					CalendarItemId = 2,
					DepartmentId = 999,
					IsV2Schedule = true,
					Start = windowStart.AddDays(-1),
					End = windowStart
				};
				var startsAtWindowEnd = new CalendarItem
				{
					CalendarItemId = 3,
					DepartmentId = 999,
					IsV2Schedule = true,
					Start = windowEnd,
					End = windowEnd.AddHours(1)
				};
				_calendarItemRepositoryMock.Setup(x => x.GetAllCalendarItemsByDepartmentIdAsync(999))
					.ReturnsAsync(new List<CalendarItem> { spansWindow, endsAtWindowStart, startsAtWindowEnd });

				// Act
				var result = await _calendarService.GetAllCalendarItemsForDepartmentInRangeAsync(999, windowStart, windowEnd);

				// Assert
				result.Should().Contain(spansWindow);
				result.Should().Contain(endsAtWindowStart);
				result.Should().NotContain(startsAtWindowEnd);
			}

			[Test]
			public void should_detect_multi_day_event()
			{
				var item = new CalendarItem
				{
					Start = new DateTime(2024, 6, 10),
					End = new DateTime(2024, 6, 12)
				};

				item.IsMultiDay.Should().BeTrue();
			}

			[Test]
			public void should_detect_single_day_event()
			{
				var item = new CalendarItem
				{
					Start = new DateTime(2024, 6, 10, 9, 0, 0),
					End = new DateTime(2024, 6, 10, 17, 0, 0)
				};

				item.IsMultiDay.Should().BeFalse();
			}

			[Test]
			public void should_create_multi_day_all_day_recurrence_items_with_correct_date_boundaries()
			{
				var parent = new CalendarItem
				{
					CalendarItemId = 200,
					DepartmentId = 999,
					Title = "Multi-day",
					IsAllDay = true,
					Start = new DateTime(2024, 6, 10, 0, 0, 0),
					End = new DateTime(2024, 6, 12, 23, 59, 59),
					StartTimezone = "UTC",
					EndTimezone = "UTC"
				};

				// CreateRecurranceItem uses the local start/end before UTC conversion;
				// pass UTC dates so no tz shift occurs.
				var child = parent.CreateRecurranceItem(
					new DateTime(2024, 7, 10, 0, 0, 0),
					new DateTime(2024, 7, 12, 23, 59, 59),
					"UTC");

				child.IsAllDay.Should().BeTrue();
				child.Start.Hour.Should().Be(0);
				child.Start.Minute.Should().Be(0);
				// End should be normalised to 23:59:59 of the end day.
				child.End.Hour.Should().Be(23);
				child.End.Minute.Should().Be(59);
				child.IsMultiDay.Should().BeTrue();
			}
		}

		// ── Calendar sync token tests ──────────────────────────────────────────────

		[TestFixture]
		public class when_managing_calendar_sync_tokens : with_the_calendar_service
		{
			private const int TestDeptId = 999;
			private const string TestUserId = "user-abc-123";

			[SetUp]
			public void SetupEncryption()
			{
				// Stub encrypt/decrypt to use a simple reversible format for testing.
				_encryptionServiceMock
					.Setup(x => x.Encrypt(It.IsAny<string>()))
					.Returns<string>(plain => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain)));

				_encryptionServiceMock
					.Setup(x => x.Decrypt(It.IsAny<string>()))
					.Returns<string>(b64 =>
					{
						// Handle URL-safe → standard Base64 normalisation the service applies.
						var std = b64.Replace('-', '+').Replace('_', '/');
						var padded = std.PadRight(std.Length + (4 - std.Length % 4) % 4, '=');
						return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
					});

				_departmentsServiceMock.Setup(x => x.GetDepartmentMemberAsync(TestUserId, TestDeptId, It.IsAny<bool>()))
					.ReturnsAsync(new DepartmentMember { UserId = TestUserId, DepartmentId = TestDeptId });
			}

			private async Task<string> IssueTokenAsync()
			{
				var profile = new UserProfile { UserId = TestUserId };
				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);
				_userProfileServiceMock.Setup(x => x.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<System.Threading.CancellationToken>()))
					.ReturnsAsync(profile);

				return await _calendarService.ActivateCalendarSyncAsync(TestDeptId, TestUserId);
			}

			[TestCase(true, false, TestName = "should_reject_token_for_a_member_removed_from_the_department")]
			[TestCase(false, true, TestName = "should_reject_token_for_a_member_disabled_in_the_department")]
			public async Task should_reject_token_once_the_membership_is_no_longer_current(bool deleted, bool disabled)
			{
				var token = await IssueTokenAsync();
				_departmentsServiceMock.Setup(x => x.GetDepartmentMemberAsync(TestUserId, TestDeptId, It.IsAny<bool>()))
					.ReturnsAsync(new DepartmentMember { UserId = TestUserId, DepartmentId = TestDeptId, IsDeleted = deleted, IsDisabled = disabled });

				var result = await _calendarService.ValidateCalendarFeedTokenAsync(token);

				result.Should().BeNull();
			}

			[Test]
			public async Task should_reject_token_when_the_user_has_no_membership_in_the_token_department()
			{
				var token = await IssueTokenAsync();
				_departmentsServiceMock.Setup(x => x.GetDepartmentMemberAsync(TestUserId, TestDeptId, It.IsAny<bool>()))
					.ReturnsAsync((DepartmentMember)null);

				var result = await _calendarService.ValidateCalendarFeedTokenAsync(token);

				result.Should().BeNull();
			}

			[Test]
			public async Task should_accept_token_again_when_a_disabled_member_is_re_enabled()
			{
				var token = await IssueTokenAsync();
				var member = new DepartmentMember { UserId = TestUserId, DepartmentId = TestDeptId, IsDisabled = true };
				_departmentsServiceMock.Setup(x => x.GetDepartmentMemberAsync(TestUserId, TestDeptId, It.IsAny<bool>()))
					.ReturnsAsync(member);
				(await _calendarService.ValidateCalendarFeedTokenAsync(token)).Should().BeNull();

				member.IsDisabled = false;

				(await _calendarService.ValidateCalendarFeedTokenAsync(token)).Should().NotBeNull();
			}

			[Test]
			public async Task should_generate_calendar_sync_token()
			{
				var profile = new UserProfile { UserId = TestUserId };

				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);
				_userProfileServiceMock.Setup(x => x.SaveProfileAsync(TestDeptId, It.IsAny<UserProfile>(), It.IsAny<System.Threading.CancellationToken>()))
					.ReturnsAsync(profile);

				var token = await _calendarService.ActivateCalendarSyncAsync(TestDeptId, TestUserId);

				token.Should().NotBeNullOrWhiteSpace();
				profile.CalendarSyncToken.Should().NotBeNullOrWhiteSpace();
			}

			[Test]
			public async Task should_regenerate_calendar_sync_token_and_produce_different_value()
			{
				var profile = new UserProfile { UserId = TestUserId, CalendarSyncToken = Guid.NewGuid().ToString("N") };
				var originalToken = profile.CalendarSyncToken;

				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);
				_userProfileServiceMock.Setup(x => x.SaveProfileAsync(TestDeptId, It.IsAny<UserProfile>(), It.IsAny<System.Threading.CancellationToken>()))
					.ReturnsAsync(profile);

				var newToken = await _calendarService.RegenerateCalendarSyncAsync(TestDeptId, TestUserId);

				newToken.Should().NotBeNullOrWhiteSpace();
				profile.CalendarSyncToken.Should().NotBe(originalToken);
			}

			[Test]
			public async Task should_validate_correct_token()
			{
				var syncGuid = Guid.NewGuid().ToString("N");
				var profile = new UserProfile { UserId = TestUserId, CalendarSyncToken = syncGuid };

				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);
				_userProfileServiceMock.Setup(x => x.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<System.Threading.CancellationToken>()))
					.ReturnsAsync(profile);

				// Activate to get a real token.
				var token = await _calendarService.ActivateCalendarSyncAsync(TestDeptId, TestUserId);

				// Re-setup so the syncGuid in profile matches what was set during Activate.
				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);

				var result = await _calendarService.ValidateCalendarFeedTokenAsync(token);

				result.Should().NotBeNull();
				result.Value.DepartmentId.Should().Be(TestDeptId);
				result.Value.UserId.Should().Be(TestUserId);
			}

			[Test]
			public async Task should_reject_invalid_token()
			{
				var result = await _calendarService.ValidateCalendarFeedTokenAsync("this-is-garbage-!!!!");

				result.Should().BeNull();
			}

			[Test]
			public async Task should_reject_token_with_stale_guid()
			{
				var oldGuid = Guid.NewGuid().ToString("N");
				var profile = new UserProfile { UserId = TestUserId, CalendarSyncToken = oldGuid };

				_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync(TestUserId, It.IsAny<bool>()))
					.ReturnsAsync(profile);
				_userProfileServiceMock.Setup(x => x.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<System.Threading.CancellationToken>()))
					.ReturnsAsync(profile);

				// Build a token with the old GUID manually (simulating a previously issued URL).
				var plainWithOldGuid = $"{TestDeptId}|{TestUserId}|{oldGuid}";
				var oldToken = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plainWithOldGuid))
					.Replace('+', '-').Replace('/', '_').TrimEnd('=');

				// Now regenerate so the profile GUID changes.
				await _calendarService.RegenerateCalendarSyncAsync(TestDeptId, TestUserId);

				// The profile.CalendarSyncToken is now a NEW guid, so old token must be rejected.
				var result = await _calendarService.ValidateCalendarFeedTokenAsync(oldToken);

				result.Should().BeNull();
			}
		}
	}
}
