using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model.Academy;
using Resgrid.Model.AdminAssist;
using Resgrid.Web.Services.Filters;
using Labels = Resgrid.Localization.Areas.User.AdminAssist.AdminAssist;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>Deterministic department setup and configuration guidance. Source configuration remains read-only; Ask is separately gated.</summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[UseCallerLanguage]
	public sealed class AdminAssistController(IAdminAssistService service, IAdminAssistAccessService access,
		IAdminAssistCatalog catalog, IStringLocalizer<Labels> labels, IAdminAssistReferenceSearch referenceSearch,
		IAdminAssistAskService ask, IAdminAssistDiagnostics diagnostics, IAdminAssistPlans plans, IAdminAssistPlanQueries planQueries, IAdminAssistWorklistService worklist, IAdminAssistMaintenanceStore maintenance, IConfigurationImpactService impacts,
		IDispatchImpactService dispatchImpacts, IPermissionImpactService permissionImpacts, IModuleImpactService moduleImpacts, ITextImportImpactService textImportImpacts, IRetentionImpactService retentionImpacts, INotificationImpactService notificationImpacts, ISecurityImpactService securityImpacts) : V4AuthenticatedApiControllerbase
	{
		private AdminAssistActor Actor => new(DepartmentId, UserId, CultureInfo.CurrentUICulture.Name);

		/// <summary>
		/// For what stays English whatever the page's language: the evidence Ask puts before the model (its prompt and checks are
		/// English) and the weekly digest, which goes out as a message.
		/// </summary>
		private AdminAssistActor EnglishActor => new(DepartmentId, UserId);
		private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
		{
			Converters = { new JsonStringEnumConverter() }
		};

		/// <summary>Read fresh, authorized configuration evidence and setup progress.</summary>
		[HttpGet("Overview")]
		public Task<IActionResult> Overview(bool setup, CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			var overview = await service.GetOverviewAsync(Actor, setup, cancellationToken);
			// Names for failing findings (e.g. which groups are empty) are for this attended page only.
			return overview with { FindingSubjects = await service.GetFindingSubjectsAsync(Actor, setup, overview.Report, cancellationToken) };
		});

		/// <summary>Read the release-pinned public setup and feature catalog.</summary>
		[HttpGet("Catalog")]
		public Task<IActionResult> Catalog(bool setup, CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			if (!await access.CanAccessAsync(Actor, setup, cancellationToken)) throw new UnauthorizedAccessException();
			return new
			{
				AskAvailable = !setup && (await ask.GetStatusAsync(Actor, cancellationToken)).Reason is "Available" or "BudgetExhausted" or "FreeAllowanceExhausted" or "FreeAttemptLimit",
				PlansAvailable = !setup && Resgrid.Config.AdminAssistConfig.PlansEnabled,
				TroubleshootingAvailable = !setup && Resgrid.Config.AdminAssistConfig.TroubleshootingEnabled,
				CanSetup = await access.CanAccessAsync(Actor, true, cancellationToken),
				ImpactSettings = catalog.Settings.Where(s => Resgrid.AdminAssist.ConfigurationImpactEvaluator.Supports(s.Id)).Select(s => s.Id).ToArray(),
				ModuleImpactTypes = ModuleImpactSelection.Supported,
				PermissionImpactTypes = Resgrid.Services.AdminAssist.PermissionImpactService.Supported,
				// An add-on built dark (no feature released, e.g. the LMS before it is sold) is neither listed nor offered.
				catalog.Version, Areas = catalog.ListedAreas(), Capabilities = catalog.ListedCapabilities(), catalog.Settings, catalog.Packs, catalog.Articles,
				// The Academy lessons the wizard links from its features, and the walkthrough of the wizard itself (its first step).
				Lessons = AcademyCatalog.AdminAssistLessons(Resgrid.Config.SystemBehaviorConfig.AcademyUrl, CultureInfo.CurrentUICulture.Name),
				SetupLessonId = AcademyCatalog.SetupWizardLessonId,
				Strings = labels.GetAllStrings(true).GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First().Value),
				RightToLeft = CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
			};
		});

		/// <summary>Read reviewed proposal templates; no configuration is applied.</summary>
		[HttpGet("PlanTemplates")]
		public Task<IActionResult> PlanTemplates(CancellationToken ct) => ExecuteAsync(async () => await plans.TemplatesAsync(Actor, ct));
		/// <summary>Build a transient proposal from authorized live evidence.</summary>
		[HttpPost("PlanDraft"), RequestSizeLimit(16384)]
		[CancelOnClientDisconnect]
		public Task<IActionResult> PlanDraft([FromBody] PlanDraftRequest request, CancellationToken ct) => ExecuteAsync(async () => await planQueries.DraftAsync(Actor, request, ct));
		/// <summary>Explicitly save a reviewed proposal as private metadata.</summary>
		[HttpPost("PlanCreate"), RequestSizeLimit(16384)]
		public Task<IActionResult> PlanCreate([FromBody] PlanCreateCommand command, CancellationToken ct) => ExecuteAsync(async () => await plans.CreateAsync(Actor, command, ct));
		/// <summary>Read a plan with fresh source authorization and verification.</summary>
		[HttpPost("Plan"), RequestSizeLimit(1024)]
		[CancelOnClientDisconnect]
		public Task<IActionResult> Plan([FromBody] PlanReference reference, CancellationToken ct) => ExecuteAsync(async () => await plans.ReadAsync(Actor, reference, ct));
		/// <summary>List currently authorized private and deliberately shared plans.</summary>
		[HttpGet("Plans")]
		public Task<IActionResult> Plans(CancellationToken ct) => ExecuteAsync(async () => await plans.ListAsync(Actor, ct));
		/// <summary>Update owned plan metadata only, using expected revision and preview digest.</summary>
		[HttpPost("PlanCommand"), RequestSizeLimit(4096)]
		public Task<IActionResult> PlanCommand([FromBody] PlanCommand command, CancellationToken ct) => ExecuteAsync(async () => await plans.CommandAsync(Actor, command, ct));
		/// <summary>Export a freshly reauthorized and escaped as-of PDF.</summary>
		[HttpPost("PlanExport"), RequestSizeLimit(1024)]
		[CancelOnClientDisconnect]
		public Task<IActionResult> PlanExport([FromBody] PlanCommand command, CancellationToken ct) => ExecuteAsync(async () => await plans.ExportAsync(Actor, command, ct));

		/// <summary>Run an attended, read-only diagnostic within the current department.</summary>
		[HttpPost("Diagnose")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(4096)]
		public Task<IActionResult> Diagnose([FromBody] DiagnosticRequest request, CancellationToken ct) => ExecuteAsync(async () => await diagnostics.RunAsync(Actor, request, ct));
		/// <summary>Refresh an owned diagnostic using current source permissions and evidence.</summary>
		[HttpPost("Diagnostic")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> Diagnostic([FromBody] DiagnosticRunCommand command, CancellationToken ct) => ExecuteAsync(async () => await diagnostics.ReadAsync(Actor, command, ct));
		/// <summary>List recent private diagnostic runs; contains no subject names or identifiers.</summary>
		[HttpGet("Diagnostics")]
		public Task<IActionResult> Diagnostics(CancellationToken ct) => ExecuteAsync(async () => await diagnostics.ListAsync(Actor, ct));
		/// <summary>Preview a reauthorized support bundle without sending it.</summary>
		[HttpPost("DiagnosticSupportPreview")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> DiagnosticSupportPreview([FromBody] DiagnosticRunCommand command, CancellationToken ct) => ExecuteAsync(async () => await diagnostics.PreviewSupportAsync(Actor, command, ct));
		/// <summary>Export only when authorized evidence still matches the reviewed preview.</summary>
		[HttpPost("DiagnosticSupportExport")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> DiagnosticSupportExport([FromBody] DiagnosticRunCommand command, CancellationToken ct) => ExecuteAsync(async () => await diagnostics.ExportSupportAsync(Actor, command, ct));
		/// <summary>Tombstone an owned diagnostic; protected content follows hold-aware cleanup.</summary>
		[HttpPost("DeleteDiagnostic")]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> DeleteDiagnostic([FromBody] DiagnosticRunCommand command, CancellationToken ct) => ExecuteAsync(async () => { await diagnostics.DeleteAsync(Actor, command, ct); return new { deleted = true }; });

		/// <summary>Update setup choices and personal learning metadata.</summary>
		[HttpPost("Setup")]
		[RequestSizeLimit(8192)]
		public Task<IActionResult> Setup([FromBody] SetupProgressCommand command, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await service.UpdateSetupAsync(Actor, command, cancellationToken));

		/// <summary>Search the allowlisted public reference corpus.</summary>
		[HttpGet("Search")]
		public Task<IActionResult> Search(string query, bool setup, CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			if (!await access.CanAccessAsync(Actor, setup, cancellationToken)) throw new UnauthorizedAccessException();
			return referenceSearch.Search(query, Actor.Locale);
		});

		/// <summary>Read tenant history with personal learning choices restricted to the current administrator.</summary>
		[HttpGet("History")]
		public Task<IActionResult> History(int skip, int take = 30, CancellationToken cancellationToken = default) =>
			ExecuteAsync(async () => await service.GetHistoryAsync(Actor, skip, take, cancellationToken));

		/// <summary>Read current findings through the department protection policy.</summary>
		[HttpGet("Worklist")]
		public Task<IActionResult> Worklist(CancellationToken cancellationToken) => ExecuteAsync(async () => await worklist.GetAsync(Actor, cancellationToken));

		/// <summary>Evaluate fresh evidence and persist meaningful finding transitions.</summary>
		[HttpPost("Verify")]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> Verify(CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			await worklist.VerifyAsync(Actor, cancellationToken);
			return new { verified = true };
		});

		/// <summary>Update finding ownership or review metadata without changing the rule result.</summary>
		[HttpPost("Review")]
		[RequestSizeLimit(16384)]
		public Task<IActionResult> Review([FromBody] FindingReviewCommand command, CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			await worklist.ReviewAsync(Actor, command, cancellationToken);
			return new { saved = true };
		});

		/// <summary>Preview a scalar proposal against fresh evidence without saving configuration.</summary>
		[HttpPost("Impact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(2048)]
		public Task<IActionResult> Impact([FromBody] ConfigurationImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await impacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Preview base-plan headroom for proposed total personnel and unit counts without provisioning.</summary>
		[HttpPost("CapacityImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> CapacityImpact([FromBody] CapacityImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await impacts.PreviewCapacityAsync(Actor, request, cancellationToken));

		/// <summary>Simulate a saved call's routes using current authorized membership and an explicit roster time; never sends.</summary>
		[HttpPost("DispatchImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(2048)]
		public Task<IActionResult> DispatchImpact([FromBody] DispatchImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await dispatchImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Compare the proposed permission gate for current members and resource targets; never changes access.</summary>
		[HttpPost("PermissionImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(4096)]
		public Task<IActionResult> PermissionImpact([FromBody] PermissionImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await permissionImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>List current department roles for a permission proposal, without exposing personnel details.</summary>
		[HttpGet("PermissionRoles")]
		public Task<IActionResult> PermissionRoles(string expectedRevision, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await permissionImpacts.GetRoleOptionsAsync(Actor, expectedRevision, cancellationToken));

		/// <summary>Preview module navigation and bounded content counts without changing module availability.</summary>
		[HttpPost("ModuleImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> ModuleImpact([FromBody] ModuleImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await moduleImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Compare a masked sender scenario against provider-specific routing; never receives or sends a message.</summary>
		[HttpPost("TextImportImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(2048)]
		public Task<IActionResult> TextImportImpact([FromBody] TextImportImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await textImportImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Compare supported department security-policy gates; never changes credentials or sessions.</summary>
		[HttpPost("SecurityImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> SecurityImpact([FromBody] ConfigurationImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await securityImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Estimate ordinary notification channel gates for a declared future cohort scenario; never sends.</summary>
		[HttpPost("NotificationImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> NotificationImpact([FromBody] NotificationImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await notificationImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Preview prospective retention windows and known hold exclusions using metadata only; never purges.</summary>
		[HttpPost("RetentionImpact")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> RetentionImpact([FromBody] RetentionImpactRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await retentionImpacts.PreviewAsync(Actor, request, cancellationToken));

		/// <summary>Read personal digest preferences and the last completed worker evaluation.</summary>
		[HttpGet("Preferences")]
		public Task<IActionResult> Preferences(CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			if (!await access.CanAccessAsync(Actor, false, cancellationToken)) throw new UnauthorizedAccessException();
			return new { DigestsAvailable = Config.AdminAssistConfig.SendAdminDigests, Preferences = await maintenance.GetPreferencesAsync(DepartmentId, UserId, cancellationToken),
				Worker = await maintenance.GetWorkerStatusAsync(DepartmentId, cancellationToken) };
		});

		/// <summary>Save the current administrator's explicit digest opt-in and quiet hours.</summary>
		[HttpPost("Preferences")]
		[RequestSizeLimit(2048)]
		public Task<IActionResult> Preferences([FromBody] AdminAssistPreferencesCommand command, CancellationToken cancellationToken) => ExecuteAsync(async () =>
		{
			if (!await access.CanAccessAsync(Actor, false, cancellationToken)) throw new UnauthorizedAccessException();
			await maintenance.SavePreferencesAsync(EnglishActor, command, cancellationToken);
			return new { saved = true };
		});

		/// <summary>Read the current Ask availability and remaining department allowance.</summary>
		[HttpGet("AskStatus")]
		public Task<IActionResult> AskStatus(CancellationToken cancellationToken) => ExecuteAsync(async () => {
			if (!await access.CanAccessAsync(Actor, false, cancellationToken)) throw new UnauthorizedAccessException();
			return await ask.GetStatusAsync(Actor, cancellationToken);
		});

		/// <summary>Select freshly authorized evidence cards using the separately gated local model.</summary>
		[HttpPost("Ask")]
		[CancelOnClientDisconnect]
		[RequestSizeLimit(16384)]
		public Task<IActionResult> Ask([FromBody] AdminAssistAskRequest request, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await ask.AskAsync(EnglishActor, request, cancellationToken));

		/// <summary>List only the current administrator's private conversations.</summary>
		[HttpGet("Conversations")]
		public Task<IActionResult> Conversations(CancellationToken cancellationToken) => ExecuteAsync(async () => await ask.ListAsync(Actor, cancellationToken));

		/// <summary>Refresh authorized evidence for the latest private conversation turns.</summary>
		[HttpGet("Conversation")]
		public Task<IActionResult> Conversation(string conversationId, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await ask.ReadAsync(Actor, conversationId, cancellationToken));

		/// <summary>Export an owned conversation through current protection/grant checks, without replaying model output.</summary>
		[HttpGet("ConversationExport")]
		public Task<IActionResult> ConversationExport(string conversationId, CancellationToken cancellationToken) =>
			ExecuteAsync(async () => await ask.ExportAsync(Actor, conversationId, cancellationToken));

		/// <summary>Tombstone an owned conversation using its expected revision; hold-aware retention handles payload deletion.</summary>
		[HttpPost("DeleteConversation")]
		[RequestSizeLimit(1024)]
		public Task<IActionResult> DeleteConversation([FromBody] DeleteConversationRequest request, CancellationToken cancellationToken) => ExecuteAsync(async () => {
			if (request == null) throw new ArgumentException("Invalid conversation.");
			await ask.DeleteAsync(Actor, request.ConversationId, request.ExpectedRevision, cancellationToken);
			return new { deleted = true };
		});
		/// <summary>Only an owned conversation identifier and expected revision are accepted.</summary>
		public sealed record DeleteConversationRequest(string ConversationId, long ExpectedRevision);

		private async Task<IActionResult> ExecuteAsync(Func<Task<object>> action)
		{
			Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
			Response.Headers["X-Content-Type-Options"] = "nosniff";
			try { return Content(JsonSerializer.Serialize(await action(), JsonOptions), "application/json"); }
			catch (UnauthorizedAccessException) { return StatusCode(403); }
			catch (AdminAssistConcurrencyException) { return Conflict(new { code = "WorkspaceChanged" }); }
			catch (ArgumentException) { return BadRequest(new { code = "InvalidSetupChoice" }); }
			// The bounded evidence read expired (for example a slow billing source); the client may retry. Not a server fault.
			catch (OperationCanceledException) when (HttpContext?.RequestAborted.IsCancellationRequested != true) { return StatusCode(503, new { code = "EvidenceTimeout" }); }
		}
	}
}
