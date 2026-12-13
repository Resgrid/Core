using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Intake;

[TestFixture]
public sealed class HostedDispatchCaseArchiveTests
{
	[Test]
	public async Task Archive_preserves_originals_and_review_state_without_exporting_live_credentials()
	{
		const int department = 81;
		const int callId = 123;
		const string tokenHash = "location-bearer-proof";
		const string announcementUrl = "https://example.com/private-voice/reply/secret-token";
		var token = CancellationToken.None;
		var actor = new HostedDispatchLanguageApprovalActor(department, "reviewer", HostedDispatchLanguageApprovalSurface.Api);
		var status = new HostedDispatchEvidenceCaseStatus(2, HostedDispatchEvidenceCaseState.Held, "Approved hold", DateTimeOffset.UtcNow);
		var retention = new Mock<IHostedDispatchEvidenceRetentionService>();
		retention.Setup(service => service.ReadAsync(actor, callId, token)).ReturnsAsync(status);

		var item = Guid.NewGuid().ToString("D");
		var reply = Guid.NewGuid().ToString("N");
		var locationKey = $"location/{item}";
		var replyKey = $"voiceReply/{item}/{reply}";
		var encryption = new EncryptionService();
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(store => store.ReadVoiceMediaAsync(department, callId, token)).ReturnsAsync([
			new() { RunId = "test-media-run", Kind = HostedVoiceMediaKind.Captions, EndReason = HostedVoiceMediaEnd.LeaseExpired, ReceivedBytes = 320, StoredBytes = 160 }]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, It.IsAny<string>(), null, 0, 64, token)).ReturnsAsync([]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "smsCaseLink/", null, 0, 64, token)).ReturnsAsync([]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "location/", null, 0, 64, token)).ReturnsAsync([
			Seal(locationKey, $"{HostedDispatchEvidenceFormats.ReporterLocation}{department}|{locationKey}|1|",
				new { CallId = callId, ItemId = item, Revision = 1, TokenHash = tokenHash, Label = "Review started" })]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "voiceReply/", null, 0, 64, token)).ReturnsAsync([
			Seal(replyKey, HostedDispatchEvidenceFormats.VoiceReply,
				new { DepartmentId = department, ItemId = item, Id = reply, Revision = 1, Original = "Gate B", Translation = "Puerta B",
					Playback = 3, PlaybackDeadline = DateTimeOffset.UtcNow.AddMinutes(-1), AnnouncementUrl = announcementUrl })]);
		ledger.Setup(store => store.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.DepartmentId == department &&
			row.SubjectKey == $"caseArchiveRead/{callId}" && row.Evidence.StartsWith("enc2:")), null, token)).ReturnsAsync(true);

		var recovery = new Mock<IHostedDispatchAmbiguousSmsService>();
		recovery.Setup(service => service.ReadRecoveredCallAsync(department, callId, token))
			.ReturnsAsync([new("Acceso norte", "SM11111111111111111111111111111111", DateTimeOffset.UtcNow)]);
		var recordings = new Mock<IHostedDispatchLegacyRecordingArchive>();
		var recording = new HostedLegacyRecordingManifest("CA11111111111111111111111111111111", "RE11111111111111111111111111111111",
			DateTime.UtcNow, 10, 3, 1, "test digest", "Captured");
		recordings.Setup(service => service.ListAsync(department, callId, token)).ReturnsAsync([recording]);
		recordings.Setup(service => service.ReadAudioAsync(department, callId, recording, token)).ReturnsAsync([3, 2, 1]);
		var threads = new Mock<IIntakeConversationsRepository>();
		threads.Setup(store => store.GetAllForCallAsync(department, callId, 128, token)).ReturnsAsync([]);
		var calls = new Mock<ICallsService>();
		calls.Setup(service => service.GetCallByIdAsync(callId, true)).ReturnsAsync(new Call { CallId = callId, DepartmentId = department });
		var voice = new Mock<IHostedDispatchVoiceIntakeService>();
		var profile = new HostedVoiceProfile(department, "reviewed", "en", "en", null, null, [], []);
		var withdrawnOn = DateTimeOffset.Parse("2026-12-12T01:02:03Z", System.Globalization.CultureInfo.InvariantCulture);
		voice.Setup(service => service.ReviewCallAsync(actor, callId, token)).ReturnsAsync([
			new(new(department, "reviewed", "account", recording.CallSid, "from", "to"), 4, 2, "scope", profile,
				HostedVoiceStep.OriginalOnly, "challenge", -1, withdrawnOn.AddMinutes(1), withdrawnOn)
			{
				CarrierRecordingNotice = new(HostedVoiceConsentCopy.CarrierRecording("en"), announcementUrl),
				CarrierRecordingConsentRevision = 3, CarrierWithdrawalRequestedOnUtc = withdrawnOn, HasCarrierAudio = true
			}]);
		var service = new HostedDispatchCaseArchive(retention.Object, voice.Object,
			Mock.Of<IHostedDispatchCaptionArchive>(), Mock.Of<IHostedDispatchSmsConsentService>(), recovery.Object,
			recordings.Object, threads.Object, ledger.Object, encryption, TimeProvider.System, new(() => calls.Object));

		(await service.ExportAsync(actor with { DepartmentId = department + 1 }, callId, token)).Should().BeNull();
		var exported = await service.ExportAsync(actor, callId, token);
		using var archive = new ZipArchive(new MemoryStream(exported.Zip));
		using var clip = archive.GetEntry($"carrier-recordings/{recording.RecordingSid}.mp3")!.Open();
		using var bytes = new MemoryStream();
		await clip.CopyToAsync(bytes, token);
		bytes.ToArray().Should().Equal(3, 2, 1);
		var entries = new Dictionary<string, string>();
		foreach (var entry in archive.Entries.Where(entry => entry.Name.EndsWith(".json", StringComparison.Ordinal)))
		{
			using var reader = new StreamReader(entry.Open());
			entries.Add(entry.FullName, await reader.ReadToEndAsync(token));
		}
		using var consent = JsonDocument.Parse(entries["guided-and-live-consent.json"]);
		var carrierConsent = consent.RootElement[0];
		carrierConsent.GetProperty("CarrierNotice").GetString().Should().Be(HostedVoiceConsentCopy.CarrierRecording("en"));
		carrierConsent.GetProperty("CarrierRecordingConsentRevision").GetInt32().Should().Be(3);
		carrierConsent.GetProperty("CarrierWithdrawalRequestedOnUtc").GetDateTimeOffset().Should().Be(withdrawnOn);
		entries["sms-recovered.json"].Should().Contain("Acceso norte");
		entries[$"spoken-replies/{reply}/revision-1.json"].Should().Contain("Gate B").And.Contain("Puerta B");
		entries[$"spoken-replies/{reply}/outcome.json"].Should().Contain("Unconfirmed");
		entries["manifest.json"].Should().Contain("Approved hold");
		entries["manifest.json"].Should().Contain("voice/media-coverage.json#test-media-run");
		entries["voice/media-coverage.json"].Should().Contain("LeaseExpired").And.Contain("StoredBytes");
		entries.Values.Should().OnlyContain(content => !content.Contains(tokenHash) && !content.Contains(announcementUrl));
		retention.Verify(store => store.ReadAsync(actor, callId, token), Times.Exactly(3));
		(await service.ReadCarrierRecordingAsync(actor with { DepartmentId = department + 1 }, callId, recording.RecordingSid, token)).Should().BeNull();
		(await service.ReadCarrierRecordingAsync(actor, callId, recording.RecordingSid, token)).Should().Equal(3, 2, 1);
		retention.Setup(store => store.ReadAsync(actor, callId, token)).ReturnsAsync(status with { State = HostedDispatchEvidenceCaseState.Expired });
		(await service.ReadCarrierRecordingAsync(actor, callId, recording.RecordingSid, token)).Should().BeNull();

		HostedDispatchLanguageEvidenceRow Seal<T>(string key, string prefix, T value) =>
			new(department, key, 1, encryption.Encrypt(prefix + JsonSerializer.Serialize(value))) { CallId = callId };
	}

	[TestCase("intakeEvidenceReview/../../escape")]
	[TestCase("siteHandoff/123/nested")]
	[TestCase("recognitionTerms/bad\\segment")]
	[TestCase("siteHandoff/")]
	public async Task Review_records_with_unsafe_subject_keys_are_rejected(string unsafeKey)
	{
		const int department = 81;
		const int callId = 123;
		var token = CancellationToken.None;
		var actor = new HostedDispatchLanguageApprovalActor(department, "reviewer", HostedDispatchLanguageApprovalSurface.Api);
		var status = new HostedDispatchEvidenceCaseStatus(1, HostedDispatchEvidenceCaseState.Held, "Hold", DateTimeOffset.UtcNow);
		var retention = new Mock<IHostedDispatchEvidenceRetentionService>();
		retention.Setup(service => service.ReadAsync(actor, callId, token)).ReturnsAsync(status);

		var encryption = new EncryptionService();
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(store => store.ReadVoiceMediaAsync(department, callId, token)).ReturnsAsync([]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, It.IsAny<string>(), null, 0, 64, token)).ReturnsAsync([]);
		var prefix = unsafeKey[..(unsafeKey.IndexOf('/') + 1)];
		ledger.Setup(store => store.ReadCaseAsync(department, callId, prefix, null, 0, 64, token)).ReturnsAsync([
			new HostedDispatchLanguageEvidenceRow(department, unsafeKey, 1,
				encryption.Encrypt("resgrid-hosted-intake-review-v1|" + JsonSerializer.Serialize(new { Note = "test" }))) { CallId = callId }
		]);
		ledger.Setup(store => store.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.DepartmentId == department &&
			row.SubjectKey == $"caseArchiveRead/{callId}"), null, token)).ReturnsAsync(true);

		var calls = new Mock<ICallsService>();
		calls.Setup(service => service.GetCallByIdAsync(callId, true)).ReturnsAsync(new Call { CallId = callId, DepartmentId = department });
		var threads = new Mock<IIntakeConversationsRepository>();
		threads.Setup(store => store.GetAllForCallAsync(department, callId, 128, token)).ReturnsAsync([]);
		var recovery = new Mock<IHostedDispatchAmbiguousSmsService>();
		recovery.Setup(service => service.ReadRecoveredCallAsync(department, callId, token)).ReturnsAsync([]);
		var recordings = new Mock<IHostedDispatchLegacyRecordingArchive>();
		recordings.Setup(service => service.ListAsync(department, callId, token)).ReturnsAsync([]);

		var service = new HostedDispatchCaseArchive(retention.Object, Mock.Of<IHostedDispatchVoiceIntakeService>(),
			Mock.Of<IHostedDispatchCaptionArchive>(), Mock.Of<IHostedDispatchSmsConsentService>(), recovery.Object,
			recordings.Object, threads.Object, ledger.Object, encryption, TimeProvider.System, new(() => calls.Object));

		var act = () => service.ExportAsync(actor, callId, token);
		await act.Should().ThrowAsync<System.Security.Cryptography.CryptographicException>();
	}

	[Test]
	public async Task Review_records_with_valid_subject_keys_are_exported()
	{
		const int department = 81;
		const int callId = 123;
		var token = CancellationToken.None;
		var actor = new HostedDispatchLanguageApprovalActor(department, "reviewer", HostedDispatchLanguageApprovalSurface.Api);
		var status = new HostedDispatchEvidenceCaseStatus(1, HostedDispatchEvidenceCaseState.Held, "Hold", DateTimeOffset.UtcNow);
		var retention = new Mock<IHostedDispatchEvidenceRetentionService>();
		retention.Setup(service => service.ReadAsync(actor, callId, token)).ReturnsAsync(status);

		var encryption = new EncryptionService();
		var reviewHash = new string('A', 64);
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(store => store.ReadVoiceMediaAsync(department, callId, token)).ReturnsAsync([]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, It.IsAny<string>(), null, 0, 64, token)).ReturnsAsync([]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "intakeEvidenceReview/", null, 0, 64, token)).ReturnsAsync([
			new HostedDispatchLanguageEvidenceRow(department, $"intakeEvidenceReview/{reviewHash}", 1,
				encryption.Encrypt("resgrid-hosted-intake-review-v1|" + JsonSerializer.Serialize(new { Outcome = "Flagged" }))) { CallId = callId }
		]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "siteHandoff/", null, 0, 64, token)).ReturnsAsync([
			new HostedDispatchLanguageEvidenceRow(department, $"siteHandoff/{callId}", 2,
				encryption.Encrypt("resgrid-hosted-intake-review-v1|" + JsonSerializer.Serialize(new { Summary = "Brief" }))) { CallId = callId }
		]);
		ledger.Setup(store => store.ReadCaseAsync(department, callId, "recognitionTerms/", null, 0, 64, token)).ReturnsAsync([
			new HostedDispatchLanguageEvidenceRow(department, "recognitionTerms/run_1-a", 1,
				encryption.Encrypt("resgrid-recognition-scope-v1|" + JsonSerializer.Serialize(new { Status = "Opened" }))) { CallId = callId }
		]);
		ledger.Setup(store => store.TryAppendAsync(It.Is<HostedDispatchLanguageEvidenceRow>(row => row.DepartmentId == department &&
			row.SubjectKey == $"caseArchiveRead/{callId}"), null, token)).ReturnsAsync(true);

		var calls = new Mock<ICallsService>();
		calls.Setup(service => service.GetCallByIdAsync(callId, true)).ReturnsAsync(new Call { CallId = callId, DepartmentId = department });
		var threads = new Mock<IIntakeConversationsRepository>();
		threads.Setup(store => store.GetAllForCallAsync(department, callId, 128, token)).ReturnsAsync([]);
		var recovery = new Mock<IHostedDispatchAmbiguousSmsService>();
		recovery.Setup(service => service.ReadRecoveredCallAsync(department, callId, token)).ReturnsAsync([]);
		var recordings = new Mock<IHostedDispatchLegacyRecordingArchive>();
		recordings.Setup(service => service.ListAsync(department, callId, token)).ReturnsAsync([]);

		var service = new HostedDispatchCaseArchive(retention.Object, Mock.Of<IHostedDispatchVoiceIntakeService>(),
			Mock.Of<IHostedDispatchCaptionArchive>(), Mock.Of<IHostedDispatchSmsConsentService>(), recovery.Object,
			recordings.Object, threads.Object, ledger.Object, encryption, TimeProvider.System, new(() => calls.Object));

		var exported = await service.ExportAsync(actor, callId, token);
		exported.Should().NotBeNull();
		using var archive = new ZipArchive(new MemoryStream(exported.Zip));
		archive.GetEntry($"intakeEvidenceReview/{reviewHash}/1.json").Should().NotBeNull();
		archive.GetEntry($"siteHandoff/{callId}/2.json").Should().NotBeNull();
		archive.GetEntry("recognitionTerms/run_1-a/1.json").Should().NotBeNull();
	}
}
