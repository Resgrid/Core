extern alias Eventing;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Intake;
using Resgrid.Web.Areas.User.Models.Subscription;
using EventingHubs = Eventing::Resgrid.Web.Eventing.Hubs;
using ServicesHubs = Resgrid.Web.Services.Hubs;

namespace Resgrid.Tests.Intake;

[TestFixture]
public class MultilingualConsentRoutingAndBillingRegressionTests
{
	[Test]
	public void Translation_guard_flags_number_identifier_negation_and_glossary_conflicts()
	{
		var warnings = HostedDispatchTranslationGuard.Check(
			"Engine E-4 do not enter Gate 3 near CryoTank.",
			"El camión entra por la puerta 5 cerca del tanque.",
			new[] { "CryoTank" });

		warnings.Should().HaveCount(4);
		warnings.Should().Contain(w => w.Contains("3", StringComparison.Ordinal));
		warnings.Should().Contain(w => w.Contains("E-4", StringComparison.Ordinal));
		warnings.Should().Contain(w => w.Contains("Negation", StringComparison.OrdinalIgnoreCase));
		warnings.Should().Contain(w => w.Contains("CryoTank", StringComparison.Ordinal));

		var clean = HostedDispatchTranslationGuard.Check(
			"Engine E-4 do not enter Gate 3 near CryoTank.",
			"Unidad E-4 no entre por la puerta 3 cerca de CryoTank.",
			new[] { "CryoTank" });
		clean.Should().BeEmpty();
	}

