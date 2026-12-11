using System;
using System.Collections.Generic;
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
public sealed class HostedDispatchCaptionArchiveTests
{
	[Test]
	public async Task Caption_review_pages_the_paired_originals_and_rebuilds_audio_only_for_an_authorized_call()
	{
		const int department = 22;
		const int callId = 101;
		const string leg = "CA11111111111111111111111111111111";
		var token = CancellationToken.None;
		var actor = new HostedDispatchLanguageApprovalActor(department, "manager", HostedDispatchLanguageApprovalSurface.Api);
		var session = new HostedCaptionArchiveSession(Guid.NewGuid().ToString("N"), leg, "es", "en", DateTimeOffset.UtcNow, "Reviewed notice");
		var receipt = new HostedVoiceIntakeReceipt(new(department, "private-number", null, leg, null, null), 1, 1, null, null,
			HostedVoiceStep.GuidedCompleted, null, -1, session.StartedOnUtc, session.StartedOnUtc);
		var intake = new Mock<IHostedDispatchVoiceIntakeService>();
		intake.Setup(i => i.ReviewCallAsync(actor, callId, token)).ReturnsAsync([receipt]);

		var encryption = new EncryptionService();
		var segmentKey = HostedDispatchCaptionArchive.SegmentKey(session.Id);
		var audioKey = HostedDispatchCaptionArchive.AudioKey(session.Id);
		var rows = new List<HostedDispatchLanguageEvidenceRow>();
		HostedDispatchLanguageEvidenceRow Seal<T>(string key, int revision, T value) =>
			new(department, key, revision, encryption.Encrypt(HostedDispatchCaptionArchive.MediaContext(department, key, revision) + JsonSerializer.Serialize(value)));
		var revision = 0;
		for (var index = 1; index <= 38; index++)
		{
			if (index == 18)
				continue;
			var original = new HostedLiveCaption(index, index, "Puerta B", null, 0.85, index + 0.5);
			rows.Add(Seal(segmentKey, ++revision, original));
			if (index != 12)
				rows.Add(Seal(segmentKey, ++revision, original with { Translation = "Gate B" }));
		}
		rows.Add(Seal(audioKey, 1, new byte[] { 0xff, 0x88 }));
		rows.Add(Seal(audioKey, 2, new byte[] { 0x77, 0xff }));

		var repository = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		var ledger = repository.Object;
		repository.Setup(r => r.LatestAsync(department, It.IsAny<string>(), token)).ReturnsAsync((int _, string key, CancellationToken _) =>
			rows.LastOrDefault(row => row.SubjectKey == key));
		repository.Setup(r => r.ReadBeforeAsync(department, It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int>(), token))
			.ReturnsAsync((int _, string key, int? before, int limit, CancellationToken _) => SelectRows(key, before, limit));
		repository.Setup(r => r.ReadAsync(department, It.IsAny<string>(), 64, token))
			.ReturnsAsync((int _, string key, int limit, CancellationToken _) => SelectRows(key, null, limit));
		repository.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), 1, token))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) => { rows.Add(row); return true; });
		repository.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), null, token))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) => { rows.Add(row); return true; });

		var archive = new HostedDispatchCaptionArchive(intake.Object, ledger, encryption, TimeProvider.System);
		(await archive.RegisterAsync(department, 1, session, token)).Should().BeTrue();
		var first = await archive.ReviewAsync(actor, callId, session.Id, null, token);
		first.Captions.Should().HaveCount(32);
		first.Captions.Should().OnlyContain(caption => caption.Original == "Puerta B" && caption.EndSeconds > caption.StartSeconds);
		first.Captions.Single(caption => caption.Index == 12).Translation.Should().BeNull();
		first.Captions.Should().NotContain(caption => caption.Index == 18);
		var earlier = await archive.ReviewAsync(actor, callId, session.Id, first.BeforeIndex, token);
		earlier.Captions.Select(caption => caption.Index).Should().Equal(1, 2, 3, 4, 5);
		var originalOnly = await archive.ReadCorrectionsAsync(actor, callId, session.Id, 12, null, token);
		originalOnly.Caption.Translation.Should().BeNull();
		(await archive.OriginalAudioAsync(actor, callId, session.Id, token)).Should().Equal(G711Audio.ToWave([0xff, 0x88, 0x77, 0xff]));
		(await archive.ReviewAsync(actor, callId + 1, session.Id, null, token)).Should().BeNull();
		(await archive.OriginalAudioAsync(actor with { DepartmentId = department + 1 }, callId, session.Id, token)).Should().BeNull();
		(await archive.CorrectAsync(actor, callId, session.Id, 38, 0, "Gate D", "Verified from the recording", token)).Should().BeTrue();
		(await archive.CorrectAsync(actor, callId, session.Id, 38, 0, "Gate E", "Stale correction", token)).Should().BeFalse();
		(await archive.CorrectAsync(actor, callId + 1, session.Id, 38, 1, "Gate E", "Wrong call", token)).Should().BeFalse();
		var corrections = await archive.ReadCorrectionsAsync(actor, callId, session.Id, 38, null, token);
		corrections.Caption.Translation.Should().Be("Gate B");
		corrections.Corrections.Should().ContainSingle(c => c.Text == "Gate D" && c.ActorId == actor.UserId);

		IReadOnlyList<HostedDispatchLanguageEvidenceRow> SelectRows(string key, int? before, int limit) =>
			rows.Where(row => row.SubjectKey == key && (!before.HasValue || row.Revision < before)).OrderByDescending(row => row.Revision).Take(limit).ToArray();
	}
}
