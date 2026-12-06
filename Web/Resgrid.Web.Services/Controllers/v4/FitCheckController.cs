using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Ai.FitCheck;
using Resgrid.Config;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.ApplicationCore.FitCheck;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.FitCheck;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// The public "Is Resgrid right for my department?" fit check behind resgrid.com/fit-check. Anonymous and called from the
	/// browser, so it takes only the visitor's description and counts; the prompt and the capability catalog stay on the server.
	/// Off (404) unless <see cref="FitCheckConfig.Enabled"/> and the operator AI model are configured; the site then uses its
	/// in-browser analysis.
	/// </summary>
	[ApiController]
	[AllowAnonymous]
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Produces("application/json")]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public class FitCheckController : ControllerBase
	{
		private readonly FitCheckService _fitCheckService;
		private readonly FitCheckRateLimiter _rateLimiter;

		/// <summary>Creates the controller.</summary>
		public FitCheckController(FitCheckService fitCheckService, FitCheckRateLimiter rateLimiter)
		{
			_fitCheckService = fitCheckService;
			_rateLimiter = rateLimiter;
		}

		/// <summary>
		/// Matches a prospective customer's description of their needs to Resgrid capabilities.
		/// </summary>
		/// <param name="input">The description, site language and optional counts</param>
		/// <returns>
		/// Matched capability ids, each with the visitor's need it matches (Id and Need only: how the capability meets the need is
		/// the site's to show from its own catalog entry for that id), gaps, follow-up questions, and the personnel, units and region
		/// used (the visitor's own values when sent, otherwise as read from the description)
		/// </returns>
		[HttpPost("Analyze"), RequestSizeLimit(32768)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
		public async Task<ActionResult<FitCheckResult>> Analyze([FromBody] FitCheckInput input)
		{
			if (!_fitCheckService.IsAvailable())
				return NotFound();

			var text = (input?.Text ?? "").Trim();
			if (text.Length < Math.Max(1, FitCheckConfig.MinTextLength) || text.Length > Math.Max(FitCheckConfig.MinTextLength, FitCheckConfig.MaxTextLength))
				return BadRequest();

			var request = new FitCheckRequest(
				text,
				FitCheckPrompt.Languages.ContainsKey(input.Language ?? "") ? input.Language.Trim().ToLowerInvariant() : "en",
				input.Region is "europe" or "northAmerica" ? input.Region : null,
				input.Personnel is > 0 and < 1_000_000 ? input.Personnel : null,
				input.Units is > 0 and < 1_000_000 ? input.Units : null);

			// A request that cannot run (no catalog, or a description too long to fit next to it) is answered before any limit
			// counts it, like a malformed one; the IpRateLimiting rule for this route caps how often anyone can send them.
			var refused = await _fitCheckService.PrecheckAsync(request, HttpContext.RequestAborted);
			if (refused != null)
				return Refused(refused.Value);

			// Every limit is checked before the model is called, and the decision holds this instance's model slot until the
			// answer is back.
			using var limit = await _rateLimiter.TryAcquireAsync(ClientIp(), DateTime.UtcNow);
			if (!limit.Allowed)
				return RateLimited(limit.RetryAfterSeconds);

			var outcome = await _fitCheckService.AnalyzeAsync(request, HttpContext.RequestAborted);
			if (outcome.Outcome != FitCheckOutcome.Answered)
				return Refused(outcome.Outcome);

			var answer = outcome.Answer;
			var result = new FitCheckResult();
			result.Data.Summary = answer.Summary;
			result.Data.Matches = answer.Matches.Select(m => new FitCheckMatchData { Id = m.Id, Need = m.Need }).ToList();
			result.Data.Gaps = answer.Gaps.Select(g => new FitCheckGapData { Need = g.Need, Note = g.Note }).ToList();
			result.Data.FollowUps = answer.FollowUps.ToList();
			// What the visitor chose wins; the model's reading only fills what they left out (null means "infer it").
			result.Data.Personnel = request.Personnel ?? answer.Personnel;
			result.Data.Units = request.Units ?? answer.Units;
			result.Data.Region = request.Region ?? answer.Region;
			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private string ClientIp()
		{
			try
			{
				return IpAddressHelper.GetRequestIP(Request, true);
			}
			catch (Exception)
			{
				return null;
			}
		}

		/// <summary>413 for a description that does not fit the prompt (it is never trimmed), otherwise 503 so the site falls back.</summary>
		private ActionResult Refused(FitCheckOutcome outcome) =>
			StatusCode(outcome == FitCheckOutcome.DescriptionTooLong ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status503ServiceUnavailable);

		private ActionResult RateLimited(int retryAfterSeconds)
		{
			Response.Headers.RetryAfter = Math.Max(1, retryAfterSeconds).ToString(CultureInfo.InvariantCulture);
			return StatusCode(StatusCodes.Status429TooManyRequests);
		}
	}
}
