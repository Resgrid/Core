using System;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Services.DispatcherDesk
{
	public partial class DispatcherDeskServiceTests
	{
		[Test]
		public async Task A_keypad_language_match_wins_the_first_voice_offer_but_can_only_hold_one_voice_item()
		{
			var h = new Harness();
			h.OnDuty("ann", "bob", "carol");
			h.SignedIn("ann", minutesSinceOffer: 90);
			h.SignedIn("bob", minutesSinceOffer: 60);
			h.SignedIn("carol", minutesSinceOffer: 30);
			h.PresenceOf("ann").CallbackNumber = "+15555550101";
			h.PresenceOf("bob").CallbackNumber = "+15555550102";
			h.PresenceOf("carol").CallbackNumber = "+15555550103";
			h.PresenceOf("carol").Capacity = 2;
			h.Languages["bob"] = new DispatcherLanguageProfile { WrittenLanguages = new[] { "es" } };
			h.Languages["carol"] = new DispatcherLanguageProfile { SpokenLanguages = new[] { "es" } };

			Task<DispatcherRouteResult> Incoming(string sid) => h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept, Kind = DispatcherQueueItemKinds.Voice, TargetAddress = "+15555550999", ExternalReference = sid,
				PrivateVoiceFallbackNumber = "+15555550888", ReporterLanguage = "es"
			});

			var first = await Incoming("CAfirst");
			first.UserId.Should().Be("carol");
			first.Item.ReporterLanguage.Should().Be("es");
			(await h.Routing.AcceptAsync(Dept, first.Item.DispatcherQueueItemId, "carol")).Success.Should().BeTrue();
			(await Incoming("CAsecond")).UserId.Should().Be("ann");
		}

		[Test]
		public async Task An_explicit_private_sms_language_is_used_for_the_first_offer()
		{
			var h = new Harness();
			h.OnDuty("ann", "bob", "carol");
			h.SignedIn("ann", minutesSinceOffer: 100);
			h.SignedIn("bob", minutesSinceOffer: 50);
			h.SignedIn("carol", minutesSinceOffer: 2);
			h.Languages["bob"] = new DispatcherLanguageProfile { SpokenLanguages = ["es"] };
			h.Languages["carol"] = new DispatcherLanguageProfile { WrittenLanguages = ["es"] };

			var (thread, call) = h.IntakeThread(101, Guid.NewGuid().ToString());
			thread.FirstOfferLanguage = DispatcherLanguageRules.PrivateSmsPreference(" [es-MX] Necesito ayuda en la puerta 3");
			var first = await h.Routing.RouteIntakeConversationAsync(thread, call);
			first.UserId.Should().Be("carol");
			first.Item.ReporterLanguage.Should().Be("es-MX");

			var (secondThread, secondCall) = h.IntakeThread(102, Guid.NewGuid().ToString());
			secondThread.FirstOfferLanguage = DispatcherLanguageRules.PrivateSmsPreference("Español: Torre B");
			(await h.Routing.RouteIntakeConversationAsync(secondThread, secondCall)).UserId.Should().Be("ann");
		}

		[TestCase("En el pasillo", null)]
		[TestCase("[not-a-language] East gate", null)]
		[TestCase("Door marked ES: 10", null)]
		[TestCase("English: Door 10", "en")]
		public void Private_sms_language_requires_an_explicit_prefix(string text, string expected) =>
			DispatcherLanguageRules.PrivateSmsPreference(text).Should().Be(expected);

		[Test]
		public async Task A_private_text_is_reoffered_by_written_language_without_moving_the_current_owner()
		{
			var h = new Harness();
			h.OnDuty("ann", "bob", "carol");
			h.SignedIn("ann", minutesSinceOffer: 100);
			h.SignedIn("bob", minutesSinceOffer: 50);
			h.SignedIn("carol", minutesSinceOffer: 2);
			h.Languages["bob"] = new DispatcherLanguageProfile { SpokenLanguages = new[] { "es" } };
			h.Languages["carol"] = new DispatcherLanguageProfile { WrittenLanguages = new[] { "es" } };
			var (thread, call) = h.IntakeThread(100);
			h.Intake.Setup(x => x.GetViewAsync(Dept, thread.IntakeConversationId, It.IsAny<string>()))
				.ReturnsAsync(new IntakeConversationView { Conversation = thread });
			var offer = await h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept, Kind = DispatcherQueueItemKinds.Text, CallId = call.CallId,
				IntakeConversationId = thread.IntakeConversationId
			});
			offer.UserId.Should().Be("ann");

			var itemId = offer.Item.DispatcherQueueItemId;
			(await h.Routing.AcceptAsync(Dept, itemId, "ann")).Success.Should().BeTrue();
			var accepted = h.Item(itemId);
			var selected = await h.Routing.SetReporterLanguageAsync(Dept, itemId, "ann", " ES-mx ", accepted.Version);

			selected.Success.Should().BeTrue();
			selected.Value.ReporterLanguage.Should().Be("es-MX");
			selected.Value.AssignedUserId.Should().Be("ann");
			var languageHelp = await h.Routing.GetItemDetailAsync(Dept, itemId, "ann");
			languageHelp.CanSetReporterLanguage.Should().BeTrue();
			languageHelp.AvailableLanguageDispatcherName.Should().Be("carol");
			(await h.Routing.GetItemDetailAsync(Dept, itemId, "bob")).AvailableLanguageDispatcherName.Should().BeNull();
			(await h.Routing.SetReporterLanguageAsync(Dept, itemId, "bob", "en", selected.Value.Version)).Error
				.Should().Be(DispatcherDeskErrors.NotAssignedToYou);
			(await h.Routing.SetReporterLanguageAsync(Dept, itemId, "ann", "en", selected.Value.Version - 1)).Error
				.Should().Be(DispatcherDeskErrors.ItemNotAvailable);
			h.Store.Events.Should().ContainSingle(e => e.DispatcherQueueItemId == itemId &&
				e.EventType == (int)DispatcherQueueEventTypes.ReporterLanguageChanged && e.UserId == "ann" && e.Detail == "es-MX");

			(await h.Routing.ReleaseAsync(Dept, itemId, "ann")).Success.Should().BeTrue();
			h.Item(itemId).AssignedUserId.Should().Be("carol");
			h.Item(itemId).ReporterLanguage.Should().Be("es-MX");
		}

		[Test]
		public async Task A_spoken_match_is_suggested_to_the_voice_owner_when_the_matching_dispatcher_finishes_other_work()
		{
			var h = new Harness();
			h.OnDuty("ann", "bob", "carol");
			h.SignedIn("ann", minutesSinceOffer: 90);
			h.SignedIn("bob", minutesSinceOffer: 60);
			h.SignedIn("carol", minutesSinceOffer: 30);
			h.PresenceOf("carol").CallbackNumber = "+15555550101";
			h.PresenceOf("carol").Capacity = 2;
			h.Languages["bob"] = new DispatcherLanguageProfile { WrittenLanguages = new[] { "es" } };
			h.Languages["carol"] = new DispatcherLanguageProfile { SpokenLanguages = new[] { "es" } };
			var occupied = await h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept, Kind = DispatcherQueueItemKinds.Voice, TargetAddress = "+15555550999", ExternalReference = "CA0002",
				PreferredUserId = "carol"
			});
			var occupiedId = occupied.Item.DispatcherQueueItemId;
			(await h.Routing.AcceptAsync(Dept, occupiedId, "carol")).Success.Should().BeTrue();

			var incoming = await h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept, Kind = DispatcherQueueItemKinds.Voice, TargetAddress = "+15555550999", ExternalReference = "CA0003"
			});
			incoming.UserId.Should().Be("ann");
			var incomingId = incoming.Item.DispatcherQueueItemId;
			(await h.Routing.AcceptAsync(Dept, incomingId, "ann")).Success.Should().BeTrue();
			(await h.Routing.SetReporterLanguageAsync(Dept, incomingId, "ann", "es", h.Item(incomingId).Version)).Success.Should().BeTrue();
			(await h.Routing.GetItemDetailAsync(Dept, incomingId, "ann")).AvailableLanguageDispatcherName.Should().BeNull();

			(await h.Routing.CompleteAsync(Dept, occupiedId, "carol", DispatcherQueueItemOutcomes.NoActionNeeded, null, null)).Success.Should().BeTrue();

			(await h.Routing.GetItemDetailAsync(Dept, incomingId, "ann")).AvailableLanguageDispatcherName.Should().Be("carol");
			h.Item(incomingId).AssignedUserId.Should().Be("ann");
			(await h.Routing.GetItemDetailAsync(Dept, incomingId, "carol")).AvailableLanguageDispatcherName.Should().BeNull();
		}

		[Test]
		public async Task The_reporter_language_edit_requires_a_private_number_belonging_to_the_department()
		{
			var h = new Harness();
			h.OnDuty("ann");
			h.SignedIn("ann");
			var offer = await h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept, Kind = DispatcherQueueItemKinds.Voice, TargetAddress = "+15555550000", ExternalReference = "CA0001"
			});
			var itemId = offer.Item.DispatcherQueueItemId;
			(await h.Routing.AcceptAsync(Dept, itemId, "ann")).Success.Should().BeTrue();

			var result = await h.Routing.SetReporterLanguageAsync(Dept, itemId, "ann", "es", h.Item(itemId).Version);

			result.Error.Should().Be(DispatcherDeskErrors.ChannelUnavailable);
			h.Item(itemId).ReporterLanguage.Should().BeNull();
		}

		[Test]
		public void Spoken_and_written_matches_are_independent_and_different_scripts_are_not_equivalent()
		{
			var profile = new DispatcherLanguageProfile { SpokenLanguages = new[] { "es-MX" }, WrittenLanguages = new[] { "zh-Hans" } };
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Voice, "es-MX").Should().Be(2);
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Voice, "es").Should().Be(1);
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Voice, "es-ES").Should().Be(0);
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Text, "es-MX").Should().Be(0);
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Text, "zh-Hant").Should().Be(0);
			DispatcherLanguageRules.Weight(profile, DispatcherQueueItemKinds.Text, "zh-Hans").Should().Be(2);
		}

		[Test]
		public void Lists_accept_canonical_tags_and_reject_invalid_or_oversized_values()
		{
			DispatcherLanguageRules.TryNormalizeList(new[] { " es ", "ES", "en-gb" }, out var tags).Should().BeTrue();
			tags.Should().Equal("en-GB", "es");
			DispatcherLanguageRules.TryNormalizeList(new[] { "hello, this is a report" }, out _).Should().BeFalse();
			DispatcherLanguageRules.TryNormalizeList(new string[25], out _).Should().BeFalse();
			DispatcherLanguageRules.TryNormalizeList(Array.Empty<string>(), out _).Should().BeTrue();
		}
	}
}
