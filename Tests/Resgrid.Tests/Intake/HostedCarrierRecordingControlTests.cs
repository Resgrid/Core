using System;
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
public sealed class HostedCarrierRecordingControlTests
{
	private const string Account = "AC1234567890abcdef1234567890abcdef";
	private const string Call = "CA1234567890abcdef1234567890abcdef";
	private const string Recording = "RE1234567890abcdef1234567890abcdef";
	private const string Number = "df9f9b09-cc9a-43ee-931a-7230c34e3870";
	private const int Dept = 71;
	private static readonly CancellationToken Ct = CancellationToken.None;
	private static readonly HostedVoiceLeg Reporter = new(Dept, Number, Account, Call, "+15555550101", "+15555550102");

	[Test]
	public async Task Signed_opt_in_starts_the_reporter_track_once_and_recording_does_not_restart_on_retry()
	{
		var previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.CarrierRecordingEnabled,
			HostedDispatchLanguageConfig.CarrierRecordingRetentionHours, HostedDispatchLanguageConfig.CarrierRecordingAlertLeadHours,
			IntakeConfig.VoiceRecordingEnabled, NumberProviderConfig.TwilioAccountSid);
		try
		{
			HostedDispatchLanguageConfig.Enabled = HostedDispatchLanguageConfig.CarrierRecordingEnabled = IntakeConfig.VoiceRecordingEnabled = true;
			HostedDispatchLanguageConfig.CarrierRecordingRetentionHours = 72;
			HostedDispatchLanguageConfig.CarrierRecordingAlertLeadHours = 24;
			NumberProviderConfig.TwilioAccountSid = Account;
			var h = new Harness();
			h.Approvals.Setup(x => x.GetCurrentGrantAsync(Dept, Number, Ct)).ReturnsAsync(new HostedDispatchLanguageReceipt
			{
				Revision = 4, Purposes = HostedDispatchLanguagePurposes.GuidedVoice,
				Qualification = new() { CarrierRecordingAllowed = true }
			});
			h.Numbers.Setup(x => x.GetForDepartmentAsync(Dept, It.IsAny<string>()))
				.ReturnsAsync(new DepartmentPhoneNumber { DepartmentId = Dept, DepartmentPhoneNumberId = Number, Status = (int)DepartmentPhoneNumberStatuses.Active, VoiceRecordingEnabled = true });
			h.Control.SetupSequence(x => x.TryAuthorizeHostedLegAsync(It.IsAny<VoiceCarrierRecordingLeg>(), Ct)).ReturnsAsync(true).ReturnsAsync(false);
			h.Control.Setup(x => x.SaveHostedCarrierStatusAsync(It.IsAny<VoiceCarrierRecordingLeg>(), Recording, null, Ct)).ReturnsAsync(true);
			h.Carrier.Setup(x => x.StartInboundRecordingAsync(Call, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Recording);
			var receipt = new HostedVoiceIntakeReceipt(Reporter, 5, 4, "profile", null, HostedVoiceStep.Ready, "challenge", 0,
				DateTimeOffset.UtcNow.AddMinutes(2), DateTimeOffset.UtcNow)
			{
				CarrierRecordingNotice = new(HostedVoiceConsentCopy.CarrierRecording("en"), "https://audio.example/recording.wav")
			};

			await h.Service.StartAsync(receipt, Ct);
			h.Carrier.Verify(x => x.StartInboundRecordingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			var allowed = receipt with { CarrierRecordingConsentRevision = 5 };
			await h.Service.StartAsync(allowed, Ct);
			await h.Service.StartAsync(allowed, Ct);

			h.Carrier.Verify(x => x.StartInboundRecordingAsync(Call, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
			h.Carrier.Verify(x => x.StartCallRecordingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			h.Control.Verify(x => x.TryAuthorizeHostedLegAsync(It.Is<VoiceCarrierRecordingLeg>(leg =>
				leg.HostedConsentRevision == 5 && leg.CarrierExpiryOnUtc == leg.StartedOnUtc.AddHours(72) &&
				leg.AlertDueOnUtc == leg.StartedOnUtc.AddHours(48)), Ct), Times.Exactly(2));
		}
		finally
		{
			(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.CarrierRecordingEnabled,
				HostedDispatchLanguageConfig.CarrierRecordingRetentionHours, HostedDispatchLanguageConfig.CarrierRecordingAlertLeadHours,
				IntakeConfig.VoiceRecordingEnabled, NumberProviderConfig.TwilioAccountSid) = previous;
		}
	}

	[Test]
	public async Task Dispatcher_withdrawal_uses_the_current_owner_and_keeps_an_uncertain_stop_pending()
	{
		var account = NumberProviderConfig.TwilioAccountSid;
		try
		{
			NumberProviderConfig.TwilioAccountSid = Account;
			var h = new Harness();
			var itemId = Guid.NewGuid().ToString("D");
			var item = new DispatcherQueueItem { DispatcherQueueItemId = itemId, DepartmentId = Dept, AssignedUserId = "owner",
				State = (int)DispatcherQueueItemStates.Accepted, Kind = (int)DispatcherQueueItemKinds.Voice,
				ExternalReference = Call, PrivateVoiceFallbackNumber = "+15555550303" };
			var leg = new VoiceCarrierRecordingLeg { AccountSid = Account, CallSid = Call, DepartmentId = Dept,
				HostedConsentRevision = 5, HostedNumberId = Number, HostedRecordingSid = Recording };
			h.Items.Setup(x => x.GetItemAsync(itemId, Ct)).ReturnsAsync(item);
			h.Access.Setup(x => x.CanUseDispatchAsync(Dept, It.IsAny<string>())).ReturnsAsync(true);
			h.Manifest.Setup(x => x.GetLegAsync(Account, Call, Ct)).ReturnsAsync(leg);
			h.Control.Setup(x => x.WithdrawAsync(leg, It.IsAny<DateTime>(), "owner", Ct)).ReturnsAsync(() =>
			{
				leg.ConsentWithdrawnOnUtc = DateTime.UtcNow;
				return leg;
			});
			h.Carrier.Setup(x => x.StopCallRecordingAsync(Account, Call, Recording, It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await h.Service.StopFromDeskAsync(new(Dept, "previous", HostedDispatchLanguageApprovalSurface.Api), itemId, Ct)).Should().BeFalse();
			(await h.Service.StopFromDeskAsync(new(Dept, "owner", HostedDispatchLanguageApprovalSurface.Api), itemId, Ct)).Should().BeTrue();
			(await h.Service.DeskStatusAsync(new(Dept, "owner", HostedDispatchLanguageApprovalSurface.Api), itemId, Ct)).Should().Be("stopping");

			h.Carrier.Verify(x => x.StopCallRecordingAsync(Account, Call, Recording, It.IsAny<CancellationToken>()), Times.Once);
			h.Control.Verify(x => x.SaveHostedCarrierStatusAsync(It.IsAny<VoiceCarrierRecordingLeg>(), It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
		}
		finally { NumberProviderConfig.TwilioAccountSid = account; }
	}

	private sealed class Harness
	{
		public Mock<IHostedCarrierRecordingRepository> Control { get; } = new();
		public Mock<IVoiceCarrierRecordingRepository> Manifest { get; } = new();
		public Mock<IVoiceRecordingProvider> Carrier { get; } = new();
		public Mock<IHostedDispatchLanguageApprovalService> Approvals { get; } = new();
		public Mock<IDepartmentPhoneNumbersService> Numbers { get; } = new();
		public Mock<IDispatcherQueueItemsRepository> Items { get; } = new();
		public Mock<IDispatchAccessService> Access { get; } = new();

		public HostedCarrierRecordingService Service => new(Control.Object, Manifest.Object, Carrier.Object, Approvals.Object, Numbers.Object,
			Items.Object, Access.Object, Mock.Of<IDispatcherPresenceService>(), Mock.Of<IDepartmentsService>(), Mock.Of<IIntakeMessagesRepository>(),
			Mock.Of<IDispatcherDeskNotifier>(), TimeProvider.System, new(() => Mock.Of<IHostedDispatchVoiceIntakeService>()));
	}
}
