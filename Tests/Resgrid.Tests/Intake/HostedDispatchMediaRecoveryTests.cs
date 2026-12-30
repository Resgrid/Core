using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

[TestFixture]
public class HostedDispatchMediaRecoveryTests
{
	[Test]
	public async Task A_reviewed_publication_can_be_read_without_the_designer_while_its_approval_is_current()
	{
		const int department = 41;
		const string numberId = "number-41";
		var token = CancellationToken.None;
		var clock = new SnapshotClock();
		var actor = new HostedDispatchLanguageApprovalActor(department, "reviewer", HostedDispatchLanguageApprovalSurface.Web);
		var profiles = new[] { new HostedVoiceProfile(department, numberId, "es", "en",
			new(HostedVoiceConsentCopy.Processing("es"), "https://audio.example/consent.wav"),
			new(HostedVoiceConsentCopy.Recording("es"), "https://audio.example/recording.wav"),
			[new("location", "Location", "https://audio.example/site.wav")], []) };
		var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profiles)));
		var grant = new HostedDispatchLanguageReceipt { Revision = 2, NumberId = numberId, DepartmentId = department,
			Purposes = HostedDispatchLanguagePurposes.GuidedVoice, Qualification = new() { PublishedProfileReference = digest, ExpiresOnUtc = clock.Now.AddHours(1) } };
		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(service => service.GetAsync(actor, "en", token)).ReturnsAsync(HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Ok(null));
		approvals.Setup(service => service.GetCurrentGrantAsync(department, numberId, It.IsAny<CancellationToken>())).ReturnsAsync(() => grant);
		approvals.Setup(service => service.GetCurrentGrantOrThrowOnOutageAsync(department, numberId, It.IsAny<CancellationToken>())).ReturnsAsync(() => grant);
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(service => service.GetForDepartmentAsync(department, It.IsAny<string>())).ReturnsAsync(new DepartmentPhoneNumber
			{ DepartmentId = department, DepartmentPhoneNumberId = numberId, VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active });
		numbers.Setup(service => service.GetAllForDepartmentAsync(department)).ReturnsAsync([new DepartmentPhoneNumber
			{ DepartmentId = department, DepartmentPhoneNumberId = numberId, VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active }]);
		var config = new Mock<IDispatcherDeskConfigService>();
		config.Setup(service => service.GetConfigAsync(department, true)).ReturnsAsync(new DispatcherDeskConfig());
		var cache = new Mock<ICacheProvider>();
		var snapshots = new Dictionary<string, string>();
		cache.Setup(service => service.IsConnected()).Returns(true);
		cache.Setup(service => service.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string key) => snapshots.GetValueOrDefault(key));
		cache.Setup(service => service.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
			.ReturnsAsync((string key, string value, TimeSpan _) => snapshots.TryAdd(key, value));
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		HostedDispatchLanguageEvidenceRow saved = null;
		HostedDispatchLanguageEvidenceRow languageReview = null;
		var designerDown = false;
		ledger.Setup(store => store.LatestAsync(department, "voiceProfiles", It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => designerDown ? throw new TimeoutException("Designer unavailable") : saved);
		ledger.Setup(store => store.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), token))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) =>
				(row.SubjectKey == "voiceProfiles" ? saved = row : languageReview = row) != null);
		ledger.Setup(store => store.LatestForSubjectsAsync(department, It.IsAny<IEnumerable<string>>(), token))
			.ReturnsAsync(() => languageReview == null ? [] : [languageReview]);
		var service = new HostedDispatchVoiceProfileService(approvals.Object, numbers.Object, ledger.Object,
			new EncryptionService(), clock, config.Object, cache.Object);

		(await service.SaveAsync(actor, 0, profiles, token)).Should().BeTrue();
		snapshots.Should().BeEmpty();
		(await service.PublishAsync(actor, 1, token)).Should().BeFalse();
		(await service.ApproveDraftLanguageAsync(actor, "es", digest, token)).Should().BeTrue();
		(await service.PublishAsync(actor, 1, token)).Should().BeTrue();
		snapshots.Values.Should().ContainSingle().Subject.Should().StartWith("enc2:");
		designerDown = true;
		(await service.ReadPublishedAsync(department, numberId, token)).Should().BeEquivalentTo(profiles);

		var currentGrant = grant;
		grant = null;
		await FluentActions.Awaiting(() => service.ReadPublishedAsync(department, numberId, token)).Should().ThrowAsync<TimeoutException>();
		grant = currentGrant;
		clock.Now = clock.Now.AddHours(2);
		await FluentActions.Awaiting(() => service.ReadPublishedAsync(department, numberId, token)).Should().ThrowAsync<TimeoutException>();

		saved = null;
		designerDown = false;
		(await service.ReadPublishedAsync(department, numberId, token)).Should().BeNull();
	}

	[TestCase(4, 80)]
	[TestCase(2, 300)]
	public async Task Discontinuous_media_records_the_tail_without_joining_or_fabricating_audio(int chunk, int timestamp)
	{
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		var start = new HostedVoiceMediaStart(41, Guid.NewGuid().ToString("N"), "voice/test", HostedVoiceMediaKind.Guided, null, 0, 1, "voice/test", 2, 1);
		var run = new HostedVoiceMediaRun(ledger.Object, start);
		using var first = Frame(1, 20);
		using var discontinuity = Frame(chunk, timestamp);
		var received = run.ReadAudio(first.RootElement, 320);
		run.StoredBytes = received.Length;

		run.ReadAudio(discontinuity.RootElement, 320).Should().BeNull();
		await run.FinishAsync();

		ledger.Verify(store => store.EndVoiceMediaAsync(41, start.RunId, new(160, 160, 1, chunk),
			HostedVoiceMediaEnd.DiscontinuousAudio, It.IsAny<CancellationToken>()), Times.Once);
	}

	private static JsonDocument Frame(int index, int timestamp) => JsonSerializer.SerializeToDocument(new
	{
		media = new { track = "inbound", chunk = index.ToString(), timestamp = timestamp.ToString(), payload = Convert.ToBase64String(new byte[160]) }
	});

	private sealed class SnapshotClock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
		public override DateTimeOffset GetUtcNow() => Now;
	}
}
