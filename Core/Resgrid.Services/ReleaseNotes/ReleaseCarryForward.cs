using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

public static class ReleaseCarryForward
{
	/// <summary>Compute the unresolved changes carried by an exact target from reported build ranges.</summary>
	public static async Task<ReleaseCarryForwardResult> OutstandingAsync(ReleaseBuildRecord final,
		IReleaseBuildRepository builds, IEnumerable<ReleaseDelivery> delivered,
		string variant, string platform, string track, CancellationToken ct,
		IEnumerable<ReleaseChangeAlias> aliases = null, IEnumerable<ReleaseChangeDisposition> dispositions = null)
	{
		if (final?.Source.Product != "omni" || final.Source.Status != "succeeded" ||
			!final.Source.Artifacts.Any(a => a.Variant == variant && a.Platform == platform))
			return new([], null);

		var chain = new Stack<ReleaseBuildRecord>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var unresolved = final.Source.Changes.Length == 0 && string.IsNullOrWhiteSpace(final.Source.BaseCommit) ? final.Source.Commit : null;
		for (var current = final; ;)
		{
			chain.Push(current);
			seen.Add(current.Source.Commit);
			if (current.Source.ChangesTruncated)
			{
				unresolved = current.Source.Commit;
				break;
			}
			var previous = current.Source.BaseCommit;
			if (string.IsNullOrWhiteSpace(previous))
				break;
			var candidate = chain.Count < 128 && !seen.Contains(previous)
				? Predecessor(await builds.FindCommitAsync("omni", final.Source.Project, previous, ct), variant, platform)
				: null;
			if (candidate == null)
			{
				unresolved = previous;
				break;
			}
			current = candidate;
		}

		return new(Calculate(chain, delivered, variant, platform, track, aliases, dispositions), unresolved);
	}

	internal static ReleaseBuildRecord Predecessor(IEnumerable<ReleaseBuildRecord> candidates, string variant, string platform)
	{
		var successful = candidates.Where(b => b.Source.Status == "succeeded" &&
			(b.Source.Changes.Length > 0 || !string.IsNullOrWhiteSpace(b.Source.BaseCommit))).ToArray();
		var exactVariant = successful.Where(b => b.Source.Artifacts.Any(a => a.Variant == variant)).ToArray();
		var candidatesForTarget = exactVariant.Length > 0 ? exactVariant : successful;
		var chosen = candidatesForTarget.FirstOrDefault();
		if (chosen == null)
			return null;
		var applicable = Fingerprint(chosen);
		return candidatesForTarget.Skip(1).All(b => b.Source.BaseCommit == chosen.Source.BaseCommit &&
			b.Source.ChangesTruncated == chosen.Source.ChangesTruncated && Fingerprint(b).SequenceEqual(applicable))
			? chosen : null;

		IEnumerable<(string, string, string)> Fingerprint(ReleaseBuildRecord b) => b.Source.Changes
			.Where(c => Applies(c, variant, platform)).Select(c => (c.Key, c.Text, c.Reverts));
	}

	internal static IReadOnlyList<OutstandingReleaseChange> Calculate(IEnumerable<ReleaseBuildRecord> chain,
		IEnumerable<ReleaseDelivery> delivered, string variant, string platform, string track,
		IEnumerable<ReleaseChangeAlias> aliases = null, IEnumerable<ReleaseChangeDisposition> dispositions = null)
	{
		var aliasMap = (aliases ?? [])
			.Where(a => a != null && !string.IsNullOrWhiteSpace(a.AliasKey) && !string.IsNullOrWhiteSpace(a.CanonicalKey))
			.GroupBy(a => a.AliasKey, StringComparer.Ordinal)
			.ToDictionary(g => g.Key, g => g.Last().CanonicalKey, StringComparer.Ordinal);
		string Canonical(string key) => aliasMap.TryGetValue(key, out var mapped) ? mapped : key;

		var active = new Dictionary<string, OutstandingReleaseChange>(StringComparer.Ordinal);
		foreach (var build in chain)
		{
			foreach (var change in build.Source.Changes.Where(c => Applies(c, variant, platform)))
			{
				if (!string.IsNullOrWhiteSpace(change.Reverts))
					active.Remove(Canonical(change.Reverts));
				else
				{
					var canonical = Canonical(change.Key);
					active[canonical] = new(canonical, build.Id, change.Text, platform, track);
				}
			}
		}

		// Rolled-back deliveries do not count as coverage, so reintroduced changes become eligible again.
		var covered = (delivered ?? [])
			.Where(d => !d.RolledBack && d.Variant == variant && d.Platform == platform && d.Track == track)
			.Select(d => Canonical(d.ChangeKey)).ToHashSet(StringComparer.Ordinal);
		// Explicit exclusions with a documented reason also suppress repeat carry-forward for that destination.
		foreach (var exclusion in (dispositions ?? []).Where(d => d != null &&
			string.Equals(d.Disposition, "excluded", StringComparison.OrdinalIgnoreCase) &&
			!string.IsNullOrWhiteSpace(d.Reason) && d.Variant == variant && d.Platform == platform && d.Track == track))
		{
			covered.Add(Canonical(exclusion.ChangeKey));
		}

		return active.Values.Where(c => !covered.Contains(c.Key)).ToArray();
	}

	private static bool Applies(ReleaseBuildChange change, string variant, string platform) =>
		(change.Shared || (change.Variants ?? []).Contains(variant)) &&
		(change.Platforms is not { Length: > 0 } || change.Platforms.Contains(platform));
}
