using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class ReporterSiteDirectoryService(IHostedDispatchLanguageApprovalService approvals,
	IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, TimeProvider clock) : IReporterSiteDirectoryService
{
	private const string Key = "reporterSiteDirectory";
	private const string Prefix = "resgrid-reporter-site-directory-v1|";

	public async Task<ReporterSiteDirectory> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token)
	{
		if (!await CanManageAsync(actor, token))
			return null;
		var entry = await LatestAsync(actor.DepartmentId, token);
		return new(entry?.Revision ?? 0, entry?.Sites ?? []);
	}

	public async Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int expectedRevision, ReporterSiteEntry[] sites, CancellationToken token)
	{
		if (expectedRevision is < 0 or int.MaxValue || sites is not { Length: <= 200 } ||
			sites.Any(site => site == null || !ValidCode(site.Code) || !ValidText(site.Label) || site.Incident == null ||
				!ValidPoint(site.Incident) || !ValidPoint(site.Entrance) || !ValidPoint(site.MeetingPoint) ||
				site.StartsOnUtc != null && site.EndsOnUtc != null && site.StartsOnUtc >= site.EndsOnUtc) ||
			!await CanManageAsync(actor, token))
			return false;
		if (sites.Select(site => site.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sites.Length)
			return false;

		var entry = new Entry(actor.DepartmentId, expectedRevision + 1, actor.UserId, clock.GetUtcNow(),
			sites.Select(site => site with { Code = site.Code.ToUpperInvariant() }).OrderBy(site => site.Code, StringComparer.Ordinal).ToArray());
		var secured = encryption.Encrypt(Prefix + JsonSerializer.Serialize(entry));
		if (secured?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("The report location directory could not be sealed.");
		return await ledger.TryAppendAsync(new(actor.DepartmentId, Key, entry.Revision, secured), null, token);
	}

	public async Task<ReporterSiteMatch> ResolveAsync(int departmentId, string code, CancellationToken token)
	{
		if (departmentId <= 0 || !ValidCode(code))
			return null;
		var entry = await LatestAsync(departmentId, token);
		var now = clock.GetUtcNow();
		var match = entry?.Sites?.SingleOrDefault(site => site != null && string.Equals(site.Code, code, StringComparison.OrdinalIgnoreCase) &&
			(site.StartsOnUtc == null || site.StartsOnUtc <= now) && (site.EndsOnUtc == null || site.EndsOnUtc > now));
		return match == null ? null : new(entry.Revision, match);
	}

	private async Task<Entry> LatestAsync(int departmentId, CancellationToken token)
	{
		var row = await ledger.LatestAsync(departmentId, Key, token);
		if (row == null)
			return null;
		var plain = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		var entry = plain?.StartsWith(Prefix, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<Entry>(plain[Prefix.Length..]) : null;
		if (entry?.DepartmentId != departmentId || entry.Revision != row.Revision)
			throw new CryptographicException("Invalid incident location directory.");
		return entry;
	}

	private async Task<bool> CanManageAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token) =>
		actor?.DepartmentId > 0 && (await approvals.HistoryAsync(actor, null, token)).Error == HostedDispatchLanguageApprovalError.None;

	public static bool ValidCode(string code) => code is { Length: > 0 and <= 24 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
	private static bool ValidText(string text) => text is { Length: > 0 and <= 160 } && !text.Any(char.IsControl) &&
		!string.IsNullOrWhiteSpace(text) && !ProtectedOutboundGuard.MightContainEnvelope(text);
	private static bool ValidPoint(ReporterSitePoint point) => point == null ||
		ValidText(point.Label) && point.Latitude is >= -90 and <= 90 && point.Longitude is >= -180 and <= 180;
	private sealed record Entry(int DepartmentId, int Revision, string ActorId, DateTimeOffset SavedOnUtc, ReporterSiteEntry[] Sites);
}
