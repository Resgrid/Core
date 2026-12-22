using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

/// <summary>
/// Chooses the SBOMs a release publishes. The candidates are the builds its shipments confirm (the selected builds when
/// none are confirmed), successful and of the release's product line. Each artifact is taken from the newest candidate
/// build that carries it, and gets that build's SBOM for the artifact, otherwise that build's whole-build SBOM. An older
/// build's SBOM never stands in for a newer build of the same artifact; such an artifact is reported missing instead.
/// </summary>
public static class ReleaseSbomSelection
{
	public static async Task<ReleaseSbomPlan> ResolveAsync(ReleaseNote note, IReleaseBuildRepository builds, CancellationToken ct)
	{
		ArgumentNullException.ThrowIfNull(note);
		ArgumentNullException.ThrowIfNull(builds);
		var ids = (note.Shipments ?? []).Where(s => s != null).Select(s => s.ArtifactBuildId).Distinct().ToArray();
		if (ids.Length == 0)
			ids = (note.BuildIds ?? []).Distinct().ToArray();
		var line = note.Product.ToString().ToLowerInvariant();
		var records = new List<ReleaseBuildRecord>();
		foreach (var id in ids)
		{
			var build = await builds.GetAsync(id, ct);
			if (build?.Source is { Status: "succeeded" } source && source.Product == line)
				records.Add(build);
		}
		if (records.Count == 0)
			return new([], []);

		var sboms = (await builds.ListSbomsAsync(records.Select(r => r.Id).ToArray(), ct) ?? [])
			.Where(s => s != null).ToArray();
		bool inLine(string variant) => note.Product != ReleaseProduct.Omni || string.IsNullOrEmpty(variant) || variant == note.Variant;
		var newestFirst = records.OrderByDescending(r => r.Source.CompletedUtc).ThenByDescending(r => r.ReceivedOn).ThenBy(r => r.Id).ToArray();

		var attached = new List<(ReleaseBuildRecord Build, ReleaseBuildSbom Sbom)>();
		var missing = new List<string>();
		var seen = new HashSet<(string, string, string, string)>();
		foreach (var build in newestFirst)
		{
			foreach (var artifact in (build.Source.Artifacts ?? []).Where(a => a != null && inLine(a.Variant)))
			{
				var identity = (artifact.Name, artifact.Variant ?? "", artifact.Platform ?? "", artifact.Architecture ?? "");
				if (!seen.Add(identity))
					continue;
				var own = sboms.FirstOrDefault(s => s.BuildId == build.Id && s.Subject == identity.Name && (s.Variant ?? "") == identity.Item2 &&
					(s.Platform ?? "") == identity.Item3 && (s.Architecture ?? "") == identity.Item4);
				var chosen = own ?? sboms.FirstOrDefault(s => s.BuildId == build.Id && string.IsNullOrEmpty(s.Subject));
				if (chosen != null)
					attached.Add((build, chosen));
				else
					missing.Add(Label(artifact.Name, identity.Item3, identity.Item4));
			}
		}

		// A build without artifacts (a Software Factory receipt for a source release, say) counts once, by its newest receipt.
		var bare = newestFirst.Where(b => (b.Source.Artifacts ?? []).Length == 0)
			.GroupBy(b => (b.Source.Project, b.Source.Job)).Select(g => g.First());
		foreach (var build in bare)
		{
			var whole = sboms.FirstOrDefault(s => s.BuildId == build.Id && string.IsNullOrEmpty(s.Subject));
			if (whole != null)
				attached.Add((build, whole));
			else
				missing.Add(Label($"{build.Source.Project} {build.Source.Job}", "", ""));
		}

		var published = attached.DistinctBy(a => a.Sbom.Id)
			.OrderBy(a => a.Sbom.Subject ?? "", StringComparer.Ordinal).ThenBy(a => a.Sbom.Platform ?? "", StringComparer.Ordinal)
			.ThenBy(a => a.Sbom.Architecture ?? "", StringComparer.Ordinal)
			.Select(a => new ReleaseSbom(a.Sbom.Subject ?? "", a.Sbom.Variant ?? "", a.Sbom.Platform ?? "", a.Sbom.Architecture ?? "",
				a.Sbom.ArtifactDigest, a.Build.Id, a.Build.Source.Build, a.Sbom.Format, a.Sbom.SpecVersion, a.Sbom.Sha256, a.Sbom.Bytes,
				a.Sbom.Components)).ToArray();
		return new(published, missing.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
	}

	private static string Label(string name, string platform, string architecture)
	{
		var target = string.Join("/", new[] { platform, architecture }.Where(p => !string.IsNullOrEmpty(p)));
		return target.Length == 0 ? name : $"{name} ({target})";
	}
}
