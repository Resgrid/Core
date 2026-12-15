using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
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
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public class HostedDispatchSmsConsentTests
{
	private const int Dept = 17;
	private const string Operator = "dispatcher";
	private const string ItemId = "work-item";
	private const string Master = "+15555550100";
	private const string PrivateNumber = "+15555550101";
	private static readonly HostedDispatchLanguageApprovalActor Actor = new(Dept, Operator, HostedDispatchLanguageApprovalSurface.Api);
	private static readonly CancellationToken Ct = CancellationToken.None;
	private HostedDispatchSmsConsentService _service;
	private IntakeConversation _thread;
	private DispatcherQueueItem _item;
	private HostedDispatchLanguageReceipt _grant;
	private bool _unique;
	private string _notice;
	private int _outboundCount;
	private Func<Task> _beforeNoticeConfirmation;
	private string _submittedReply;
	private ReviewedSmsDeliveryState _deliveryState;
	private DispatcherLanguageProfile _profile;
	private Mock<IHostedDispatchVoiceProfileService> _glossary;
	private (bool Host, bool Sms, string Signing, string Master, string TranslatorRegion, string TranslatorKey) _previous;

	[SetUp]
	public void SetUp()
	{
		_previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.WrittenAssistanceEnabled, HostedDispatchLanguageConfig.ChallengeSigningKey,
			NumberProviderConfig.TwilioResgridNumber, HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey);
		HostedDispatchLanguageConfig.Enabled = true;
		HostedDispatchLanguageConfig.WrittenAssistanceEnabled = true;
		HostedDispatchLanguageConfig.ChallengeSigningKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
		NumberProviderConfig.TwilioResgridNumber = Master;
		HostedDispatchLanguageConfig.AzureTranslatorRegion = "westeurope";
		HostedDispatchLanguageConfig.AzureTranslatorKey = "synthetic-test-key";
		_unique = true;
		_notice = null;
		_outboundCount = 0;
		_beforeNoticeConfirmation = null;
		_submittedReply = null;
		_deliveryState = ReviewedSmsDeliveryState.Pending;
		_profile = new DispatcherLanguageProfile { SpokenLanguages = ["es"], WrittenLanguages = ["en"] };
		_grant = new HostedDispatchLanguageReceipt
		{
			DepartmentId = Dept, NumberId = "n-1", Revision = 3, Purposes = HostedDispatchLanguagePurposes.WrittenTranslation,
			Qualification = new HostedDispatchLanguageQualification { AzureTranslatorRegion = "West Europe" }, QualificationDigest = "qualification"
		};
		_thread = new IntakeConversation
		{
			IntakeConversationId = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CallId = 33, DeskItemId = ItemId,
			IntakeChannelId = "sms-private-channel",
			ChannelType = (int)IntakeChannelTypes.Sms, Handler = (int)IntakeConversationHandlers.Dispatcher,
			ParticipantAddress = "+15555550102", InboundAddress = PrivateNumber, ReplyFromAddress = Master, AssignedUserId = Operator
		};
		_item = new DispatcherQueueItem
		{
			DispatcherQueueItemId = ItemId, DepartmentId = Dept, CallId = 33, Kind = (int)DispatcherQueueItemKinds.Text,
			State = (int)DispatcherQueueItemStates.Accepted, AssignedUserId = Operator,
			ExternalReference = DispatcherRoutingPolicy.IntakeReference(_thread.IntakeConversationId)
		};
		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(a => a.GetCurrentGrantAsync(Dept, "n-1", It.IsAny<CancellationToken>())).ReturnsAsync(() => _grant);
		approvals.Setup(a => a.HistoryAsync(Actor, null, Ct))
			.ReturnsAsync(HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageReceipt>>.Ok([]));
		var departments = new Mock<IDepartmentsService>();
		departments.Setup(d => d.GetDepartmentMemberAsync(Operator, Dept, true)).ReturnsAsync(new DepartmentMember
			{ DepartmentId = Dept, DepartmentMemberId = 123, UserId = Operator });
		var access = new Mock<IDispatchAccessService>();
		access.Setup(a => a.CanUseDispatchAsync(Dept, Operator)).ReturnsAsync(true);
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(n => n.GetByNumberAsync(PrivateNumber)).ReturnsAsync(new DepartmentPhoneNumber
			{ DepartmentId = Dept, DepartmentPhoneNumberId = "n-1", Status = (int)DepartmentPhoneNumberStatuses.Active });
		var items = new Mock<IDispatcherQueueItemsRepository>();
		items.Setup(i => i.GetItemAsync(ItemId)).ReturnsAsync(_item);
		var calls = new Mock<ICallsService>();
		calls.Setup(c => c.GetCallByIdAsync(33, true)).ReturnsAsync(new Call { DepartmentId = Dept, CallId = 33, State = (int)CallStates.Pending });
		calls.Setup(c => c.GetCallByIdAsync(34, true)).ReturnsAsync(new Call { DepartmentId = Dept, CallId = 34, ContactNumber = _thread.ParticipantAddress });
		calls.Setup(c => c.GetCallByIdAsync(35, true)).ReturnsAsync(new Call { DepartmentId = Dept + 1, CallId = 35, ContactNumber = _thread.ParticipantAddress });
		var received = new Mock<IIntakeMessagesRepository>();
		received.Setup(repo => repo.GetByCallIdsAsync(Dept, It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 34 })))).ReturnsAsync([
			new() { DepartmentId = Dept, CallId = 34, IntakeChannelId = _thread.IntakeChannelId, Sender = _thread.ParticipantAddress,
				ChannelType = (int)IntakeChannelTypes.Sms, State = (int)IntakeMessageStates.CallCreated }]);
		var presence = new Mock<IDispatcherPresenceService>();
		presence.Setup(p => p.GetDeskAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => new DispatcherDeskSnapshot
		{
			Enabled = true, Members = [new() { UserId = Operator, IsOnDuty = true, LanguageProfile = _profile }]
		});
		var threads = new Mock<IIntakeConversationsRepository>();
		threads.Setup(t => t.GetByIdAsync(_thread.IntakeConversationId)).ReturnsAsync(_thread);
		threads.Setup(t => t.HasUniqueSmsReplyRouteAsync(_thread, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _unique);
		var transport = new Mock<IHostedDispatchSmsTransport>();
		transport.Setup(t => t.SendLanguageNoticeAsync(_thread, Operator, It.IsAny<string>())).Returns(async (IntakeConversation _, string _, string notice) =>
		{
			_notice = notice;
			_outboundCount++;
			if (_beforeNoticeConfirmation != null)
				await _beforeNoticeConfirmation();
			return new IntakeConversationMessage { Status = (int)IntakeConversationMessageStatuses.Sent, ProviderMessageId = "SM-notice" };
		});
		transport.Setup(t => t.SendReviewedReplyAsync(_thread, Operator, It.IsAny<string>(), It.IsAny<Uri>(), It.IsAny<Func<Task<bool>>>()))
			.Returns(async (IntakeConversation _, string _, string text, Uri _, Func<Task<bool>> permitted) =>
			{
				if (!await permitted())
					return new IntakeConversationMessage { Error = "ReviewedPermissionChanged" };
				_submittedReply.Should().BeNull("an approved reply may be submitted only once");
				_submittedReply = text;
				return new IntakeConversationMessage { Status = (int)IntakeConversationMessageStatuses.Sent, ProviderMessageId = "SM-reply" };
			});
		var delivery = new Mock<IReviewedSmsDeliveryService>();
		delivery.Setup(d => d.PrepareAsync(Dept, _thread.ParticipantAddress, _thread.CallId, It.IsAny<CancellationToken>()))
			.ReturnsAsync(Guid.NewGuid().ToString("N"));
		delivery.Setup(d => d.ReadAsync(Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(() => _deliveryState);
		var rows = new Dictionary<(int, string), HostedDispatchLanguageEvidenceRow>();
		var evidence = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		evidence.Setup(r => r.LatestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int dept, string key, CancellationToken _) => rows.GetValueOrDefault((dept, key)));
		bool Append(HostedDispatchLanguageEvidenceRow row, int? grant)
		{
			var key = (row.DepartmentId, row.SubjectKey);
			if (grant.HasValue && grant != _grant?.Revision || row.Revision != (rows.GetValueOrDefault(key)?.Revision ?? 0) + 1)
				return false;
			row.Evidence.Should().StartWith("enc2:");
			rows[key] = row;
			return true;
		}
		evidence.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? grant, CancellationToken _) => Append(row, grant));
		evidence.Setup(r => r.TryAppendIfCurrentAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int>(),
				It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int grant, string subject, int revision, CancellationToken _) =>
				rows.GetValueOrDefault((row.DepartmentId, subject))?.Revision == revision && Append(row, grant));
		evidence.Setup(r => r.TryAppendCaseProjectionAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<string>(), It.IsAny<int>(), Ct))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, string subject, int revision, CancellationToken _) =>
				rows.GetValueOrDefault((row.DepartmentId, subject))?.Revision == revision && Append(row, null));
		_glossary = new Mock<IHostedDispatchVoiceProfileService>();
		_service = new HostedDispatchSmsConsentService(approvals.Object, departments.Object, access.Object, numbers.Object, items.Object,
			new Lazy<ICallsService>(() => calls.Object), presence.Object, threads.Object, Mock.Of<IIntakeBlockedSendersRepository>(),
			new Lazy<IHostedDispatchSmsTransport>(() => transport.Object), evidence.Object, new EncryptionService(), TimeProvider.System, delivery.Object, received.Object,
			profiles: _glossary.Object);
	}

	[TearDown]
	public void Restore() => (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.WrittenAssistanceEnabled,
		HostedDispatchLanguageConfig.ChallengeSigningKey, NumberProviderConfig.TwilioResgridNumber,
		HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey) = _previous;

	[Test]
	public async Task Archived_original_can_be_linked_only_after_reporter_confirmation_and_to_the_same_private_line()
	{
		var message = new IntakeConversationMessage { IntakeConversationMessageId = Guid.NewGuid().ToString("D"), CallNoteId = 1,
			ProviderMessageId = "SM-test-case-link" };
		var sourceKey = $"source/{_thread.IntakeConversationId}/{message.IntakeConversationMessageId}";
		await _service.RecordInboundAsync(_thread, message, "El incidente es en la puerta B.", Ct);
		(await _service.LinkOriginalToCaseAsync(Actor, 33, 34, _thread.IntakeConversationId, sourceKey, "Verified with reporter", false, Ct)).Should().BeFalse();
		(await _service.LinkOriginalToCaseAsync(Actor, 33, 35, _thread.IntakeConversationId, sourceKey, "Verified with reporter", true, Ct)).Should().BeFalse();
		(await _service.LinkOriginalToCaseAsync(Actor, 33, 34, _thread.IntakeConversationId, sourceKey, "Verified with reporter", true, Ct)).Should().BeTrue();
		(await _service.LinkOriginalToCaseAsync(Actor, 33, 34, _thread.IntakeConversationId, sourceKey, "Verified with reporter", true, Ct)).Should().BeTrue();
		_thread.CallId.Should().Be(33);
	}

	[Test]
	public async Task An_explicitly_addressed_thread_still_requires_independent_permission_and_omits_the_reference_from_provider_input()
	{
		_thread.ExplicitSmsReply = true;
		_unique = false;
		await OperatorReviewAsync();
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		var reference = IntakeSmsThreadReference.For(_thread.IntakeConversationId);
		_notice.Should().Contain(reference + " ES " + Code());
		await _service.RecordInboundAsync(_thread, AddressedMessage(), IntakeSmsThreadReference.For(Guid.NewGuid().ToString("D")) + " ES " + Code(), Ct);
		(await _service.PreviewReplyAsync(Actor, ItemId, "Which gate?", (_, _) => throw new InvalidOperationException(), Ct)).Should().BeNull();
		await _service.RecordInboundAsync(_thread, AddressedMessage(), reference + " ES " + Code(), Ct);

		var message = AddressedMessage();
		var original = reference + "  Puerta 4 ";
		await _service.RecordInboundAsync(_thread, message, original, Ct);
		var translated = await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", (input, _) =>
		{
			input.Text.Should().Be("Puerta 4 ");
			return Task.FromResult("Gate 4");
		}, Ct);
		translated.Original.Should().Be(original);
		var preview = await _service.PreviewReplyAsync(Actor, ItemId, "Which gate?", (_, _) => Task.FromResult("Que puerta?"), Ct);
		preview.SmsText.Should().Contain(reference).And.Contain("Que puerta?");
		(await _service.SendReplyAsync(Actor, ItemId, preview.Id, Ct)).Status.Should().Be(HostedSmsReplyStatus.CarrierAccepted);
		_submittedReply.Should().Be(preview.SmsText);
	}

	[Test]
	public async Task Regional_translation_requires_all_permissions_and_preserves_the_exact_original()
	{
		var message = Message();
		const string original = "  Pasillo B, nivel 15.\nCaja azul.  ";
		await _service.RecordInboundAsync(_thread, message, original, Ct);
		var requests = 0;
		Task<string> Translate(HostedSmsTranslationRequest input, CancellationToken _)
		{
			requests++;
			input.Text.Should().Be(original);
			input.From.Should().Be("es");
			input.To.Should().Be("en");
			input.Region.Should().Be("West Europe");
			return Task.FromResult("Hallway B, level 15. Blue box.");
		}
		(await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", Translate, Ct)).Should().BeNull();
		await OperatorReviewAsync();
		_unique = false;
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeFalse();
		_outboundCount.Should().Be(0);
		_unique = true;
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		_outboundCount.Should().Be(1);
		(await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", Translate, Ct)).Should().BeNull();

		_unique = false;
		await ReporterAsync();
		(await _service.GetAsync(Actor, ItemId, Ct)).Status.Should().Be(HostedSmsLanguageStatus.AwaitingReporter);
		_unique = true;
		await ReporterAsync();
		var result = await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", Translate, Ct);
		result.Original.Should().Be(original);
		result.Translation.Should().Be("Hallway B, level 15. Blue box.");
		(await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", Translate, Ct)).Should().BeEquivalentTo(result);
		requests.Should().Be(1);
	}

	[Test]
	public async Task A_reply_received_during_notice_delivery_counts_only_after_confirmation()
	{
		await OperatorReviewAsync();
		_beforeNoticeConfirmation = async () =>
		{
			await ReporterAsync();
			(await _service.GetAsync(Actor, ItemId, Ct)).Status.Should().Be(HostedSmsLanguageStatus.OriginalOnly);
		};
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		(await _service.GetAsync(Actor, ItemId, Ct)).Status.Should().Be(HostedSmsLanguageStatus.Consented);
	}

	[Test]
	public async Task A_bound_original_choice_is_saved_after_the_thread_closes()
	{
		await OperatorReviewAsync();
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		_thread.State = (int)IntakeConversationStates.Closed;

		await _service.RecordInboundAsync(_thread, Message(), "ORIGINAL " + Code(), Ct);

		_thread.IsOpen.Should().BeFalse();
		_thread.State = (int)IntakeConversationStates.Open;
		(await _service.GetAsync(Actor, ItemId, Ct)).Status.Should().Be(HostedSmsLanguageStatus.OriginalOnly);
	}

	[Test]
	public async Task A_written_match_or_withdrawal_blocks_provider_traffic_and_discards_an_in_flight_result()
	{
		var message = Message();
		await _service.RecordInboundAsync(_thread, message, "Original en español.", Ct);
		await OperatorReviewAsync();
		(await _service.RequestReporterAsync(Actor, ItemId, Ct)).Should().BeTrue();
		await ReporterAsync();

		var outbound = 0;
		_profile = new DispatcherLanguageProfile { WrittenLanguages = ["en", "es"] };
		(await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", (_, _) =>
		{
			outbound++;
			return Task.FromResult("Unexpected translation");
		}, Ct)).Should().BeNull();
		outbound.Should().Be(0);
		_profile = new DispatcherLanguageProfile { WrittenLanguages = ["en"] };
		(await _service.TranslateAsync(Actor, ItemId, message.IntakeConversationMessageId, "en", async (_, _) =>
		{
			outbound++;
			await _service.RecordInboundAsync(_thread, Message(), "ORIGINAL " + Code(), Ct);
			return "Late translation";
		}, Ct)).Should().BeNull();
		outbound.Should().Be(1);
		await ReporterAsync();
		(await _service.GetAsync(Actor, ItemId, Ct)).Status.Should().Be(HostedSmsLanguageStatus.OriginalOnly);
	}

	[Test]
	public async Task A_reviewed_reply_sends_the_exact_preview_once_and_reports_carrier_delivery_separately()
	{
		await OperatorReviewAsync();
		await _service.RequestReporterAsync(Actor, ItemId, Ct);
		await ReporterAsync();

		var preview = await _service.PreviewReplyAsync(Actor, ItemId, "Use gate B", (request, _) =>
		{
			request.Text.Should().Be("Use gate B");
			request.From.Should().Be("en");
			request.To.Should().Be("es");
			return Task.FromResult("Use la entrada B — espere.");
		}, Ct);
		preview.Original.Should().Be("Use gate B");
		preview.SmsText.Should().Be("Use la entrada B - espere.");
		_submittedReply.Should().BeNull();

		(await _service.SendReplyAsync(Actor, ItemId, preview.Id, Ct)).Status.Should().Be(HostedSmsReplyStatus.CarrierAccepted);
		_submittedReply.Should().Be(preview.SmsText);
		(await _service.SendReplyAsync(Actor, ItemId, preview.Id, Ct)).Status.Should().Be(HostedSmsReplyStatus.CarrierAccepted);
		_deliveryState = ReviewedSmsDeliveryState.Delivered;
		(await _service.ReplyStatusAsync(Actor, ItemId, preview.Id, Ct)).Status.Should().Be(HostedSmsReplyStatus.Delivered);
	}

	[Test]
	public async Task A_reply_preview_warns_when_an_approved_department_term_is_not_kept_verbatim()
	{
		// PR 606 review: the preview passed a null voice profile to EffectiveRecognitionTermsAsync, which threw and silently dropped the
		// glossary check. It now asks for the department's approved glossary phrases directly.
		_glossary.Setup(g => g.ApprovedGlossaryPhrasesAsync(Dept, It.IsAny<DateTimeOffset>(), Ct)).ReturnsAsync(["Gate B"]);
		await OperatorReviewAsync();
		await _service.RequestReporterAsync(Actor, ItemId, Ct);
		await ReporterAsync();

		var preview = await _service.PreviewReplyAsync(Actor, ItemId, "Use Gate B", (_, _) => Task.FromResult("Use la entrada B"), Ct);

		preview.ConflictWarnings.Should().Contain(warning => warning.Contains("Gate B"));
		_glossary.Verify(g => g.EffectiveRecognitionTermsAsync(It.IsAny<int>(), It.IsAny<HostedVoiceProfile>(), It.IsAny<PrivateDispatchSiteRoute>(),
			It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task A_reviewed_reply_is_refused_after_a_consent_change_or_an_owner_change()
	{
		await OperatorReviewAsync();
		await _service.RequestReporterAsync(Actor, ItemId, Ct);
		await ReporterAsync();
		var preview = await _service.PreviewReplyAsync(Actor, ItemId, "Use gate B", (_, _) => Task.FromResult("Use la entrada B"), Ct);
		preview.Should().NotBeNull();
		_thread.AssignedOn = DateTime.UtcNow;
		(await _service.SendReplyAsync(Actor, ItemId, preview.Id, Ct)).Should().BeNull();

		var second = await _service.PreviewReplyAsync(Actor, ItemId, "Use gate B", (_, _) => Task.FromResult("Use la entrada B"), Ct);
		await _service.OriginalOnlyAsync(Actor, ItemId, Ct);
		(await _service.SendReplyAsync(Actor, ItemId, second.Id, Ct)).Should().BeNull();
		_submittedReply.Should().BeNull();
	}

	[Test]
	public async Task Azure_adapter_pins_the_approved_geography_and_preserves_explicit_source_and_target()
	{
		var handler = new TranslatorStub();
		using var client = new HttpClient(handler);
		var translator = new AzureDispatchSmsTranslator(client);
		var input = new HostedSmsTranslationRequest("Prueba", "es", "en", "West Europe", "trace-1");
		(await translator.TranslateAsync(input with { Region = "East US 2" }, Ct)).Should().BeNull();
		handler.Count.Should().Be(0);
		(await translator.TranslateAsync(input, Ct)).Should().Be("Test");
		handler.Count.Should().Be(1);
		handler.Address.Should().Be("https://api-eur.cognitive.microsofttranslator.com/translate?api-version=3.0&from=es&to=en");
		handler.Body.Should().Contain("Prueba");
	}

	private async Task OperatorReviewAsync()
	{
		var review = await _service.ReviewAsync(Actor, ItemId, "es", Ct);
		var keys = review.Notice.Acknowledgments.Select(ack => ack.Key).ToArray();
		(await _service.AcknowledgeAsync(Actor, ItemId, review.Challenge, [keys[0]], Ct)).Should().BeFalse();
		(await _service.AcknowledgeAsync(Actor, ItemId, review.Challenge, keys, Ct)).Should().BeTrue();
	}

	private string Code() => Regex.Match(_notice, @"ES ([A-F0-9]{10})", RegexOptions.None, TimeSpan.FromSeconds(1)).Groups[1].Value;
	private Task ReporterAsync() => _service.RecordInboundAsync(_thread, Message(), "ES " + Code(), Ct);
	private IntakeConversationMessage AddressedMessage()
	{
		var message = Message();
		message.DepartmentId = _thread.DepartmentId;
		message.IntakeConversationId = _thread.IntakeConversationId;
		return message;
	}

	private static IntakeConversationMessage Message() => new()
	{
		IntakeConversationMessageId = Guid.NewGuid().ToString("D"), ProviderMessageId = Guid.NewGuid().ToString("N"), CallNoteId = 18
	};

	private sealed class TranslatorStub : HttpMessageHandler
	{
		public int Count { get; private set; }
		public string Address { get; private set; }
		public string Body { get; private set; }
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Count++;
			Address = request.RequestUri.ToString();
			Body = await request.Content.ReadAsStringAsync(cancellationToken);
			request.Headers.GetValues("Ocp-Apim-Subscription-Region").Should().Equal("westeurope");
			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"translations":[{"to":"en","text":"Test"}]}]""") };
		}
	}
}
