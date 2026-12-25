using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Resgrid.Localization;
using Resgrid.Model.Academy;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Providers.Claims;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;

namespace Resgrid.Web.Services.Controllers.v4;

/// <summary>Member release history, installed updates and read receipts.</summary>
[Route("api/v{VersionId:apiVersion}/ReleaseNotes")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReleaseNotesController(IReleaseNotesService notes) : V4AuthenticatedApiControllerbase
{
	/// <summary>Lists the member-visible releases for the selected product.</summary>
	[HttpGet("GetReleases")]
	public async Task<ActionResult<ReleaseNotesResult>> GetReleases([FromQuery] ReleaseNotesRequest request, CancellationToken ct)
	{
		if (!ProtectedWorkflowCallerHelper.IsInteractiveUser(User))
			return Forbid();
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (!TryQuery(request, out var query, out var before, out var cursor))
			return BadRequest();

		// History can browse versions above the installed app. Use the installed ceiling only in the update sheet.
		var history = await notes.GetHistoryAsync(Actor(request.Locale), query with { InstalledVersion = null }, false, ct);
		if (query.Product == ReleaseProduct.Omni && string.IsNullOrEmpty(query.Variant))
			return Ok(PageCombinedOmni(history, cursor, request.Take));
		return Ok(Page(history, before, request.Take, unreadOnly: false));
	}

	/// <summary>Returns one eligible release and its visible items.</summary>
	[HttpGet("GetRelease")]
	public async Task<ActionResult<ReleaseNotesResult>> GetRelease([FromQuery] ReleaseNotesRequest request, string version, CancellationToken ct)
	{
		if (!ProtectedWorkflowCallerHelper.IsInteractiveUser(User))
			return Forbid();
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (!TryQuery(request, out var query, out _, out _) || !ReleaseVersion.TryParse(version, out var key) ||
			(query.Product == ReleaseProduct.Omni && string.IsNullOrEmpty(query.Variant)))
			return BadRequest();

		var history = await notes.GetHistoryAsync(Actor(request.Locale), query with { InstalledVersion = null }, true, ct);
		var release = history.Releases.FirstOrDefault(r => r.Version == key.ToString());
		return release == null ? NotFound() : Ok(Result(new ReleaseNotesPage(history.Generation, [release], null, history.Releases.Count(r => r.Unread), null)));
	}

	/// <summary>Lists unread installed releases and the newest available app update.</summary>
	[HttpGet("GetWhatsNew")]
	public async Task<ActionResult<ReleaseNotesResult>> GetWhatsNew([FromQuery] ReleaseNotesRequest request, CancellationToken ct)
	{
		if (!ProtectedWorkflowCallerHelper.IsInteractiveUser(User))
			return Forbid();
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (!TryQuery(request, out var query, out var before, out _))
			return BadRequest();

		var history = query.Product != ReleaseProduct.Core && !ReleaseVersion.TryParse(query.InstalledVersion, out _)
			? new ReleaseHistory(0, [])
			: await notes.GetHistoryAsync(Actor(request.Locale), query, false, ct);
		var page = Page(history, before, request.Take, unreadOnly: true);
		page.Data = page.Data with { UpdateAvailable = await notes.GetUpdateAsync(query, ct) };
		return Ok(page);
	}

	/// <summary>Marks eligible releases through the requested version (or all eligible releases when All is true) as read.</summary>
	[HttpPost("MarkRead")]
	public async Task<ActionResult<ReleaseNotesResult>> MarkRead(ReleaseNotesMarkRead input, CancellationToken ct)
	{
		if (!ProtectedWorkflowCallerHelper.IsInteractiveUser(User))
			return Forbid();
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (input?.Scope == null || !TryQuery(input.Scope, out var query, out _, out _) ||
			input.Generation <= 0 ||
			(!input.All && !ReleaseVersion.TryParse(input.Version, out _)) ||
			(input.Version != null && !ReleaseVersion.TryParse(input.Version, out _)) ||
			(!input.All && query.Product == ReleaseProduct.Omni && string.IsNullOrEmpty(query.Variant)))
			return BadRequest();

		var actor = Actor(input.Scope.Locale);
		try
		{
			if (!await notes.MarkReadAsync(actor, query, input.Version, input.Generation, ct, input.All))
				return NotFound();
		}
		catch (ReleaseNoteConflictException)
		{
			return Conflict();
		}

		var history = await notes.GetHistoryAsync(actor, query, false, ct);
		return Ok(Result(new ReleaseNotesPage(history.Generation, [], null, history.Releases.Count(r => r.Unread), null)));
	}

	private AcademyGuidanceActor Actor(string locale) => new()
	{
		DepartmentId = DepartmentId,
		UserId = UserId,
		Locale = locale ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
		IsDepartmentAdmin = User.HasClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
	};

	private bool TryQuery(ReleaseNotesRequest request, out ReleaseNoteQuery query, out int before, out CombinedCursor cursor)
	{
		query = null;
		before = int.MaxValue;
		cursor = null;
		if (!ReleaseNotesRequest.TryProduct(request.Product, out var product) ||
			request.Take is < 1 or > 100 || !ReleaseNotesRequest.ValidLocale(request.Locale))
			return false;
		var variant = request.Variant ?? (product == ReleaseProduct.Omni ? Request.Headers["X-Resgrid-Client"].ToString().ToLowerInvariant() : "");
		if (!ReleaseNotesRequest.ValidTarget(product, variant, request.Platform))
			return false;
		if (request.BeforeVersion != null)
		{
			if (!ReleaseVersion.TryParse(request.BeforeVersion, out var key))
				return false;
			before = key.Key;
		}
		if (request.Cursor != null && !TryDecodeCursor(request.Cursor, out cursor))
			return false;

		var client = Request.Headers["X-Resgrid-Client"].ToString();
		var sameClient = product == ReleaseProduct.Omni && string.Equals(client, variant, StringComparison.OrdinalIgnoreCase) ||
			product == ReleaseProduct.Relay && string.Equals(client, "relay", StringComparison.OrdinalIgnoreCase);
		query = new(product, string.IsNullOrEmpty(variant) ? null : variant, request.Platform,
			request.InstalledVersion ?? (sameClient ? Request.Headers["X-Resgrid-App-Version"].ToString() : null),
			request.NativeVersion, request.Channel, request.RuntimeVersion);
		return true;
	}

	private static ReleaseNotesResult PageCombinedOmni(ReleaseHistory history, CombinedCursor cursor, int take)
	{
		static int Key(ReleaseView r) => ReleaseVersion.TryParse(r.Version, out var rv) ? rv.Key : 0;
		var ordered = history.Releases
			.OrderByDescending(r => r.PublishedOn.UtcTicks)
			.ThenBy(r => r.Variant, StringComparer.Ordinal)
			.ThenByDescending(Key)
			.Where(r => cursor == null || After(r, cursor, Key(r)))
			.Take(take + 1).ToArray();
		var hasMore = ordered.Length > take;
		var slice = ordered.Take(take).ToArray();
		var nextCursor = hasMore ? EncodeCursor(slice[^1], Key(slice[^1])) : null;
		return Result(new ReleaseNotesPage(history.Generation, slice.Select(r => r with { Items = [] }).ToArray(),
			null, history.Releases.Count(r => r.Unread), null, nextCursor));
	}

	private static ReleaseNotesResult Page(ReleaseHistory history, int before, int take, bool unreadOnly)
	{
		var page = history.Releases.Where(r => (r.Unread || !unreadOnly) && ReleaseVersion.TryParse(r.Version, out var rv) && rv.Key < before)
			.Take(take + 1).ToArray();
		// Use an exclusive boundary. Keep versions shared by separate variants in the same page.
		var end = Math.Min(page.Length, take);
		if (page.Length > take)
			while (end > 0 && page[end - 1].Version == page[take].Version)
				end--;
		if (end == 0 && page.Length > 0)
			end = page.Length;
		var next = end < page.Length ? page[end - 1].Version : null;
		return Result(new ReleaseNotesPage(history.Generation, page.Take(end).Select(r => r with { Items = [] }).ToArray(),
			next, history.Releases.Count(r => r.Unread), null));
	}

	private sealed record CombinedCursor(long Ticks, string Variant, int Key);

	private static string EncodeCursor(ReleaseView row, int key) =>
		WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new CombinedCursor(row.PublishedOn.UtcTicks, row.Variant ?? "", key)));

	private static bool TryDecodeCursor(string value, out CombinedCursor cursor)
	{
		cursor = null;
		if (value.Length > 512)
			return false;
		try
		{
			cursor = JsonSerializer.Deserialize<CombinedCursor>(WebEncoders.Base64UrlDecode(value));
			return cursor != null && cursor.Variant != null;
		}
		catch (Exception ex) when (ex is JsonException or FormatException)
		{
			return false;
		}
	}

	private static bool After(ReleaseView row, CombinedCursor cursor, int key)
	{
		var date = row.PublishedOn.UtcTicks.CompareTo(cursor.Ticks);
		if (date != 0)
			return date < 0;
		var variant = string.CompareOrdinal(row.Variant ?? "", cursor.Variant);
		return variant != 0 ? variant > 0 : key < cursor.Key;
	}

	private static ReleaseNotesResult Result(ReleaseNotesPage data)
	{
		var result = new ReleaseNotesResult { Data = data, Status = ResponseHelper.Success, PageSize = data.Releases.Length };
		ResponseHelper.PopulateV4ResponseData(result);
		return result;
	}
}

