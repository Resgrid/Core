using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public sealed class HostedDispatchVoiceIntakeTests
{
	private const string Account = "AC11111111111111111111111111111111";
	private const string Call = "CA11111111111111111111111111111111";
	private const string Stream = "MZ11111111111111111111111111111111";
	private static readonly HostedVoiceLeg Leg = new(41, "number-41", Account, Call, "+15555550101", "+15555550102");
	private static readonly CancellationToken Ct = CancellationToken.None;

	private HostedDispatchLanguageReceipt _approval;
	private HostedDispatchVoiceIntakeService _service;
	private List<HostedDispatchLanguageEvidenceRow> _evidence;
	private List<DispatcherDeskMember> _available;
	private Mock<IVoiceIntakeSessionsRepository> _starts;
	private (bool Enabled, bool Guided, string Profiles, string AccountSid, bool Intake) _previous;
	private (bool Captions, bool Speak, bool Conference) _previousLive;
	private HostedVoiceProfile _profile;

	[SetUp]
	public void SetUp()
	{
		_previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled,
			HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, NumberProviderConfig.TwilioAccountSid, IntakeConfig.Enabled);
		_previousLive = (HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled, IntakeConfig.PrivateDeskConferenceEnabled);
		HostedDispatchLanguageConfig.Enabled = true;
		IntakeConfig.Enabled = true;
		HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled = true;
		NumberProviderConfig.TwilioAccountSid = Account;
		_profile = new HostedVoiceProfile(41, Leg.NumberId, "es", "en",
			new(HostedVoiceConsentCopy.Processing("es"), "https://audio.example/consent-es.wav"),
			new(HostedVoiceConsentCopy.Recording("es"), "https://audio.example/recording-es.wav"),
			[new("location", "Location", "https://audio.example/location-es.wav"), new("matter", "What happened", "https://audio.example/matter-es.wav")],
			["Nivel quince"]);
		var package = new[] { _profile };
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = JsonSerializer.Serialize(package);
		var reference = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(package)));
		_approval = new HostedDispatchLanguageReceipt
		{
			Purposes = HostedDispatchLanguagePurposes.GuidedVoice | HostedDispatchLanguagePurposes.RecognitionKeywords,
			Revision = 2, Number = Leg.To, NumberId = Leg.NumberId,
			Qualification = new HostedDispatchLanguageQualification
			{
				PublishedProfileReference = reference, DeepgramRegion = "EU", AzureTranslatorRegion = "West Europe",
				ExpiresOnUtc = DateTimeOffset.UtcNow.AddHours(1)
			}
		};
		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.GetCurrentGrantAsync(41, Leg.NumberId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _approval);
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(x => x.GetByNumberAsync(Leg.To)).ReturnsAsync(new DepartmentPhoneNumber
		{
			DepartmentId = 41, DepartmentPhoneNumberId = Leg.NumberId, Status = (int)DepartmentPhoneNumberStatuses.Active, VoiceCapable = true
		});
		_evidence = [];
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(x => x.LatestAsync(41, "voice/" + Call, It.IsAny<CancellationToken>())).ReturnsAsync(() => _evidence.LastOrDefault());
		ledger.Setup(x => x.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? grant, CancellationToken _) =>
			{
				if (row.Revision != _evidence.Count + 1 || grant != null && grant != _approval?.Revision)
					return false;
				_evidence.Add(row);
				return true;
			});
		_available = [];
		var presence = new Mock<IDispatcherPresenceService>();
		presence.Setup(x => x.GetRoutableAsync(41, It.IsAny<DateTime>(), It.IsAny<IEnumerable<string>>())).ReturnsAsync(() => _available);
		var entry = new Mock<IVoiceIntakeService>();
		entry.Setup(x => x.CheckVoiceEntryAsync(It.IsAny<DepartmentPhoneNumber>(), Leg.From, It.IsAny<DateTime>()))
			.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice, DepartmentId = 41 });
		var channels = new Mock<IIntakeChannelsRepository>();
		channels.Setup(x => x.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, Leg.To)).ReturnsAsync(new IntakeChannel { DepartmentId = 41, IsEnabled = true });
		var profiles = new Mock<IHostedDispatchVoiceProfileService>();
		profiles.Setup(x => x.ReadPublishedAsync(41, Leg.NumberId, It.IsAny<CancellationToken>())).ReturnsAsync((HostedVoiceProfile[])null);
		_starts = new Mock<IVoiceIntakeSessionsRepository>();
		_starts.Setup(x => x.TryReserveHostedStartAsync(Leg.DepartmentId, Leg.CallSid, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		_service = new HostedDispatchVoiceIntakeService(approvals.Object, ledger.Object, new EncryptionService(), presence.Object,
			Mock.Of<IDispatcherRoutingService>(), entry.Object, numbers.Object, profiles.Object,
			new Lazy<ICallsService>(() => Mock.Of<ICallsService>()), channels.Object, TimeProvider.System,
			Mock.Of<IDispatcherQueueItemsRepository>(), Mock.Of<IDispatchAccessService>(), _starts.Object);
	}

	[TearDown]
	public void Restore()
	{
		(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled,
			HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, NumberProviderConfig.TwilioAccountSid, IntakeConfig.Enabled) = _previous;
		(HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled, IntakeConfig.PrivateDeskConferenceEnabled) = _previousLive;
	}

	[Test]
	public async Task Reviewed_keypad_choices_follow_the_published_branch_without_starting_recognition()
	{
		_profile = _profile with
		{
			Questions =
			[
				new("location", "Ubicación", "https://audio.example/location.wav", Choices:
					[new("1", "Entrada norte", HostedVoiceBranches.Finish), new("2", "Otra entrada", "details")]),
				new("details", "Más información", "https://audio.example/details.wav")
			]
		};
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = JsonSerializer.Serialize(new[] { _profile });
		_approval = _approval with { Qualification = _approval.Qualification with
		{
			PublishedProfileReference = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { _profile })))
		} };
		var offered = await _service.OfferAsync(Leg, "es", Ct);
		var recording = await _service.ConfirmAsync(Leg, offered.Challenge, "1", Ct);
		var ready = await _service.ConfirmAsync(Leg, recording.Challenge, "1", Ct);

		(await _service.ClaimAsync(Leg.DepartmentId, Account, Call, Stream, ready.Challenge, Ct)).Should().BeNull();
		var answer = await _service.ChooseAsync(Leg, ready.Challenge, "1", Ct);

		answer.Answers.Should().ContainSingle().Which.SelectedLabel.Should().Be("Entrada norte");
		(await _service.AdvanceAsync(Leg, ready.Challenge, Ct)).Should().BeNull();
		(await _service.CompleteGuidedAsync(answer, Ct)).Should().BeTrue();
	}

	[Test]
	public async Task Both_notices_must_be_accepted_on_the_same_leg_before_one_stream_can_open()
	{
		var offered = await _service.OfferAsync(Leg, "es", Ct);
		offered.Step.Should().Be(HostedVoiceStep.ProcessingNotice);
		(await ClaimAsync(offered)).Should().BeNull();
		(await _service.ConfirmAsync(Leg with { From = "+15555550199" }, offered.Challenge, "1", Ct)).Should().BeNull();

		var recording = await _service.ConfirmAsync(Leg, offered.Challenge, "1", Ct);
		recording.Step.Should().Be(HostedVoiceStep.RecordingNotice);
		(await ClaimAsync(recording)).Should().BeNull();
		(await _service.ConfirmAsync(Leg, offered.Challenge, "1", Ct)).Should().BeNull();

		var ready = await _service.ConfirmAsync(Leg, recording.Challenge, "1", Ct);
		var stream = await ClaimAsync(ready);
		stream.SendKeyterms.Should().BeTrue();
		(await ClaimAsync(ready)).Should().BeNull();
		var captured = await _service.CaptureAsync(stream.Receipt, " Nivel quince. ", [255, 127], Ct);
		(await _service.SaveTranslationAsync(captured, "Level fifteen.", Ct)).Should().BeTrue();
		var next = await _service.AdvanceAsync(Leg, ready.Challenge, Ct);
		next.Turn.Should().Be(1);
		next.Answers.Should().ContainSingle().Which.Original.Should().Be(" Nivel quince. ");
		_evidence.Should().OnlyContain(row => row.Evidence.StartsWith("enc2:") && !row.Evidence.Contains("Nivel quince."));
	}

	[Test]
	public async Task Unsupported_languages_direct_matches_and_withdrawn_approvals_prevent_provider_use()
	{
		(await _service.OfferAsync(Leg, "fr", Ct)).Should().BeNull();
		_available.Add(new DispatcherDeskMember { HasVoiceEndpoint = true, LanguageProfile = new() { SpokenLanguages = ["es"] } });
		(await _service.OfferAsync(Leg, "es", Ct)).Should().BeNull();
		_evidence.Should().BeEmpty();
		_available.Clear();
		var offer = await _service.OfferAsync(Leg, "es", Ct);
		var recording = await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct);
		var ready = await _service.ConfirmAsync(Leg, recording.Challenge, "1", Ct);
		var started = await ClaimAsync(ready);
		_approval = null;
		(await _service.MayProcessAsync(started.Receipt, Ct)).Should().BeFalse();
		var captured = await _service.CaptureAsync(started.Receipt, "No permiso", [255], Ct);
		captured.Should().NotBeNull();
		(await _service.MayProcessAsync(captured, Ct)).Should().BeFalse();
		(await _service.SaveTranslationAsync(captured, "No permission", Ct)).Should().BeFalse();
		(await _service.StopAsync(started.Receipt, Ct)).Should().BeTrue();
		(await ClaimAsync(ready)).Should().BeNull();
	}

	[Test]
	public async Task Declining_recording_keeps_the_language_and_leaves_the_call_original_only()
	{
		var offer = await _service.OfferAsync(Leg, "es", Ct);
		var recording = await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct);
		(await _service.ConfirmAsync(Leg, recording.Challenge, "0", Ct)).Should().BeNull();
		var stopped = await _service.ReadAsync(Leg, Ct);
		stopped.Step.Should().Be(HostedVoiceStep.OriginalOnly);
		stopped.Profile.Language.Should().Be("es");
		stopped.Choice.Should().Be("OriginalOnly");
		(await _service.OfferAsync(Leg, "es", Ct)).Should().BeNull();
	}

	private Task<HostedVoiceStreamGrant> ClaimAsync(HostedVoiceIntakeReceipt choice) =>
		_service.ClaimAsync(41, Account, Call, Stream, choice.Challenge, Ct);

	[Test]
	public async Task Captions_and_spoken_replies_require_their_own_caller_choices()
	{
		HostedDispatchLanguageConfig.LiveCaptionsEnabled = true;
		HostedDispatchLanguageConfig.SpokenRepliesEnabled = true;
		IntakeConfig.PrivateDeskConferenceEnabled = true;
		HostedVoiceProfile[] package = [_profile with
		{
			CaptionsNotice = new(HostedVoiceConsentCopy.Captions("es"), "https://audio.example/captions-es.wav"),
			SpokenReplyNotice = new(HostedVoiceConsentCopy.SpokenReplies("es"), "https://audio.example/replies-es.wav")
		}];
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = JsonSerializer.Serialize(package);
		_approval = _approval with
		{
			Purposes = _approval.Purposes | HostedDispatchLanguagePurposes.LiveCaptions | HostedDispatchLanguagePurposes.SpokenReplies,
			Qualification = _approval.Qualification with { PublishedProfileReference = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(package))) }
		};

		var offer = await _service.OfferAsync(Leg, "es", Ct);
		var recording = await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct);
		var captions = await _service.ConfirmAsync(Leg, recording.Challenge, "1", Ct);
		captions.Step.Should().Be(HostedVoiceStep.CaptionsNotice);
		(await ClaimAsync(captions)).Should().BeNull();
		var replies = await _service.ConfirmAsync(Leg, captions.Challenge, "2", Ct);
		replies.Step.Should().Be(HostedVoiceStep.SpokenReplyNotice);
		var ready = await _service.ConfirmAsync(Leg, replies.Challenge, "1", Ct);
		ready.Step.Should().Be(HostedVoiceStep.Ready);
		ready.LiveCaptionsAllowed.Should().BeFalse();
		ready.SpokenRepliesAllowed.Should().BeTrue();
	}

	[TestCase("1", "1", true, true, HostedVoiceStep.LiveAssistanceReady)]
	[TestCase("1", "2", true, false, HostedVoiceStep.LiveAssistanceReady)]
	[TestCase("2", "1", false, true, HostedVoiceStep.LiveAssistanceReady)]
	[TestCase("2", "2", false, false, HostedVoiceStep.OriginalOnly)]
	[TestCase("1", "0", false, false, HostedVoiceStep.OriginalOnly)]
	public async Task Standalone_choices_route_without_starting_guided_intake(string captions, string speech,
		bool allowCaptions, bool allowSpeech, HostedVoiceStep expected)
	{
		UseStandalone(HostedDispatchLanguagePurposes.LiveCaptions | HostedDispatchLanguagePurposes.SpokenReplies);
		var offer = await _service.OfferAsync(Leg, "es", Ct, guidedMediaAvailable: false);
		offer.Step.Should().Be(HostedVoiceStep.CaptionsNotice);
		var secondNotice = await _service.ConfirmAsync(Leg, offer.Challenge, captions, Ct);
		secondNotice.Step.Should().Be(HostedVoiceStep.SpokenReplyNotice);
		(await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct)).Should().BeNull();

		await _service.ConfirmAsync(Leg, secondNotice.Challenge, speech, Ct);
		var final = await _service.ReadAsync(Leg, Ct);

		final.Step.Should().Be(expected);
		final.IsLiveAssistanceReady.Should().Be(expected == HostedVoiceStep.LiveAssistanceReady);
		if (expected == HostedVoiceStep.LiveAssistanceReady)
		{
			final.LiveCaptionsAllowed.Should().Be(allowCaptions);
			final.SpokenRepliesAllowed.Should().Be(allowSpeech);
		}
		final.Answers.Should().BeEmpty();
		(await ClaimAsync(final)).Should().BeNull();
		_starts.Verify(x => x.TryReserveHostedStartAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(),
			It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task Standalone_spoken_replies_skip_the_caption_notice_and_stop_after_department_withdrawal()
	{
		UseStandalone(HostedDispatchLanguagePurposes.SpokenReplies);
		var offer = await _service.OfferAsync(Leg, "es", Ct, guidedMediaAvailable: false);
		offer.Step.Should().Be(HostedVoiceStep.SpokenReplyNotice);
		_approval = null;

		(await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct)).Should().BeNull();
		(await _service.ReadAsync(Leg, Ct)).IsLiveAssistanceReady.Should().BeFalse();
	}

	private void UseStandalone(HostedDispatchLanguagePurposes purposes)
	{
		HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled = false;
		HostedDispatchLanguageConfig.LiveCaptionsEnabled = true;
		HostedDispatchLanguageConfig.SpokenRepliesEnabled = true;
		IntakeConfig.PrivateDeskConferenceEnabled = true;
		HostedVoiceProfile[] package = [_profile with
		{
			Questions = [], ProcessingNotice = null, RecordingNotice = null,
			CaptionsNotice = new(HostedVoiceConsentCopy.Captions("es", guided: false), "https://audio.example/live-captions-es.wav"),
			SpokenReplyNotice = new(HostedVoiceConsentCopy.SpokenReplies("es", guided: false), "https://audio.example/live-replies-es.wav")
		}];
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = JsonSerializer.Serialize(package);
		_approval = _approval with
		{
			Purposes = purposes,
			Qualification = _approval.Qualification with { PublishedProfileReference = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(package))) }
		};
	}
}
