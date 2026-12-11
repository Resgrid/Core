using System;
using System.Collections.Generic;
using System.Text.Json;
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
public sealed class PrivateVoiceConferenceTests
{
	private const string Reporter = "CA11111111111111111111111111111111";
	private const string OwnerLeg = "CA22222222222222222222222222222222";
	private const string Replacement = "CA33333333333333333333333333333333";
	private const string Conference = "CF11111111111111111111111111111111";
	private static readonly CancellationToken Ct = CancellationToken.None;
	private static readonly HostedDispatchLanguageApprovalActor Owner = new(9, "owner", HostedDispatchLanguageApprovalSurface.Api);
	private DispatcherQueueItem _item;
	private PrivateVoiceConferenceService _service;
	private Mock<IDispatcherVoiceProvider> _carrier;
	private (bool Enabled, string Audio, string Base) _previous;

	[SetUp]
	public void Setup()
	{
		_previous = (IntakeConfig.PrivateDeskConferenceEnabled, IntakeConfig.PrivateDeskTransferInviteAudioUrl, SystemBehaviorConfig.ResgridApiBaseUrl);
		IntakeConfig.PrivateDeskConferenceEnabled = true;
		IntakeConfig.PrivateDeskTransferInviteAudioUrl = "https://audio.example/transfer.wav";
		SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.example";
		_item = new DispatcherQueueItem
		{
			DispatcherQueueItemId = Guid.NewGuid().ToString("N"), DepartmentId = 9, State = (int)DispatcherQueueItemStates.Accepted,
			Kind = (int)DispatcherQueueItemKinds.Voice, ExternalReference = Reporter, AssignedUserId = Owner.UserId,
			PrivateVoiceFallbackNumber = "+15555550199", TargetAddress = "+15555550101", ReporterLanguage = "es"
		};
		var repository = new Mock<IDispatcherQueueItemsRepository>();
		repository.Setup(x => x.GetItemAsync(_item.DispatcherQueueItemId)).ReturnsAsync(() =>
			new DispatcherQueueItem
			{
				DispatcherQueueItemId = _item.DispatcherQueueItemId, DepartmentId = _item.DepartmentId, State = _item.State,
				Kind = _item.Kind, ExternalReference = _item.ExternalReference, AssignedUserId = _item.AssignedUserId,
				PrivateVoiceFallbackNumber = _item.PrivateVoiceFallbackNumber, TargetAddress = _item.TargetAddress,
				ReporterLanguage = _item.ReporterLanguage, PrivateVoiceConferenceState = _item.PrivateVoiceConferenceState,
				PrivateVoiceHandoffUserId = _item.PrivateVoiceHandoffUserId, PrivateVoiceHandoffExpiresOn = _item.PrivateVoiceHandoffExpiresOn,
				Version = _item.Version
			});
		repository.Setup(x => x.TryUpdateAsync(It.IsAny<DispatcherQueueItem>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((DispatcherQueueItem item, int revision, CancellationToken _) =>
			{
				if (revision != _item.Version)
					return false;
				item.Version = revision + 1;
				_item = item;
				return true;
			});
		var access = new Mock<IDispatchAccessService>();
		access.Setup(x => x.CanUseDispatchAsync(9, Owner.UserId)).ReturnsAsync(true);
		var voice = new Mock<IDispatcherVoiceService>();
		voice.Setup(x => x.ResolveCallbackNumberAsync(9, "qualified", null)).ReturnsAsync("+15555550122");
		var presence = new Mock<IDispatcherPresenceService>();
		presence.Setup(x => x.GetRoutableAsync(9, It.IsAny<DateTime>(), It.IsAny<IEnumerable<string>>()))
			.ReturnsAsync([new() { UserId = "qualified", HasVoiceEndpoint = true, LanguageProfile = new() { SpokenLanguages = ["es"] } }]);
		presence.Setup(x => x.CanTakePrivateVoiceAsync(It.IsAny<DispatcherQueueItem>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(true);
		_carrier = new Mock<IDispatcherVoiceProvider>();
		_carrier.Setup(x => x.RedirectCallAsync(Reporter, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		_carrier.Setup(x => x.PlaceCallAsync("+15555550122", _item.TargetAddress, It.IsAny<string>(), It.IsAny<string>(), 18, It.IsAny<CancellationToken>()))
			.ReturnsAsync(Replacement);
		_service = new PrivateVoiceConferenceService(repository.Object, Mock.Of<IDispatcherRoutingService>(), _carrier.Object, voice.Object,
			presence.Object, access.Object, TimeProvider.System);
	}

	[TearDown]
	public void Restore() => (IntakeConfig.PrivateDeskConferenceEnabled, IntakeConfig.PrivateDeskTransferInviteAudioUrl,
		SystemBehaviorConfig.ResgridApiBaseUrl) = _previous;

	[Test]
	public async Task The_old_dispatcher_keeps_the_call_until_the_new_leg_and_two_way_audio_are_confirmed()
	{
		var bridge = await ConnectAsync();
		(await _service.InviteAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeTrue();
		var invitation = State().InviteToken;
		_item.AssignedUserId.Should().Be("owner");
		(await _service.ConfirmAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeFalse();
		(await _service.CanJoinReplacementAsync(_item.DispatcherQueueItemId, invitation, Replacement, true, Ct)).Should().BeTrue();
		await _service.ObserveAsync(_item.DispatcherQueueItemId, bridge.Token, Conference, Replacement, "participant-join", Ct);
		(await _service.ConfirmAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeFalse();

		_carrier.Setup(x => x.IsConferenceParticipantAsync(Conference, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		_carrier.Setup(x => x.EndCallAsync(OwnerLeg, It.IsAny<CancellationToken>()))
			.Callback(() => _item.AssignedUserId.Should().Be("qualified")).ReturnsAsync(true);
		(await _service.ConfirmAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeTrue();
		State().OwnerLeg.Should().Be(Replacement);
		await _service.ObserveAsync(_item.DispatcherQueueItemId, bridge.Token, Conference, OwnerLeg, "participant-leave", Ct);
		State().Ended.Should().BeFalse();
		_carrier.Verify(x => x.EndCallAsync(Reporter, It.IsAny<CancellationToken>()), Times.Never);
	}

	[Test]
	public async Task Cancelled_invitation_keeps_the_current_reporter_and_owner_connected()
	{
		await ConnectAsync();
		(await _service.InviteAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeTrue();
		var prior = State().InviteToken;
		(await _service.CancelAsync(Owner, _item.DispatcherQueueItemId, Ct)).Should().BeTrue();
		(await _service.CanJoinReplacementAsync(_item.DispatcherQueueItemId, prior, Replacement, true, Ct)).Should().BeFalse();
		_item.AssignedUserId.Should().Be("owner");
		State().CallerJoined.Should().BeTrue();
		_carrier.Verify(x => x.EndCallAsync(OwnerLeg, It.IsAny<CancellationToken>()), Times.Never);
		_carrier.Verify(x => x.EndCallAsync(Replacement, It.IsAny<CancellationToken>()), Times.Once);
	}

	[Test]
	public async Task Recovery_redirect_is_acknowledged_and_only_one_callback_can_start_staffed_fallback()
	{
		var bridge = await ConnectAsync();
		var itemId = _item.DispatcherQueueItemId;
		await _service.ObserveAsync(itemId, bridge.Token, Conference, OwnerLeg, "participant-leave", Ct);
		await _service.ObserveAsync(itemId, bridge.Token, Conference, OwnerLeg, "participant-leave", Ct);

		State().ReporterRedirectPending.Should().BeFalse();
		_carrier.Verify(x => x.RedirectCallAsync(Reporter, It.Is<string>(url => url.Contains(DispatcherVoiceRoutes.ConferenceCallerExit)), It.IsAny<CancellationToken>()), Times.Once);
		(await _service.TryBeginReporterFallbackAsync(itemId, bridge.Token, Reporter, Ct)).Should().BeTrue();
		(await _service.TryBeginReporterFallbackAsync(itemId, bridge.Token, Reporter, Ct)).Should().BeFalse();
	}

	private async Task<PrivateVoiceConference> ConnectAsync()
	{
		var bridge = await _service.StartAsync(_item, Owner.UserId, OwnerLeg, Ct);
		await _service.ObserveAsync(_item.DispatcherQueueItemId, bridge.Token, Conference, Reporter, "participant-join", Ct);
		await _service.ObserveAsync(_item.DispatcherQueueItemId, bridge.Token, Conference, OwnerLeg, "participant-join", Ct);
		return bridge;
	}

	private PrivateVoiceConference State() => JsonSerializer.Deserialize<PrivateVoiceConference>(_item.PrivateVoiceConferenceState);
}
