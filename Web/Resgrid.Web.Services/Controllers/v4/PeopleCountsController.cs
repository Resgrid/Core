using System;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Attributes;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.PeopleCounts;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// People Counts: counting systems (people counters, camera systems that count at the edge, turnstiles, a vendor's bridge) send counts
	/// per area with a department API key holding peoplecounts.write; displays and partner dashboards read the newest counts with
	/// peoplecounts.read. Counts only: there is no field for an image, a device or a person.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class PeopleCountsController : V4AuthenticatedApiControllerbase
	{
		private readonly IPeopleCountsService _peopleCounts;

		public PeopleCountsController(IPeopleCountsService peopleCounts)
		{
			_peopleCounts = peopleCounts;
		}

		/// <summary>
		/// Stores up to 1000 counts. Each count is checked on its own: the response says how many were stored and why any were refused.
		/// Sending a count again (same area and minute) replaces it, so a sender may retry safely.
		/// </summary>
		[HttpPost("SubmitCounts")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Department_Update)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.PeopleCountsWrite)]
		public async Task<ActionResult<SubmitPeopleCountsResult>> SubmitCounts([FromBody] SubmitPeopleCountsInput input, CancellationToken cancellationToken)
		{
			if (input?.Counts == null || input.Counts.Count == 0)
				return BadRequest("Send at least one count.");
			if (input.Counts.Count > PeopleCountFormat.MaxReadingsPerRequest)
				return BadRequest($"Send at most {PeopleCountFormat.MaxReadingsPerRequest} counts in one request.");

			var counts = input.Counts.Select(c => new PeopleCountInput
			{
				Area = c?.Area, Time = c?.Time?.UtcDateTime, Occupancy = c?.Occupancy, Entries = c?.Entries, Exits = c?.Exits, Minutes = c?.Minutes
			}).ToList();
			var outcome = await _peopleCounts.SubmitAsync(DepartmentId, counts, PeopleCountSources.Api, UserId, cancellationToken);

			var result = new SubmitPeopleCountsResult
			{
				Data = new SubmitPeopleCountsResultData
				{
					Accepted = outcome.Accepted,
					Rejected = outcome.Rejected.Select(r => new PeopleCountRejectionResultData { Index = r.Index, Area = r.Area, Code = r.Code, Message = r.Message }).ToList()
				},
				PageSize = 1,
				Status = ResponseHelper.Success
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>The department's active areas with their newest occupancy counts, capacity levels and today's entries and exits.</summary>
		[HttpGet("GetCurrentCounts")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.PeopleCountsRead)]
		public async Task<ActionResult<GetCurrentPeopleCountsResult>> GetCurrentCounts(CancellationToken cancellationToken)
		{
			var live = await _peopleCounts.GetLiveAsync(DepartmentId, cancellationToken);
			var result = new GetCurrentPeopleCountsResult
			{
				Data = live.Areas.Select(a => new CurrentPeopleCountResultData
				{
					Code = a.Area.Code,
					Name = a.Area.Name,
					StationId = a.Area.DepartmentGroupId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					StationName = a.StationName ?? string.Empty,
					Occupancy = a.Occupancy,
					CountedOn = a.OccupancyOn,
					Stale = a.Stale,
					Capacity = a.Area.Capacity,
					PercentOfCapacity = a.PercentOfCapacity,
					Level = a.Level?.ToString() ?? string.Empty,
					EntriesToday = a.EntriesToday,
					ExitsToday = a.ExitsToday,
					PeakToday = a.PeakToday
				}).ToList()
			};
			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
	}
}
