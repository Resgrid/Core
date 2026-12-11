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
	private Mock<IHostedDispatchLanguageEvidenceRepository> _ledger;
	private Mock<IIntakeService> _intake;
	private Mock<ICallsService> _calls;
	private Mock<IDispatcherRoutingService> _routing;
	private Mock<IDispatcherQueueItemsRepository> _items;
	private Mock<IDispatchAccessService> _access;
	private (bool Enabled, bool Guided, string Profiles, string AccountSid, bool Intake) _previous;
	private (bool Captions, bool Speak, bool Conference) _previousLive;
	private (string Region, string Key) _previousSpeech;
	private HostedVoiceProfile _profile;

	[SetUp]
	public void SetUp()
	{
		_previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled,
			HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, NumberProviderConfig.TwilioAccountSid, IntakeConfig.Enabled);
		_previousLive = (HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled, IntakeConfig.PrivateDeskConferenceEnabled);
		_previousSpeech = (HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey);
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
		_ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		_ledger.Setup(x => x.LatestAsync(41, "voice/" + Call, It.IsAny<CancellationToken>())).ReturnsAsync(() => _evidence.LastOrDefault());
		_ledger.Setup(x => x.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.SubjectKey == "voice/" + Call), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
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
		_intake = new Mock<IIntakeService>();
		_calls = new Mock<ICallsService>();
		_routing = new Mock<IDispatcherRoutingService>();
		_items = new Mock<IDispatcherQueueItemsRepository>();
		_access = new Mock<IDispatchAccessService>();
		_service = new HostedDispatchVoiceIntakeService(approvals.Object, _ledger.Object, new EncryptionService(), presence.Object,
			_routing.Object, entry.Object, numbers.Object, profiles.Object, new(() => _calls.Object), channels.Object,
			TimeProvider.System, _items.Object, _access.Object, _starts.Object, new(() => _intake.Object));
	}

	[TearDown]
	public void Restore()
	{
		(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled,
			HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, NumberProviderConfig.TwilioAccountSid, IntakeConfig.Enabled) = _previous;
		(HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled, IntakeConfig.PrivateDeskConferenceEnabled) = _previousLive;
		(HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey) = _previousSpeech;
	}

	[Test]
	public async Task Reviewed_keypad_choices_follow_the_published_branch_without_starting_recognition()
	{
		_profile = _profile with
		{
			Questions =
			[
				new("location", "Ubicación", "https://audio.example/location.wav", Choices:
					[new("1", "Entrada norte", HostedVoiceBranches.Finish), new("2", "Otra entrada", "details")], KeypadRetries: 1),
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
		(await _service.RetryKeypadAsync(Leg, ready.Challenge, "0", Ct)).Should().BeNull();
		var repeat = await _service.RetryKeypadAsync(Leg, ready.Challenge, "", Ct);
		repeat.Turn.Should().Be(ready.Turn);
		(await _service.ChooseAsync(Leg, ready.Challenge, "1", Ct)).Should().BeNull();
		(await _service.RetryKeypadAsync(Leg, repeat.Challenge, "9", Ct)).Should().BeNull();
		var answer = await _service.ChooseAsync(Leg, repeat.Challenge, "1", Ct);

		answer.Answers.Should().ContainSingle().Which.SelectedLabel.Should().Be("Entrada norte");
		_intake.Verify(x => x.ReceiveAsync(It.Is<IntakeEnvelope>(e => e.ProviderMessageId == Call && e.IsGuidedVoiceReport), It.IsAny<CancellationToken>()), Times.Once);
		_evidence.Where(row => row.NextGuidedReportAttemptOnUtc.HasValue).Should().ContainSingle().Which.Revision.Should().Be(answer.Revision);
		(await _service.AdvanceAsync(Leg, ready.Challenge, Ct)).Should().BeNull();
		(await _service.CompleteGuidedAsync(answer, Ct)).Should().BeTrue();
	}

	[Test]
	public async Task The_designer_rejects_unconfirmed_speech_value_branches_reserved_digits_and_unreachable_questions()
	{
		var settings = new HostedVoiceQuestionSettings("site_code", HostedVoiceAnswerKind.Identifier, 9, 1, true, false, true,
			[new(null, "TB-02", "matter")]);
		var first = _profile.Questions[0] with { Settings = settings };
		var invalid = new[]
		{
			first with { Settings = settings with { ConfirmAnswer = false } },
			first with { Choices = [new("8", "Sur", "matter", "TB-02")] },
			first with { Settings = settings with { Branches = [new(null, "TB-02", "location")] } },
			first with { Destination = "finish", Settings = settings with { Branches = [] } }
		};

		foreach (var question in invalid)
		{
			PublishTestProfile(question, _profile.Questions[1]);
			(await _service.OfferAsync(Leg, "es", Ct)).Should().BeNull();
		}
		PublishTestProfile(first, _profile.Questions[1]);
		(await _service.OfferAsync(Leg, "es", Ct)).Should().NotBeNull();
	}

	[TestCase("8", HostedVoiceOutcomes.Unknown, "matter")]
	[TestCase("9", HostedVoiceOutcomes.Skipped, "followup")]
	public async Task Explicit_unknown_and_skip_take_distinct_configured_branches(string digit, string outcome, string nextKey)
	{
		PublishTestProfile(_profile.Questions[0] with
		{
			Choices = [new("1", "Entrada", "matter", "entrada")],
			Settings = new("location", HostedVoiceAnswerKind.Text, 7, 1, true, true, false,
				[new(HostedVoiceOutcomes.Unknown, null, "matter"), new(HostedVoiceOutcomes.Skipped, null, "followup")])
		}, _profile.Questions[1], new("followup", "Follow-up", "https://audio.example/followup.wav"));
		var ready = await ReadyAsync();

		var answer = await _service.ChooseAsync(Leg, ready.Challenge, digit, Ct);
		var next = await _service.AdvanceAsync(Leg, answer.Challenge, Ct);

		answer.Answers.Should().ContainSingle().Which.Outcome.Should().Be(outcome);
		answer.Answers[0].Value.Should().BeNull();
		next.Question.Key.Should().Be(nextKey);
	}

	[Test]
	public async Task Silence_uses_the_configured_retry_and_exhaustion_branch_without_fabricating_an_answer()
	{
		PublishTestProfile(_profile.Questions[0] with
		{
			Choices = [new("1", "Entrada", "matter")],
			Settings = new(null, HostedVoiceAnswerKind.Text, 5, 1, false, false, false, [new(HostedVoiceOutcomes.TimedOut, null, "matter")])
		}, _profile.Questions[1]);
		var ready = await ReadyAsync();

		var first = await _service.ChooseAsync(Leg, ready.Challenge, "", Ct);
		var retry = await _service.AdvanceAsync(Leg, first.Challenge, Ct);
		var exhausted = await _service.ChooseAsync(Leg, retry.Challenge, "", Ct);
		var next = await _service.AdvanceAsync(Leg, exhausted.Challenge, Ct);

		retry.Challenge.Should().NotBe(ready.Challenge);
		retry.Question.ResponseSeconds.Should().Be(5);
		first.Answers.Should().BeEmpty();
		exhausted.Answers.Should().ContainSingle().Which.Outcome.Should().Be(HostedVoiceOutcomes.TimedOut);
		next.Question.Key.Should().Be("matter");
		_intake.Verify(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task A_corrected_structured_answer_keeps_leading_zeroes_and_only_the_confirmed_value_selects_the_branch()
	{
		PublishTestProfile(_profile.Questions[0] with
		{
			Settings = new("site_code", HostedVoiceAnswerKind.Digits, 10, 1, true, false, true,
				[new(null, "013", "followup")])
		}, _profile.Questions[1], new("followup", "Follow-up", "https://audio.example/followup.wav"));
		var first = await StartFirstTurnAsync();
		var captured = await _service.CaptureAsync(first.Receipt, "cero uno dos", [255], Ct);
		await _service.SaveTranslationAsync(captured, "zero one two", Ct);
		var pending = await _service.ReadAsync(Leg, Ct);
		var preparation = await _service.BeginReadbackAsync(pending, Ct);
		var confirming = await _service.SaveReadbackAsync(preparation.Receipt, [255, 255], Ct);

		(await _service.ConfirmAnswerAsync(confirming, "1", Ct)).Should().BeNull("the clip has not been fetched");
		(await _service.ReadReadbackAudioAsync(Leg.DepartmentId, Call, confirming.Challenge, Ct)).Should().Equal(255, 255);
		var correction = await _service.ConfirmAnswerAsync(await _service.ReadAsync(Leg, Ct), "2", Ct);
		var retry = await _service.AdvanceAsync(Leg, correction.Challenge, Ct);
		var second = await ClaimAsync(retry);
		var corrected = await _service.CaptureAsync(second.Receipt, "013", [255], Ct);
		await _service.SaveTranslationAsync(corrected, "013", Ct);
		var prepared = await _service.BeginReadbackAsync(await _service.ReadAsync(Leg, Ct), Ct);
		var reviewed = await _service.SaveReadbackAsync(prepared.Receipt, [255], Ct);
		await _service.ReadReadbackAudioAsync(Leg.DepartmentId, Call, reviewed.Challenge, Ct);
		var answer = await _service.ConfirmAnswerAsync(await _service.ReadAsync(Leg, Ct), "1", Ct);
		var next = await _service.AdvanceAsync(Leg, answer.Challenge, Ct);

		preparation.Text.Should().Be("cero, uno, dos");
		pending.Candidate.Value.Should().Be("012");
		pending.Candidate.Outcome.Should().Be(HostedVoiceOutcomes.Unconfirmed);
		correction.Choice.Should().Be("CorrectionRequested");
		answer.Answers.Should().ContainSingle().Which.Should().Be(new HostedVoiceAnswer("location", "Location", "013", "013",
			Field: "site_code", Value: "013", Outcome: HostedVoiceOutcomes.Confirmed));
		next.Question.Key.Should().Be("followup");
		(await _service.ReadReadbackAudioAsync(Leg.DepartmentId, Call, reviewed.Challenge, Ct)).Should().BeNull();
	}

	private void PublishTestProfile(params HostedVoiceQuestion[] questions)
	{
		_profile = _profile with { Questions = questions };
		_profile = _profile with { ProcessingNotice = _profile.ProcessingNotice with { Text = HostedVoiceConsentCopy.Processing("es", _profile.UsesReadback) } };
		var profiles = new[] { _profile };
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = JsonSerializer.Serialize(profiles);
		(HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey) = ("westeurope", "synthetic-key");
		_approval = _approval with { Qualification = _approval.Qualification with
		{
			AzureSpeechRegion = "westeurope",
			PublishedProfileReference = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profiles)))
		} };
	}

	[Test]
	public async Task A_deployment_drain_refuses_new_voice_sessions_and_keeps_an_existing_notice_usable()
	{
		var previous = HostedDispatchLanguageConfig.Draining;
		try
		{
			HostedDispatchLanguageConfig.Draining = false;
			var offered = await _service.OfferAsync(Leg, "es", Ct);
			HostedDispatchLanguageConfig.Draining = true;
			(await _service.OfferAsync(Leg with { CallSid = "CA99999999999999999999999999999999" }, "es", Ct)).Should().BeNull();
			(await _service.ConfirmAsync(Leg, offered.Challenge, "1", Ct)).Step.Should().Be(HostedVoiceStep.RecordingNotice);
		}
		finally
		{
			HostedDispatchLanguageConfig.Draining = previous;
		}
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
		_intake.Verify(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()), Times.Never);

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

	[TestCase("Nivel quince")]
	[TestCase("")]
	public async Task The_first_capture_links_and_queues_the_report_without_translation_or_a_later_callback(string original)
	{
		PrepareReport();
		var stream = await StartFirstTurnAsync();

		var captured = await _service.CaptureAsync(stream.Receipt, original, [255, 127], Ct);
		var retry = await _service.EnsureGuidedReportAsync(captured, Ct);

		retry.Should().Be(90);
		captured.Audio.Should().Equal(255, 127);
		_intake.Verify(x => x.ReceiveAsync(It.Is<IntakeEnvelope>(e => e.ProviderMessageId == Call && e.IsGuidedVoiceReport &&
			e.Subject == "Private voice report" && !e.Body.Contains("Nivel quince")), It.IsAny<CancellationToken>()), Times.Once);
		_ledger.Verify(x => x.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.SubjectKey == "voiceCall/90" && row.CallId == 90),
			null, It.IsAny<CancellationToken>()), Times.Once);
		_routing.Verify(x => x.EnqueueAsync(It.Is<DispatcherEnqueueRequest>(r => r.Kind == DispatcherQueueItemKinds.PendingCall && r.CallId == 90),
			It.IsAny<CancellationToken>()), Times.AtLeastOnce);
		_ledger.Verify(x => x.SetGuidedReportRetryAsync(Leg.DepartmentId, "voice/" + Call, null, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
	}

	[Test]
	public async Task Worker_recovers_first_evidence_after_an_interrupted_intake_write()
	{
		PrepareReport();
		_intake.SetupSequence(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new TimeoutException()).ReturnsAsync(new IntakeResult { DepartmentId = Leg.DepartmentId, CallId = 90 });
		_ledger.Setup(x => x.ListDueGuidedReportsAsync(It.IsAny<DateTime>(), 32, Ct))
			.ReturnsAsync([new(Leg.DepartmentId, "voice/" + Call)]);
		var stream = await StartFirstTurnAsync();
		var captured = await _service.CaptureAsync(stream.Receipt, "Nivel quince", [255], Ct);
		var marker = _evidence.Single(row => row.NextGuidedReportAttemptOnUtc.HasValue);

		(await _service.RecoverGuidedReportsAsync(marker.NextGuidedReportAttemptOnUtc.Value, Ct)).Should().Be(1);

		captured.Revision.Should().Be(marker.Revision);
		_intake.Verify(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
		_ledger.Verify(x => x.SetGuidedReportRetryAsync(Leg.DepartmentId, "voice/" + Call, null, Ct), Times.Once);
	}

	[Test]
	public async Task Recovery_links_to_the_verified_live_item_when_fallback_ran_before_the_report_was_created()
	{
		PrepareReport();
		var stream = await StartFirstTurnAsync();
		var live = new DispatcherQueueItem
		{
			DepartmentId = Leg.DepartmentId, Kind = (int)DispatcherQueueItemKinds.Voice, State = (int)DispatcherQueueItemStates.Queued,
			ExternalReference = Call, SourceAddress = Leg.From, TargetAddress = Leg.To, PrivateVoiceFallbackNumber = "+15555550999"
		};
		_routing.Setup(x => x.GetItemByExternalReferenceAsync(Call)).ReturnsAsync(live);
		_routing.Setup(x => x.LinkGuidedReportToLiveItemAsync(live, 90, It.IsAny<CancellationToken>())).ReturnsAsync(true);

		await _service.CaptureAsync(stream.Receipt, "Nivel quince", [255], Ct);

		_routing.Verify(x => x.LinkGuidedReportToLiveItemAsync(live, 90, It.IsAny<CancellationToken>()), Times.Once);
		_routing.Verify(x => x.EnqueueAsync(It.IsAny<DispatcherEnqueueRequest>(), It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task The_assigned_dispatcher_can_review_the_original_before_a_translation_was_saved()
	{
		PrepareReport();
		var stream = await StartFirstTurnAsync();
		var actor = new HostedDispatchLanguageApprovalActor(Leg.DepartmentId, "dispatcher", HostedDispatchLanguageApprovalSurface.Api);
		var itemId = Guid.NewGuid().ToString();
		_items.Setup(x => x.GetItemAsync(itemId)).ReturnsAsync(new DispatcherQueueItem
		{
			DepartmentId = Leg.DepartmentId, CallId = 90, AssignedUserId = actor.UserId, State = (int)DispatcherQueueItemStates.Accepted
		});
		_access.Setup(x => x.CanUseDispatchAsync(Leg.DepartmentId, actor.UserId)).ReturnsAsync(true);
		_ledger.Setup(x => x.TryAppendAuditAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), Ct)).ReturnsAsync(true);

		await _service.CaptureAsync(stream.Receipt, "Nivel quince", [255], Ct);
		var report = await _service.ReadDeskReportAsync(actor, itemId, Ct);

		report.Incomplete.Should().BeTrue();
		report.Answers.Should().ContainSingle().Which.Should().Be(new HostedVoiceAnswer("location", "Location", "Nivel quince", null));
	}

	private async Task<HostedVoiceStreamGrant> StartFirstTurnAsync()
		=> await ClaimAsync(await ReadyAsync());

	private async Task<HostedVoiceIntakeReceipt> ReadyAsync()
	{
		var offer = await _service.OfferAsync(Leg, "es", Ct);
		var recording = await _service.ConfirmAsync(Leg, offer.Challenge, "1", Ct);
		return await _service.ConfirmAsync(Leg, recording.Challenge, "1", Ct);
	}

	private void PrepareReport()
	{
		const int reportId = 90;
		int? bound = null;
		HostedDispatchLanguageEvidenceRow link = null;
		_calls.Setup(x => x.GetCallByIdAsync(reportId, true)).ReturnsAsync(new Call
		{
			CallId = reportId, DepartmentId = Leg.DepartmentId, State = (int)CallStates.Pending,
			CallSource = (int)CallSources.VoiceIntake, SourceIdentifier = Call
		});
		_intake.Setup(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new IntakeResult { DepartmentId = Leg.DepartmentId, CallId = reportId });
		_ledger.Setup(x => x.GetBoundCallAsync(Leg.DepartmentId, "voice/" + Call, It.IsAny<CancellationToken>())).ReturnsAsync(() => bound);
		_ledger.Setup(x => x.BindInteractionAsync(Leg.DepartmentId, "voice/" + Call, reportId, It.IsAny<CancellationToken>()))
			.Callback(() => bound = reportId).ReturnsAsync(true);
		_ledger.Setup(x => x.ReadAsync(Leg.DepartmentId, "voiceCall/90", It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => link == null ? [] : new[] { link });
		_ledger.Setup(x => x.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.SubjectKey == "voiceCall/90"), null, It.IsAny<CancellationToken>()))
			.Callback((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) => link = row).ReturnsAsync(true);
		_routing.Setup(x => x.EnqueueAsync(It.IsAny<DispatcherEnqueueRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DispatcherRouteResult
		{
			Item = new DispatcherQueueItem { DepartmentId = Leg.DepartmentId, CallId = reportId }
		});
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
