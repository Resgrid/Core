using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.EmailProvider;
using Resgrid.Services;
using Resgrid.Tests.Services.CommunicationServiceTests;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Calendar RSVP from email: the signed Yes / No / Maybe links, the email wording, the anonymous page service that
	/// records the answer and sends the confirmation (with the event as an .ics file), and the notification routing
	/// that sends the button email in place of the plain "Reply YES or NO" email.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CalendarRsvpEmailTests
	{
		private const string UserId = "3f6b1f2a-5c3e-4b6f-9a51-0d6e2c7a9b10";
		private string _previousPassphrase;
		private string _previousBaseUrl;

		[SetUp]
		public void SetUp()
		{
			_previousPassphrase = SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			_previousBaseUrl = SystemBehaviorConfig.ResgridBaseUrl;
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "rsvp-test";
			SystemBehaviorConfig.ResgridBaseUrl = "https://app.resgrid.test";
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = _previousPassphrase;
			SystemBehaviorConfig.ResgridBaseUrl = _previousBaseUrl;
		}

		private static CalendarItem Event(int id = 42, int hoursFromNow = 24, string title = "Training Night", string location = "Station 1")
		{
			var start = DateTime.UtcNow.AddHours(hoursFromNow);
			return new CalendarItem
			{
				CalendarItemId = id,
				DepartmentId = 7,
				Title = title,
				Location = location,
				Start = start,
				End = start.AddHours(2),
				SignupType = (int)CalendarItemSignupTypes.RSVP
			};
		}

		// ── Links ────────────────────────────────────────────────────────────────────

		[Test]
		public void the_shipped_sample_passphrase_disables_rsvp_links()
		{
			var item = Event();
			var token = CalendarRsvpLinks.CreateToken(item, UserId);
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "NvM28Q8EJejQSdxS";

			CalendarRsvpLinks.CreateToken(item, UserId).Should().BeNull();
			CalendarRsvpLinks.TryRead(token, out _, out _).Should().BeFalse();
		}

		[Test]
		public void an_all_day_rsvp_attachment_keeps_the_departments_calendar_dates()
		{
			var item = Event();
			item.IsAllDay = true;
			item.Start = new DateTime(2026, 12, 10, 5, 0, 0, DateTimeKind.Utc);
			item.End = new DateTime(2026, 12, 11, 4, 59, 59, DateTimeKind.Utc);
			var export = new CalendarExportService(Mock.Of<ICalendarService>(), Mock.Of<IDepartmentsService>());

			var ics = export.GenerateICalForMember(item, new Department { TimeZone = "Eastern Standard Time" });

			ics.Should().Contain("DTSTART;VALUE=DATE:20261210").And.Contain("DTEND;VALUE=DATE:20261211");
		}

		[Test]
		public async Task Invitation_and_confirmation_subjects_normalize_newlines_without_changing_email_content()
		{
			const string title = "Training\r\nStation 1\nEngine 5";
			const string address = "member@example.test";
			var sent = new List<Email>();
			var sender = new Mock<IEmailSender>();
			sender.Setup(s => s.Send(It.IsAny<Email>())).Callback<Email>(sent.Add).ReturnsAsync(true);
			var provider = new PostmarkTemplateProvider(sender.Object);

			(await provider.SendCalendarRsvpMail(address, new CalendarRsvpEmailContent
			{
				Subject = title, TextBody = title, YesUrl = "https://example.test/yes", NoUrl = "https://example.test/no", MaybeUrl = "https://example.test/maybe"
			})).Should().BeTrue();
			(await provider.SendCalendarRsvpConfirmationMail(address, new CalendarRsvpConfirmationEmailContent
			{
				Subject = title, TextBody = title
			})).Should().BeTrue();

			sent.Should().HaveCount(2).And.OnlyContain(email => email.Subject == "Training Station 1 Engine 5" && email.TextBody == title);
		}

		[Test]
		public void a_token_reads_back_as_the_item_and_member_it_was_made_for()
		{
			var token = CalendarRsvpLinks.CreateToken(Event(), UserId);

			CalendarRsvpLinks.TryRead(token, out var itemId, out var userId).Should().BeTrue();
			itemId.Should().Be(42);
			userId.Should().Be(UserId);
		}

		[Test]
		public void a_token_with_another_member_or_item_swapped_in_is_refused()
		{
			var parts = CalendarRsvpLinks.CreateToken(Event(), UserId).Split('.');

			var otherMember = string.Join(".", parts[0], "9d2c0a51-0000-4000-8000-000000000001", parts[2], parts[3]);
			var otherItem = string.Join(".", "43", parts[1], parts[2], parts[3]);
			var longerLife = string.Join(".", parts[0], parts[1], (long.Parse(parts[2]) + 86400).ToString(), parts[3]);

			CalendarRsvpLinks.TryRead(otherMember, out _, out _).Should().BeFalse();
			CalendarRsvpLinks.TryRead(otherItem, out _, out _).Should().BeFalse();
			CalendarRsvpLinks.TryRead(longerLife, out _, out _).Should().BeFalse();
			CalendarRsvpLinks.TryRead("garbage", out _, out _).Should().BeFalse();
			CalendarRsvpLinks.TryRead(null, out _, out _).Should().BeFalse();
		}

		[Test]
		public void a_token_expires_when_the_event_ends()
		{
			var item = Event();
			var token = CalendarRsvpLinks.CreateToken(item, UserId);

			CalendarRsvpLinks.TryRead(token, out _, out _, item.End.AddMinutes(-1)).Should().BeTrue();
			CalendarRsvpLinks.TryRead(token, out _, out _, item.End.AddMinutes(1)).Should().BeFalse();
		}

		[Test]
		public void no_token_is_made_for_an_event_that_is_over_or_without_a_passphrase()
		{
			CalendarRsvpLinks.CreateToken(Event(hoursFromNow: -5), UserId).Should().BeNull();

			var token = CalendarRsvpLinks.CreateToken(Event(), UserId);
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = " ";

			CalendarRsvpLinks.CreateToken(Event(), UserId).Should().BeNull();
			CalendarRsvpLinks.TryRead(token, out _, out _).Should().BeFalse("without the passphrase the signing key is public");
		}

		[Test]
		public void the_button_links_go_to_the_public_rsvp_page()
		{
			var url = CalendarRsvpLinks.BuildUrl("42.abc.1.sig", CalendarRsvpChoices.Maybe);

			url.Should().Be("https://app.resgrid.test/public/calendar/rsvp?t=42.abc.1.sig&r=maybe");
		}

		[TestCase("yes", CalendarRsvpChoices.Yes, (int)CalendarItemAttendeeTypes.RSVP)]
		[TestCase("NO", CalendarRsvpChoices.No, (int)CalendarItemAttendeeTypes.NotAttending)]
		[TestCase(" Maybe ", CalendarRsvpChoices.Maybe, (int)CalendarItemAttendeeTypes.Optional)]
		public void choices_map_to_the_attendee_types_the_text_rsvp_uses(string value, CalendarRsvpChoices expected, int attendeeType)
		{
			CalendarRsvpChoiceMapping.TryParse(value, out var choice).Should().BeTrue();
			choice.Should().Be(expected);
			choice.ToAttendeeType().Should().Be(attendeeType);
			CalendarRsvpChoiceMapping.FromAttendeeType(attendeeType).Should().Be(expected);
		}

		// ── Email wording ────────────────────────────────────────────────────────────

		[Test]
		public void the_rsvp_email_drops_the_reply_line_and_carries_three_links()
		{
			var item = Event();
			var token = CalendarRsvpLinks.CreateToken(item, UserId);

			var content = CalendarRsvpEmailComposer.BuildRsvpContent(item, "Upcoming: Training Night",
				"on 12/10/2026 - 7:00 PM at Station 1" + CalendarRsvpLinks.TextReplySuffix, "Springfield Fire", token);

			content.Intro.Should().Be("on 12/10/2026 - 7:00 PM at Station 1");
			content.Heading.Should().Be("Upcoming: Training Night");
			content.Subject.Should().Be("RSVP: Training Night");
			content.YesUrl.Should().EndWith("&r=yes");
			content.NoUrl.Should().EndWith("&r=no");
			content.MaybeUrl.Should().EndWith("&r=maybe");
			content.TextBody.Should().Contain(content.YesUrl).And.Contain(content.NoUrl).And.Contain(content.MaybeUrl);
			content.TextBody.Should().NotContain("Reply YES");
		}

		[Test]
		public void a_protected_title_and_location_never_reach_the_email()
		{
			var item = Event(title: ProtectedDataEnvelope.RedactionValue, location: ProtectedDataEnvelope.RedactionValue);

			var content = CalendarRsvpEmailComposer.BuildConfirmationContent(item, CalendarRsvpChoices.Yes, null, "BEGIN:VCALENDAR");

			content.Subject.Should().NotContain(ProtectedDataEnvelope.RedactionValue);
			content.When.Should().NotContain(" at ");
			CalendarRsvpEmailComposer.SafeLocation(item).Should().BeNull();
		}

		[Test]
		public void the_confirmation_attaches_the_event_only_when_given_one()
		{
			var item = Event();

			var yes = CalendarRsvpEmailComposer.BuildConfirmationContent(item, CalendarRsvpChoices.Yes, new Department { Name = "Springfield Fire" }, "BEGIN:VCALENDAR");
			var no = CalendarRsvpEmailComposer.BuildConfirmationContent(item, CalendarRsvpChoices.No, null, null);

			yes.ICal.Should().Be("BEGIN:VCALENDAR");
			yes.ICalFileName.Should().Be("resgrid-event-42.ics");
			yes.Subject.Should().Be("You're going: Training Night");
			yes.When.Should().EndWith(" at Station 1");
			yes.ViewUrl.Should().Be("https://app.resgrid.test/User/Calendar/View?calendarItemId=42");
			no.ICal.Should().BeNull();
			no.Subject.Should().Be("Not attending: Training Night");
		}

		[Test]
		public void the_member_ics_file_carries_no_attendee_list()
		{
			var item = Event();
			item.Attendees = new List<CalendarItemAttendee> { new CalendarItemAttendee { UserId = "someone-else" } };
			var export = new CalendarExportService(Mock.Of<ICalendarService>(), Mock.Of<IDepartmentsService>());

			var ics = export.GenerateICalForMember(item);

			ics.Should().Contain("BEGIN:VEVENT").And.Contain("Training Night");
			ics.Should().NotContain("ATTENDEE").And.NotContain("someone-else");
		}

		// ── The page service ─────────────────────────────────────────────────────────

		private Mock<ICalendarService> _calendar;
		private Mock<IDepartmentsService> _departments;
		private Mock<IEmailService> _email;
		private Mock<ICalendarExportService> _export;

		private CalendarRsvpLinkService Service(CalendarItem item, CalendarItemAttendee existing = null, bool member = true)
		{
			_calendar = new Mock<ICalendarService>();
			_departments = new Mock<IDepartmentsService>();
			_email = new Mock<IEmailService>();
			_export = new Mock<ICalendarExportService>();

			_calendar.Setup(x => x.GetCalendarItemByIdAsync(item.CalendarItemId)).ReturnsAsync(item);
			_calendar.Setup(x => x.GetCalendarItemAttendeeByUserAsync(item.CalendarItemId, UserId)).ReturnsAsync(existing);
			_departments.Setup(x => x.GetActiveMemberUserIdsAsync(item.DepartmentId)).ReturnsAsync(
				new HashSet<string>(member ? new[] { UserId } : Array.Empty<string>(), StringComparer.OrdinalIgnoreCase));
			_departments.Setup(x => x.GetDepartmentByIdAsync(item.DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = item.DepartmentId, Name = "Springfield Fire" });
			_export.Setup(x => x.GenerateICalForMember(item, It.IsAny<Department>())).Returns("BEGIN:VCALENDAR");
			_email.Setup(x => x.SendCalendarRsvpConfirmationEmailAsync(UserId, item, It.IsAny<CalendarRsvpChoices>(), It.IsAny<string>(), null)).ReturnsAsync(true);

			return new CalendarRsvpLinkService(_calendar.Object, _departments.Object, _email.Object, _export.Object);
		}

		[Test]
		public async Task opening_the_link_records_nothing()
		{
			var item = Event();
			var service = Service(item);

			var page = await service.GetPageAsync(CalendarRsvpLinks.CreateToken(item, UserId), CalendarRsvpChoices.Yes);

			page.Available.Should().BeTrue();
			page.Title.Should().Be("Training Night");
			page.DepartmentName.Should().Be("Springfield Fire");
			page.Recorded.Should().BeFalse();
			_calendar.Verify(x => x.SignupForEvent(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			_email.VerifyNoOtherCalls();
		}

		[Test]
		public async Task answering_yes_records_the_rsvp_and_emails_the_event()
		{
			var item = Event();
			var service = Service(item);

			var page = await service.RespondAsync(CalendarRsvpLinks.CreateToken(item, UserId), CalendarRsvpChoices.Yes);

			page.Recorded.Should().BeTrue();
			page.ConfirmationEmailSent.Should().BeTrue();
			_calendar.Verify(x => x.SignupForEvent(42, UserId, "Yes", (int)CalendarItemAttendeeTypes.RSVP, It.IsAny<CancellationToken>()), Times.Once);
			_email.Verify(x => x.SendCalendarRsvpConfirmationEmailAsync(UserId, item, CalendarRsvpChoices.Yes, "BEGIN:VCALENDAR", null), Times.Once);
		}

		[Test]
		public async Task answering_no_records_not_attending_and_attaches_nothing()
		{
			var item = Event();
			var service = Service(item);

			await service.RespondAsync(CalendarRsvpLinks.CreateToken(item, UserId), CalendarRsvpChoices.No);

			_calendar.Verify(x => x.SignupForEvent(42, UserId, "No", (int)CalendarItemAttendeeTypes.NotAttending, It.IsAny<CancellationToken>()), Times.Once);
			_email.Verify(x => x.SendCalendarRsvpConfirmationEmailAsync(UserId, item, CalendarRsvpChoices.No, null, null), Times.Once);
			_export.Verify(x => x.GenerateICalForMember(It.IsAny<CalendarItem>(), It.IsAny<Department>()), Times.Never);
		}

		[Test]
		public async Task answering_again_with_the_same_answer_changes_nothing_and_sends_no_email()
		{
			var item = Event();
			var service = Service(item, new CalendarItemAttendee { AttendeeType = (int)CalendarItemAttendeeTypes.Optional });

			var page = await service.RespondAsync(CalendarRsvpLinks.CreateToken(item, UserId), CalendarRsvpChoices.Maybe);

			page.Recorded.Should().BeTrue();
			_calendar.Verify(x => x.SignupForEvent(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			_email.VerifyNoOtherCalls();
		}

		[Test]
		public async Task a_failed_confirmation_email_still_records_the_answer()
		{
			var item = Event();
			var service = Service(item);
			_email.Setup(x => x.SendCalendarRsvpConfirmationEmailAsync(UserId, item, It.IsAny<CalendarRsvpChoices>(), It.IsAny<string>(), null))
				.ThrowsAsync(new InvalidOperationException("provider down"));

			var page = await service.RespondAsync(CalendarRsvpLinks.CreateToken(item, UserId), CalendarRsvpChoices.Yes);

			page.Recorded.Should().BeTrue();
			page.ConfirmationEmailSent.Should().BeFalse();
			_calendar.Verify(x => x.SignupForEvent(42, UserId, "Yes", (int)CalendarItemAttendeeTypes.RSVP, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task a_removed_member_or_an_event_no_longer_taking_rsvps_cannot_answer()
		{
			var item = Event();
			var token = CalendarRsvpLinks.CreateToken(item, UserId);

			var removed = await Service(item, member: false).RespondAsync(token, CalendarRsvpChoices.Yes);
			removed.Available.Should().BeFalse();
			removed.UnavailableReason.Should().Be(CalendarRsvpPageModel.ReasonNotMember);
			_calendar.Verify(x => x.SignupForEvent(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

			item.SignupType = (int)CalendarItemSignupTypes.None;
			var notRsvp = await Service(item).RespondAsync(token, CalendarRsvpChoices.Yes);
			notRsvp.UnavailableReason.Should().Be(CalendarRsvpPageModel.ReasonNotRsvp);

			var invalid = await Service(Event()).RespondAsync("42.x.1.bad", CalendarRsvpChoices.Yes);
			invalid.UnavailableReason.Should().Be(CalendarRsvpPageModel.ReasonInvalid);
		}
	}

	[TestFixture]
	[NonParallelizable]
	public class when_sending_calendar_rsvp_notifications : with_the_communication_service
	{
		[Test]
		public async Task the_email_gets_the_buttons_and_the_text_keeps_the_reply_line()
		{
			var profile = new UserProfile { UserId = "user-1", SendNotificationSms = true, SendNotificationEmail = true, MobileNumberVerified = true, EmailVerified = true };
			var item = new CalendarItem { CalendarItemId = 42, DepartmentId = 1, SignupType = (int)CalendarItemSignupTypes.RSVP };
			var message = "on 12/10/2026 - 7:00 PM" + CalendarRsvpLinks.TextReplySuffix;

			await _communicationService.SendCalendarRsvpNotificationAsync(item, profile.UserId, message, null, null, "Upcoming: Training", profile);

			_smsServiceMock.Verify(x => x.SendNotificationAsync(profile.UserId, 1, "Upcoming: Training " + message, null, profile), Times.Once);
			_emailServiceMock.Verify(x => x.SendCalendarRsvpEmailAsync(profile.UserId, item, "Upcoming: Training", message, false, profile), Times.Once);
			_emailServiceMock.Verify(x => x.SendNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<UserProfile>()), Times.Never);
		}

		[Test]
		public async Task a_new_event_notice_uses_the_calendar_rsvp_email()
		{
			var profile = new UserProfile { UserId = "user-1", SendNotificationEmail = true, EmailVerified = true };
			var item = new CalendarItem { CalendarItemId = 42, DepartmentId = 1, SignupType = (int)CalendarItemSignupTypes.RSVP };

			await _communicationService.SendCalendarRsvpAsync(item, profile.UserId, "on 12/10/2026", null, "New: Training", profile);

			_emailServiceMock.Verify(x => x.SendCalendarRsvpEmailAsync(profile.UserId, item, "New: Training", "on 12/10/2026", true, profile), Times.Once);
			_emailServiceMock.Verify(x => x.SendCalendarAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<UserProfile>()), Times.Never);
		}
	}
}