	[Test]
	public void Sms_segment_estimator_distinguishes_gsm7_and_ucs2_boundaries()
	{
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('A', 160)).Should().Be((1, "GSM-7"));
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('A', 161)).Should().Be((2, "GSM-7"));
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('€', 80)).Should().Be((1, "GSM-7"));
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('€', 81)).Should().Be((2, "GSM-7"));
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('á', 70)).Should().Be((1, "UCS-2"));
		HostedDispatchTranslationGuard.EstimateSmsSegments(new string('á', 71)).Should().Be((2, "UCS-2"));
	}

	[Test]
	public void Pending_call_language_weight_matches_spoken_or_written_skills()
	{
		var spokenOnly = new DispatcherLanguageProfile { SpokenLanguages = new[] { "es" }, WrittenLanguages = Array.Empty<string>() };
		var writtenOnly = new DispatcherLanguageProfile { SpokenLanguages = Array.Empty<string>(), WrittenLanguages = new[] { "es-MX" } };

		DispatcherLanguageRules.Weight(spokenOnly, DispatcherQueueItemKinds.PendingCall, "es").Should().Be(2);
		DispatcherLanguageRules.Weight(writtenOnly, DispatcherQueueItemKinds.PendingCall, "es-MX").Should().Be(2);
		DispatcherLanguageRules.Weight(writtenOnly, DispatcherQueueItemKinds.PendingCall, "es").Should().Be(1);
		DispatcherLanguageRules.Weight(spokenOnly, DispatcherQueueItemKinds.PendingCall, "fr").Should().Be(0);
	}

	[Test]
	public void Last_available_match_warning_identifies_languages_losing_sole_coverage()
	{
		var now = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
		var config = new DispatcherDeskConfig { Enabled = true, RouteVoice = true, RouteText = true, HeartbeatTimeoutMinutes = 5 };
		var ann = new DispatcherDeskMember
		{
			UserId = "ann",
			IsOnDuty = true,
			HasVoiceEndpoint = true,
			Presence = new DispatcherPresence { State = (int)DispatcherPresenceStates.Available, LastSeenOn = now },
			LanguageCoverageKnown = true,
			LanguageProfile = new DispatcherLanguageProfile { UserId = "ann", SpokenLanguages = new[] { "en", "es" }, WrittenLanguages = new[] { "en", "es" } }
		};
		var bob = new DispatcherDeskMember
		{
			UserId = "bob",
			IsOnDuty = true,
			HasVoiceEndpoint = true,
			Presence = new DispatcherPresence { State = (int)DispatcherPresenceStates.Available, LastSeenOn = now },
			LanguageCoverageKnown = true,
			LanguageProfile = new DispatcherLanguageProfile { UserId = "bob", SpokenLanguages = new[] { "en" }, WrittenLanguages = new[] { "en" } }
		};
		var snapshot = new DispatcherDeskSnapshot { Enabled = true, LanguageCoverageKnown = true, Members = new List<DispatcherDeskMember> { ann, bob } };

		DispatcherLanguageRules.LastAvailableMatchLanguages(snapshot, config, "ann", now).Should().Equal("es");
		DispatcherLanguageRules.LastAvailableMatchLanguages(snapshot, config, "bob", now).Should().BeEmpty();
	}

	[Test]
	public async Task Legacy_send_is_refused_when_hosted_sms_translation_requires_reviewed_send()
	{
		var conv = new IntakeConversation
		{
			IntakeConversationId = "conv-1",
			DepartmentId = 42,
			CallId = 99,
			State = (int)IntakeConversationStates.Open,
			Handler = (int)IntakeConversationHandlers.Dispatcher,
			AssignedUserId = "ann"
		};
		var conversations = new Mock<IIntakeConversationsRepository>();
		conversations.Setup(r => r.GetByIdAsync("conv-1")).ReturnsAsync(conv);
		var hostedSms = new Mock<IHostedDispatchSmsConsentService>();
		hostedSms.Setup(s => s.RequiresReviewedSendAsync(42, "conv-1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

		var service = new IntakeConversationService(
			conversations.Object,
			Mock.Of<IIntakeConversationMessagesRepository>(),
			Mock.Of<IIntakeChannelsRepository>(),
			Mock.Of<ICallsService>(),
			Mock.Of<IDepartmentsService>(),
			Mock.Of<IUserProfileService>(),
			Mock.Of<IIntakeSmsProvider>(),
			Mock.Of<IIntakeConversationAssistant>(),
			Mock.Of<IProtectedReadService>(),
			Mock.Of<IQueueService>(),
			Mock.Of<IEventAggregator>(),
			new Lazy<IEnumerable<IIntakeConversationRouter>>(() => Array.Empty<IIntakeConversationRouter>()),
			Mock.Of<IIntakeBlockedSendersRepository>(),
			TimeProvider.System,
			new Lazy<IHostedDispatchSmsConsentService>(() => hostedSms.Object));

		var outcome = await service.SendDispatcherMessageAsync(42, "conv-1", "ann", "Unreviewed reply");

		outcome.Should().Be(IntakeConversationActionResults.ReviewedSendRequired);
	}

	[Test]
	public async Task Eventing_hubs_require_dispatch_access_before_joining_hosted_caption_group()
	{
		var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
		{
			new Claim(ClaimTypes.PrimarySid, "user-1"),
			new Claim(ClaimTypes.PrimaryGroupSid, "42")
		}, "test"));

		var context = new Mock<HubCallerContext>();
		context.Setup(c => c.User).Returns(principal);
		context.Setup(c => c.ConnectionId).Returns("conn-1");
		context.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);

		var deniedGroups = new Mock<IGroupManager>();
		var allowedGroups = new Mock<IGroupManager>();
		var clients = new Mock<IHubCallerClients>();
		clients.Setup(c => c.Caller).Returns(Mock.Of<ISingleClientProxy>());

		var deniedAccess = new Mock<IDispatchAccessService>();
		deniedAccess.Setup(a => a.CanUseDispatchAsync(42, "user-1")).ReturnsAsync(false);
		var allowedAccess = new Mock<IDispatchAccessService>();
		allowedAccess.Setup(a => a.CanUseDispatchAsync(42, "user-1")).ReturnsAsync(true);

		var servicesHubDenied = new ServicesHubs.EventingHub(Mock.Of<IDepartmentLinksService>(), deniedAccess.Object)
		{
			Context = context.Object, Groups = deniedGroups.Object, Clients = clients.Object
		};
		await servicesHubDenied.Connect(42);
		deniedGroups.Verify(g => g.AddToGroupAsync("conn-1", "42", It.IsAny<CancellationToken>()), Times.Once);
		deniedGroups.Verify(g => g.AddToGroupAsync("conn-1", It.Is<string>(s => s.StartsWith("desk-captions:")), It.IsAny<CancellationToken>()), Times.Never);

		var servicesHubAllowed = new ServicesHubs.EventingHub(Mock.Of<IDepartmentLinksService>(), allowedAccess.Object)
		{
			Context = context.Object, Groups = allowedGroups.Object, Clients = clients.Object
		};
		await servicesHubAllowed.Connect(42);
		allowedGroups.Verify(g => g.AddToGroupAsync("conn-1", "desk-captions:42:user-1", It.IsAny<CancellationToken>()), Times.Once);

		var eventingDeniedGroups = new Mock<IGroupManager>();
		var eventingHubDenied = new EventingHubs.EventingHub(Mock.Of<IDepartmentLinksService>(), Mock.Of<ICallsService>(), deniedAccess.Object)
		{
			Context = context.Object, Groups = eventingDeniedGroups.Object, Clients = clients.Object
		};
		await eventingHubDenied.Connect(42);
		eventingDeniedGroups.Verify(g => g.AddToGroupAsync("conn-1", It.Is<string>(s => s.StartsWith("desk-captions:")), It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task Language_availability_dismissal_suppresses_current_candidate_and_withdrawal_pushes_desk_refresh()
	{
		var rows = new Dictionary<string, List<HostedDispatchLanguageEvidenceRow>>();
		var evidence = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		evidence.Setup(e => e.LatestAsync(42, It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int _, string key, CancellationToken _) => rows.TryGetValue(key, out var list) && list.Count > 0 ? list[^1] : null);
		evidence.Setup(e => e.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) =>
			{
				if (!rows.TryGetValue(row.SubjectKey, out var list))
					rows[row.SubjectKey] = list = new List<HostedDispatchLanguageEvidenceRow>();
				list.Add(row);
				return true;
			});

		var enc = new Mock<IEncryptionService>();
		enc.Setup(e => e.Encrypt(It.IsAny<string>())).Returns((string s) => "enc2:" + s);
		enc.Setup(e => e.Decrypt(It.IsAny<string>())).Returns((string s) => s.StartsWith("enc2:") ? s[5..] : s);

		var item = new DispatcherQueueItem
		{
			DispatcherQueueItemId = "item-1",
			DepartmentId = 42,
			State = (int)DispatcherQueueItemStates.Accepted,
			AssignedUserId = "ann",
			AcceptedOn = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc),
			ReporterLanguage = "es",
			Version = 3
		};
		var items = new Mock<IDispatcherQueueItemsRepository>();
		items.Setup(i => i.GetItemAsync("item-1")).ReturnsAsync(item);

		var notifier = new Mock<IDispatcherDeskNotifier>();
		notifier.Setup(n => n.NotifyLanguageMatchAsync(item, "ann", It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

		var service = new DispatcherLanguageAvailabilityService(evidence.Object, enc.Object, items.Object, notifier.Object);
		var t0 = new DateTime(2026, 12, 12, 10, 1, 0, DateTimeKind.Utc);

		await service.ObserveAsync(item, "carlos", t0, CancellationToken.None);
		(await service.IsDismissedAsync(item, "carlos", CancellationToken.None)).Should().BeFalse();

		(await service.DismissAsync(item, "ann", t0.AddSeconds(10), CancellationToken.None)).Should().BeTrue();
		(await service.IsDismissedAsync(item, "carlos", CancellationToken.None)).Should().BeTrue();
		(await service.IsDismissedAsync(item, "elena", CancellationToken.None)).Should().BeFalse("a new candidate resurfaces the banner");

		await service.ObserveAsync(item, null, t0.AddSeconds(20), CancellationToken.None);
		notifier.Verify(n => n.PublishDeskChangedAsync(42, "ann"), Times.AtLeast(2));
	}

	[Test]
	public void Pilot_usage_thresholds_evaluate_status_projection_and_reset_date()
	{
		var month = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
		var midMonth = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
		var totals = new[]
		{
			new HostedDispatchUsageTotal(HostedDispatchUsageKind.GuidedRecognitionMilliseconds, 18, 250L * 60_000L, 0),
			new HostedDispatchUsageTotal(HostedDispatchUsageKind.CaptionRecognitionMilliseconds, 4, 210L * 60_000L, 0),
			new HostedDispatchUsageTotal(HostedDispatchUsageKind.TranslatorCharacters, 100, 100_000, 0),
			new HostedDispatchUsageTotal(HostedDispatchUsageKind.SynthesisCharacters, 20, 5_000, 0)
		};

		var summary = HostedDispatchUsageThresholds.Evaluate(month, midMonth, totals, 300, 200, 300_000, 25_000);

		summary.MonthUtc.Should().Be("2026-12");
		summary.ResetOnUtc.Should().Be(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		summary.GuidedVoiceStarts.Should().Be(18);
		summary.Thresholds.Should().ContainSingle(m => m.Metric == "guided_voice_minutes" && m.Status == "Warning80" && m.UsedUnits == 250);
		summary.Thresholds.Should().ContainSingle(m => m.Metric == "live_caption_minutes" && m.Status == "Exceeded100" && m.UsedUnits == 210);
		summary.Thresholds.Should().ContainSingle(m => m.Metric == "translation_characters" && m.Status == "Ok" && m.ProjectedMonthEndUnits > 100_000);
		summary.Thresholds.Should().ContainSingle(m => m.Metric == "synthesis_characters" && m.Status == "Ok");
	}

	[Test]
	public void Dedicated_number_addon_slug_matches_renamed_product_page()
	{
		var addon = AddonCatalog.Get(PlanAddonTypes.DedicatedNumber);
		addon.Slug.Should().Be("private-inbound-dispatch-number");
		addon.LearnMoreUrl.Should().Be("https://resgrid.com/features/private-inbound-dispatch-number");
	}
}
