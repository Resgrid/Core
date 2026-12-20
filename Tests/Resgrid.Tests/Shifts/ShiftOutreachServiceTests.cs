using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Messaging;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM5 outreach (shifts plan §4.10): offers and recalls reach members by push, SMS, voice and email in their language, skip the
	/// channels a member turned off or cannot be reached on, tag pushes with the "VO:"/"RC:" answer codes, send an emergency recall on the
	/// critical path, and read the month's SMS and voice use and the quiet hours in the department's time zone.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class ShiftOutreachServiceTests
	{
		private const int DepartmentId = 7;
		private const string UserId = "member-1";
		private const string Token = "0123456789abcdef0123456789abcdef";

		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IDepartmentsService> _departments;
		private Mock<IUserProfileService> _profiles;
		private Mock<IUsersService> _users;
		private Mock<IVacancyCampaignsRepository> _campaigns;
		private Mock<IVacancyOffersRepository> _offers;
		private Mock<IStaffingVacanciesRepository> _vacancies;
		private Mock<IRecallsRepository> _recalls;
		private Mock<IRecallResponsesRepository> _responses;
		private Mock<IShiftsRepository> _shifts;
		private Mock<IShiftPositionsRepository> _positions;
		private Mock<IPersonnelRolesRepository> _roles;
		private Mock<IPushService> _push;
		private Mock<ISmsService> _sms;
		private Mock<IOutboundVoiceProvider> _voice;
		private Mock<IEmailSender> _email;
		private Mock<IPhoneNumberProcesserProvider> _phones;
		private Department _department;
		private UserProfile _profile;
		private readonly List<StandardPushMessage> _pushes = new();
		private readonly List<string> _texts = new();
		private readonly List<MailMessage> _mails = new();
		private bool _doNotBroadcast;
		private ShiftOutreachService _service;

		[SetUp]
		public void SetUp()
		{
			_doNotBroadcast = SystemBehaviorConfig.DoNotBroadcast;
			SystemBehaviorConfig.DoNotBroadcast = false;
			_pushes.Clear();
			_texts.Clear();
			_mails.Clear();

			_department = new Department { DepartmentId = DepartmentId, Code = "ABCD", TimeZone = "Eastern Standard Time", Use24HourTime = false };
			_profile = new UserProfile
			{
				UserId = UserId, FirstName = "Sam", Language = "en", MembershipEmail = "sam@example.test",
				SendNotificationPush = true, SendNotificationSms = true, SendNotificationEmail = true,
				MobileNumber = "+15555550100", MobileNumberVerified = true, EmailVerified = true
			};

			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetVacancyDeliveryPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new VacancyDeliveryPolicy());
			_settings.Setup(s => s.GetTextToCallNumberForDepartmentAsync(DepartmentId)).ReturnsAsync("+15555550199");
			_settings.Setup(s => s.GetTtsLanguageForDepartmentAsync(DepartmentId)).ReturnsAsync("en-us");
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _department);
			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetProfileByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(() => _profile);
			_users = new Mock<IUsersService>();
			_campaigns = new Mock<IVacancyCampaignsRepository>();
			_offers = new Mock<IVacancyOffersRepository>();
			_vacancies = new Mock<IStaffingVacanciesRepository>();
			_recalls = new Mock<IRecallsRepository>();
			_responses = new Mock<IRecallResponsesRepository>();
			_shifts = new Mock<IShiftsRepository>();
			_positions = new Mock<IShiftPositionsRepository>();
			_roles = new Mock<IPersonnelRolesRepository>();
			_push = new Mock<IPushService>();
			_push.Setup(p => p.PushNotification(It.IsAny<StandardPushMessage>(), UserId, It.IsAny<UserProfile>()))
				.Callback((StandardPushMessage m, string _, UserProfile __) => _pushes.Add(m)).ReturnsAsync(true);
			_sms = new Mock<ISmsService>();
			_sms.Setup(s => s.SendCommunicationTestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), DepartmentId))
				.Callback((string _, string body, string __, MobileCarriers ___, int ____) => _texts.Add(body)).ReturnsAsync(true);
			_voice = new Mock<IOutboundVoiceProvider>();
			_voice.Setup(v => v.SendShiftOfferCallAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			_voice.Setup(v => v.SendRecallCallAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			_email = new Mock<IEmailSender>();
			_email.Setup(e => e.SendEmail(It.IsAny<MailMessage>())).Callback((MailMessage m) => _mails.Add(m)).ReturnsAsync(true);
			_phones = new Mock<IPhoneNumberProcesserProvider>();
			_phones.Setup(p => p.Process(It.IsAny<string>(), It.IsAny<string>()))
				.Returns((string number, string _) => new PhoneNumberResult { IsValid = true, InternationalNumber = number });

			_service = new ShiftOutreachService(_settings.Object, _departments.Object, _profiles.Object, _users.Object, _campaigns.Object, _offers.Object,
				_vacancies.Object, _recalls.Object, _responses.Object, _shifts.Object, _positions.Object, _roles.Object, _push.Object, _sms.Object,
				_voice.Object, _email.Object, _phones.Object);
		}

		[TearDown]
		public void TearDown() => SystemBehaviorConfig.DoNotBroadcast = _doNotBroadcast;

		private static OutreachRequest Offer(int channels) => new()
		{
			DepartmentId = DepartmentId, UserId = UserId, Kind = OutreachKinds.VacancyOffer, Channels = channels, Token = Token,
			StartsOnUtc = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc),
			ExpiresOnUtc = new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc), ShiftName = "A Shift", SeatName = "Engineer"
		};

		private static OutreachRequest Recall(int channels, string message = "Structure fire, all hands.") => new()
		{
			DepartmentId = DepartmentId, UserId = UserId, Kind = OutreachKinds.EmergencyRecall, Channels = channels, Token = Token, Critical = true,
			Message = message, ReportTo = "Station 1"
		};

		private const int All = (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email);

		// ---- SendAsync ----

		[Test]
		public async Task Offer_GoesByPushSmsAndEmail_WithTheOfferCode()
		{
			var result = await _service.SendAsync(Offer(All));

			result.Pushes.Should().Be(1);
			result.Sms.Should().Be(1);
			result.Emails.Should().Be(1);
			result.VoiceCalls.Should().Be(0, "calls by voice are off on this profile");
			result.ChannelsDelivered.Should().Be((int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email));

			_pushes.Single().Id.Should().Be("VO:" + Token);
			_pushes.Single().Critical.Should().BeFalse();
			_pushes.Single().DepartmentCode.Should().Be("ABCD");
			_texts.Single().Should().Contain("Reply YES to take it, NO to pass").And.Contain("A Shift, Engineer");
			_texts.Single().Length.Should().BeLessThanOrEqualTo(ShiftOutreachText.SmsLength);
			_mails.Single().Body.Should().Contain("/User/ShiftCallbacks/MyOffers").And.NotContain(Token);
			_mails.Single().IsBodyHtml.Should().BeFalse();
		}

		[Test]
		public async Task Offer_TimesAreInTheDepartmentZone()
		{
			await _service.SendAsync(Offer((int)OutreachChannels.Sms));

			// 12:00 UTC is 7:00 AM in New York on 8 December.
			_texts.Single().Should().Contain("Tue Dec 8 7:00 AM-7:00 PM").And.Contain("Open until Tue Dec 8 6:00 AM");
		}

		[Test]
		public async Task OptedOutSms_AndPushOff_AreSkipped()
		{
			// A STOP reply turns every SMS opt-in off; push is off on the profile.
			_profile.SendNotificationSms = false;
			_profile.SendSms = false;
			_profile.SendNotificationPush = false;

			var result = await _service.SendAsync(Offer(All));

			result.Sms.Should().Be(0);
			result.Pushes.Should().Be(0);
			result.Emails.Should().Be(1);
			_sms.Verify(s => s.SendCommunicationTestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>()), Times.Never);
			_push.Verify(p => p.PushNotification(It.IsAny<StandardPushMessage>(), It.IsAny<string>(), It.IsAny<UserProfile>()), Times.Never);
		}

		[TestCase(null)]
		[TestCase(false)]
		public async Task UnverifiedMobile_GetsNoText(bool? verified)
		{
			_profile.MobileNumberVerified = verified;

			var result = await _service.SendAsync(Offer((int)OutreachChannels.Sms));

			result.Delivered.Should().BeFalse();
			_texts.Should().BeEmpty();
		}

		[Test]
		public async Task ChannelsNotAskedFor_AreNotUsed()
		{
			var result = await _service.SendAsync(Offer((int)OutreachChannels.Push));

			result.ChannelsDelivered.Should().Be((int)OutreachChannels.Push);
			_texts.Should().BeEmpty();
			_mails.Should().BeEmpty();
		}

		[Test]
		public async Task EmergencyRecall_UsesTheCriticalPath_EvenWithOnlyCallPushOn()
		{
			_profile.SendNotificationPush = false;
			_profile.SendPush = true;

			var result = await _service.SendAsync(Recall((int)OutreachChannels.Push));

			result.Pushes.Should().Be(1);
			_pushes.Single().Critical.Should().BeTrue();
			_pushes.Single().Id.Should().Be("RC:" + Token);
		}

		[Test]
		public async Task DeploymentPoll_IsNotCritical()
		{
			var request = Recall((int)OutreachChannels.Push);
			request.Kind = OutreachKinds.DeploymentPoll;
			request.Critical = false;

			await _service.SendAsync(request);

			_pushes.Single().Critical.Should().BeFalse();
			_pushes.Single().Id.Should().Be("RC:" + Token);
		}

		[Test]
		public async Task RecallText_FitsOneSegment_AndAsksForMinutes()
		{
			await _service.SendAsync(Recall((int)OutreachChannels.Sms, new string('x', 300)));

			_texts.Single().Length.Should().BeLessThanOrEqualTo(ShiftOutreachText.SmsLength);
			_texts.Single().Should().StartWith("Resgrid RECALL:").And.EndWith("Reply YES (and minutes) if coming, NO if not.");
		}

		[Test]
		public async Task Voice_CallsTheVerifiedNumberWithTheToken()
		{
			_profile.VoiceForCall = true;
			_profile.VoiceCallMobile = true;

			var offer = await _service.SendAsync(Offer((int)OutreachChannels.Voice));
			var recall = await _service.SendAsync(Recall((int)OutreachChannels.Voice));

			offer.VoiceCalls.Should().Be(1);
			recall.VoiceCalls.Should().Be(1);
			_voice.Verify(v => v.SendShiftOfferCallAsync("+15555550100", Token), Times.Once);
			_voice.Verify(v => v.SendRecallCallAsync("+15555550100", Token), Times.Once);
		}

		[Test]
		public async Task Voice_ToAnUnverifiedHomeNumber_IsSkipped()
		{
			_profile.VoiceForCall = true;
			_profile.VoiceCallMobile = false;
			_profile.VoiceCallHome = true;
			_profile.HomeNumber = "+15555550111";
			_profile.HomeNumberVerified = false;

			var result = await _service.SendAsync(Recall((int)OutreachChannels.Voice));

			result.VoiceCalls.Should().Be(0);
			_voice.Verify(v => v.SendRecallCallAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task DeliveryFailure_IsNotThrown_AndLeftOutOfTheResult()
		{
			_sms.Setup(s => s.SendCommunicationTestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>()))
				.ThrowsAsync(new InvalidOperationException("provider down"));

			var result = await _service.SendAsync(Offer((int)(OutreachChannels.Push | OutreachChannels.Sms)));

			result.Sms.Should().Be(0);
			result.Pushes.Should().Be(1);
			result.ChannelsDelivered.Should().Be((int)OutreachChannels.Push);
		}

		[Test]
		public async Task DoNotBroadcast_SendsNothing()
		{
			SystemBehaviorConfig.DoNotBroadcast = true;

			var result = await _service.SendAsync(Offer(All));

			result.Delivered.Should().BeFalse();
			_pushes.Should().BeEmpty();
		}

		[Test]
		public async Task MemberLanguage_IsUsed()
		{
			_profile.Language = "de";

			await _service.SendAsync(Offer((int)(OutreachChannels.Push | OutreachChannels.Sms)));

			_pushes.Single().Title.Should().Be(ShiftOutreachText.Text("PushOfferTitle", "de"));
			_texts.Single().Should().Contain("JA").And.Contain("offene Schicht");
		}

		[Test]
		public async Task OfferOutcome_SaysWhetherTheMemberWon_AndPlacesNoCall()
		{
			_profile.VoiceForCall = true;
			_profile.VoiceCallMobile = true;
			var request = Offer(All);
			request.Kind = OutreachKinds.OfferOutcome;
			request.Won = true;

			var result = await _service.SendAsync(request);

			result.VoiceCalls.Should().Be(0);
			_texts.Single().Should().Contain("is yours");
			_pushes.Single().Title.Should().Be("Shift confirmed");
		}

		// ---- reachability ----

		[Test]
		public void Reachable_CountsVerifiedOptedInChannels_PerKind()
		{
			var profile = new UserProfile
			{
				SendPush = true, SendSms = true, SendEmail = true, MobileNumber = "+15555550100", MobileNumberVerified = true, EmailVerified = true
			};

			ShiftOutreachService.ReachableChannels(profile, "a@b.test", OutreachKinds.VacancyOffer).Should().Be(0,
				"offers use the notification opt-ins, which are all off");
			ShiftOutreachService.ReachableChannels(profile, "a@b.test", OutreachKinds.EmergencyRecall).Should().Be(
				(int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email), "a recall also counts the call opt-ins");
		}

		[Test]
		public void Reachable_LeavesOutAnEmailThatWasNeverVerified()
		{
			var profile = new UserProfile
			{
				SendPush = true, SendSms = true, SendEmail = true, MobileNumber = "+15555550100", MobileNumberVerified = true, EmailVerified = null
			};

			ShiftOutreachService.ReachableChannels(profile, "a@b.test", OutreachKinds.EmergencyRecall).Should().Be(
				(int)(OutreachChannels.Push | OutreachChannels.Sms), "an address nobody verified gets no recall email");
		}

		[Test]
		public async Task GetReachableChannels_ReadsTheProfile()
		{
			(await _service.GetReachableChannelsAsync(DepartmentId, UserId)).Should()
				.Be((int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email));
		}

		// ---- budget ----

		[Test]
		public void MonthStart_IsTheDepartmentLocalMonth()
		{
			// 03:00 UTC on 1 December is still 30 November (22:00) in New York: the month began 1 November 00:00 EDT (04:00 UTC).
			ShiftOutreachService.MonthStartUtc(new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc), _department)
				.Should().Be(new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc));
			// 06:00 UTC on 1 December is 01:00 EST: the month began 1 December 00:00 EST (05:00 UTC).
			ShiftOutreachService.MonthStartUtc(new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc), _department)
				.Should().Be(new DateTime(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public async Task Budget_SumsCampaignAndRecallUseSinceTheLocalMonthStart()
		{
			var since = new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc);
			_campaigns.Setup(c => c.GetUsageSinceAsync(DepartmentId, since)).ReturnsAsync((12, 3));
			_recalls.Setup(r => r.GetUsageSinceAsync(DepartmentId, since)).ReturnsAsync((5, 2));

			var budget = await _service.GetBudgetAsync(DepartmentId, new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc));

			budget.MonthlySmsUsed.Should().Be(17);
			budget.MonthlyVoiceUsed.Should().Be(5);
			budget.MonthlySmsRemaining.Should().Be(483);
			budget.QuietNow.Should().BeTrue("22:00 local is inside the default 22:00-07:00 quiet hours");
		}

		[TestCase(4, 30, true)]   // 23:30 local
		[TestCase(11, 30, true)]  // 06:30 local, the morning side of a window that crosses midnight
		[TestCase(12, 0, false)]  // 07:00 local, the window has ended
		[TestCase(20, 0, false)]  // 15:00 local
		public async Task QuietHours_CrossMidnight_InTheDepartmentZone(int utcHour, int utcMinute, bool quiet)
		{
			_campaigns.Setup(c => c.GetUsageSinceAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync((0, 0));
			_recalls.Setup(r => r.GetUsageSinceAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync((0, 0));

			var budget = await _service.GetBudgetAsync(DepartmentId, new DateTime(2026, 12, 8, utcHour, utcMinute, 0, DateTimeKind.Utc));

			budget.QuietNow.Should().Be(quiet);
		}

		// ---- reply targets and voice script ----

		[Test]
		public async Task ReplyTargets_ListOpenOffersAndRecalls_NewestFirst()
		{
			var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
			_offers.Setup(o => o.GetOpenForUserAsync(DepartmentId, UserId, now)).ReturnsAsync(new List<VacancyOffer>
			{
				new() { VacancyOfferId = 11, DepartmentId = DepartmentId, StaffingVacancyId = 3, UserId = UserId, Status = (int)VacancyOfferStatuses.Sent, Token = "offer", SentOn = now.AddMinutes(-30) }
			});
			_vacancies.Setup(v => v.GetByIdForDepartmentAsync(DepartmentId, 3)).ReturnsAsync(new StaffingVacancy
			{
				StaffingVacancyId = 3, DepartmentId = DepartmentId, ShiftId = 5, Status = (int)VacancyStatuses.Offering, StartsOnUtc = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc)
			});
			_shifts.Setup(s => s.GetByIdAsync(5)).ReturnsAsync(new Shift { ShiftId = 5, DepartmentId = DepartmentId, Name = "A Shift" });
			_responses.Setup(r => r.GetOpenForUserAsync(DepartmentId, UserId)).ReturnsAsync(new List<RecallResponse>
			{
				new() { RecallResponseId = 21, RecallId = 4, DepartmentId = DepartmentId, UserId = UserId, Token = "recall", SentOn = now.AddMinutes(-5) },
				new() { RecallResponseId = 22, RecallId = 4, DepartmentId = DepartmentId, UserId = UserId, Token = "unsent" }
			});
			_recalls.Setup(r => r.GetByIdForDepartmentAsync(DepartmentId, 4)).ReturnsAsync(new Resgrid.Model.Recall
			{
				RecallId = 4, DepartmentId = DepartmentId, Kind = (int)RecallKinds.Emergency, Status = (int)RecallStatuses.Open, StartedOn = now.AddMinutes(-6)
			});

			var targets = await _service.GetReplyTargetsAsync(DepartmentId, UserId, now);

			targets.Select(t => t.Id).Should().Equal(21, 11);
			targets[0].Kind.Should().Be(OutreachReplyTargetKinds.Recall);
			targets[0].Label.Should().StartWith("Emergency recall");
			targets[1].Label.Should().Be("Open shift A Shift Tue Dec 8 7:00 AM");
			targets[1].Token.Should().Be("offer");
		}

		[Test]
		public async Task VoiceScript_SpeaksTheMembersLanguage_WhereTheTtsHasIt()
		{
			_profile.Language = "de";
			var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
			_offers.Setup(o => o.GetByTokenAsync(Token)).ReturnsAsync(new VacancyOffer
			{
				VacancyOfferId = 11, DepartmentId = DepartmentId, StaffingVacancyId = 3, UserId = UserId, Status = (int)VacancyOfferStatuses.Sent,
				Token = Token, ExpiresOn = now.AddHours(1)
			});
			_vacancies.Setup(v => v.GetByIdForDepartmentAsync(DepartmentId, 3)).ReturnsAsync(new StaffingVacancy
			{
				StaffingVacancyId = 3, DepartmentId = DepartmentId, Status = (int)VacancyStatuses.Offering,
				StartsOnUtc = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc)
			});

			var script = await _service.GetVoiceScriptAsync(OutreachKinds.VacancyOffer, "VO:" + Token.ToUpperInvariant(), now);

			script.Found.Should().BeTrue();
			script.Open.Should().BeTrue();
			script.Culture.Should().Be("de");
			script.Voice.Should().Be("de");
			script.DepartmentId.Should().Be(DepartmentId);
			script.Menu.Should().Be(ShiftOutreachText.Text("VoiceOfferMenu", "de"));
		}

		[Test]
		public async Task VoiceScript_ForAClosedPoll_IsFoundButNotOpen()
		{
			var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
			_responses.Setup(r => r.GetByTokenAsync(Token)).ReturnsAsync(new RecallResponse { RecallResponseId = 21, RecallId = 4, DepartmentId = DepartmentId, UserId = UserId, Token = Token });
			_recalls.Setup(r => r.GetByIdForDepartmentAsync(DepartmentId, 4)).ReturnsAsync(new Resgrid.Model.Recall
			{
				RecallId = 4, DepartmentId = DepartmentId, Kind = (int)RecallKinds.DeploymentPoll, Status = (int)RecallStatuses.Closed, Message = "Wildfire strike team"
			});

			var script = await _service.GetVoiceScriptAsync(OutreachKinds.EmergencyRecall, Token, now);

			script.Found.Should().BeTrue();
			script.Open.Should().BeFalse();
			script.Kind.Should().Be(OutreachKinds.DeploymentPoll);
			script.Prompt.Should().Contain("Wildfire strike team.");
			script.Voice.Should().Be("en-us", "the department's voice already speaks English");
		}

		[Test]
		public async Task VoiceScript_UnknownToken_IsNotFound()
		{
			var script = await _service.GetVoiceScriptAsync(OutreachKinds.VacancyOffer, "nope", DateTime.UtcNow);

			script.Found.Should().BeFalse();
		}

		// ---- push channel plumbing ----

		[Test]
		public async Task PushService_SendsACriticalMessageOnTheCriticalChannel()
		{
			var novu = new Mock<INovuProvider>();
			novu.Setup(n => n.SendUserCriticalNotification(It.IsAny<string>(), It.IsAny<string>(), UserId, "ABCD", "RC:" + Token, It.IsAny<string>())).ReturnsAsync(true);
			var push = new PushService(Mock.Of<IPushLogsService>(), Mock.Of<IUserProfileService>(), novu.Object, Mock.Of<IUnitsService>(), Mock.Of<ICacheProvider>());

			var sent = await push.PushNotification(new StandardPushMessage { Title = "t", SubTitle = "b", Id = "RC:" + Token, DepartmentCode = "ABCD", Critical = true },
				UserId, new UserProfile { UserId = UserId, SendPush = true, SendNotificationPush = false });

			sent.Should().BeTrue();
			novu.Verify(n => n.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushService_OrdinaryMessage_StillNeedsTheNotificationOptIn()
		{
			var novu = new Mock<INovuProvider>();
			var push = new PushService(Mock.Of<IPushLogsService>(), Mock.Of<IUserProfileService>(), novu.Object, Mock.Of<IUnitsService>(), Mock.Of<ICacheProvider>());

			var sent = await push.PushNotification(new StandardPushMessage { Title = "t", SubTitle = "b", Id = "VO:" + Token, DepartmentCode = "ABCD" },
				UserId, new UserProfile { UserId = UserId, SendPush = true, SendNotificationPush = false });

			sent.Should().BeFalse();
		}

		[TestCase("VO:abc", "notifications")]
		[TestCase("RC:abc", "notifications")]
		[TestCase("RCA:12", "calls")]
		[TestCase("C12", "calls")]
		public void AndroidChannel_ForOutreachCodes(string eventCode, string channel)
		{
			NovuProvider.GetAndroidChannelName(eventCode).Should().Be(channel);
		}
	}
}
