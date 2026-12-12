using System;
using System.Linq;
using System.Collections.Generic;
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
		var current = await LatestAsync(actor.DepartmentId, token);
		if ((current?.Revision ?? 0) != expectedRevision)
			return false;
		var identities = (current?.Codes ?? []).ToDictionary(row => row.Code, row => row.LocationId, StringComparer.OrdinalIgnoreCase);
		var priorSites = (current?.Sites ?? []).ToDictionary(site => site.Code, StringComparer.OrdinalIgnoreCase);
		var input = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var updated = new List<ReporterSiteEntry>();
		foreach (var site in sites)
		{
			priorSites.TryGetValue(site.Code, out var prior);
			var locationId = site.LocationId ?? prior?.LocationId ?? prior?.Code ?? Guid.NewGuid().ToString("N");
			var original = priorSites.Values.FirstOrDefault(row => (row.LocationId ?? row.Code) == locationId);
			if (site.LocationId != null && original == null || original != null &&
				(original.Incident.Latitude != site.Incident.Latitude || original.Incident.Longitude != site.Incident.Longitude) ||
				!ValidAccess(site.AccessChange) || (site.Aliases?.Length ?? 0) > 12)
				return false;
			var aliases = site.Aliases ?? [];
			foreach (var code in aliases.Prepend(site.Code))
			{
				if (!ValidCode(code) || !input.Add(code) || identities.TryGetValue(code, out var reserved) && reserved != locationId)
					return false;
				identities[code] = locationId;
			}
			updated.Add(site with { Code = site.Code.ToUpperInvariant(), LocationId = locationId,
				Aliases = aliases.Select(alias => alias.ToUpperInvariant()).ToArray() });
		}
		var entry = new Entry(actor.DepartmentId, expectedRevision + 1, actor.UserId, clock.GetUtcNow(),
			updated.OrderBy(site => site.Code, StringComparer.Ordinal).ToArray(),
			identities.Select(pair => new CodeAssignment(pair.Key.ToUpperInvariant(), pair.Value)).ToArray());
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
		var match = entry?.Sites?.SingleOrDefault(site => site != null && (string.Equals(site.Code, code, StringComparison.OrdinalIgnoreCase) ||
			site.Aliases?.Contains(code, StringComparer.OrdinalIgnoreCase) == true) &&
			(site.StartsOnUtc == null || site.StartsOnUtc <= now) && (site.EndsOnUtc == null || site.EndsOnUtc > now));
		if (match == null)
			return null;
		var access = match.AccessChange;
		var active = access != null && access.StartsOnUtc <= now && now < access.EndsOnUtc;
		return new(entry.Revision, match with
		{
			Entrance = active && access.EntranceClosed ? access.AlternateEntrance : active ? access.AlternateEntrance ?? match.Entrance : match.Entrance,
			AccessChange = active ? access : null
		});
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
		return entry with
		{
			Codes = entry.Codes ?? entry.Sites.SelectMany(site => (site.Aliases ?? []).Prepend(site.Code)
				.Select(code => new CodeAssignment(code, site.LocationId ?? site.Code))).ToArray()
		};
	}

	private async Task<bool> CanManageAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token) =>
		actor?.DepartmentId > 0 && (await approvals.HistoryAsync(actor, null, token)).Error == HostedDispatchLanguageApprovalError.None;

	public static bool ValidCode(string code) => code is { Length: > 0 and <= 24 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
	private static bool ValidText(string text) => text is { Length: > 0 and <= 160 } && !text.Any(char.IsControl) &&
		!string.IsNullOrWhiteSpace(text) && !ProtectedOutboundGuard.MightContainEnvelope(text);
	private static bool ValidPoint(ReporterSitePoint point) => point == null ||
		ValidText(point.Label) && point.Latitude is >= -90 and <= 90 && point.Longitude is >= -180 and <= 180;
	private static bool ValidAccess(ReporterSiteAccessWindow access) => access == null ||
		access.StartsOnUtc < access.EndsOnUtc && ValidPoint(access.AlternateEntrance) &&
		(access.EscortContact == null || ValidText(access.EscortContact)) &&
		(access.Instructions == null || ValidText(access.Instructions)) &&
		(access.EntranceClosed || access.AlternateEntrance != null || access.EscortContact != null || access.Instructions != null);
	private sealed record CodeAssignment(string Code, string LocationId);
	private sealed record Entry(int DepartmentId, int Revision, string ActorId, DateTimeOffset SavedOnUtc, ReporterSiteEntry[] Sites,
		CodeAssignment[] Codes = null);
}
