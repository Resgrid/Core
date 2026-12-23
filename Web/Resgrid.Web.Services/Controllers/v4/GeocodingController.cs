using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Framework;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Geocoding;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Forward and reverse geocoding operations. Requests are proxied through the
	/// server-side geocoding provider so that external API keys are never exposed
	/// to the client, and so that all calls pass through the configured rate limiter.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class GeocodingController : V4AuthenticatedApiControllerbase
	{
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IDepartmentAbuseLimiter _abuseLimiter;
		private readonly ISubscriptionsService _subscriptionsService;

		public GeocodingController(IGeoLocationProvider geoLocationProvider, IDepartmentsService departmentsService, IDepartmentSettingsService departmentSettingsService,
			IDepartmentAbuseLimiter abuseLimiter, ISubscriptionsService subscriptionsService)
		{
			_abuseLimiter = abuseLimiter;
			_subscriptionsService = subscriptionsService;
			_geoLocationProvider = geoLocationProvider;
			_departmentsService = departmentsService;
			_departmentSettingsService = departmentSettingsService;
		}

		/// <summary>
		/// Counts one lookup (each is paid unless cached) against the department's day. Past the cap the answer is the one a failed
		/// provider gives (LookupSucceeded false), so a call can still be saved without coordinates.
		/// </summary>
		private async Task<bool> MayLookUpAsync()
		{
			// A self-hosted installation runs on the free plan and pays its own providers.
			var isFreePlan = false;
			if (Config.InfoConfig.IsResgridOperated())
			{
				try
				{
					isFreePlan = (await _subscriptionsService.GetCurrentPlanForDepartmentAsync(DepartmentId, byPassCache: false))?.IsFree ?? false;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Department {DepartmentId}'s plan could not be read; the paid lookup budget applies.");
				}
			}

			return await _abuseLimiter.TryAcquireInteractiveLookupAsync(DepartmentId, isFreePlan);
		}

		/// <summary>
		/// Converts a human-readable address string into geographic coordinates.
		/// </summary>
		/// <param name="address">Address string to geocode.</param>
		/// <returns>ForwardGeocodeResult with Latitude/Longitude, or nulls if not found.</returns>
		[HttpGet("ForwardGeocode")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ForwardGeocodeResult>> ForwardGeocode([FromQuery] string address)
		{
			if (string.IsNullOrWhiteSpace(address))
				return BadRequest();

			var result = new ForwardGeocodeResult();

			try
			{
				var mayLookUp = await MayLookUpAsync();
				var coordinates = mayLookUp ? await _geoLocationProvider.GetLatLonFromAddress(address) : null;
				result.Data.LookupSucceeded = mayLookUp;

				if (!string.IsNullOrEmpty(coordinates))
				{
					var parts = coordinates.Split(',');
					if (parts.Length == 2 &&
						double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var lat) &&
						double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var lng))
					{
						result.Data.Latitude = lat;
						result.Data.Longitude = lng;
						result.Data.Address = address;
					}
				}
			}
			catch { /* provider errors are non-fatal */ }

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Converts a what3words address ("filled.count.soap") into geographic coordinates.
		/// Proxied server-side: the what3words API rejects browser origins, so the Dispatch and
		/// BigBoard web builds cannot call it directly.
		/// </summary>
		/// <param name="words">what3words address, with or without the leading "///".</param>
		[HttpGet("What3WordsLookup")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ForwardGeocodeResult>> What3WordsLookup([FromQuery] string words)
		{
			if (string.IsNullOrWhiteSpace(words))
				return BadRequest();

			var result = new ForwardGeocodeResult();
			var normalizedWords = words.Trim().TrimStart('/');

			try
			{
				var mayLookUp = await MayLookUpAsync();
				var coordinates = mayLookUp ? await _geoLocationProvider.GetCoordinatesFromW3WAsync(normalizedWords) : null;
				result.Data.LookupSucceeded = mayLookUp;

				if (coordinates != null && coordinates.Latitude.HasValue && coordinates.Longitude.HasValue)
				{
					result.Data.Latitude = coordinates.Latitude.Value;
					result.Data.Longitude = coordinates.Longitude.Value;
					result.Data.Address = $"///{normalizedWords}";
				}
			}
			catch { /* provider errors are non-fatal */ }

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Converts an Open Location Code (plus code) into geographic coordinates. Full codes resolve on
		/// their own; a short code ("8FW4+Q3 Zottegem") needs the locality it was shortened against, so
		/// the caller passes the whole string through.
		/// </summary>
		/// <param name="code">Plus code, optionally followed by a locality.</param>
		[HttpGet("PlusCodeLookup")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ForwardGeocodeResult>> PlusCodeLookup([FromQuery] string code)
		{
			if (string.IsNullOrWhiteSpace(code))
				return BadRequest();

			var trimmed = code.Trim();

			// Full codes decode locally, so plus codes work whatever geocoders the install uses (plan D25).
			if (OpenLocationCode.TryDecodeFull(trimmed, out var latitude, out var longitude))
				return Ok(PlusCodeResult(trimmed, latitude, longitude));

			// A short code on its own ("CWC8+R9") is recovered against the department's map centre; one followed by a
			// locality ("CWC8+R9 Mountain View") still geocodes as an ordinary address query, as before.
			if (trimmed.IndexOf(' ') < 0 && trimmed.IndexOf(',') < 0)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
				var center = department != null ? await _departmentSettingsService.GetMapCenterCoordinatesAsync(department) : null;

				if (center?.Latitude != null && center.Longitude != null &&
					OpenLocationCode.TryRecoverShort(trimmed, center.Latitude.Value, center.Longitude.Value, out latitude, out longitude))
					return Ok(PlusCodeResult(trimmed, latitude, longitude));
			}

			// This exists as its own endpoint so the client can report "that is not a valid plus code" rather than
			// "address not found".
			return await ForwardGeocode(trimmed);
		}

		private static ForwardGeocodeResult PlusCodeResult(string code, double latitude, double longitude)
		{
			var result = new ForwardGeocodeResult();
			result.Data.LookupSucceeded = true;
			result.Data.Latitude = latitude;
			result.Data.Longitude = longitude;
			result.Data.Address = code;
			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Converts geographic coordinates into a human-readable address string.
		/// </summary>
		/// <param name="lat">Latitude of the location to reverse-geocode.</param>
		/// <param name="lon">Longitude of the location to reverse-geocode.</param>
		/// <returns>ReverseGeocodeResult with Address, or empty string if not found.</returns>
		[HttpGet("ReverseGeocode")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ReverseGeocodeResult>> ReverseGeocode([FromQuery] double lat, [FromQuery] double lon)
		{
			var result = new ReverseGeocodeResult();

			try
			{
				var mayLookUp = await MayLookUpAsync();
				var address = mayLookUp ? await _geoLocationProvider.GetAddressFromLatLong(lat, lon) : null;
				result.Data.Address = address ?? string.Empty;
				result.Data.LookupSucceeded = mayLookUp;
			}
			catch { /* provider errors are non-fatal */ }

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}
	}
}
