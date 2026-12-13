using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public sealed class ReporterLocationTests
{
	private const int Department = 17;
	private const string Reporter = "+15555550101";
	private const string PrivateNumber = "+15555550102";
	private const string Master = "+15555550103";
	private const string Account = "AC00000000000000000000000000000001";
	private const string Carrier = "SM00000000000000000000000000000001";
	private static readonly HostedDispatchLanguageApprovalActor Actor = new(Department, "dispatcher", HostedDispatchLanguageApprovalSurface.Api);
	private static readonly CancellationToken Token = CancellationToken.None;
	private readonly Mock<IIntakeSmsProvider> _sms = new();
	private readonly Mock<ICallsService> _calls = new();
	private readonly TestClock _clock = new();
	private readonly string _itemId = Guid.NewGuid().ToString();
	private ReporterLocationService _locations;
	private Mock<IIntakeConversationsRepository> _threads;
	private ReviewedSmsDeliveryService _delivery;
	private DispatcherQueueItem _item;
	private string _sent;
	private Uri _callback;
	private (bool Enabled, string Site, string Api, string Allowed, string Account, string Master) _original;

	[SetUp]
	public void SetUp()
	{
		_original = (IntakeConfig.ReporterLocationEnabled, SystemBehaviorConfig.ResgridBaseUrl, SystemBehaviorConfig.ResgridApiBaseUrl,
			SystemBehaviorConfig.SmsAllowedUrlDomains, NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber);
		IntakeConfig.ReporterLocationEnabled = true;
		SystemBehaviorConfig.ResgridBaseUrl = "https://test.resgrid.com";
		SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.resgrid.com";
		SystemBehaviorConfig.SmsAllowedUrlDomains = "resgrid.com";
		NumberProviderConfig.TwilioAccountSid = Account;
		NumberProviderConfig.TwilioResgridNumber = Master;
		_sent = null;
		_callback = null;
		_clock.UtcNow = DateTimeOffset.UtcNow;
		_sms.Reset();
		_calls.Reset();
		_item = new DispatcherQueueItem
		{
			DepartmentId = Department, DispatcherQueueItemId = _itemId, AssignedUserId = Actor.UserId,
			Kind = (int)DispatcherQueueItemKinds.Voice, State = (int)DispatcherQueueItemStates.Accepted, CallId = 9,
			TargetAddress = PrivateNumber, SourceAddress = Reporter, PrivateVoiceFallbackNumber = "+15555550104"
		};

		var desk = new Mock<IDispatchAccessService>();
		desk.Setup(d => d.CanUseDispatchAsync(Department, Actor.UserId)).ReturnsAsync(true);
		var items = new Mock<IDispatcherQueueItemsRepository>();
		items.Setup(r => r.GetItemAsync(_itemId)).ReturnsAsync(_item);
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(r => r.GetByNumberAsync(PrivateNumber)).ReturnsAsync(new DepartmentPhoneNumber
			{ DepartmentId = Department, Status = (int)DepartmentPhoneNumberStatuses.Active });
		_calls.Setup(r => r.GetCallByIdAsync(9, true)).ReturnsAsync(new Call { CallId = 9, DepartmentId = Department, State = (int)CallStates.Pending });
		_sms.Setup(s => s.SendReviewedAsync(Reporter, It.IsAny<string>(), Department, It.IsAny<int>(), It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((string _, string text, int _, int _, Uri callback, CancellationToken _) =>
			{
				_sent = text;
				_callback = callback;
				return new IntakeSmsSendResult { Success = true, ProviderMessageId = Carrier };
			});

		var rows = new Dictionary<(int, string), HostedDispatchLanguageEvidenceRow>();
		var evidence = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		evidence.Setup(r => r.LatestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int department, string key, CancellationToken _) => rows.GetValueOrDefault((department, key)));
		evidence.Setup(r => r.LatestForSubjectsAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int department, IEnumerable<string> keys, CancellationToken _) => keys.Select(key => rows.GetValueOrDefault((department, key)))
				.Where(row => row != null).ToArray());
		evidence.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) => Save(row));
		evidence.Setup(r => r.TryAppendBeforeAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, DateTime deadline, CancellationToken _) => deadline > _clock.UtcNow.UtcDateTime && Save(row));
		bool Save(HostedDispatchLanguageEvidenceRow row)
		{
			row.Evidence.Should().StartWith("enc2:");
			var key = (row.DepartmentId, row.SubjectKey);
			if (row.Revision != (rows.GetValueOrDefault(key)?.Revision ?? 0) + 1)
				return false;
			rows[key] = row;
			return true;
		}
		var authorization = new Mock<IAuthorizationService>();
		authorization.Setup(a => a.CanUserViewCallAsync(Actor.UserId, 9)).ReturnsAsync(true);
		var encryption = new EncryptionService();
		_delivery = new ReviewedSmsDeliveryService(evidence.Object, encryption, _clock);
		_threads = new Mock<IIntakeConversationsRepository>();
		_locations = new ReporterLocationService(desk.Object, items.Object, numbers.Object, _threads.Object,
			Mock.Of<IIntakeBlockedSendersRepository>(), new(() => _calls.Object), _sms.Object, evidence.Object, encryption, _clock, _delivery, Mock.Of<IDispatcherDeskNotifier>(), authorization.Object,
			new(() => Mock.Of<IIntakeService>()), new(() => Mock.Of<IDispatcherRoutingService>()), Mock.Of<IEventAggregator>(), Mock.Of<IReporterSiteDirectoryService>(), Mock.Of<IDepartmentDataProtectionService>(), new(() => Mock.Of<ICallLocationHistoryService>()));
	}

	[TearDown]
	public void Restore() => (IntakeConfig.ReporterLocationEnabled, SystemBehaviorConfig.ResgridBaseUrl, SystemBehaviorConfig.ResgridApiBaseUrl,
		SystemBehaviorConfig.SmsAllowedUrlDomains, NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber) = _original;

	[TestCase("en")]
	[TestCase("es")]
	public async Task A_threaded_location_text_keeps_the_link_thread_reference_and_stop_instruction(string language)
	{
		var threadId = Guid.NewGuid().ToString("D");
		_item.Kind = (int)DispatcherQueueItemKinds.Text;
		_item.ExternalReference = DispatcherRoutingPolicy.IntakeReference(threadId);
		_threads.Setup(r => r.GetByIdAsync(threadId)).ReturnsAsync(new IntakeConversation
		{
			IntakeConversationId = threadId, DepartmentId = Department, CallId = _item.CallId, DeskItemId = _itemId,
			ChannelType = (int)IntakeChannelTypes.Sms, InboundAddress = PrivateNumber, ReplyFromAddress = Master,
			ParticipantAddress = Reporter, ExplicitSmsReply = true
		});

		var request = await _locations.RequestAsync(Actor, _itemId, 0, true, language, Token);

		request.Should().NotBeNull();
		request.Status.Should().Be(ReporterLocationStatus.CarrierAccepted);
		_sent.Should().Contain($"https://test.resgrid.com/ReporterLocation?language={language}#")
			.And.Contain(IntakeSmsThreadReference.For(threadId)).And.Contain("STOP");
		_sent.Length.Should().BeLessThanOrEqualTo(320);
	}

	[Test]
	public async Task Anonymous_share_is_single_use_and_keeps_reporter_and_incident_points_separate()
	{
		(await _locations.RequestAsync(Actor, _itemId, 0, false, "es", Token)).Should().BeNull();
		var request = await _locations.RequestAsync(Actor, _itemId, 0, true, "es", Token);
		request.Status.Should().Be(ReporterLocationStatus.CarrierAccepted);
		_sent.Should().Contain("https://test.resgrid.com/ReporterLocation?language=es#");
		var capability = Capability();
		var observation = new ReporterLocationObservation(30, -90, 6, _clock.UtcNow, "Puerta B", ReporterLocationRelevance.Elsewhere, false, 30.1m, -90.1m);
		(await _locations.SubmitAsync(capability, observation with { Latitude = 91 }, Token)).Should().BeFalse();
		(await _locations.SubmitAsync(capability, observation, Token)).Should().BeTrue();
		(await _locations.SubmitAsync(capability, observation, Token)).Should().BeTrue();
		(await _locations.SubmitAsync(capability, observation with { Landmark = "Changed" }, Token)).Should().BeFalse();

		var state = await _locations.StatusAsync(Actor, _itemId, Token);
		state.Status.Should().Be(ReporterLocationStatus.Submitted);
		state.Observation.Should().Be(observation);
		var reviewed = await _locations.ReviewAsync(Actor, _itemId, state.Revision, true, "Reporter described a separate incident location.", Token);
		reviewed.Status.Should().Be(ReporterLocationStatus.Reviewed);
		_calls.Verify(c => c.SaveCallNoteAsync(It.Is<CallNote>(note => note.CallId == 9 && note.Latitude == null && note.Longitude == null),
			It.IsAny<CancellationToken>()), Times.Once);
		_calls.Verify(c => c.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task A_replacement_link_revokes_the_old_one_and_expired_or_closed_calls_cannot_redeem()
	{
		var request = await _locations.RequestAsync(Actor, _itemId, 0, true, "en", Token);
		var first = Capability();
		_clock.UtcNow = _clock.UtcNow.AddMinutes(1);
		await _locations.RequestAsync(Actor, _itemId, request.Revision, true, "en", Token);
		var second = Capability();
		var observation = new ReporterLocationObservation(null, null, null, null, "West entrance", ReporterLocationRelevance.Unknown, false);
		(await _locations.SubmitAsync(first, observation, Token)).Should().BeFalse();

		_item.State = (int)DispatcherQueueItemStates.Completed;
		(await _locations.SubmitAsync(second, observation, Token)).Should().BeFalse();
		_item.State = (int)DispatcherQueueItemStates.Accepted;

		_clock.UtcNow = _clock.UtcNow.AddMinutes(15);
		(await _locations.SubmitAsync(second, observation, Token)).Should().BeFalse();
		(await _locations.StatusAsync(Actor, _itemId, Token)).Status.Should().Be(ReporterLocationStatus.Expired);
	}

	[Test]
	public async Task Carrier_callbacks_bind_to_the_message_and_late_queued_reports_cannot_undo_delivery()
	{
		await _locations.RequestAsync(Actor, _itemId, 0, true, "en", Token);
		var id = _callback.Query.Split("id=", 2)[1];
		await _delivery.ObserveAsync(Department, id, Account, Master, "+15555550109", Carrier, "delivered", Token);
		(await _locations.StatusAsync(Actor, _itemId, Token)).Status.Should().Be(ReporterLocationStatus.CarrierAccepted);

		await _delivery.ObserveAsync(Department, id, Account, Master, Reporter, Carrier, "delivered", Token);
		await _delivery.ObserveAsync(Department, id, Account, Master, Reporter, Carrier, "queued", Token);
		(await _locations.StatusAsync(Actor, _itemId, Token)).Status.Should().Be(ReporterLocationStatus.Delivered);
	}

	[Test]
	public async Task Legacy_delivery_observations_reconcile_early_callbacks_and_ambiguous_submissions()
	{
		var first = Guid.NewGuid().ToString("D");
		var firstCallback = await _delivery.PrepareMessageAsync(Department, Reporter, 9, null, first, Token);
		var firstId = firstCallback.Query.Split("id=", 2)[1];
		await _delivery.ObserveAsync(Department, firstId, Account, Master, Reporter, Carrier, "delivered", Token);
		await _delivery.RecordSubmissionAsync(Department, first, new IntakeSmsSendResult { Success = true, ProviderMessageId = Carrier }, Token);
		await _delivery.ObserveAsync(Department, firstId, Account, Master, Reporter, Carrier, "queued", Token);

		var second = Guid.NewGuid().ToString("D");
		var secondCallback = await _delivery.PrepareMessageAsync(Department, Reporter, 9, null, second, Token);
		var secondId = secondCallback.Query.Split("id=", 2)[1];
		await _delivery.RecordSubmissionAsync(Department, second, new IntakeSmsSendResult { SubmissionUnconfirmed = true }, Token);
		var before = await _delivery.ReadMessagesAsync(Department, [first, second], Token);
		before[first].Should().Be(ReviewedSmsDeliveryState.Delivered);
		before[second].Should().Be(ReviewedSmsDeliveryState.Unconfirmed);

		var secondCarrierId = "SM22222222222222222222222222222222";
		await _delivery.ObserveAsync(Department, secondId, Account, Master, Reporter, secondCarrierId, "undelivered", Token);
		(await _delivery.ReadMessagesAsync(Department, [second], Token))[second].Should().Be(ReviewedSmsDeliveryState.Failed);
		(await _delivery.ReadMessagesAsync(Department + 1, [first, second], Token)).Should().BeEmpty();
	}

	[Test]
	public async Task ReviewedSmsDeliveryService_handles_malformed_and_null_message_ids_safely()
	{
		(await _delivery.PrepareMessageAsync(Department, Reporter, 9, null, "not-a-guid", Token)).Should().BeNull();
		(await _delivery.PrepareMessageAsync(Department, Reporter, 9, null, null, Token)).Should().BeNull();

		var recordInvalid = () => _delivery.RecordSubmissionAsync(Department, "not-a-guid", new IntakeSmsSendResult { Success = true, ProviderMessageId = Carrier }, Token);
		await recordInvalid.Should().NotThrowAsync();

		var recordNullResult = () => _delivery.RecordSubmissionAsync(Department, Guid.NewGuid().ToString("D"), null, Token);
		await recordNullResult.Should().NotThrowAsync();

		(await _delivery.ReadMessagesAsync(Department, null, Token)).Should().BeEmpty();
		(await _delivery.ReadMessagesAsync(Department, [null, "", "not-a-guid"], Token)).Should().BeEmpty();
	}

	private string Capability() => _sent.Split('#', 2)[1].Split('\n', 2)[0];

	private sealed class TestClock : TimeProvider
	{
		public DateTimeOffset UtcNow { get; set; }
		public override DateTimeOffset GetUtcNow() => UtcNow;
	}
}
