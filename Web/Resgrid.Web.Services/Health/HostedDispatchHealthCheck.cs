using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Resgrid.Config;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Web.Services.Health;

/// <summary>Checks local deployment configuration. Live provider availability is qualified separately.</summary>
public sealed class HostedDispatchHealthCheck(HostedDispatchProviderCapacity capacity) : IHealthCheck
{
	public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
	{
		if (!HostedDispatchLanguageConfig.Enabled)
			return Task.FromResult(HealthCheckResult.Healthy("Hosted language assistance is disabled."));
		if (HostedDispatchLanguageConfig.Draining)
			return Task.FromResult(HealthCheckResult.Degraded("Hosted language assistance is draining."));
		if (capacity.HasOpenCircuit)
			return Task.FromResult(HealthCheckResult.Degraded("A hosted language provider is cooling down after failures.", data: capacity.Status()));

		var requirements = new List<string>();
		var recognition = HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled || HostedDispatchLanguageConfig.LiveCaptionsEnabled;
		// A published guided profile can require read-back independently of live spoken replies.
		var synthesis = HostedDispatchLanguageConfig.SpokenRepliesEnabled || HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled;
		if ((recognition || synthesis || HostedDispatchLanguageConfig.WrittenAssistanceEnabled) &&
			HostedDispatchLanguageConfig.GetAzureTranslatorHost(HostedDispatchLanguageConfig.AzureTranslatorRegion) == null)
			requirements.Add("Azure Translator");
		if (recognition && (HostedDispatchLanguageConfig.DeepgramRegion?.ToLowerInvariant() is not ("us" or "eu") ||
			string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey)))
			requirements.Add("Deepgram");
		if (synthesis && !HostedDispatchLanguageConfig.IsAzureSpeechConfigured(HostedDispatchLanguageConfig.AzureSpeechRegion))
			requirements.Add("Azure Speech");
		if ((recognition || synthesis) && (!Uri.TryCreate(SystemBehaviorConfig.ResgridApiBaseUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps))
			requirements.Add("HTTPS API origin");
		return Task.FromResult(requirements.Count == 0
			? HealthCheckResult.Healthy("Hosted language configuration is present.", capacity.Status())
			: HealthCheckResult.Degraded("Review hosted dispatch configuration for " + string.Join(", ", requirements) + "."));
	}
}