public sealed class ReleaseNotesRequest
{
	public string Product { get; set; } = "core";
	public string Variant { get; set; }
	public string Platform { get; set; }
	public string Locale { get; set; }
	public string InstalledVersion { get; set; }
	public string NativeVersion { get; set; }
	public string Channel { get; set; }
	public string RuntimeVersion { get; set; }
	public string BeforeVersion { get; set; }
	public string Cursor { get; set; }
	public int Take { get; set; } = 20;

	internal static bool TryProduct(string value, out ReleaseProduct product)
	{
		product = value?.ToLowerInvariant() switch
		{
			"core" => ReleaseProduct.Core, "omni" => ReleaseProduct.Omni, "relay" => ReleaseProduct.Relay, _ => (ReleaseProduct)(-1)
		};
		return Enum.IsDefined(product);
	}

	internal static bool ValidLocale(string locale) => locale == null || SupportedLocales.SupportedLanguagesMap.ContainsKey(locale);

	internal static bool ValidTarget(ReleaseProduct product, string variant, string platform) =>
		(string.IsNullOrEmpty(variant) || product == ReleaseProduct.Omni && variant is "responder" or "unit" or "ic" or "dispatch" or "bigboard") &&
		(platform == null || platform is "ios" or "android" or "web" or "electron" or "windows" or "linux" or "macos" or "docker");
}

public sealed record ReleaseNotesMarkRead(ReleaseNotesRequest Scope, string Version, long Generation, bool All = false);
public sealed record ReleaseNotesPage(long Generation, ReleaseView[] Releases, string NextBeforeVersion, int UnreadCount, ReleaseUpdate UpdateAvailable, string NextCursor = null);
public sealed class ReleaseNotesResult : StandardApiResponseV4Base
{
	public ReleaseNotesPage Data { get; set; }
}
