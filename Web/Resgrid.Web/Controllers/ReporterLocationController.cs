using System;
using System.Globalization;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Localization;
using Resgrid.Model.Services;

namespace Resgrid.Web.Controllers;

[AllowAnonymous]
[Route("ReporterLocation")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReporterLocationController(IReporterLocationService locations) : Controller
{
	private static readonly PartitionedRateLimiter<string> Attempts = PartitionedRateLimiter.Create<string, string>(ip =>
		RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
		{
			PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
		}));

	[HttpGet]
	public IActionResult Index(string language)
	{
		if (!IntakeConfig.ReporterLocationEnabled)
			return NotFound();
		SetPageHeaders(language);
		return View();
	}

	[HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(4096)]
	public async Task<IActionResult> Submit([FromForm] LocationInput input, CancellationToken token)
	{
		if (!IntakeConfig.ReporterLocationEnabled)
			return NotFound();
		SetPageHeaders(input?.Language);
		using var permit = Attempts.AttemptAcquire(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
		if (!permit.IsAcquired)
			return StatusCode(429);

		var declined = input?.Action == "decline";
		var observation = declined ? new ReporterLocationObservation(null, null, null, null, null, ReporterLocationRelevance.Unknown, true) :
			new ReporterLocationObservation(Decimal(input?.Latitude), Decimal(input?.Longitude), Decimal(input?.Accuracy), DeviceTime(input?.Measured),
				input?.Landmark, input?.Relevance ?? ReporterLocationRelevance.Unknown, false,
				Decimal(input?.IncidentLatitude, CultureInfo.CurrentUICulture), Decimal(input?.IncidentLongitude, CultureInfo.CurrentUICulture), string.IsNullOrWhiteSpace(input?.SiteCode) ? null : input.SiteCode.Trim());
		var valid = input != null && ModelState.IsValid && (declined || input.Action == "share" && input.Confirmed &&
			Parsable(input.Latitude, observation.Latitude) && Parsable(input.Longitude, observation.Longitude) &&
			Parsable(input.Accuracy, observation.AccuracyMeters) && Parsable(input.IncidentLatitude, observation.SuggestedIncidentLatitude) &&
			Parsable(input.IncidentLongitude, observation.SuggestedIncidentLongitude) &&
			(string.IsNullOrEmpty(input.Measured) || observation.DeviceTime.HasValue));
		var accepted = valid && await locations.SubmitAsync(input.Code?.Trim(), observation, token);
		ViewBag.Outcome = accepted ? declined ? "Declined" : "Received" : "Unavailable";
		return View("Index");
	}

	private void SetPageHeaders(string language)
	{
		if (!string.IsNullOrEmpty(language) && SupportedLocales.SupportedLanguagesMap.ContainsKey(language))
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
		Response.Headers["Referrer-Policy"] = "no-referrer";
		Response.Headers["Permissions-Policy"] = "geolocation=(self), camera=(), microphone=()";
		Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
		Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
	}

	private static decimal? Decimal(string value, IFormatProvider culture = null)
	{
		const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
		return decimal.TryParse(value, style, CultureInfo.InvariantCulture, out var parsed) ||
			culture != null && decimal.TryParse(value, style, culture, out parsed) ? parsed : null;
	}
	private static bool Parsable(string value, decimal? parsed) => string.IsNullOrEmpty(value) || parsed.HasValue;

	private static DateTimeOffset? DeviceTime(string value) =>
		DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

	public sealed record LocationInput(string Code, string Language, string Action, bool Confirmed, string Latitude, string Longitude,
		string Accuracy, string Measured, string Landmark, ReporterLocationRelevance Relevance, string IncidentLatitude, string IncidentLongitude, string SiteCode);
}
