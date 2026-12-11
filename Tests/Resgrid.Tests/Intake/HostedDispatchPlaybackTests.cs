using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public sealed class HostedDispatchPlaybackTests
{
	private const int Department = 22;
	private const string Caller = "CA11111111111111111111111111111111";
	private const string OwnerLeg = "CA22222222222222222222222222222222";
	private const string Conference = "CF11111111111111111111111111111111";
	private const string Account = "AC11111111111111111111111111111111";
	private static readonly HostedDispatchLanguageApprovalActor Actor = new(Department, "owner", HostedDispatchLanguageApprovalSurface.Api);
	private static readonly CancellationToken Token = CancellationToken.None;

	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task Cancellation_before_fetch_is_final_and_fetch_during_playback_requires_carrier_evidence(bool fetched, bool hasMoreAudio)
	{
		var savedAccount = NumberProviderConfig.TwilioAccountSid;
		NumberProviderConfig.TwilioAccountSid = Account;
		try
		{
			var id = Guid.NewGuid().ToString("N");
			var bridge = Guid.NewGuid().ToString("N");
			var replyId = Guid.NewGuid().ToString("N");
			var url = $"https://api.resgrid.com/api/Twilio/PrivateVoiceReplyAudio?department={Department}&itemId={id}&id={replyId}";
			var item = new DispatcherQueueItem
			{
				DispatcherQueueItemId = id, DepartmentId = Department, Kind = (int)DispatcherQueueItemKinds.Voice,
				PrivateVoiceFallbackNumber = "+15555550101", ExternalReference = Caller, AssignedUserId = Actor.UserId,
				PrivateVoiceConferenceState = JsonSerializer.Serialize(new PrivateVoiceConference(bridge, OwnerLeg, Conference, true, true))
			};
			var items = new Mock<IDispatcherQueueItemsRepository>();
			items.Setup(r => r.GetItemAsync(id)).ReturnsAsync(item);
			var dispatch = new Mock<IDispatchAccessService>();
			dispatch.Setup(d => d.CanUseDispatchAsync(Department, Actor.UserId)).ReturnsAsync(true);
			var encryption = new EncryptionService();
			var revision = fetched ? 5 : 4;
			var now = DateTimeOffset.UtcNow;
			var stored = JsonSerializer.Serialize(new
			{
				Id = replyId, DepartmentId = Department, ItemId = id, ActorId = Actor.UserId, ConferenceSid = Conference, CallerLeg = Caller,
				DispatcherLeg = OwnerLeg, ApprovalRevision = 1, Revision = revision, ExpiresOnUtc = now.AddSeconds(30), PlaybackDeadline = now.AddMinutes(1),
				AudioUrl = url, Playback = fetched ? HostedVoicePlaybackState.Playing : HostedVoicePlaybackState.Requested, FetchedOnUtc = fetched ? now : (DateTimeOffset?)null,
				ChunkIndex = hasMoreAudio ? 0 : (int?)null, AudioLength = hasMoreAudio ? 48000 : (int?)null
			});
			var key = $"voiceReply/{id}/{replyId}";
			var row = new HostedDispatchLanguageEvidenceRow(Department, key, revision, encryption.Encrypt("resgrid-dispatch-voice-reply-v1|" + stored));
			var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
			ledger.Setup(r => r.LatestAsync(Department, key, It.IsAny<CancellationToken>())).ReturnsAsync(() => row);
			ledger.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((HostedDispatchLanguageEvidenceRow next, int? _, CancellationToken _) =>
				{
					if (next.Revision != row.Revision + 1)
						return false;
					row = next;
					return true;
				});
			var replies = new HostedDispatchVoiceReplies(null, null, ledger.Object, items.Object, null, null, dispatch.Object, null, encryption,
				null, null, TimeProvider.System);

			var cancelled = await replies.CancelAsync(Actor, id, replyId, Token);
			var state = fetched ? HostedVoicePlaybackState.InterruptionUnconfirmed : HostedVoicePlaybackState.Cancelled;
			cancelled.State.Should().Be(state);
			cancelled.CanCancel.Should().BeFalse();

			var controller = new PrivateVoiceConferenceController(Mock.Of<IPrivateVoiceConferenceService>(), items.Object, null, replies, Mock.Of<IDispatcherRoutingService>())
				{ ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
			controller.Request.ContentType = "application/x-www-form-urlencoded";
			var fields = new Dictionary<string, StringValues>
			{
				["AccountSid"] = Account, ["ConferenceSid"] = Conference, ["FriendlyName"] = "rgdesk-private-" + id, ["CallSid"] = Caller,
				["StatusCallbackEvent"] = "announcement-end", ["AnnounceUrl"] = url + "mismatch"
			};
			controller.Request.Form = new FormCollection(fields);
			await controller.Event(id, bridge);
			(await replies.PlaybackAsync(Actor, id, replyId, Token)).State.Should().Be(state);

			fields["AnnounceUrl"] = url;
			controller.Request.Form = new FormCollection(fields);
			await controller.Event(id, bridge);
			(await replies.PlaybackAsync(Actor, id, replyId, Token)).State.Should().Be(fetched ? hasMoreAudio ? HostedVoicePlaybackState.Interrupted : HostedVoicePlaybackState.Completed : state);
		}
		finally { NumberProviderConfig.TwilioAccountSid = savedAccount; }
	}
}
