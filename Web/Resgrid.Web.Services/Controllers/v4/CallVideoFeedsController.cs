using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using System.Threading.Tasks;
using Resgrid.Web.Services.Helpers;
using System.Linq;
using Resgrid.Model;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Models.v4.CallVideoFeeds;
using System;
using Resgrid.Model.Helpers;
using System.Net.Mime;
using System.Globalization;
using System.Threading;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Video feeds attached to calls for live video monitoring during incidents
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class CallVideoFeedsController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly ICallsService _callsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;

		public CallVideoFeedsController(ICallsService callsService, IDepartmentsService departmentsService, Model.Services.IAuthorizationService authorizationService)
		{
			_callsService = callsService;
			_departmentsService = departmentsService;
			_authorizationService = authorizationService;
		}

		/// <summary>
		/// Changing a call's existing feed: the call must be one the member may view (group-scoped dispatch), and they need
		/// Add Call Data or edit rights to the call.
		/// </summary>
		private async Task<bool> CanChangeFeedAsync(int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return false;

			return await _authorizationService.CanUserAddCallDataAsync(UserId, callId, DepartmentId) ||
				await _authorizationService.CanUserEditCallAsync(UserId, callId);
		}
		#endregion Members and Constructors

		/// <summary>
		/// Get video feeds for a call
		/// </summary>
		/// <param name="callId">CallId of the call you want to get video feeds for</param>
		/// <returns></returns>
		[HttpGet("GetCallVideoFeeds")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<CallVideoFeedsResult>> GetCallVideoFeeds(string callId)
		{
			if (String.IsNullOrWhiteSpace(callId) || !int.TryParse(callId, out var cId))
				return BadRequest();

			var result = new CallVideoFeedsResult();

			var call = await _callsService.GetCallByIdAsync(cId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// Group-scoped dispatch, as on Calls/GetCall.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, cId))
				return Unauthorized();

			var feeds = await _callsService.GetCallVideoFeedsByCallIdAsync(cId);

			if (feeds != null && feeds.Any())
			{
				foreach (var feed in feeds.Where(f => !f.IsDeleted))
				{
					var fullName = await UserHelper.GetFullNameForUser(feed.AddedByUserId);
					result.Data.Add(ConvertCallVideoFeed(feed, fullName, department));
				}

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Saves a video feed to a call
		/// </summary>
		/// <param name="input">Video feed data</param>
		/// <param name="cancellationToken">The cancellation token</param>
		/// <returns>ActionResult.</returns>
		[HttpPost("SaveCallVideoFeed")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<ActionResult<SaveCallVideoFeedResult>> SaveCallVideoFeed(SaveCallVideoFeedInput input, CancellationToken cancellationToken)
		{
			if (!ModelState.IsValid)
				return BadRequest();

			if (!int.TryParse(input.CallId, out var parsedCallId) || !IsFeedUrl(input.Url))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(parsedCallId);

			if (call == null)
				return BadRequest();

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// A feed is call data: Security > Add Call Data on a call the member may view, as for call notes and files.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, parsedCallId) ||
				!await _authorizationService.CanUserAddCallDataAsync(UserId, parsedCallId, DepartmentId))
				return Unauthorized();

			var result = new SaveCallVideoFeedResult();

			var feed = new CallVideoFeed();
			// The id stays empty: SaveOrUpdateAsync inserts (and numbers) a feed without one, and updates a feed that has one.
			feed.CallId = parsedCallId;
			feed.DepartmentId = DepartmentId;
			feed.Name = input.Name;
			feed.Url = input.Url.Trim();
			feed.FeedType = input.FeedType;
			feed.FeedFormat = input.FeedFormat;
			feed.Description = input.Description;
			feed.Status = (int)CallVideoFeedStatuses.Active;
			feed.AddedByUserId = UserId;
			feed.AddedOn = DateTime.UtcNow;
			feed.SortOrder = input.SortOrder;

			if (!String.IsNullOrWhiteSpace(input.Latitude) && !String.IsNullOrWhiteSpace(input.Longitude))
			{
				if (!decimal.TryParse(input.Latitude, NumberStyles.Number, CultureInfo.InvariantCulture, out var lat) ||
					!decimal.TryParse(input.Longitude, NumberStyles.Number, CultureInfo.InvariantCulture, out var lng))
					return BadRequest();

				feed.Latitude = lat;
				feed.Longitude = lng;
			}

			var saved = await _callsService.SaveCallVideoFeedAsync(feed, cancellationToken);

			result.Id = saved.CallVideoFeedId;
			result.PageSize = 0;
			result.Status = ResponseHelper.Created;
			ResponseHelper.PopulateV4ResponseData(result);

			return CreatedAtAction(nameof(GetCallVideoFeeds), new { callId = saved.CallId }, result);
		}

		/// <summary>Every member who opens the call gets this link: camera and stream addresses only, nothing a browser would run or read locally.</summary>
		private static bool IsFeedUrl(string url)
		{
			// Browsers drop control characters before they read the scheme, so "java\tscript:" runs although Uri sees no scheme in it.
			if (String.IsNullOrWhiteSpace(url) || url.Any(char.IsControl) || !Uri.TryCreate(url.Trim(), UriKind.RelativeOrAbsolute, out _))
				return false;

			// Read from the text, as a browser does: Uri takes a link it cannot parse for a relative one.
			var scheme = url.Trim().Split(':')[0].ToLowerInvariant();
			return scheme is not ("javascript" or "vbscript" or "data" or "file" or "blob" or "about");
		}

		/// <summary>
		/// Updates an existing video feed
		/// </summary>
		/// <param name="input">Video feed data with Id</param>
		/// <param name="cancellationToken">The cancellation token</param>
		/// <returns>ActionResult.</returns>
		[HttpPut("EditCallVideoFeed")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<ActionResult<SaveCallVideoFeedResult>> EditCallVideoFeed(EditCallVideoFeedInput input, CancellationToken cancellationToken)
		{
			if (!ModelState.IsValid)
				return BadRequest();

			var feed = await _callsService.GetCallVideoFeedByIdAsync(input.CallVideoFeedId);

			if (feed == null)
				return BadRequest();

			if (feed.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!await CanChangeFeedAsync(feed.CallId))
				return Unauthorized();

			if (!IsFeedUrl(input.Url))
				return BadRequest();

			var result = new SaveCallVideoFeedResult();

			feed.Name = input.Name;
			feed.Url = input.Url.Trim();
			feed.FeedType = input.FeedType;
			feed.FeedFormat = input.FeedFormat;
			feed.Description = input.Description;
			feed.Status = input.Status;
			feed.SortOrder = input.SortOrder;
			feed.UpdatedOn = DateTime.UtcNow;

			if (!String.IsNullOrWhiteSpace(input.Latitude) && !String.IsNullOrWhiteSpace(input.Longitude))
			{
				if (!decimal.TryParse(input.Latitude, NumberStyles.Number, CultureInfo.InvariantCulture, out var lat) ||
					!decimal.TryParse(input.Longitude, NumberStyles.Number, CultureInfo.InvariantCulture, out var lng))
					return BadRequest();

				feed.Latitude = lat;
				feed.Longitude = lng;
			}

			var saved = await _callsService.SaveCallVideoFeedAsync(feed, cancellationToken);

			result.Id = saved.CallVideoFeedId;
			result.PageSize = 0;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Soft deletes a video feed
		/// </summary>
		/// <param name="callVideoFeedId">The video feed Id to delete</param>
		/// <param name="cancellationToken">The cancellation token</param>
		/// <returns>ActionResult.</returns>
		[HttpDelete("DeleteCallVideoFeed")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Delete)]
		public async Task<ActionResult<DeleteCallVideoFeedResult>> DeleteCallVideoFeed(string callVideoFeedId, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(callVideoFeedId))
				return BadRequest();

			var feed = await _callsService.GetCallVideoFeedByIdAsync(callVideoFeedId);

			if (feed == null)
				return BadRequest();

			if (feed.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!await CanChangeFeedAsync(feed.CallId))
				return Unauthorized();

			var result = new DeleteCallVideoFeedResult();

			await _callsService.DeleteCallVideoFeedAsync(feed, UserId, cancellationToken);

			result.PageSize = 0;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		public static CallVideoFeedResultData ConvertCallVideoFeed(CallVideoFeed feed, string fullName, Department department)
		{
			var feedResult = new CallVideoFeedResultData();
			feedResult.CallVideoFeedId = feed.CallVideoFeedId;
			feedResult.CallId = feed.CallId.ToString();
			feedResult.Name = feed.Name;
			feedResult.Url = feed.Url;
			feedResult.FeedType = feed.FeedType;
			feedResult.FeedFormat = feed.FeedFormat;
			feedResult.Description = feed.Description;
			feedResult.Status = feed.Status;
			feedResult.Latitude = feed.Latitude;
			feedResult.Longitude = feed.Longitude;
			feedResult.AddedByUserId = feed.AddedByUserId;
			feedResult.AddedOnFormatted = feed.AddedOn.TimeConverter(department).FormatForDepartment(department);
			feedResult.AddedOnUtc = feed.AddedOn;
			feedResult.SortOrder = feed.SortOrder;
			feedResult.FullName = fullName;

			return feedResult;
		}
	}
}
