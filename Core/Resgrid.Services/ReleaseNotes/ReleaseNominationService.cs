using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

public sealed class ReleaseNominationService(IReleaseNotesRepository notes, IReleaseBuildRepository builds, IReleasePromotionRepository promotions)
{
	private static readonly string[] CoreComponents =
		["resgridwebcore", "resgridwebservices", "resgridwebevents", "resgridwebmcp", "resgridwebtts", "resgridworkersconsole"];
	private static readonly string[] OptionalCoreComponents =
		["resgridwebbroker", "resgridtrackergateway", "resgridsealing"];

	public Task<ReleaseNomination[]> ListAsync(CancellationToken ct)
	{
		RequireAuthor();
		return promotions.ListNominationsAsync(ct);
	}

	public async Task<ReleaseNomination> NominateAsync(Guid releaseId, long generation, string actor, DateTimeOffset? stepUp,
		string reason, CancellationToken ct)
	{
		RequireApproval(actor, stepUp, reason);
		var catalog = await notes.ReadAsync(true, ct);
		var note = catalog.Releases.SingleOrDefault(r => r.Id == releaseId && r.EditGeneration == generation &&
			r.Status == ReleaseNoteStatus.Live && r.Product != ReleaseProduct.Omni);
		if (note == null)
			throw new ReleaseNoteConflictException("Select a published Core or Relay release.");
		if (note.HistoricalImport || note.Id == Guid.Parse("2ba10a65-08e9-4dde-90d5-801812000001"))
			throw new ArgumentException("Historical imports cannot be nominated as verified production appliance builds.");

		var expected = note.Product == ReleaseProduct.Core ? CoreComponents : ["relay"];
		var allowed = note.Product == ReleaseProduct.Core ? [.. CoreComponents, .. OptionalCoreComponents] : expected;
		var version = note.Product == ReleaseProduct.Core ? note.CoreBuild : note.Version;
		var regions = note.Shipments.Where(s => note.Product == ReleaseProduct.Core
			? s.Destination is "cmprod" or "eucentral"
			: s.Destination == "docker").GroupBy(s => s.Destination);
		var complete = new List<GoldenArtifact[]>();
		foreach (var region in regions)
		{
			var artifacts = new List<GoldenArtifact>();
			var commits = new HashSet<string>(StringComparer.Ordinal);
			foreach (var id in region.Select(s => s.ArtifactBuildId).Distinct())
			{
				var build = await builds.GetAsync(id, ct);
				if (build?.Source.Status != "succeeded" || build.Source.Build != version ||
					build.Source.Product != note.Product.ToString().ToLowerInvariant())
					continue;
				commits.Add(build.Source.Commit);
				artifacts.AddRange(build.Source.Artifacts.Where(a => a.Platform == "docker" && a.Version == version &&
					allowed.Contains(a.Name, StringComparer.OrdinalIgnoreCase) &&
					!string.IsNullOrWhiteSpace(a.Registry) && a.Digest is { Length: 71 } && a.Digest.StartsWith("sha256:", StringComparison.Ordinal) &&
					a.Digest[7..].All(Uri.IsHexDigit)).Select(a => new GoldenArtifact(a.Name, a.Registry, a.Digest,
						a.Version, a.Architecture, build.Id, build.Hash)));
			}

			var pins = artifacts.GroupBy(a => (a.Component, a.Architecture)).OrderBy(g => g.Key.Component, StringComparer.Ordinal)
				.ThenBy(g => g.Key.Architecture, StringComparer.Ordinal).ToArray();
			if (commits.Count == 1 && expected.All(component => pins.Any(g => g.Key.Component == component)) &&
				pins.All(g => g.Select(ArtifactIdentity).Distinct().Count() == 1))
				complete.Add(pins.Select(g => g.OrderBy(a => a.BuildId).First()).ToArray());
		}
		var exact = complete.FirstOrDefault();
		if (exact == null || complete.Skip(1).Any(pins => !pins.Select(ArtifactIdentity).SequenceEqual(exact.Select(ArtifactIdentity))))
			throw new ArgumentException("Nomination requires the complete confirmed production digest set without conflicting inputs.");

		var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(exact)));
		return await promotions.NominateAsync(new(Guid.NewGuid(), note.Id, note.Product.ToString().ToLowerInvariant(),
			note.Version, generation, exact, hash, actor, reason, DateTimeOffset.UtcNow, null, null, null), ct);
	}

	private static (string, string, string, string) ArtifactIdentity(GoldenArtifact artifact) =>
		(artifact.Component, artifact.Architecture, artifact.Registry, artifact.Digest);

	public Task RevokeAsync(Guid id, string actor, DateTimeOffset? stepUp, string reason, CancellationToken ct)
	{
		RequireApproval(actor, stepUp, reason);
		return promotions.RevokeAsync(id, actor, reason, ct);
	}

	private static void RequireAuthor()
	{
		if (!ReleaseNotesAdminService.Author)
			throw new UnauthorizedAccessException("Appliance nominations require the authoring instance.");
	}

	private static void RequireApproval(string actor, DateTimeOffset? stepUp, string reason)
	{
		RequireAuthor();
		var now = DateTimeOffset.UtcNow;
		if (string.IsNullOrWhiteSpace(actor) || actor.Length > 200 || string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ||
			stepUp is not { } signedIn || signedIn > now || now - signedIn > TimeSpan.FromMinutes(10))
			throw new UnauthorizedAccessException("Recent step-up and a reason are required for appliance nominations.");
	}
}
