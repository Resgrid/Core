using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Filters;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Core;

namespace Resgrid.Tests.Intake;

[TestFixture]
public class MultilingualSecurityAndContinuityRegressionTests
{
	private string _savedApiBaseUrl;
	private string _savedFallbackOrigin;
	private string _savedAuthToken;
	private string _savedApprovedDeployments;
	private string _savedApprovedProfiles;
	private bool _savedHostedEnabled;
	private bool _savedGuidedEnabled;
	private bool _savedIntakeEnabled;
	private string _savedAccountSid;
	private bool _savedRestoreInProgress;

	[SetUp]
	public void SetUp()
	{
		_savedApiBaseUrl = SystemBehaviorConfig.ResgridApiBaseUrl;
		_savedFallbackOrigin = NumberProviderConfig.TwilioPrivateVoiceFallbackOrigin;
		_savedAuthToken = NumberProviderConfig.TwilioAuthToken;
		_savedApprovedDeployments = HostedDispatchLanguageConfig.ApprovedDeploymentsJson;
		_savedApprovedProfiles = HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson;
		_savedHostedEnabled = HostedDispatchLanguageConfig.Enabled;
		_savedGuidedEnabled = HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled;
		_savedIntakeEnabled = IntakeConfig.Enabled;
		_savedAccountSid = NumberProviderConfig.TwilioAccountSid;
		_savedRestoreInProgress = HostedDispatchLanguageConfig.EvidenceRestoreInProgress;
	}

	[TearDown]
	public void TearDown()
	{
		SystemBehaviorConfig.ResgridApiBaseUrl = _savedApiBaseUrl;
		NumberProviderConfig.TwilioPrivateVoiceFallbackOrigin = _savedFallbackOrigin;
		NumberProviderConfig.TwilioAuthToken = _savedAuthToken;
		HostedDispatchLanguageConfig.ApprovedDeploymentsJson = _savedApprovedDeployments;
		HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson = _savedApprovedProfiles;
		HostedDispatchLanguageConfig.Enabled = _savedHostedEnabled;
		HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled = _savedGuidedEnabled;
		IntakeConfig.Enabled = _savedIntakeEnabled;
		NumberProviderConfig.TwilioAccountSid = _savedAccountSid;
		HostedDispatchLanguageConfig.EvidenceRestoreInProgress = _savedRestoreInProgress;
	}

	[Test]
	public void ReadbackAudio_requires_Twilio_ValidateRequest_attribute()
	{
		var method = typeof(HostedDispatchVoiceController).GetMethod(nameof(HostedDispatchVoiceController.ReadbackAudio));
		method.Should().NotBeNull();
		method.GetCustomAttribute<ValidateRequestAttribute>().Should().NotBeNull(
			"ReadbackAudio must verify Twilio signatures before serving synthesized readback audio");
	}

	[Test]
	public void PrivateVoiceIngressFallback_uses_independent_fallback_signature_filter_and_self_contained_dial_twiml()
	{
		var method = typeof(Resgrid.Web.Services.Controllers.TwilioController)
			.GetMethod(nameof(Resgrid.Web.Services.Controllers.TwilioController.PrivateVoiceIngressFallback));
		method.Should().NotBeNull();
		method.GetCustomAttribute<ValidatePrivateVoiceFallbackRequestAttribute>().Should().NotBeNull();
		method.GetCustomAttribute<ValidateRequestAttribute>().Should().BeNull(
			"global ValidateRequest pins ResgridApiBaseUrl and breaks secondary-origin Twilio fallback requests");

		var twiml = PrivateDeskVoiceTwiml.DialIngressFallback("+15551234567", "+15557654321").ToString();
		twiml.Should().Contain("<Dial");
		twiml.Should().NotContain("action=", "ingress fallback Dial must not post back to the failed primary origin");
		twiml.Should().Contain("<Hangup");
	}

