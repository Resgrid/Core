using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Ai;
using Resgrid.Ai.FitCheck;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Llm;
using Resgrid.Services.AiDispatch;

namespace Resgrid.Web.Services.ApplicationCore.FitCheck
{
	/// <summary>How a fit check ended.</summary>
	public enum FitCheckOutcome
	{
		/// <summary>The model answered and the answer passed validation.</summary>
		Answered,
		/// <summary>The catalog or the model could not answer; the site falls back to its in-browser analysis.</summary>
		Unavailable,
		/// <summary>
		/// The description does not fit the prompt next to the catalog (non-Latin text estimates at more tokens per character). It
		/// is never trimmed, so the visitor is told it is too long instead.
		/// </summary>
		DescriptionTooLong
	}

	/// <summary>The outcome of one fit check and, when answered, the validated answer.</summary>
	public sealed class FitCheckServiceResult
	{
		/// <summary>How the check ended.</summary>
		public FitCheckOutcome Outcome { get; init; }

		/// <summary>The validated answer when <see cref="Outcome"/> is answered.</summary>
		public FitCheckAnswer Answer { get; init; }
	}

	/// <summary>
	/// Runs one public fit check against the operator model. There is no department here, so nothing is metered against a
	/// department's AI budget; spend is bounded by the per-address and daily caps the controller applies. The visitor's
	/// description is never logged or stored.
	/// </summary>
	public class FitCheckService
	{
		private readonly FitCheckCatalogProvider _catalogProvider;
		private readonly Lazy<ILlmClient> _client;

		/// <summary>Creates the service; the model client is resolved lazily so an unconfigured AI endpoint does not break construction.</summary>
		public FitCheckService(FitCheckCatalogProvider catalogProvider, Lazy<ILlmClient> client)
		{
			_catalogProvider = catalogProvider;
			_client = client;
		}

		/// <summary>The endpoint is live only when turned on and the reviewed, pinned operator model is configured.</summary>
		public virtual bool IsAvailable() => FitCheckConfig.Enabled && AiDispatchEnrichmentService.OperatorConfigured();

		/// <summary>
		/// Checks, without calling the model, whether the request can run: null when it can, otherwise the outcome to answer with
		/// (no catalog, or a description that does not fit). The controller asks before counting the request against any limit.
		/// </summary>
		public virtual async Task<FitCheckOutcome?> PrecheckAsync(FitCheckRequest request, CancellationToken cancellationToken)
		{
			var catalog = await _catalogProvider.GetAsync(cancellationToken);
			if (catalog == null)
				return FitCheckOutcome.Unavailable;

			var prompt = FitCheckPrompt.Build(catalog, request);
			return prompt.Status == FitCheckPromptStatus.Ready ? null : Refused(prompt, catalog).Outcome;
		}

		/// <summary>Asks the operator model which catalog capabilities fit the request; never throws for model or catalog failures.</summary>
		public virtual async Task<FitCheckServiceResult> AnalyzeAsync(FitCheckRequest request, CancellationToken cancellationToken)
		{
			var catalog = await _catalogProvider.GetAsync(cancellationToken);
			if (catalog == null)
				return Unavailable();

			var prompt = FitCheckPrompt.Build(catalog, request);
			if (prompt.Status != FitCheckPromptStatus.Ready)
				return Refused(prompt, catalog);

			LlmResult result;
			using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
			{
				deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(FitCheckConfig.TimeoutSeconds, 5, 120)));
				try
				{
					result = await _client.Value.CompleteAsync(
						new LlmRequest(
							AiConfig.Model,
							prompt.Messages,
							new[] { FitCheckPrompt.Tool() },
							Math.Clamp(FitCheckConfig.MaxOutputTokens, 256, 2048),
							// No department: a fresh salt keeps visitors' prompts out of each other's prefix cache.
							AiCacheIsolation.SaltFor(0, AiConfig.SendCacheSalt, AiConfig.CacheSaltKey, AiConfig.AuditHmacKey)),
						deadline.Token);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (OperationCanceledException)
				{
					Logging.LogWarning("A fit check timed out waiting for the operator model.");
					return Unavailable();
				}
				catch (LlmUnavailableException ex)
				{
					// Carries no provider body, so it is safe to log.
					Logging.LogError(ex, "A fit check could not reach the operator model.");
					return Unavailable();
				}
			}

			try
			{
				return new FitCheckServiceResult { Outcome = FitCheckOutcome.Answered, Answer = FitCheckPrompt.Parse(result, catalog) };
			}
			catch (ArgumentException)
			{
				Logging.LogWarning("A fit check answer could not be used.");
				return Unavailable();
			}
		}

		private static FitCheckServiceResult Refused(FitCheckPromptBuild prompt, FitCheckCatalog catalog)
		{
			if (prompt.Status == FitCheckPromptStatus.DescriptionTooLong)
				return new FitCheckServiceResult { Outcome = FitCheckOutcome.DescriptionTooLong };

			// The provider refuses such a catalog when it loads; this is the backstop, and it is never the visitor's fault.
			Logging.LogError(FitCheckCatalogProvider.TooLargeMessage(catalog, prompt.RoomTokens));
			return Unavailable();
		}

		private static FitCheckServiceResult Unavailable() => new FitCheckServiceResult { Outcome = FitCheckOutcome.Unavailable };
	}
}
