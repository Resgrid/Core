using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers.v4;
using WebHostedDispatchLanguageController = Resgrid.Web.Areas.User.Controllers.HostedDispatchLanguageController;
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
	public async Task HostedDispatchLanguageController_policies_let_department_and_system_admins_reach_their_own_actions()
	{
		// PR 606 review: a controller-level Department_Update policy was ANDed with the action-level SystemAdmin policy, and no
		// principal carries both, so the operations actions answered 403 to everyone. Evaluate the real policy composition.
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddAuthorizationCore(options =>
		{
			// As registered in Resgrid.Web.Services Startup.
			options.AddPolicy(ResgridResources.SystemAdmin, policy => policy.RequireClaim(ClaimTypes.Role, "Admins"));
			options.AddPolicy(ResgridResources.Department_Update,
				policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
		});
		await using var provider = services.BuildServiceProvider();
		var policies = provider.GetRequiredService<IAuthorizationPolicyProvider>();
		var authorization = provider.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();

		// Built as ClaimsPrincipalFactory builds them: the system admin and department admin branches are exclusive.
		var systemAdminIdentity = new ClaimsIdentity("TestAuth");
		ClaimsLogic.AddSystemAdminClaims(systemAdminIdentity, "root", "admin-1", "System Admin");
		var departmentAdminIdentity = new ClaimsIdentity("TestAuth");
		ClaimsLogic.AddGeneralClaims(departmentAdminIdentity, "owner", "owner-1", "Owner", 12, "Department", "owner@example.com", DateTime.UtcNow);
		ClaimsLogic.AddDepartmentClaim(departmentAdminIdentity, 12, isAdmin: true);
		var systemAdmin = new ClaimsPrincipal(systemAdminIdentity);
		var departmentAdmin = new ClaimsPrincipal(departmentAdminIdentity);

		async Task<bool> Allowed(string action, ClaimsPrincipal user)
		{
			var controller = typeof(HostedDispatchLanguageController);
			var data = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
				.Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
			var policy = await AuthorizationPolicy.CombineAsync(policies, data);
			return (await authorization.AuthorizeAsync(user, policy!)).Succeeded;
		}

		foreach (var action in new[] { "UnattributedUsage", "CarrierFallback", "RepairCarrierFallback" })
		{
			(await Allowed(action, systemAdmin)).Should().BeTrue(action);
			(await Allowed(action, departmentAdmin)).Should().BeFalse(action);
		}
		foreach (var action in new[] { "Get", "Preview", "Approve", "Withdraw", "History", "Delegates", "ChangeDelegate", "Usage", "UsageSummary", "Operations" })
		{
			(await Allowed(action, departmentAdmin)).Should().BeTrue(action);
			(await Allowed(action, systemAdmin)).Should().BeFalse(action);
		}
	}

	[Test]
	public async Task HostedDispatchLanguageController_carrier_fallback_takes_the_department_from_the_system_admin_request()
	{
		// A system administrator has no PrimaryGroupSid, so the actor-derived department used before always answered 403.
		var numbers = new Mock<IDepartmentPhoneNumbersService>();
		numbers.Setup(x => x.VerifyPrivateVoiceFallbackAsync(12, true, It.IsAny<CancellationToken>()))
			.ReturnsAsync(Resgrid.Model.Providers.PrivateVoiceFallbackStatus.Verified);
		var identity = new ClaimsIdentity("TestAuth");
		ClaimsLogic.AddSystemAdminClaims(identity, "root", "admin-1", "System Admin");
		var controller = new HostedDispatchLanguageController(Mock.Of<IHostedDispatchLanguageApprovalService>(), numbers: numbers.Object)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } }
		};

		(await controller.RepairCarrierFallback(12, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
		(await controller.CarrierFallback(0, CancellationToken.None)).Should().BeOfType<BadRequestResult>();
		numbers.Verify(x => x.VerifyPrivateVoiceFallbackAsync(12, true, It.IsAny<CancellationToken>()), Times.Once);
		numbers.Verify(x => x.VerifyPrivateVoiceFallbackAsync(0, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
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

	[Test]
	public async Task Web_HostedDispatchLanguageController_Index_renders_view_for_user_with_standard_Resgrid_claims()
	{
		var expectedActor = new HostedDispatchLanguageApprovalActor(12, "owner-1", HostedDispatchLanguageApprovalSurface.Web);
		var expectedState = new HostedDispatchLanguageApprovalState(1, "+15555550100",
			HostedDispatchLanguagePurposes.WrittenTranslation, HostedDispatchLanguagePurposes.WrittenTranslation, []);

		var approvals = new Mock<IHostedDispatchLanguageApprovalService>();
		approvals.Setup(x => x.GetAsync(null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Refused(HostedDispatchLanguageApprovalError.Forbidden));
		approvals.Setup(x => x.GetAsync(expectedActor, It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Ok(expectedState));

		var identity = new ClaimsIdentity("Cookies");
		ClaimsLogic.AddGeneralClaims(identity, "owner", "owner-1", "Owner Name", 12,
			"Cedar Valley Fire & Rescue", "owner@example.com", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

		var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
		var controller = new WebHostedDispatchLanguageController(
			approvals.Object,
			Mock.Of<IHostedDispatchVoiceProfileService>(),
			Mock.Of<IHostedDispatchVoiceIntakeService>(),
			Mock.Of<IHostedDispatchCaptionArchive>(),
			Mock.Of<IHostedDispatchSmsConsentService>(),
			Mock.Of<IReporterSiteDirectoryService>(),
			Mock.Of<IHostedDispatchEvidenceRetentionService>(),
			Mock.Of<IHostedDispatchCaseArchive>(),
			Mock.Of<IHostedCarrierRecordingRepository>(),
			Mock.Of<IHostedEvidenceLifecycleRepository>(),
			Mock.Of<IHostedDispatchIntakeHistoryService>(),
			Mock.Of<IHostedDispatchUsage>())
		{
			ControllerContext = new ControllerContext { HttpContext = httpContext },
			TempData = new TempDataDictionary(httpContext, Mock.Of<ITempDataProvider>())
		};

		var result = await controller.Index(CancellationToken.None);
		result.Should().BeOfType<ViewResult>().Which.Model.Should().Be(expectedState);
	}
}