	[Test]
	public async Task ValidatePrivateVoiceFallbackRequest_accepts_secondary_origin_signature_and_rejects_primary_or_query_string()
	{
		SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.resgrid.example";
		NumberProviderConfig.TwilioPrivateVoiceFallbackOrigin = "https://fallback.resgrid.example";
		NumberProviderConfig.TwilioAuthToken = "test-twilio-auth-token-0123456789";

		var fallbackUrl = "https://fallback.resgrid.example/api/Twilio/PrivateVoiceIngressFallback";
		var primaryUrl = "https://api.resgrid.example/api/Twilio/PrivateVoiceIngressFallback";
		var fields = new Dictionary<string, string>
		{
			["AccountSid"] = "AC00000000000000000000000000000001",
			["CallSid"] = "CA00000000000000000000000000000001",
			["From"] = "+15552223333",
			["To"] = "+15554445555"
		};

		var filter = new ValidatePrivateVoiceFallbackRequestAttribute();

		var validContext = BuildFilterContext("POST", "", fields, SignTwilio(fallbackUrl, fields, NumberProviderConfig.TwilioAuthToken));
		var executed = false;
		await filter.OnActionExecutionAsync(validContext, () =>
		{
			executed = true;
			return Task.FromResult(new ActionExecutedContext(validContext, [], validContext.Controller));
		});
		executed.Should().BeTrue();
		validContext.Result.Should().BeNull();

		var primarySignedContext = BuildFilterContext("POST", "", fields, SignTwilio(primaryUrl, fields, NumberProviderConfig.TwilioAuthToken));
		await filter.OnActionExecutionAsync(primarySignedContext, () => Task.FromResult(new ActionExecutedContext(primarySignedContext, [], primarySignedContext.Controller)));
		primarySignedContext.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);

