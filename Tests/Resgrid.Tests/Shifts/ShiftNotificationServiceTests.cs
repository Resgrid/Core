using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Services;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1 shift notices (ShiftNotificationService, worker 107): the gate per member (opt-outs, urgency, quiet hours, digests), approver
	/// roles on approval notices, the staffing suppression exemption, held notices claimed once and digests folded, retention, and the
	/// ShiftDayStarting pass (once per day and start, the lead reminder to the day's working members).
	/// </summary>
	[TestFixture]
	public class ShiftNotificationServiceTests
	{
		private const int Dept = 31;
		private const int OtherDept = 32;

		private Mock<ICommunicationService> _communication;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IDepartmentsService> _departments;
		private Mock<IUserProfileService> _profiles;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IShiftNotificationPreferencesRepository> _preferences;
		private Mock<IShiftNotificationQueueRepository> _queue;
		private Mock<IEventAggregator> _events;
		private Mock<IRosterReadRepository> _rosterRead;
		private Mock<IShiftCoverageAlertsRepository> _dayDepartments;
		private Mock<IProcessLogRepository> _processLogs;
		private Mock<ILogService> _logs;
		private Mock<IShiftsService> _shifts;
		private Mock<IShiftDispatchersService> _dispatchers;

		private ShiftNotificationPolicy _policy;
		private List<ShiftNotificationPreference> _prefs;
		private List<ShiftNotificationQueueEntry> _held;
		private List<(string UserId, string Message, string Title, string EventCode, bool Exempt)> _sent;
		private List<object> _published;
		private List<ProcessLog> _processLog;
		private Department _department;
		private ShiftNotificationService _service;

		[SetUp]
		public void SetUp()
		{
			ShiftNotificationService.ForgetStartedDays();

			_communication = new Mock<ICommunicationService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_departments = new Mock<IDepartmentsService>();
			_profiles = new Mock<IUserProfileService>();
			_roles = new Mock<IPersonnelRolesService>();
			_preferences = new Mock<IShiftNotificationPreferencesRepository>();
			_queue = new Mock<IShiftNotificationQueueRepository>();
			_events = new Mock<IEventAggregator>();
			_rosterRead = new Mock<IRosterReadRepository>();
			_dayDepartments = new Mock<IShiftCoverageAlertsRepository>();
			_processLogs = new Mock<IProcessLogRepository>();
			_logs = new Mock<ILogService>();
			_shifts = new Mock<IShiftsService>();
			_dispatchers = new Mock<IShiftDispatchersService>();

			_policy = new ShiftNotificationPolicy();
			_prefs = new List<ShiftNotificationPreference>();
			_held = new List<ShiftNotificationQueueEntry>();
			_sent = new List<(string, string, string, string, bool)>();
			_published = new List<object>();
			_processLog = new List<ProcessLog>();
			_department = new Department { DepartmentId = Dept, TimeZone = "UTC" };

			_settings.Setup(x => x.GetShiftNotificationPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _policy);
			_settings.Setup(x => x.GetTextToCallNumberForDepartmentAsync(Dept)).ReturnsAsync("");
			_departments.Setup(x => x.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _department);
			_profiles.Setup(x => x.GetSelectedUserProfilesAsync(It.IsAny<List<string>>())).ReturnsAsync(new List<UserProfile>());
			_preferences.Setup(x => x.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _prefs.ToList());
			_queue.Setup(x => x.InsertAsync(It.IsAny<ShiftNotificationQueueEntry>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftNotificationQueueEntry e, CancellationToken _, bool __) =>
				{
					e.ShiftNotificationQueueEntryId = 1000 + _held.Count;
					_held.Add(e);
					return e;
				});
			_communication.Setup(x => x.SendShiftNotificationAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<string>(), It.IsAny<bool>()))
				.Callback((string userId, int _, string message, string __, Department ___, string title, UserProfile ____, string code, bool exempt) =>
					_sent.Add((userId, message, title, code, exempt)))
				.ReturnsAsync(true);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftWorkflowEvent>())).Callback((ShiftWorkflowEvent e) => _published.Add(e));
			_events.Setup(x => x.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent e) => _published.Add(e));
			_processLogs.Setup(x => x.GetByTypeAndSourcesAsync(It.IsAny<ProcessLogTypes>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ProcessLogTypes type, IEnumerable<int> ids, CancellationToken token) =>
					_processLog.Where(x => x.Type == (int)type && ids.Contains(x.SourceId)).ToList());
			_logs.Setup(x => x.SetProcessLogAsync(It.IsAny<ProcessLogTypes>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ProcessLogTypes type, int id, DateTime time, CancellationToken _) =>
				{
					var log = new ProcessLog { Type = (int)type, SourceId = id, TargetRunTime = time, Timestamp = DateTime.UtcNow };
					_processLog.Add(log);
					return log;
				});

			_service = new ShiftNotificationService(_communication.Object, _settings.Object, _departments.Object, _profiles.Object, _roles.Object,
				_preferences.Object, _queue.Object, _events.Object, _rosterRead.Object, _dayDepartments.Object, _processLogs.Object, _logs.Object,
				new Lazy<IShiftsService>(() => _shifts.Object), new Lazy<IShiftDispatchersService>(() => _dispatchers.Object));
		}

		private static readonly DateTime Noon = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

		private ShiftNotice Notice(ShiftNotificationCategories category, bool urgent = false, DateTime? now = null, params string[] to) => new ShiftNotice
		{
			DepartmentId = Dept,
			RecipientUserIds = to.ToList(),
			Category = category,
			Urgent = urgent,
			ShiftId = 4,
			ShiftDayId = 77,
			Title = "Engine 1",
			Message = "You have been added to Engine 1 on 12/9/2026",
			NowUtc = now ?? Noon
		};

		#region Gate

		[Test]
		public async Task A_notice_goes_now_with_the_shift_day_push_code_to_each_recipient_once()
		{
			var result = await _service.NotifyAsync(Notice(ShiftNotificationCategories.Assignments, false, null, "alice", "ALICE", "bob", " "));

			_sent.Select(x => x.UserId).Should().BeEquivalentTo("alice", "bob");
			_sent.Should().OnlyContain(x => x.EventCode == "SH:77" && x.Title == "Engine 1");
			result.Recipients.Should().Be(2);
			result.Delivered.Should().Be(2);
			result.Handled.Should().Be(2);
		}

		[Test]
		public async Task An_opted_out_member_gets_nothing_unless_the_change_is_urgent()
		{
			_prefs.Add(new ShiftNotificationPreference { DepartmentId = Dept, UserId = "alice", OptOutCategories = (int)ShiftNotificationCategories.Assignments });

			var dropped = await _service.NotifyAsync(Notice(ShiftNotificationCategories.Assignments, false, null, "alice"));
			dropped.Dropped.Should().Be(1);
			dropped.Handled.Should().Be(1, "an opt-out is handled, not a failure the 24-hour reminder would retry");
			_sent.Should().BeEmpty();

			// Inside 24 hours an assignment change is never optional.
			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Assignments, true, null, "alice"));
			_sent.Should().ContainSingle(x => x.UserId == "alice");
		}

		[Test]
		public async Task Quiet_hours_hold_a_notice_until_they_end_and_urgent_ones_still_go()
		{
			_policy.QuietHoursEnabled = true;
			_policy.QuietStartMinute = 22 * 60;
			_policy.QuietEndMinute = 7 * 60;
			var lateEvening = new DateTime(2026, 12, 7, 23, 0, 0, DateTimeKind.Utc);

			var result = await _service.NotifyAsync(Notice(ShiftNotificationCategories.ShiftChanges, false, lateEvening, "alice"));

			result.Deferred.Should().Be(1);
			_sent.Should().BeEmpty();
			var held = _held.Single();
			held.Decision.Should().Be((int)ShiftNotificationDecisions.Defer);
			held.DueOnUtc.Should().Be(new DateTime(2026, 12, 8, 7, 0, 0));
			held.EventCode.Should().Be("SH:77");
			held.Category.Should().Be((int)ShiftNotificationCategories.ShiftChanges);

			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Assignments, true, lateEvening, "bob"));
			_sent.Should().ContainSingle(x => x.UserId == "bob");
		}

		[Test]
		public async Task A_member_on_a_digest_has_non_urgent_notices_collected_for_the_digest_time()
		{
			_policy.DigestMinuteOfDay = 18 * 60;
			_prefs.Add(new ShiftNotificationPreference { DepartmentId = Dept, UserId = "alice", Digest = true });

			var result = await _service.NotifyAsync(Notice(ShiftNotificationCategories.Trades, false, null, "alice", "bob"));

			result.Digested.Should().Be(1);
			_held.Single().Decision.Should().Be((int)ShiftNotificationDecisions.Digest);
			_held.Single().DueOnUtc.Should().Be(new DateTime(2026, 12, 7, 18, 0, 0));
			_sent.Should().ContainSingle(x => x.UserId == "bob");

			// Approvals are never digested; a department that does not allow digests sends singly.
			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Approvals, false, null, "alice"));
			_policy.DigestAllowed = false;
			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Trades, false, null, "alice"));
			_sent.Count(x => x.UserId == "alice").Should().Be(2);
			_held.Should().ContainSingle();
		}

		[Test]
		public async Task A_held_notice_that_cannot_be_stored_is_sent_now_rather_than_lost()
		{
			_policy.QuietHoursEnabled = true;
			_queue.Setup(x => x.InsertAsync(It.IsAny<ShiftNotificationQueueEntry>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("db down"));

			await _service.NotifyAsync(Notice(ShiftNotificationCategories.ShiftChanges, false, new DateTime(2026, 12, 7, 23, 0, 0, DateTimeKind.Utc), "alice"));

			_sent.Should().ContainSingle(x => x.UserId == "alice");
		}

		[Test]
		public async Task The_reminders_switch_drops_reminders()
		{
			_policy.RemindersEnabled = false;

			var result = await _service.NotifyAsync(Notice(ShiftNotificationCategories.Reminders, false, null, "alice"));

			result.Dropped.Should().Be(1);
			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task Excluded_people_are_never_told_even_when_listed()
		{
			var notice = Notice(ShiftNotificationCategories.Trades, false, null, "alice", "bob");
			notice.ExcludeUserIds = new List<string> { "BOB" };

			await _service.NotifyAsync(notice);

			_sent.Select(x => x.UserId).Should().BeEquivalentTo("alice");
		}

		#endregion Gate

		#region Approver roles and suppression

		[Test]
		public async Task Approval_notices_also_reach_the_policys_approver_roles_of_this_department_only()
		{
			_policy.ApproverRoleIds = new List<int> { 5, 99 };
			_roles.Setup(x => x.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5, DepartmentId = Dept } });
			_roles.Setup(x => x.GetAllMembersOfRoleAsync(5)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { UserId = "captain" }, new PersonnelRoleUser { UserId = "admin" } });
			_roles.Setup(x => x.GetAllMembersOfRoleAsync(99)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { UserId = "outsider" } });

			var approval = Notice(ShiftNotificationCategories.Approvals, false, null, "admin");
			approval.ExcludeUserIds = new List<string> { "requester" };
			await _service.NotifyAsync(approval);

			_sent.Select(x => x.UserId).Should().BeEquivalentTo("admin", "captain");
			_roles.Verify(x => x.GetAllMembersOfRoleAsync(99), Times.Never);

			// Other categories never add the approver roles.
			_sent.Clear();
			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Trades, false, null, "alice"));
			_sent.Select(x => x.UserId).Should().BeEquivalentTo("alice");
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task The_staffing_suppression_exemption_is_passed_to_the_narrow_send(bool exempt)
		{
			_policy.ExemptFromStaffingSuppression = exempt;

			await _service.NotifyAsync(Notice(ShiftNotificationCategories.Assignments, false, null, "alice"));

			_sent.Single().Exempt.Should().Be(exempt);
		}

		#endregion Approver roles and suppression

		#region Policy and member choices

		[Test]
		public async Task Saving_the_policy_keeps_department_roles_and_audits_with_the_department_snapshot()
		{
			ShiftNotificationPolicy stored = null;
			_settings.Setup(x => x.SetShiftNotificationPolicyAsync(Dept, It.IsAny<ShiftNotificationPolicy>(), It.IsAny<CancellationToken>()))
				.Callback((int _, ShiftNotificationPolicy p, CancellationToken __) => stored = p)
				.ReturnsAsync(new DepartmentSetting());
			_roles.Setup(x => x.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5 } });

			await _service.SavePolicyAsync(Dept, new ShiftNotificationPolicy { ApproverRoleIds = new List<int> { 5, 77 }, StartingLeadMinutes = 99999, QuietHoursEnabled = true },
				"admin", "10.0.0.1", "agent");

			stored.ApproverRoleIds.Should().Equal(5);
			stored.StartingLeadMinutes.Should().Be(ShiftNotificationPolicy.MaxStartingLeadMinutes);
			var audit = _published.OfType<AuditEvent>().Single();
			audit.Type.Should().Be(AuditLogTypes.ShiftNotificationPolicyChanged);
			audit.DepartmentId.Should().Be(Dept);
			audit.UserId.Should().Be("admin");
			audit.IpAddress.Should().Be("10.0.0.1");
			JObject.Parse(audit.After)["DepartmentId"].Value<int>().Should().Be(Dept);
			JObject.Parse(audit.After)["QuietHoursEnabled"].Value<bool>().Should().BeTrue();
			JObject.Parse(audit.Before)["DepartmentId"].Value<int>().Should().Be(Dept);
		}

		[Test]
		public async Task Member_choices_create_no_row_for_the_defaults_and_keep_a_digest_the_department_no_longer_allows()
		{
			_preferences.Setup(x => x.GetForUserAsync(Dept, "alice")).ReturnsAsync((ShiftNotificationPreference)null);
			(await _service.SaveChoicesAsync(Dept, "alice", 0, false)).OptOutCategories.Should().Be(0);
			_preferences.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftNotificationPreference>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			var existing = new ShiftNotificationPreference { ShiftNotificationPreferenceId = 3, DepartmentId = Dept, UserId = "alice", Digest = true };
			_preferences.Setup(x => x.GetForUserAsync(Dept, "alice")).ReturnsAsync(existing);
			_preferences.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftNotificationPreference>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftNotificationPreference p, CancellationToken _, bool __) => p);
			_policy.DigestAllowed = false;

			var choices = await _service.SaveChoicesAsync(Dept, "alice", (int)(ShiftNotificationCategories.Trades | ShiftNotificationCategories.Reminders) | 4096, false);

			choices.OptOutCategories.Should().Be((int)(ShiftNotificationCategories.Trades | ShiftNotificationCategories.Reminders), "unknown bits are dropped");
			existing.Digest.Should().BeTrue("the choice is kept for when the department allows digests again");
			choices.DigestAllowed.Should().BeFalse();
		}

		#endregion Policy and member choices

		#region Worker 107: held notices

		private ShiftNotificationQueueEntry Held(int id, string userId, ShiftNotificationDecisions decision, string message, string code = "SH:77",
			ShiftNotificationCategories category = ShiftNotificationCategories.ShiftChanges, int minutes = 0) => new ShiftNotificationQueueEntry
		{
			ShiftNotificationQueueEntryId = id,
			DepartmentId = Dept,
			UserId = userId,
			Decision = (int)decision,
			Category = (int)category,
			Title = "Engine 1",
			Message = message,
			EventCode = code,
			CreatedOnUtc = Noon.AddMinutes(-60 + minutes),
			DueOnUtc = Noon
		};

		[Test]
		public async Task Due_held_notices_are_claimed_then_sent_deferred_singly_and_digests_folded_per_member()
		{
			var due = new List<ShiftNotificationQueueEntry>
			{
				Held(1, "alice", ShiftNotificationDecisions.Defer, "Quiet one"),
				Held(2, "alice", ShiftNotificationDecisions.Digest, "First", "SH:77", minutes: 1),
				Held(3, "ALICE", ShiftNotificationDecisions.Digest, "Second", "SH:78", minutes: 2),
				Held(4, "bob", ShiftNotificationDecisions.Digest, "Only", "SH:79")
			};
			_queue.Setup(x => x.GetDueAsync(Noon, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(due);
			var claimed = new List<int>();
			_queue.Setup(x => x.DeleteByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => { claimed.AddRange(ids); return ids.Count(); });
			_dayDepartments.Setup(x => x.GetDepartmentIdsWithShiftDaysAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int>());

			await _service.RunAsync(Noon);

			claimed.Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
			_sent.Should().HaveCount(3);
			_sent.Should().Contain(x => x.UserId == "alice" && x.Message == "Quiet one" && x.EventCode == "SH:77");
			var digest = _sent.Single(x => x.UserId == "alice" && x.Message != "Quiet one");
			digest.Title.Should().Be("Shift updates (2)");
			digest.Message.Should().Be("- First\n- Second");
			digest.EventCode.Should().BeNull("the entries are about different days");
			_sent.Should().Contain(x => x.UserId == "bob" && x.Message == "Only" && x.EventCode == "SH:79" && x.Title == "Engine 1");
			_queue.Verify(x => x.DeleteOlderThanAsync(Noon.AddDays(-ShiftNotificationGate.RetentionDays), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Held_notices_another_host_already_claimed_are_not_sent_and_a_later_opt_out_still_applies()
		{
			_queue.Setup(x => x.GetDueAsync(Noon, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ShiftNotificationQueueEntry>
			{
				Held(1, "alice", ShiftNotificationDecisions.Defer, "Taken"),
				Held(2, "bob", ShiftNotificationDecisions.Defer, "Opted out", category: ShiftNotificationCategories.Trades)
			});
			_queue.Setup(x => x.DeleteByIdsAsync(It.Is<IEnumerable<int>>(ids => ids.Contains(1)), It.IsAny<CancellationToken>())).ReturnsAsync(0);
			_queue.Setup(x => x.DeleteByIdsAsync(It.Is<IEnumerable<int>>(ids => ids.Contains(2)), It.IsAny<CancellationToken>())).ReturnsAsync(1);
			_prefs.Add(new ShiftNotificationPreference { DepartmentId = Dept, UserId = "bob", OptOutCategories = (int)ShiftNotificationCategories.Trades });

			await _service.RunAsync(Noon);

			_sent.Should().BeEmpty();
		}

		[Test]
		public void A_digest_lists_ten_lines_then_counts_the_rest_and_one_entry_goes_as_it_is()
		{
			var many = Enumerable.Range(1, 13).Select(i => Held(i, "alice", ShiftNotificationDecisions.Digest, "Change " + i)).ToList();

			var folded = ShiftNotificationService.FoldDigest(many);

			folded.Title.Should().Be("Shift updates (13)");
			folded.Message.Split('\n').Should().HaveCount(11);
			folded.Message.Should().EndWith("and 3 more");
			folded.EventCode.Should().Be("SH:77", "every entry is about the same day");

			var one = ShiftNotificationService.FoldDigest(many.Take(1).ToList());
			one.Message.Should().Be("Change 1");
			one.Title.Should().Be("Engine 1");
		}

		#endregion Worker 107: held notices

		#region Worker 107: starting days

		private void SetupStartingDay(DateTime startUtc, int shiftDayId = 501)
		{
			_queue.Setup(x => x.GetDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ShiftNotificationQueueEntry>());
			_dayDepartments.Setup(x => x.GetDepartmentIdsWithShiftDaysAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int> { Dept });
			_rosterRead.Setup(x => x.GetShiftDaysInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<ShiftDay>
				{
					new ShiftDay { ShiftDayId = shiftDayId, ShiftId = 4, Day = startUtc.Date, StartsOnUtc = startUtc, EndsOnUtc = startUtc.AddHours(12) },
					// Starts tomorrow: not due.
					new ShiftDay { ShiftDayId = 502, ShiftId = 4, Day = startUtc.Date.AddDays(1), StartsOnUtc = startUtc.AddDays(1), EndsOnUtc = startUtc.AddDays(1).AddHours(12) }
				});
			_rosterRead.Setup(x => x.GetShiftDefinitionsAsync(Dept, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<Shift> { new Shift { ShiftId = 4, DepartmentId = Dept, Name = "Engine 1", Code = "E1", AssignmentType = (int)ShiftAssignmentTypes.Assigned } });
			_shifts.Setup(x => x.GetShiftDayScheduleAsync(shiftDayId)).ReturnsAsync(new ShiftDaySchedule
			{
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = "alice" },
					new ShiftDayRosterEntry { UserId = "pending", ApprovalPending = true },
					new ShiftDayRosterEntry { UserId = "away", OnLeave = true }
				}
			});
			_dispatchers.Setup(x => x.GetDayRosterAsync(Dept, shiftDayId)).ReturnsAsync(new List<DispatcherDutyWindow>
			{
				new DispatcherDutyWindow { UserId = "dispatcher" }
			});
		}

		[Test]
		public async Task A_day_inside_its_lead_time_fires_ShiftDayStarting_once_and_reminds_its_working_members()
		{
			_policy.StartingLeadMinutes = 60;
			var start = Noon.AddMinutes(45);
			SetupStartingDay(start);

			await _service.RunAsync(Noon);

			var started = _published.OfType<ShiftWorkflowEvent>().Single();
			started.Change.Should().Be(ShiftWorkflowChanges.ShiftDayStarting);
			started.DepartmentId.Should().Be(Dept);
			started.ShiftDayId.Should().Be(501);
			started.ShiftName.Should().Be("Engine 1");
			started.StartsOn.Should().Be(start);
			started.LeadMinutes.Should().Be(60);
			started.MemberUserId.Should().BeNull();
			_logs.Verify(x => x.SetProcessLogAsync(ProcessLogTypes.ShiftDayStarting, 501, It.Is<DateTime>(t => t == start && t.Kind == DateTimeKind.Unspecified),
				It.IsAny<CancellationToken>()), Times.Once);
			_sent.Select(x => x.UserId).Should().BeEquivalentTo("alice", "dispatcher");
			_sent.Should().OnlyContain(x => x.EventCode == "SH:501" && x.Message == ShiftNotificationService.StartingReminderText("Engine 1", start));

			// The next pass (same process) and a pass on another host (only the process log) do nothing more.
			await _service.RunAsync(Noon.AddMinutes(5));
			ShiftNotificationService.ForgetStartedDays();
			await _service.RunAsync(Noon.AddMinutes(10));

			_published.OfType<ShiftWorkflowEvent>().Should().ContainSingle();
			_sent.Should().HaveCount(2);
		}

		[Test]
		public async Task With_reminders_off_the_trigger_still_fires_but_nobody_is_reminded()
		{
			_policy.RemindersEnabled = false;
			SetupStartingDay(Noon.AddMinutes(30));

			await _service.RunAsync(Noon);

			_published.OfType<ShiftWorkflowEvent>().Should().ContainSingle();
			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task A_day_outside_its_lead_time_is_left_for_a_later_pass()
		{
			_policy.StartingLeadMinutes = 15;
			SetupStartingDay(Noon.AddMinutes(45));

			await _service.RunAsync(Noon);

			_published.OfType<ShiftWorkflowEvent>().Should().BeEmpty();
			_processLogs.Verify(x => x.GetByTypeAndSourcesAsync(It.IsAny<ProcessLogTypes>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()), Times.Never, "the process log is read only when a day is due");
		}

		[TestCase(-61, false)]
		[TestCase(-60, true)]
		[TestCase(0, true)]
		[TestCase(14, true)]
		[TestCase(15, false)]
		public void Starting_is_due_from_the_lead_until_the_grace_after_the_start(int minutesFromStart, bool due)
		{
			var start = Noon;
			ShiftNotificationService.IsStartingDue(start, start.AddMinutes(minutesFromStart), 60).Should().Be(due);
		}

		[Test]
		public async Task Worker_107_reports_a_failed_pass_without_throwing()
		{
			var notices = new Mock<IShiftNotificationService>();
			notices.Setup(x => x.RunAsync(Noon, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

			var result = await ShiftNotificationsLogic.Process(notices.Object, Noon, CancellationToken.None);

			result.Item1.Should().BeFalse();
			result.Item2.Should().Contain("boom");

			notices.Setup(x => x.RunAsync(Noon, It.IsAny<CancellationToken>())).ReturnsAsync(3);
			(await ShiftNotificationsLogic.Process(notices.Object, Noon, CancellationToken.None)).Should().Be(new Tuple<bool, string>(true, "3 handled"));
		}

		#endregion Worker 107: starting days
	}
}
