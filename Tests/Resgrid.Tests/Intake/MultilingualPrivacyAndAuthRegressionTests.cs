using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers.v4;
using Sentry;

namespace Resgrid.Tests.Intake;

[TestFixture]
public class MultilingualPrivacyAndAuthRegressionTests
{
	[Test]
	public void Sentry_redaction_scrubs_deepgram_keyterms_readback_tickets_voice_webhooks_and_hosted_endpoints()
	{
		var deepgramUrl = "wss://api.deepgram.com/v1/listen?encoding=mulaw&keyterm=PlantB&keyterm=Valve42";
		SentryTransactionFilter.RedactSensitiveUrl(deepgramUrl).Should().Be("wss://api.deepgram.com/v1/listen");

		var readbackEvent = new SentryEvent
		{
			Request = new SentryRequest
			{
				Url = "https://api.resgrid.example/api/Twilio/PrivateGuidedReadbackAudio?ticket=secret-ticket-123",
				QueryString = "ticket=secret-ticket-123",
				Data = "sensitive-body"
			},
			Message = new SentryMessage
			{
				Message = "Failed calling wss://api.deepgram.com/v1/listen?keyterm=AmmoniaTank",
				Formatted = "Failed calling wss://api.deepgram.com/v1/listen?keyterm=AmmoniaTank"
			}
		};
		SentryTransactionFilter.RedactEvent(readbackEvent, "/api/Twilio/PrivateGuidedReadbackAudio");
		readbackEvent.Request.Url.Should().Be("https://api.resgrid.example/api/Twilio/PrivateGuidedReadbackAudio");
		readbackEvent.Request.QueryString.Should().BeNull();
		readbackEvent.Request.Data.Should().BeNull();
		readbackEvent.Message.Formatted.Should().NotContain("AmmoniaTank");

		var locationEvent = new SentryEvent
		{
			Request = new SentryRequest
			{
				Url = "https://app.resgrid.example/ReporterLocation?capability=secret-cap",
				QueryString = "capability=secret-cap",
				Data = "{\"lat\":30.1,\"lng\":-90.2}"
			}
		};
		SentryTransactionFilter.RedactEvent(locationEvent, "/ReporterLocation");
		locationEvent.Request.Url.Should().Be("https://app.resgrid.example/ReporterLocation");
		locationEvent.Request.QueryString.Should().BeNull();
		locationEvent.Request.Data.Should().BeNull();

		var hostedSmsEvent = new SentryEvent
		{
			Request = new SentryRequest
			{
				Url = "https://api.resgrid.example/api/v4/HostedDispatchSms/PreviewReply",
				Data = "{\"text\":\"confidential incident details\"}"
			}
		};
		SentryTransactionFilter.RedactEvent(hostedSmsEvent, "/api/v4/HostedDispatchSms/PreviewReply");
		hostedSmsEvent.Request.Data.Should().BeNull();
	}