		var queryContext = BuildFilterContext("POST", "?extra=1", fields, SignTwilio(fallbackUrl + "?extra=1", fields, NumberProviderConfig.TwilioAuthToken));
		await filter.OnActionExecutionAsync(queryContext, () => Task.FromResult(new ActionExecutedContext(queryContext, [], queryContext.Controller)));
		queryContext.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
	}

	[Test]
	public async Task Pinned_in_flight_guided_voice_session_continues_across_profile_publish_but_stops_on_withdrawal()
	{
		const int dept = 44;
		const string numberId = "num-44";
		const string account = "AC00000000000000000000000000000044";
		const string callSid = "CA00000000000000000000000000000044";
		var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
		var clock = new FixedClock(now);

		HostedDispatchLanguageConfig.Enabled = true;
		HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled = true;
		IntakeConfig.Enabled = true;
		NumberProviderConfig.TwilioAccountSid = account;

		var v1Profile = new HostedVoiceProfile(dept, numberId, "es", "en",
			new(HostedVoiceConsentCopy.Processing("es"), "https://audio.example/p.wav"),
			new(HostedVoiceConsentCopy.Recording("es"), "https://audio.example/r.wav"),
			[
				new("gate", "Gate", "https://audio.example/gate.wav", Choices: [new("1", "North Gate", "details")]),
				new("details", "Details", "https://audio.example/details.wav", Choices: [new("1", "Minor", HostedVoiceBranches.Finish)])
			], []);
		var v2Profile = v1Profile with
		{
			Questions = [new("gate", "Updated Gate", "https://audio.example/gate-v2.wav", Choices: [new("1", "South Gate", HostedVoiceBranches.Finish)])]
		};
		var digestV1 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { v1Profile })));
		var digestV2 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { v2Profile })));

		var currentGrant = new HostedDispatchLanguageReceipt
		{
			DepartmentId = dept, NumberId = numberId, Number = "+15550000044", Revision = 1,
			Purposes = HostedDispatchLanguagePurposes.GuidedVoice,
			Qualification = new() { PublishedProfileReference = digestV1, DeepgramRegion = "us", AzureTranslatorRegion = "eastus", ExpiresOnUtc = now.AddHours(2) }
		};
		var withdrawn = false;

		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.GetCurrentGrantAsync(dept, numberId, It.IsAny<CancellationToken>())).ReturnsAsync(() => currentGrant);
		approvals.Setup(x => x.HasWithdrawalSinceAsync(dept, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => withdrawn);

		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		var phone = new DepartmentPhoneNumber { DepartmentId = dept, DepartmentPhoneNumberId = numberId, PhoneNumber = "+15550000044", Status = (int)DepartmentPhoneNumberStatuses.Active, VoiceCapable = true };
		numbers.Setup(x => x.GetByNumberAsync("+15550000044")).ReturnsAsync(phone);

		var channels = new Mock<IIntakeChannelsRepository>();
		channels.Setup(x => x.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, "+15550000044"))
			.ReturnsAsync(new IntakeChannel { DepartmentId = dept, IsEnabled = true });

		var existingVoice = new Mock<IVoiceIntakeService>();
		existingVoice.Setup(x => x.CheckPublicVoiceEntryAsync(phone, "+15550009999", It.IsAny<DateTime>()))
			.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice, DepartmentId = dept });

		var presence = new Mock<IDispatcherPresenceService>();
		presence.Setup(x => x.GetRoutableAsync(dept, It.IsAny<DateTime>(), It.IsAny<IEnumerable<string>>()))
			.ReturnsAsync(new List<DispatcherDeskMember>());

		var routing = new Mock<IDispatcherRoutingService>();
		var starts = new Mock<IVoiceIntakeSessionsRepository>();
		starts.Setup(x => x.TryReserveHostedStartAsync(dept, callSid, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

		var profiles = new Mock<IHostedDispatchVoiceProfileService>();
		profiles.Setup(x => x.ReadPublishedAsync(dept, numberId, It.IsAny<CancellationToken>())).ReturnsAsync([v1Profile]);
		profiles.Setup(x => x.EffectiveRecognitionTermsAsync(dept, It.IsAny<HostedVoiceProfile>(), It.IsAny<PrivateDispatchSiteRoute>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync([]);

		var intake = new Mock<IIntakeService>();
		intake.Setup(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new IntakeResult { DepartmentId = dept, CallId = 9001 });
		var calls = new Mock<ICallsService>();
		calls.Setup(x => x.GetCallByIdAsync(9001, true)).ReturnsAsync(new Call { CallId = 9001, DepartmentId = dept, CallSource = (int)CallSources.VoiceIntake, SourceIdentifier = callSid, State = (int)CallStates.Pending });

		var rows = new List<HostedDispatchLanguageEvidenceRow>();
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(x => x.LatestAsync(dept, It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int d, string key, CancellationToken _) => rows.LastOrDefault(r => r.DepartmentId == d && r.SubjectKey == key));
		ledger.Setup(x => x.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? expectedGrant, CancellationToken _) =>
			{
				if (expectedGrant.HasValue && expectedGrant.Value != currentGrant.Revision)
					return false;
				rows.Add(row);
				return true;
			});

		var items = new Mock<IDispatcherQueueItemsRepository>();
		var access = new Mock<IDispatchAccessService>();
		var carrier = new Mock<IHostedCarrierRecordingService>();

		var service = new HostedDispatchVoiceIntakeService(approvals.Object, ledger.Object, new EncryptionService(), presence.Object,
			routing.Object, existingVoice.Object, numbers.Object, profiles.Object, new Lazy<ICallsService>(() => calls.Object),
			channels.Object, clock, items.Object, access.Object, starts.Object, new Lazy<IIntakeService>(() => intake.Object),
			new Lazy<IHostedCarrierRecordingService>(() => carrier.Object));

		var leg = new HostedVoiceLeg(dept, numberId, account, callSid, "+15550009999", "+15550000044");
		var offered = await service.OfferAsync(leg, "es", CancellationToken.None);
		var rec = await service.ConfirmAsync(leg, offered.Challenge, "1", CancellationToken.None);
		var ready = await service.ConfirmAsync(leg, rec.Challenge, "1", CancellationToken.None);
		ready.Step.Should().Be(HostedVoiceStep.Ready);

		// Publish v2 profile (bumps grant revision & published digest) mid-call.
		currentGrant = currentGrant with
		{
			Revision = 2,
			Qualification = currentGrant.Qualification with { PublishedProfileReference = digestV2 }
		};

		var answered1 = await service.ChooseAsync(leg, ready.Challenge, "1", CancellationToken.None);
		answered1.Should().NotBeNull("active pinned session must survive a profile publish");
		var nextQ = await service.AdvanceAsync(leg, answered1.Challenge, CancellationToken.None);
		nextQ.Should().NotBeNull();
		nextQ.Question.Key.Should().Be("details");

		// If a withdrawal occurred between revisions, the pinned session must stop immediately.
		withdrawn = true;
		(await service.ChooseAsync(leg, nextQ.Challenge, "1", CancellationToken.None)).Should().BeNull();

		// When there is no withdrawal, the pinned session finishes cleanly on its original script.
		withdrawn = false;
		var answered2 = await service.ChooseAsync(leg, nextQ.Challenge, "1", CancellationToken.None);
		answered2.Should().NotBeNull();
		(await service.CompleteGuidedAsync(answered2, CancellationToken.None)).Should().BeTrue();
	}

	[Test]
	public async Task Approved_glossary_phrases_come_from_the_concrete_service_without_a_voice_profile()
	{
		// PR 606 review: the SMS preview's glossary check used to call EffectiveRecognitionTermsAsync with a null profile, which threw a
		// NullReferenceException in the concrete service (mocks hid it). This exercises the real service.
		const int dept = 46;
		var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
		var actor = new HostedDispatchLanguageApprovalActor(dept, "reviewer", HostedDispatchLanguageApprovalSurface.Web);
		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.GetAsync(actor, "en", It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Ok(null));
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(x => x.GetForDepartmentAsync(dept, It.IsAny<string>())).ReturnsAsync(new DepartmentPhoneNumber
		{
			DepartmentId = dept, DepartmentPhoneNumberId = "number-46", VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active
		});
		numbers.Setup(x => x.GetAllForDepartmentAsync(dept)).ReturnsAsync([new DepartmentPhoneNumber
		{
			DepartmentId = dept, DepartmentPhoneNumberId = "number-46", VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active
		}]);
		var config = new Mock<IDispatcherDeskConfigService>();
		config.Setup(x => x.GetConfigAsync(dept, true)).ReturnsAsync(new DispatcherDeskConfig());
		HostedDispatchLanguageEvidenceRow glossary = null;
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(x => x.LatestAsync(dept, "voiceRecognitionGlossary", It.IsAny<CancellationToken>())).ReturnsAsync(() => glossary);
		ledger.Setup(x => x.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) => (glossary = row) != null);
		var service = new HostedDispatchVoiceProfileService(approvals.Object, numbers.Object, ledger.Object,
			new EncryptionService(), new FixedClock(now), config.Object, Mock.Of<ICacheProvider>());

		(await service.ApprovedGlossaryPhrasesAsync(dept, now, CancellationToken.None)).Should().BeEmpty();

		(await service.SaveGlossaryAsync(actor, 0,
		[
			new HostedVoiceGlossaryTerm(null, "es", "Calle Mayor", ["Mayor"], 10, null, null, Approved: true),
			new HostedVoiceGlossaryTerm(null, "en", "Station 4", [], 5, now.AddDays(-1), now.AddDays(1), Approved: true),
			new HostedVoiceGlossaryTerm(null, "en", "Draft Term", [], 5, null, null, Approved: false),
			new HostedVoiceGlossaryTerm(null, "en", "Old Gate", [], 5, null, now.AddMinutes(-1), Approved: true),
			new HostedVoiceGlossaryTerm(null, "en", "New Gate", [], 5, now.AddHours(1), null, Approved: true)
		], CancellationToken.None)).Should().BeTrue();

		(await service.ApprovedGlossaryPhrasesAsync(dept, now, CancellationToken.None))
			.Should().BeEquivalentTo(["Calle Mayor", "Mayor", "Station 4"]);
	}

	[Test]
	public async Task Offline_voice_profile_snapshot_succeeds_during_db_outage_and_respects_journal_withdrawal()
	{
		const int dept = 45;
		const string numberId = "number-45";
		var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
		var clock = new FixedClock(now);
		var actor = new HostedDispatchLanguageApprovalActor(dept, "reviewer", HostedDispatchLanguageApprovalSurface.Web);
		var profiles = new[]
		{
			new HostedVoiceProfile(dept, numberId, "es", "en",
				new(HostedVoiceConsentCopy.Processing("es"), "https://audio.example/p.wav"),
				new(HostedVoiceConsentCopy.Recording("es"), "https://audio.example/r.wav"),
				[new("location", "Location", "https://audio.example/l.wav")], [])
		};
		var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profiles)));
		HostedDispatchLanguageConfig.Enabled = true;
		HostedDispatchLanguageConfig.ApprovedDeploymentsJson = JsonSerializer.Serialize(new[]
		{
			new HostedDispatchLanguageQualification
			{
				DepartmentId = dept, NumberId = numberId, PolicyVersion = "private-dispatch-language-v1", SiteName = "Plant A",
				TwilioRegion = "us1", DeepgramRegion = "us", AzureTranslatorRegion = "eastus",
				Purposes = HostedDispatchLanguagePurposes.GuidedVoice, StaffedFallbackNumber = "+15551230000",
				PublishedProfileReference = digest, ExpiresOnUtc = now.AddHours(2),
				ProviderReviewReference = "PR-1", RetentionPolicyReference = "RP-1", FallbackDrillReference = "FD-1"
			}
		});

		var grant = new HostedDispatchLanguageReceipt
		{
			DepartmentId = dept, NumberId = numberId, Revision = 3,
			Purposes = HostedDispatchLanguagePurposes.GuidedVoice,
			Qualification = new() { PublishedProfileReference = digest, ExpiresOnUtc = now.AddHours(2) }
		};
		var dbOutage = false;
		var journalWithdrawn = false;

		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.GetAsync(actor, "en", It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Ok(null));
		approvals.Setup(x => x.GetCurrentGrantAsync(dept, numberId, It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => dbOutage ? null : grant);
		approvals.Setup(x => x.GetCurrentGrantOrThrowOnOutageAsync(dept, numberId, It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => dbOutage ? throw new TimeoutException("Primary DB unreachable") : grant);

		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(x => x.GetForDepartmentAsync(dept, It.IsAny<string>())).ReturnsAsync(new DepartmentPhoneNumber
		{
			DepartmentId = dept, DepartmentPhoneNumberId = numberId, VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active
		});
		numbers.Setup(x => x.GetAllForDepartmentAsync(dept)).ReturnsAsync([new DepartmentPhoneNumber
		{
			DepartmentId = dept, DepartmentPhoneNumberId = numberId, VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active
		}]);
		var config = new Mock<IDispatcherDeskConfigService>();
		config.Setup(x => x.GetConfigAsync(dept, true)).ReturnsAsync(new DispatcherDeskConfig());

		var snapshots = new Dictionary<string, string>();
		var cache = new Mock<ICacheProvider>();
		cache.Setup(x => x.IsConnected()).Returns(true);
		cache.Setup(x => x.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string key) => snapshots.GetValueOrDefault(key));
		cache.Setup(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
			.ReturnsAsync((string key, string value, TimeSpan _) => { snapshots[key] = value; return true; });

		HostedDispatchLanguageEvidenceRow saved = null;
		HostedDispatchLanguageEvidenceRow langReview = null;
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(x => x.LatestAsync(dept, "voiceProfiles", It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => dbOutage ? throw new TimeoutException("Primary DB unreachable") : saved);
		ledger.Setup(x => x.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) =>
				(row.SubjectKey == "voiceProfiles" ? saved = row : langReview = row) != null);
		ledger.Setup(x => x.LatestForSubjectsAsync(dept, It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => langReview == null ? [] : [langReview]);

		var lifecycle = new Mock<IHostedEvidenceLifecycleRepository>();
		lifecycle.Setup(x => x.HasJournalWithdrawalOrClosure(dept, 3)).Returns(() => journalWithdrawn);

		var service = new HostedDispatchVoiceProfileService(approvals.Object, numbers.Object, ledger.Object,
			new EncryptionService(), clock, config.Object, cache.Object, lifecycle.Object);

		(await service.SaveAsync(actor, 0, profiles, CancellationToken.None)).Should().BeTrue();
		(await service.ApproveDraftLanguageAsync(actor, "es", digest, CancellationToken.None)).Should().BeTrue();
		(await service.PublishAsync(actor, 1, CancellationToken.None)).Should().BeTrue();

		// Both evidence store AND approvals DB are completely down -> Redis snapshot still succeeds.
		dbOutage = true;
		(await service.ReadPublishedAsync(dept, numberId, CancellationToken.None)).Should().BeEquivalentTo(profiles);

		// Local retention journal records withdrawal -> fails closed even while DB is down.
		journalWithdrawn = true;
		await FluentActions.Awaiting(() => service.ReadPublishedAsync(dept, numberId, CancellationToken.None))
			.Should().ThrowAsync<TimeoutException>();
	}

	private static ActionExecutingContext BuildFilterContext(string method, string queryString, Dictionary<string, string> fields, string signature)
	{
		var httpContext = new DefaultHttpContext();
		httpContext.Request.Method = method;
		httpContext.Request.QueryString = new QueryString(queryString);
		httpContext.Request.ContentType = "application/x-www-form-urlencoded";
		httpContext.Request.Form = new FormCollection(fields.ToDictionary(pair => pair.Key, pair => new StringValues(pair.Value)));
		if (signature != null)
			httpContext.Request.Headers["X-Twilio-Signature"] = signature;

		var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
		return new ActionExecutingContext(actionContext, [], new Dictionary<string, object>(), controller: new object());
	}

	private static string SignTwilio(string url, Dictionary<string, string> parameters, string authToken)
	{
		var builder = new StringBuilder(url);
		foreach (var key in parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))
		{
			builder.Append(key);
			builder.Append(parameters[key]);
		}
		var hash = HMACSHA1.HashData(Encoding.UTF8.GetBytes(authToken), Encoding.UTF8.GetBytes(builder.ToString()));
		return Convert.ToBase64String(hash);
	}

	private sealed class FixedClock(DateTimeOffset now) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => now;
	}
}
