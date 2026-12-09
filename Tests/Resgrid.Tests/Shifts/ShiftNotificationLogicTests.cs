using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Tests.Helpers;
using Resgrid.Workers.Framework.Logic;
using Resgrid.Workers.Framework.Workers.ShiftNotifier;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1 shift queue notices (ShiftNotificationLogic) and the 24-hour reminder (ShiftNotifierLogic) go through the notification service
	/// with targeted recipients and the right category: a new shift reaches its groups and roster (never the whole department), a changed one
	/// its people, assignment changes are Assignments (urgent inside 24 hours), pending requests Approvals, decisions SignupDecisions, trades
	/// Trades and the reminder Reminders.
	/// </summary>
	[TestFixture]
	[BroadcastEnabled] // asserts on sent notices; a TestBase fixture run first turns DoNotBroadcast on for the process
	public class ShiftNotificationLogicTests
	{
		private const int Dept = 41;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

		private Mock<IShiftsService> _shifts;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IShiftNotificationService> _notices;
		private List<ShiftNotice> _sent;
		private IContainer _container;

		[SetUp]
		public void SetUp()
		{
			_shifts = new Mock<IShiftsService>();
			_profiles = new Mock<IUserProfileService>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_notices = new Mock<IShiftNotificationService>();
			_sent = new List<ShiftNotice>();

			_departments.Setup(x => x.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			_departments.Setup(x => x.GetAllAdminsForDepartmentAsync(Dept)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "admin" } });
			_profiles.Setup(x => x.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync((string id, bool _) => new UserProfile { UserId = id, FirstName = id, LastName = "X" });
			_notices.Setup(x => x.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.Callback((ShiftNotice n, CancellationToken _) => _sent.Add(n))
				.ReturnsAsync((ShiftNotice n, CancellationToken _) => new ShiftNoticeResult { Recipients = n.RecipientUserIds.Count(), Sent = n.RecipientUserIds.Count(), Delivered = n.RecipientUserIds.Count() });

			var builder = new ContainerBuilder();
			builder.RegisterInstance(_shifts.Object).As<IShiftsService>();
			builder.RegisterInstance(_profiles.Object).As<IUserProfileService>();
			builder.RegisterInstance(_departments.Object).As<IDepartmentsService>();
			builder.RegisterInstance(_groups.Object).As<IDepartmentGroupsService>();
			builder.RegisterInstance(_settings.Object).As<IDepartmentSettingsService>();
			builder.RegisterInstance(_notices.Object).As<IShiftNotificationService>();
			builder.RegisterInstance(new Mock<IPersonnelRolesService>().Object).As<IPersonnelRolesService>();
			builder.RegisterInstance(new Mock<IWorkShiftsService>().Object).As<IWorkShiftsService>();
			_container = builder.Build();
		}

		[TearDown]
		public void TearDown() => _container?.Dispose();

		private Task<bool> Process(ShiftQueueItem item) => ShiftNotificationLogic.ProcessShiftQueueItemAsync(_container, item, Now);

		private Shift ShiftWith(params string[] standing) => new Shift
		{
			ShiftId = 9,
			DepartmentId = Dept,
			Name = "Engine 1",
			StartTime = "07:00",
			EndTime = "19:00",
			Personnel = standing.Select(x => new ShiftPerson { ShiftId = 9, UserId = x }).ToList(),
			Groups = new List<ShiftGroup> { new ShiftGroup { ShiftId = 9, DepartmentGroupId = 100 } },
			Days = new List<ShiftDay>
			{
				new ShiftDay { ShiftDayId = 80, ShiftId = 9, Day = Now.Date.AddDays(-1) },
				new ShiftDay { ShiftDayId = 81, ShiftId = 9, Day = Now.Date.AddDays(2) }
			}
		};

		[Test]
		public async Task A_new_shift_is_announced_to_its_groups_and_roster_never_the_whole_department()
		{
			_shifts.Setup(x => x.GetShiftByIdAsync(9)).ReturnsAsync(ShiftWith("standing"));
			_groups.Setup(x => x.GetAllMembersForGroupAsync(100)).ReturnsAsync(new List<DepartmentGroupMember>
			{
				new DepartmentGroupMember { UserId = "member" }, new DepartmentGroupMember { UserId = "standing" }
			});

			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftId = 9, Type = (int)ShiftQueueTypes.ShiftCreated, DepartmentNumber = "555" });

			var notice = _sent.Single();
			notice.RecipientUserIds.Distinct().Should().BeEquivalentTo("standing", "member");
			notice.Category.Should().Be(ShiftNotificationCategories.ShiftChanges);
			notice.Urgent.Should().BeFalse();
			notice.Message.Should().Be("New Shift Engine 1 has been created");
			notice.Title.Should().Be("New Shift");
			notice.ShiftDayId.Should().Be(81, "the push opens the next day");
			notice.DepartmentNumber.Should().Be("555");
			_profiles.Verify(x => x.GetAllProfilesForDepartmentAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_changed_shift_tells_its_roster_and_everyone_signed_up_from_today_on()
		{
			var shift = ShiftWith("standing");
			shift.Signups = new List<ShiftSignup>
			{
				new ShiftSignup { UserId = "upcoming", ShiftDay = Now.Date.AddDays(2) },
				new ShiftSignup { UserId = "pending", ShiftDay = Now.Date.AddDays(3), ApprovalPending = true },
				new ShiftSignup { UserId = "past", ShiftDay = Now.Date.AddDays(-2) },
				new ShiftSignup { UserId = "denied", ShiftDay = Now.Date.AddDays(2), Denied = true },
				new ShiftSignup { UserId = "removed", ShiftDay = Now.Date.AddDays(2), Kind = (int)ShiftSignupKinds.Removal }
			};
			_shifts.Setup(x => x.GetShiftByIdAsync(9)).ReturnsAsync(shift);

			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftId = 9, Type = (int)ShiftQueueTypes.ShiftUpdated });
			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftId = 9, Type = (int)ShiftQueueTypes.ShiftDaysAdded });

			_sent.Should().HaveCount(2);
			_sent.Should().OnlyContain(n => n.Category == ShiftNotificationCategories.ShiftChanges && n.Message == "Shift Engine 1 has been updated");
			_sent[0].RecipientUserIds.Should().BeEquivalentTo("standing", "upcoming", "pending");
		}

		[TestCase(20, true)]
		[TestCase(30, false)]
		public async Task An_assignment_change_is_an_Assignments_notice_and_urgent_inside_24_hours(int hoursAhead, bool urgent)
		{
			var shift = ShiftWith();
			var dayStart = Now.AddHours(hoursAhead);
			_shifts.Setup(x => x.GetShiftSignupByIdAsync(5)).ReturnsAsync(new ShiftSignup { ShiftSignupId = 5, ShiftId = 9, UserId = "alice", ShiftDay = dayStart.Date });
			_shifts.Setup(x => x.GetShiftByIdAsync(9)).ReturnsAsync(shift);
			_shifts.Setup(x => x.GetShiftDayForSignupAsync(5)).ReturnsAsync(new ShiftDay
			{
				ShiftDayId = 82, ShiftId = 9, Day = dayStart.Date, StartsOnUtc = dayStart, EndsOnUtc = dayStart.AddHours(12)
			});

			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftSignupId = 5, Type = (int)ShiftQueueTypes.DayAssigned, SourceUserId = "supervisor" });

			var notice = _sent.Single();
			notice.Category.Should().Be(ShiftNotificationCategories.Assignments);
			notice.Urgent.Should().Be(urgent);
			notice.RecipientUserIds.Should().Equal("alice");
			notice.ExcludeUserIds.Should().Equal("supervisor");
			notice.ShiftDayId.Should().Be(82);
			notice.ShiftId.Should().Be(9);
			notice.Message.Should().StartWith("You have been added to Engine 1 on ");
		}

		[Test]
		public async Task A_pending_signup_asks_the_approvers_and_a_decision_goes_to_the_member()
		{
			_shifts.Setup(x => x.GetShiftSignupByIdAsync(6)).ReturnsAsync(new ShiftSignup
			{
				ShiftSignupId = 6, ShiftId = 9, UserId = "alice", ShiftDay = Now.Date.AddDays(5), DepartmentGroupId = 100, ApprovalPending = true
			});
			_shifts.Setup(x => x.GetShiftByIdAsync(9)).ReturnsAsync(ShiftWith());
			_groups.Setup(x => x.GetAllAdminsForGroupAndAncestorsAsync(100)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "captain" } });

			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftSignupId = 6, Type = (int)ShiftQueueTypes.SignupPendingApproval });
			await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftSignupId = 6, Type = (int)ShiftQueueTypes.SignupReviewed });

			_sent[0].Category.Should().Be(ShiftNotificationCategories.Approvals);
			_sent[0].RecipientUserIds.Should().BeEquivalentTo("admin", "captain");
			_sent[0].ExcludeUserIds.Should().Equal("alice");
			_sent[1].Category.Should().Be(ShiftNotificationCategories.SignupDecisions);
			_sent[1].RecipientUserIds.Should().Equal("alice");
			_sent[1].Urgent.Should().BeFalse();
		}

		[Test]
		public async Task A_missing_shift_or_trade_sends_nothing()
		{
			(await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftId = 404, Type = (int)ShiftQueueTypes.ShiftCreated })).Should().BeTrue();
			(await Process(new ShiftQueueItem { DepartmentId = Dept, ShiftSignupTradeId = 404, Type = (int)ShiftQueueTypes.TradeRequested })).Should().BeTrue();

			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task The_24_hour_reminder_is_a_Reminders_notice_for_the_resolved_roster()
		{
			var shift = ShiftWith();
			var item = new ShiftNotifierQueueItem
			{
				Shift = shift,
				Day = new ShiftDay { ShiftDayId = 81, ShiftId = 9, Day = Now.Date.AddDays(1) },
				UserIds = new List<string> { "alice", "ALICE", "bob", "" }
			};

			var result = await ShiftNotifierLogic.ProcessAsync(_container, item, Now);

			result.Item1.Should().BeTrue();
			var notice = _sent.Single();
			notice.Category.Should().Be(ShiftNotificationCategories.Reminders);
			notice.RecipientUserIds.Should().BeEquivalentTo("alice", "bob");
			notice.ShiftDayId.Should().Be(81);
			notice.Title.Should().Be("Engine 1");
			notice.Message.Should().StartWith("Shift (Engine 1) starts ");
		}

		[Test]
		public async Task A_reminder_nobody_received_or_held_is_retried()
		{
			_notices.Setup(x => x.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ShiftNoticeResult { Recipients = 2, Sent = 2, Delivered = 0 });
			var item = new ShiftNotifierQueueItem { Shift = ShiftWith(), Day = new ShiftDay { ShiftDayId = 81 }, UserIds = new List<string> { "alice", "bob" } };

			(await ShiftNotifierLogic.ProcessAsync(_container, item, Now)).Item1.Should().BeFalse();

			// An opt-out or a quiet-hours hold counts as handled: the day is done.
			_notices.Setup(x => x.NotifyAsync(It.IsAny<ShiftNotice>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ShiftNoticeResult { Recipients = 2, Dropped = 1, Deferred = 1 });
			(await ShiftNotifierLogic.ProcessAsync(_container, item, Now)).Item1.Should().BeTrue();
		}
	}
}