	[Test]
	public async Task SiteHandoff_requires_active_accepted_owner_with_dispatch_access_and_non_deleted_call()
	{
		const int dept = 55;
		const int callId = 701;
		var actor = new HostedDispatchLanguageApprovalActor(dept, "disp-1", HostedDispatchLanguageApprovalSurface.Api);

		var retention = new Mock<IHostedDispatchEvidenceRetentionService>();
		retention.Setup(x => x.ReadAsync(actor, callId, It.IsAny<CancellationToken>())).ReturnsAsync((HostedDispatchEvidenceCaseStatus)null);
		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		var departments = new Mock<IDepartmentsService>();
		var queue = new Mock<IDispatcherQueueItemsRepository>();
		var notices = new Mock<IDispatcherDeskNotifier>();
		var lifecycle = new Mock<IHostedEvidenceLifecycleRepository>();
		var dispatchAccess = new Mock<IDispatchAccessService>();
		var calls = new Mock<ICallsService>();

		var item = new DispatcherQueueItem { DepartmentId = dept, CallId = callId, State = (int)DispatcherQueueItemStates.Completed, AssignedUserId = "DISP-1" };
		queue.Setup(x => x.GetLatestForCallAsync(dept, callId, It.IsAny<CancellationToken>())).ReturnsAsync(() => item);
		var call = new Call { CallId = callId, DepartmentId = dept, IsDeleted = false };
		calls.Setup(x => x.GetCallByIdAsync(callId, true)).ReturnsAsync(() => call);
		var canDispatch = true;
		dispatchAccess.Setup(x => x.CanUseDispatchAsync(dept, "disp-1")).ReturnsAsync(() => canDispatch);

		var service = new HostedDispatchIntakeHistoryService(retention.Object, ledger.Object, departments.Object,
			queue.Object, notices.Object, new EncryptionService(), TimeProvider.System, lifecycle.Object,
			dispatchAccess.Object, new Lazy<ICallsService>(() => calls.Object));

		// Former assignee (Completed state) must be denied.
		(await service.ReadHandoffAsync(actor, callId, CancellationToken.None)).Should().BeNull();

		// Accepted owner without dispatch access must be denied.
		item.State = (int)DispatcherQueueItemStates.Accepted;
		canDispatch = false;
		(await service.ReadHandoffAsync(actor, callId, CancellationToken.None)).Should().BeNull();

		// Deleted call must be denied even for active owner.
		canDispatch = true;
		call.IsDeleted = true;
		(await service.ReadHandoffAsync(actor, callId, CancellationToken.None)).Should().BeNull();

		// Active accepted owner with dispatch access on non-deleted call is allowed.
		call.IsDeleted = false;
		(await service.ReadHandoffAsync(actor, callId, CancellationToken.None)).Should().NotBeNull();
	}

	[Test]
	public async Task HostedDispatchLanguageController_handles_null_usage_and_distinguishes_503_from_403()
	{
		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.AuthorizeOwnerAsync(It.IsAny<HostedDispatchLanguageApprovalActor>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalError.None);

		var controller = new HostedDispatchLanguageController(approvals.Object, usage: null)
		{
			ControllerContext = new ControllerContext
			{
				HttpContext = new DefaultHttpContext
				{
					User = new ClaimsPrincipal(new ClaimsIdentity(
					[
						new Claim(ClaimTypes.PrimarySid, "owner-1"),
						new Claim(ClaimTypes.PrimaryGroupSid, "12")
					], "TestAuth"))
				}
			}
		};

		(await controller.Operations("2026-12", CancellationToken.None)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
		(await controller.UnattributedUsage("2026-12", CancellationToken.None)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

		approvals.Setup(x => x.AuthorizeOwnerAsync(It.IsAny<HostedDispatchLanguageApprovalActor>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalError.Unavailable);
		var usageMock = new Mock<IHostedDispatchUsage>();
		var controllerWithUsage = new HostedDispatchLanguageController(approvals.Object, usageMock.Object)
		{
			ControllerContext = controller.ControllerContext
		};
		(await controllerWithUsage.Usage("2026-12", CancellationToken.None)).Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
		(await controllerWithUsage.Operations("2026-12", CancellationToken.None)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
	}

	[Test]
	public async Task HostedDispatchVoiceEvidenceController_forbids_unauthenticated_actor_on_timeline_and_handoff_actions()
	{
		var controller = new HostedDispatchVoiceEvidenceController(
			new Mock<IHostedDispatchVoiceIntakeService>().Object,
			new Mock<IHostedDispatchCaptionArchive>().Object,
			new Mock<IHostedDispatchCaseArchive>().Object,
			new Mock<IHostedDispatchIntakeHistoryService>().Object)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
		};

		(await controller.Timeline(1, null, null, null, 0, null, null, false, CancellationToken.None)).Should().BeOfType<ForbidResult>();
		(await controller.ReviewTimeline(1, null, CancellationToken.None)).Should().BeOfType<ForbidResult>();
		(await controller.RedactedArchive(1, CancellationToken.None)).Should().BeOfType<ForbidResult>();
		(await controller.SiteHandoff(1, CancellationToken.None)).Should().BeOfType<ForbidResult>();
		(await controller.WriteSiteHandoff(1, null, CancellationToken.None)).Should().BeOfType<ForbidResult>();
	}
}
