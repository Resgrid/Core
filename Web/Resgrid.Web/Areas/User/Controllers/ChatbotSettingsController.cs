using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Chatbot.NLU;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public class ChatbotSettingsController : SecureBaseController
	{
		private readonly IChatbotDepartmentConfigService _chatbotConfigService;
		private readonly IAuthorizationService _authorizationService;

		public ChatbotSettingsController(IChatbotDepartmentConfigService chatbotConfigService, IAuthorizationService authorizationService)
		{
			_chatbotConfigService = chatbotConfigService;
			_authorizationService = authorizationService;
		}

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var config = await _chatbotConfigService.GetConfigAsync(DepartmentId);

			var model = new ChatbotSettingsModel
			{
				IsEnabled = config?.IsEnabled ?? false,
				AllowedPlatforms = config?.AllowedPlatforms ?? "*",
				AllowDispatchViaChatbot = config?.AllowDispatchViaChatbot ?? false,
				RequireConfirmationForStatusChange = config?.RequireConfirmationForStatusChange ?? false,
				RequireLinkingConfirmation = config?.RequireLinkingConfirmation ?? true,
				ProactiveNotificationsEnabled = config?.ProactiveNotificationsEnabled ?? false,
				MessagesPerUserPerMinute = config?.MessagesPerUserPerMinute == null ? null : ChatbotDepartmentConfig.EffectiveRateLimit(config.MessagesPerUserPerMinute, ChatbotConfig.MessagesPerUserPerMinute),
				MessagesPerDepartmentPerMinute = config?.MessagesPerDepartmentPerMinute == null ? null : ChatbotDepartmentConfig.EffectiveRateLimit(config.MessagesPerDepartmentPerMinute, ChatbotConfig.MessagesPerDepartmentPerMinute),
				LlmApiEndpoint = config?.LlmApiEndpoint,
				LlmModelName = config?.LlmModelName,
				HasLlmApiKey = !string.IsNullOrWhiteSpace(config?.LlmApiKey),
				ProviderId = string.IsNullOrWhiteSpace(config?.LlmApiEndpoint) ? null : LlmProviderCatalog.Infer(config.LlmApiEndpoint).Id,
				OwnProviderStatus = await _chatbotConfigService.GetLlmOverrideStatusAsync(DepartmentId, bypassCache: true)
			};

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Index(ChatbotSettingsModel model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return Unauthorized();

			var existing = await _chatbotConfigService.GetConfigAsync(DepartmentId, bypassCache: true);
			model.OwnProviderStatus = await _chatbotConfigService.GetLlmOverrideStatusAsync(DepartmentId, bypassCache: true);

			// Removing a saved provider is always allowed. Without the Enhanced AI add-on, or under Advanced Data Protection,
			// the saved values are kept as they are (the form's provider fields are disabled), and a posted change is
			// reported rather than applied.
			string llmEndpoint = model.LlmApiEndpoint, llmModel = model.LlmModelName, newPlaintextKey;
			if (model.RemoveLlmProvider)
			{
				llmEndpoint = null;
				llmModel = null;
				newPlaintextKey = "";
			}
			else if (!model.OwnProviderAllowed)
			{
				model.OwnProviderNotApplied = LlmProviderCatalog.SetsNewProvider(existing?.LlmApiEndpoint, existing?.LlmModelName,
					model.LlmApiEndpoint, model.LlmModelName, model.LlmApiKey);
				llmEndpoint = existing?.LlmApiEndpoint;
				llmModel = existing?.LlmModelName;
				newPlaintextKey = null;
			}
			else
			{
				// Same SSRF guard as the v4 API config writer (ChatbotController.UpdateConfig).
				if (!string.IsNullOrWhiteSpace(model.LlmApiEndpoint) &&
					!LlmEndpointValidator.IsValid(model.LlmApiEndpoint, out var llmEndpointError))
					ModelState.AddModelError(nameof(model.LlmApiEndpoint), llmEndpointError);

				// A blank key means "keep the existing one"; a value is encrypted and stored by the service.
				newPlaintextKey = string.IsNullOrWhiteSpace(model.LlmApiKey) ? null : model.LlmApiKey;
			}

			if (!ModelState.IsValid)
			{
				model.HasLlmApiKey = !string.IsNullOrWhiteSpace(existing?.LlmApiKey);
				model.LlmApiKey = null;
				return View(model);
			}

			try
			{
				var config = new ChatbotDepartmentConfig
				{
					DepartmentId = DepartmentId,
					IsEnabled = model.IsEnabled,
					AllowedPlatforms = string.IsNullOrWhiteSpace(model.AllowedPlatforms) ? "*" : model.AllowedPlatforms,
					AllowDispatchViaChatbot = model.AllowDispatchViaChatbot,
					RequireConfirmationForStatusChange = model.RequireConfirmationForStatusChange,
					RequireLinkingConfirmation = model.RequireLinkingConfirmation,
					ProactiveNotificationsEnabled = model.ProactiveNotificationsEnabled,
					MessagesPerUserPerMinute = model.MessagesPerUserPerMinute.HasValue ? ChatbotDepartmentConfig.EffectiveRateLimit(model.MessagesPerUserPerMinute, ChatbotConfig.MessagesPerUserPerMinute) : (int?)null,
					MessagesPerDepartmentPerMinute = model.MessagesPerDepartmentPerMinute.HasValue ? ChatbotDepartmentConfig.EffectiveRateLimit(model.MessagesPerDepartmentPerMinute, ChatbotConfig.MessagesPerDepartmentPerMinute) : (int?)null,
					LlmApiEndpoint = string.IsNullOrWhiteSpace(llmEndpoint) ? null : llmEndpoint.Trim(),
					LlmModelName = string.IsNullOrWhiteSpace(llmModel) ? null : llmModel.Trim()
				};

				await _chatbotConfigService.SaveConfigAsync(config, newPlaintextKey);

				// Show what was stored, not what was posted, so a kept or removed provider is visible.
				ModelState.Remove(nameof(model.LlmApiEndpoint));
				ModelState.Remove(nameof(model.LlmModelName));
				ModelState.Remove(nameof(model.RemoveLlmProvider));
				ModelState.Remove(nameof(model.ProviderId));
				ModelState.Remove(nameof(model.MessagesPerUserPerMinute));
				ModelState.Remove(nameof(model.MessagesPerDepartmentPerMinute));
				model.MessagesPerUserPerMinute = config.MessagesPerUserPerMinute;
				model.MessagesPerDepartmentPerMinute = config.MessagesPerDepartmentPerMinute;
				model.LlmApiEndpoint = config.LlmApiEndpoint;
				model.LlmModelName = config.LlmModelName;
				model.RemoveLlmProvider = false;
				model.ProviderId = string.IsNullOrWhiteSpace(config.LlmApiEndpoint) ? null : LlmProviderCatalog.Infer(config.LlmApiEndpoint).Id;
				model.HasLlmApiKey = !string.IsNullOrWhiteSpace(config.LlmApiKey);
				model.LlmApiKey = null;
				model.Saved = true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				model.Saved = false;
			}

			return View(model);
		}
	}
}
