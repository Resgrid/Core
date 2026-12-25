using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Events;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Announcements
{
	/// <summary>
	/// Department announcements: who may publish, what an announcement must have, who is shown it, what an acknowledgement accepts, and who
	/// is pushed. The repository's own rules are proved against real databases in DepartmentAnnouncementsDatabaseTests.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class DepartmentAnnouncementsServiceTests
	{
		private const int Dept = 7;
		private const string Chief = "chief";
		private const string Medic = "medic";

		private Mock<IDepartmentAnnouncementsRepository> _repository;
		private Mock<IContentAudienceService> _audience;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IPushService> _push;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private List<AuditEvent> _audits;
		private DepartmentAnnouncementsService _service;
		private DepartmentAnnouncement _stored;
		private bool _doNotBroadcast;

		private static readonly DepartmentAnnouncementActor Actor = new DepartmentAnnouncementActor { UserId = Chief, IpAddress = "10.0.0.1", UserAgent = "test" };

		[SetUp]
		public void SetUp()
		{
			_doNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
			_stored = null;
			_audits = new List<AuditEvent>();
			_repository = new Mock<IDepartmentAnnouncementsRepository>();
			_repository.Setup(r => r.CreateAsync(It.IsAny<DepartmentAnnouncement>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((DepartmentAnnouncement a, CancellationToken _) => { a.DepartmentAnnouncementId = 41; return _stored = a; });
			_repository.Setup(r => r.UpdateContentAsync(It.IsAny<DepartmentAnnouncement>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_repository.Setup(r => r.GetAsync(Dept, 41, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
			_repository.Setup(r => r.GetAcksAsync(Dept, 41, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncementAck>());

			_audience = new Mock<IContentAudienceService>();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, Code = "ABCD", ManagingUserId = "owner" });
			Member(Chief, admin: true);
			Member(Medic);
			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetGroupByIdAsync(12, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 12, DepartmentId = Dept });
			_groups.Setup(g => g.GetGroupByIdAsync(99, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 99, DepartmentId = Dept + 1 });
			_roles = new Mock<IPersonnelRolesService>();
			_permissions = new Mock<IPermissionsService>();
			_push = new Mock<IPushService>();
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			var events = new Mock<IEventAggregator>();
			events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent a) => _audits.Add(a));
			_service = new DepartmentAnnouncementsService(_repository.Object, _audience.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object,
				Mock.Of<ICertificationService>(), Mock.Of<IUnitsService>(), Mock.Of<IShiftsService>(), profiles.Object, _push.Object, _limiter.Object, events.Object);
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _doNotBroadcast;

		private void Member(string userId, bool admin = false, bool hidden = false, bool deleted = false) =>
			_departments.Setup(d => d.GetDepartmentMemberAsync(userId, Dept, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = userId, IsAdmin = admin, IsHidden = hidden, IsDeleted = deleted });

		private void Permission(PermissionActions action, string data = null) =>
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.PublishAnnouncements))
				.ReturnsAsync(new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.PublishAnnouncements, Action = (int)action, Data = data });

		private static DepartmentAnnouncementInput Input(Action<DepartmentAnnouncementInput> change = null)
		{
			var input = new DepartmentAnnouncementInput { Title = " Radio change ", Body = "Line one\r\nLine two ", Audience = new List<ContentAudienceRule> { new ContentAudienceRule(ContentAudienceKinds.Everyone) } };
			change?.Invoke(input);
			return input;
		}

		private static DepartmentAnnouncement Showing(params ContentAudienceRule[] rules) => new DepartmentAnnouncement
		{
			DepartmentAnnouncementId = 41, DepartmentId = Dept, Title = "t", Body = "b", Revision = 2, StartsOn = DateTime.UtcNow.AddHours(-2), CreatedOn = DateTime.UtcNow.AddHours(-3),
			Audience = (rules.Length == 0 ? new[] { new ContentAudienceRule(ContentAudienceKinds.Everyone) } : rules)
				.Select(r => new DepartmentAnnouncementAudience { Kind = r.Kind, RefId = r.RefId ?? "", DepartmentId = Dept }).ToList()
		};

		#region Who may publish

		[Test]
		public async Task Without_a_saved_rule_only_department_admins_publish()
		{
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, UserId = Medic, IsAdmin = true } });

			(await _service.CanPublishAsync(Dept, Chief)).Should().BeTrue();
			(await _service.CanPublishAsync(Dept, Medic)).Should().BeFalse();
			(await _service.CanPublishAsync(Dept, "stranger")).Should().BeFalse();
		}

		[Test]
		public async Task The_permission_can_be_widened_to_group_admins_and_chosen_roles()
		{
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, UserId = Medic, IsAdmin = true } });
			Permission(PermissionActions.DepartmentAndGroupAdmins);
			(await _service.CanPublishAsync(Dept, Medic)).Should().BeTrue();

			Permission(PermissionActions.DepartmentAdminsAndSelectRoles, "5");
			(await _service.CanPublishAsync(Dept, Medic)).Should().BeFalse("a group admin without the role");
			_roles.Setup(r => r.GetRolesForUserAsync(Medic, Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5, DepartmentId = Dept } });
			(await _service.CanPublishAsync(Dept, Medic)).Should().BeTrue();
		}

		[Test]
		public async Task A_removed_admin_publishes_nothing()
		{
			Member(Chief, admin: true, deleted: true);

			(await _service.CanPublishAsync(Dept, Chief)).Should().BeFalse();
		}

		[Test]
		public async Task Nobody_else_reads_the_list_the_receipts_or_changes_anything()
		{
			_stored = Showing();
			var actor = new DepartmentAnnouncementActor { UserId = Medic };

			(await _service.GetAllAsync(Dept, Medic)).Should().BeNull();
			(await _service.GetAckCountsAsync(Dept, Medic)).Should().BeEmpty();
			(await _service.GetReceiptsAsync(Dept, Medic, 41)).Should().BeNull();
			(await _service.SaveAsync(Dept, Input(), actor)).Error.Should().Be(DepartmentAnnouncementErrors.NotAllowed);
			(await _service.WithdrawAsync(Dept, 41, actor)).Error.Should().Be(DepartmentAnnouncementErrors.NotAllowed);
			_repository.VerifyNoOtherCalls();
			_audits.Should().BeEmpty();
		}

		#endregion Who may publish

		#region Publishing and editing

		[Test]
		public async Task A_new_announcement_starts_now_with_its_text_cleaned_and_no_text_in_the_audit()
		{
			var before = DateTime.UtcNow;

			var result = await _service.SaveAsync(Dept, Input(), Actor);

			result.Success.Should().BeTrue();
			_stored.Title.Should().Be("Radio change");
			_stored.Body.Should().Be("Line one\nLine two");
			_stored.StartsOn.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
			_stored.EndsOn.Should().BeNull();
			_stored.Revision.Should().Be(1);
			_stored.CreatedByUserId.Should().Be(Chief);
			_stored.Audience.Should().ContainSingle().Which.RefId.Should().Be("", "the column does not take null");
			var audit = _audits.Should().ContainSingle().Which;
			audit.Type.Should().Be(AuditLogTypes.AnnouncementPublished);
			audit.After.Should().Contain("\"DepartmentAnnouncementId\":41").And.Contain("Everyone").And.NotContain("Radio").And.NotContain("Line");
			_limiter.Verify(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>()), Times.Never, "no push was asked for");
		}

		private static IEnumerable<TestCaseData> Refusals()
		{
			TestCaseData Case(DepartmentAnnouncementErrors error, Action<DepartmentAnnouncementInput> change, string name) => new TestCaseData(error, change).SetName("Refused: " + name);
			yield return Case(DepartmentAnnouncementErrors.TitleRequired, i => i.Title = "  ", "no title");
			yield return Case(DepartmentAnnouncementErrors.TitleTooLong, i => i.Title = new string('a', 151), "long title");
			yield return Case(DepartmentAnnouncementErrors.BodyRequired, i => i.Body = "\r\n", "no message");
			yield return Case(DepartmentAnnouncementErrors.BodyTooLong, i => i.Body = new string('a', 4001), "long message");
			yield return Case(DepartmentAnnouncementErrors.EndInPast, i => i.EndsOn = DateTime.UtcNow.AddMinutes(-1), "end passed");
			yield return Case(DepartmentAnnouncementErrors.EndBeforeStart, i => { i.StartsOn = DateTime.UtcNow.AddHours(2); i.EndsOn = DateTime.UtcNow.AddHours(1); }, "end before start");
			yield return Case(DepartmentAnnouncementErrors.AudienceRequired, i => i.Audience.Clear(), "no audience");
			yield return Case(DepartmentAnnouncementErrors.AudienceUnknown, i => i.Audience = new List<ContentAudienceRule> { new ContentAudienceRule(ContentAudienceKinds.Group, "99") }, "another department's group");
			yield return Case(DepartmentAnnouncementErrors.AudienceUnknown, i => i.Audience.Add(new ContentAudienceRule(ContentAudienceKinds.User, Medic)), "one member");
			yield return Case(DepartmentAnnouncementErrors.AudienceUnknown, i => i.Audience = new List<ContentAudienceRule> { new ContentAudienceRule(ContentAudienceKinds.Group, "12"), new ContentAudienceRule(ContentAudienceKinds.Group, "abc") }, "an id that cannot be read");
			yield return Case(DepartmentAnnouncementErrors.AudienceUnknown, i => i.Audience = new List<ContentAudienceRule> { new ContentAudienceRule { Kind = 42, RefId = "1" } }, "an unknown kind");
		}

		[TestCaseSource(nameof(Refusals))]
		public async Task What_cannot_be_published_is_refused_with_its_reason(DepartmentAnnouncementErrors error, Action<DepartmentAnnouncementInput> change)
		{
			(await _service.SaveAsync(Dept, Input(i => { i.SendPush = true; change(i); }), Actor)).Error.Should().Be(error);

			_stored.Should().BeNull();
			_audits.Should().BeEmpty();
			_limiter.Verify(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>()), Times.Never, "a refused announcement uses none of the message limit");
		}

		[Test]
		public async Task Too_many_open_announcements_or_messages_are_refused()
		{
			_limiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			(await _service.SaveAsync(Dept, Input(i => i.SendPush = true), Actor)).Error.Should().Be(DepartmentAnnouncementErrors.PushLimit);

			_repository.Setup(r => r.CountOpenAsync(Dept, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(DepartmentAnnouncementFormat.MaxOpen);
			(await _service.SaveAsync(Dept, Input(), Actor)).Error.Should().Be(DepartmentAnnouncementErrors.TooManyOpen);
			_stored.Should().BeNull();
		}

		[Test]
		public async Task An_edit_keeps_the_start_of_one_already_showing_and_passes_show_again_on()
		{
			_stored = Showing();
			var started = _stored.StartsOn;

			// The form sends the start back cut to the minute.
			var result = await _service.SaveAsync(Dept, Input(i => { i.DepartmentAnnouncementId = 41; i.StartsOn = started.AddSeconds(-20); i.ShowAgain = true; }), Actor);

			result.Success.Should().BeTrue();
			_stored.StartsOn.Should().Be(started);
			_repository.Verify(r => r.UpdateContentAsync(It.IsAny<DepartmentAnnouncement>(), true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_audits.Should().ContainSingle().Which.Type.Should().Be(AuditLogTypes.AnnouncementEdited);
		}

		[Test]
		public async Task A_push_still_waiting_to_go_out_is_not_counted_again_but_a_second_one_is()
		{
			_stored = Showing();
			_stored.SendPush = true;
			(await _service.SaveAsync(Dept, Input(i => { i.DepartmentAnnouncementId = 41; i.SendPush = true; }), Actor)).Success.Should().BeTrue();
			_limiter.Verify(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>()), Times.Never);

			_stored.PushedOn = DateTime.UtcNow;
			(await _service.SaveAsync(Dept, Input(i => { i.DepartmentAnnouncementId = 41; i.SendPush = true; }), Actor)).Success.Should().BeTrue();
			_limiter.Verify(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task One_that_ended_or_was_withdrawn_is_closed_for_good()
		{
			_stored = Showing();
			_stored.EndsOn = DateTime.UtcNow.AddMinutes(-1);
			(await _service.SaveAsync(Dept, Input(i => i.DepartmentAnnouncementId = 41), Actor)).Error.Should().Be(DepartmentAnnouncementErrors.Closed);
			(await _service.WithdrawAsync(Dept, 41, Actor)).Error.Should().Be(DepartmentAnnouncementErrors.Closed);
			(await _service.SaveAsync(Dept, Input(i => i.DepartmentAnnouncementId = 40), Actor)).Error.Should().Be(DepartmentAnnouncementErrors.NotFound);
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task Withdrawing_is_audited()
		{
			_stored = Showing();
			_repository.Setup(r => r.WithdrawAsync(Dept, 41, Chief, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			(await _service.WithdrawAsync(Dept, 41, Actor)).Success.Should().BeTrue();

			var audit = _audits.Should().ContainSingle().Which;
			audit.Type.Should().Be(AuditLogTypes.AnnouncementWithdrawn);
			audit.Before.Should().Contain("\"WithdrawnOn\":null");
			audit.After.Should().NotContain("\"WithdrawnOn\":null");
		}

		#endregion Publishing and editing

		#region Members

		[Test]
		public async Task A_member_sees_what_is_for_everyone_or_for_something_they_belong_to()
		{
			_repository.Setup(r => r.GetUnacknowledgedAsync(Dept, Medic, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncement>
			{
				Showing(), Showing(new ContentAudienceRule(ContentAudienceKinds.Group, "12")), Showing(new ContentAudienceRule(ContentAudienceKinds.Role, "3"))
			});
			_audience.Setup(a => a.GetMemberFactsAsync(Dept, Medic)).ReturnsAsync(new ContentAudienceMemberFacts { UserId = Medic, IsActive = true, GroupIds = { 12 } });

			(await _service.GetActiveForUserAsync(Dept, Medic)).Select(a => a.Audience[0].Kind).Should().Equal(0, 1);
		}

		[Test]
		public async Task What_a_member_belongs_to_is_not_read_when_everything_is_for_everyone()
		{
			Member(Medic, hidden: true);
			_repository.Setup(r => r.GetUnacknowledgedAsync(Dept, Medic, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncement> { Showing() });

			(await _service.GetActiveForUserAsync(Dept, Medic)).Should().ContainSingle("a hidden member is still in the department");
			_audience.VerifyNoOtherCalls();
		}

		[Test]
		public async Task A_former_member_sees_and_closes_nothing()
		{
			Member(Medic, deleted: true);
			_stored = Showing();

			(await _service.GetActiveForUserAsync(Dept, Medic)).Should().BeEmpty();
			(await _service.AcknowledgeAsync(Dept, Medic, 41, 1, null)).Should().BeFalse();
			_repository.VerifyNoOtherCalls();
		}

		[Test]
		public async Task A_late_acknowledgement_counts_with_the_time_the_member_closed_it()
		{
			_stored = Showing();
			_stored.WithdrawnOn = DateTime.UtcNow.AddMinutes(-5);
			var closed = DateTime.UtcNow.AddMinutes(-30);

			(await _service.AcknowledgeAsync(Dept, Medic, 41, 1, closed)).Should().BeTrue("it was offline, and an older revision was what it showed");

			_repository.Verify(r => r.AcknowledgeAsync(It.Is<DepartmentAnnouncementAck>(a => a.UserId == Medic && a.Revision == 1 && a.DepartmentId == Dept && a.AcknowledgedOn == closed), It.IsAny<CancellationToken>()));
		}

		[Test]
		public async Task A_wrong_device_clock_and_an_unknown_revision_are_not_believed()
		{
			_stored = Showing();
			foreach (var wrong in new[] { DateTime.UtcNow.AddDays(1), DateTime.UtcNow.AddYears(-3) })
				(await _service.AcknowledgeAsync(Dept, Medic, 41, 2, wrong)).Should().BeTrue();
			_repository.Verify(r => r.AcknowledgeAsync(It.Is<DepartmentAnnouncementAck>(a => a.AcknowledgedOn == a.ReceivedOn), It.IsAny<CancellationToken>()), Times.Exactly(2));

			(await _service.AcknowledgeAsync(Dept, Medic, 41, 3, null)).Should().BeFalse();
			(await _service.AcknowledgeAsync(Dept, Medic, 41, 0, null)).Should().BeFalse();
			(await _service.AcknowledgeAsync(Dept, Medic, 40, 1, null)).Should().BeFalse();
			_repository.Verify(r => r.AcknowledgeAsync(It.IsAny<DepartmentAnnouncementAck>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task Receipts_name_who_closed_it_and_who_has_not()
		{
			_stored = Showing();
			_repository.Setup(r => r.GetAcksAsync(Dept, 41, 2, It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncementAck> { new DepartmentAnnouncementAck { UserId = "MEDIC", Revision = 2, AcknowledgedOn = DateTime.UtcNow } });
			_audience.Setup(a => a.ResolveAsync(Dept, It.IsAny<IEnumerable<IContentAudienceRule>>()))
				.ReturnsAsync(new ContentAudienceResolution { MemberUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Medic, "z", "a" } });
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = Medic, FirstName = "Mia", LastName = "Medic" }, new PersonName { UserId = "z", FirstName = "Abe", LastName = "Able" }, new PersonName { UserId = "a", FirstName = "Zoe", LastName = "Zed" }
			});

			var receipts = await _service.GetReceiptsAsync(Dept, Chief, 41);

			receipts.Acknowledged.Should().ContainSingle().Which.Name.Should().Contain("Mia");
			receipts.Waiting.Select(w => w.UserId).Should().Equal("z", "a");
		}

		#endregion Members

		#region Push

		private void Due(bool claimed = true)
		{
			_stored = Showing();
			_stored.Body = "One\n" + new string('x', 400);
			_repository.Setup(r => r.GetPushDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncement> { _stored });
			_repository.Setup(r => r.TryClaimPushAsync(41, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(claimed);
			_repository.Setup(r => r.GetAcksAsync(Dept, 41, 2, It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncementAck> { new DepartmentAnnouncementAck { UserId = "CLOSED" } });
			_audience.Setup(a => a.ResolveAsync(Dept, It.IsAny<IEnumerable<IContentAudienceRule>>()))
				.ReturnsAsync(new ContentAudienceResolution { MemberUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Medic, "closed", "driver" } });
		}

		[Test]
		public async Task The_push_is_an_ordinary_notification_to_members_who_have_not_closed_it()
		{
			Due();
			var sent = new List<(string UserId, StandardPushMessage Message)>();
			_push.Setup(p => p.PushNotification(It.IsAny<StandardPushMessage>(), It.IsAny<string>(), It.IsAny<UserProfile>()))
				.Callback((StandardPushMessage m, string u, UserProfile _) => sent.Add((u, m)))
				// One member's failure does not stop the others.
				.Returns((StandardPushMessage _, string u, UserProfile __) => u == Medic ? throw new InvalidOperationException("push") : Task.FromResult(true));

			(await _service.SendDuePushesAsync(DateTime.UtcNow)).Should().Be(1);

			sent.Select(s => s.UserId).Should().BeEquivalentTo(Medic, "driver");
			sent.Should().OnlyContain(s => s.Message.Id == "NDA:41" && !s.Message.Critical && s.Message.DepartmentCode == "ABCD" && s.Message.SubTitle.Length <= 180 && s.Message.SubTitle.StartsWith("One x"));
		}

		[Test]
		public async Task A_push_another_worker_claimed_is_not_sent()
		{
			Due(claimed: false);

			(await _service.SendDuePushesAsync(DateTime.UtcNow)).Should().Be(0);

			_push.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Nothing_is_sent_from_an_installation_that_does_not_broadcast()
		{
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = true;
			Due();

			await _service.SendDuePushesAsync(DateTime.UtcNow);

			_push.VerifyNoOtherCalls();
		}

		[Test]
		public async Task The_worker_reports_what_it_pushed_and_survives_a_failure()
		{
			var service = new Mock<IDepartmentAnnouncementsService>();
			service.SetupSequence(s => s.SendDuePushesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(2).ReturnsAsync(0).ThrowsAsync(new InvalidOperationException("database"));

			(await DepartmentAnnouncementsLogic.Process(service.Object, DateTime.UtcNow, CancellationToken.None)).Should().Be(Tuple.Create(true, "2 pushed"));
			(await DepartmentAnnouncementsLogic.Process(service.Object, DateTime.UtcNow, CancellationToken.None)).Should().Be(Tuple.Create(true, ""));
			(await DepartmentAnnouncementsLogic.Process(service.Object, DateTime.UtcNow, CancellationToken.None)).Should().Be(Tuple.Create(false, "database"));
		}

		#endregion Push
	}
}
