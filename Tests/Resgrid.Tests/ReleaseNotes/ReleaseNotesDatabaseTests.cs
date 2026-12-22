using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentMigrator;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Tests.ReleaseNotes;

[TestFixture(true), TestFixture(false), NonParallelizable]
public sealed class ReleaseNotesDatabaseTests(bool postgres)
{
	[Test]
	public async Task MigrateSeedAndReplicateWithdrawalWithoutLeakingAdminNotes()
	{
		var server = Environment.GetEnvironmentVariable(postgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
		if (string.IsNullOrWhiteSpace(server))
			Assert.Ignore("Set the isolated database test connection.");
		var database = "release_notes_" + Guid.NewGuid().ToString("N");
		DbConnection Connect(string value) => postgres ? new NpgsqlConnection(value) : new SqlConnection(value);
		await using var master = Connect(server);
		await master.ExecuteAsync("CREATE DATABASE " + database);
		var connection = postgres
			? new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = false }.ConnectionString
			: new SqlConnectionStringBuilder(server) { InitialCatalog = database, Pooling = false }.ConnectionString;
		try
		{
			if (postgres)
			{
				await using var db = Connect(connection);
				await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext");
			}
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				postgres ? new M0375_AddAcademyGuidancePg() : new M0375_AddAcademyGuidance(),
				postgres ? new M0501_ReleaseNotesPg() : new M0501_ReleaseNotes(),
				postgres ? new M0507_AddReleaseBuildSbomsPg() : new M0507_AddReleaseBuildSboms()
			});
			using var provider = new ServiceCollection().AddFluentMigratorCore()
				.ConfigureRunner(r =>
				{
					if (postgres) r.AddPostgres();
					else r.AddSqlServer();
					r.WithGlobalConnectionString(connection);
				})
				.AddSingleton(source.Object)
				.BuildServiceProvider();
			using var scope = provider.CreateScope();
			var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
			runner.MigrateUp();
			runner.MigrateUp();
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(connection));
			var repo = new ReleaseNotesRepository(connections.Object);
			var ct = CancellationToken.None;
			var builds = new ReleaseBuildRepository(connections.Object);
			var receipt = new ReleaseBuildSubmission
			{
				Project = "Resgrid/Omni", Pipeline = "Release", Run = "42", Attempt = 1, Job = "unit",
				Product = "omni", Commit = "test-commit", Status = "succeeded"
			};
			var build = await builds.SubmitAsync("ci", receipt, ct);
			Assert.That((await builds.FindCommitAsync(receipt.Product, receipt.Project, receipt.Commit, ct)).Single().Id, Is.EqualTo(build.BuildId));
			Assert.That((await builds.SubmitAsync("ci", receipt, ct)).Duplicate, Is.True);

			// SBOMs: one per build and subject, each distinct document stored once and shared between builds.
			var sbomBytes = System.Text.Encoding.UTF8.GetBytes("{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\",\"components\":[]}");
			var sbomSha = new string('a', 64);
			ReleaseBuildSbom Sbom(Guid buildId, string sha) =>
				new(Guid.Empty, buildId, "", "", "", "", null, "cyclonedx", "1.6", sha, sbomBytes.Length, 0, DateTimeOffset.UtcNow);
			var compressedSbom = ReleaseSbomFormat.Compress(sbomBytes);
			var firstSbom = await builds.AttachSbomAsync(Sbom(build.BuildId, sbomSha), compressedSbom, ct);
			Assert.That(firstSbom.Duplicate, Is.False);
			Assert.That(await builds.AttachSbomAsync(Sbom(build.BuildId, sbomSha), compressedSbom, ct), Is.EqualTo(firstSbom with { Duplicate = true }));
			Assert.ThrowsAsync<ReleaseNoteConflictException>(() => builds.AttachSbomAsync(Sbom(build.BuildId, new string('b', 64)), compressedSbom, ct));
			var rebuilt = await builds.SubmitAsync("ci", receipt with { Run = "43" }, ct);
			await builds.AttachSbomAsync(Sbom(rebuilt.BuildId, sbomSha), compressedSbom, ct);
			var listed = await builds.ListSbomsAsync([build.BuildId, rebuilt.BuildId], ct);
			Assert.That(listed.Select(s => s.BuildId), Is.EquivalentTo(new[] { build.BuildId, rebuilt.BuildId }));
			Assert.That(listed.All(s => s.Format == "cyclonedx" && s.SpecVersion == "1.6" && s.Bytes == sbomBytes.Length && s.Subject == ""), Is.True);
			Assert.That(ReleaseSbomFormat.Decompress((await builds.GetSbomDocumentAsync(sbomSha, ct)).Compressed, ReleaseSbomFormat.MaxBytes),
				Is.EqualTo(sbomBytes));
			await using (var db = Connect(connection))
				Assert.That(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ReleaseSbomDocuments"), Is.EqualTo(1));
			var failed = await builds.SubmitAsync("ci", receipt with { Run = "44", Status = "failed" }, ct);
			await builds.AttachSbomAsync(Sbom(failed.BuildId, sbomSha), compressedSbom, ct);
			Assert.That(await builds.PruneUnlinkedFailedAsync(DateTimeOffset.UtcNow.AddMinutes(1), ct), Is.EqualTo(1));
			Assert.That(await builds.ListSbomsAsync([failed.BuildId], ct), Is.Empty);
			Assert.That(await builds.ListSbomsAsync([build.BuildId], ct), Has.Length.EqualTo(1));
			var edition = await repo.ReadAsync(true, ct);
			Assert.That(edition.Releases.Single().Version, Is.EqualTo("2026.12.1"));
			Assert.That(edition.Releases.Single().Items, Has.Length.GreaterThan(0));

			var user = Guid.NewGuid().ToString("D");
			var receiptKeys = new[] { "releases:core:20261201", "whatsnew:2026.12" };
			await Task.WhenAll(repo.SaveReceiptsAsync(42, user, receiptKeys, edition.Generation, ct),
				repo.SaveReceiptsAsync(42, user, receiptKeys, edition.Generation, ct));
			await using (var db = Connect(connection))
				Assert.That(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AcademyGuidanceStates WHERE DepartmentId=42 AND State=1"), Is.EqualTo(2));

			var queued = new ReleaseCompositionJob(Guid.NewGuid(), "editor", edition.Releases.Single().Id, 1, ReleaseProduct.Core, "",
				[new(Guid.NewGuid(), "User-facing improvement")], ReleaseCompositionStatus.Pending);
			await repo.EnqueueCompositionAsync(queued, ct);
			Assert.That(await repo.GetCompositionAsync(queued.Id, "different-editor", ct), Is.Null);
			var claims = await Task.WhenAll(repo.ClaimCompositionAsync(ct), repo.ClaimCompositionAsync(ct));
			var lease = claims.Single(c => c != null);
			var reservations = await Task.WhenAll(repo.ReserveInferenceAsync(queued.Id, lease.Lease, "test-model", 8000, 8000, ct),
				repo.ReserveInferenceAsync(queued.Id, lease.Lease, "test-model", 8000, 8000, ct));
			var reservation = reservations.Single(id => id.HasValue).Value;
			await repo.RecordInferenceAsync(reservation, 500, 75, ct);
			await repo.RecordInferenceAsync(reservation, 1, 1, ct);
			Assert.That(await repo.ReserveInferenceAsync(queued.Id, lease.Lease, "test-model", 7000, 8000, ct), Is.Not.Null);
			Assert.That(await repo.ReserveInferenceAsync(queued.Id, Guid.NewGuid(), "test-model", 100, 8000, ct), Is.Null);
			await repo.FinishCompositionAsync(queued.Id, lease.Lease, new("Draft", "Summary", []), null, "test-model", ct);
			var drafted = await repo.GetCompositionAsync(queued.Id, queued.Actor, ct);
			Assert.That(drafted.Status, Is.EqualTo(ReleaseCompositionStatus.Complete));
			Assert.That(drafted.Sources, Is.Empty);
			Assert.That(drafted.Suggestion.Title, Is.EqualTo("Draft"));
			Assert.That(drafted.Usage, Is.EqualTo(new ReleaseDraftUsage(500, 75, 7575)));

			var draft = new ReleaseNote
			{
				Id = Guid.NewGuid(), Version = "2026.12.2", Title = new() { ["en"] = "Private header" },
				PublicTitle = new() { ["en"] = "Public title" }, PublicSummary = new() { ["en"] = "Public summary" },
				Items = [
					new()
					{
						Key = "ordinary", Public = true, Title = new() { ["en"] = "A published change" },
						SourceBuildIds = [build.BuildId], SuggestionFingerprint = "private-suggestion-fingerprint"
					},
					new() { Key = "admin", Audience = ReleaseAudience.DepartmentAdmins, Title = new() { ["en"] = "restricted-canary" } },
					new() { Key = "other-variant", Public = true, Visibility = ["variant:unit"], Title = new() { ["en"] = "other-variant-canary" } }
				]
			};
			static ReleaseNoteWrite Write() => new(Guid.NewGuid(), "test-staff", "Test publication", DateTimeOffset.UtcNow, true, true);

			draft = await repo.SaveAsync(draft, Write(), ct);
			Assert.That((await repo.ExportAsync("public", "test", null, ct)).Entries, Is.Empty);
			var liveSbom = new ReleaseSbom("", "", "", "", null, build.BuildId, "4.1", "cyclonedx", "1.6", sbomSha, sbomBytes.Length, 0);
			var live = await repo.SaveAsync(draft with { Status = ReleaseNoteStatus.Live, PublishedOn = DateTimeOffset.UtcNow, Sboms = [liveSbom] }, Write(), ct);
			var nomination = new ReleaseNomination(Guid.NewGuid(), live.Id, "core", live.Version, live.EditGeneration,
				[], new string('A', 64), "test-staff", "Test nomination", DateTimeOffset.UtcNow, null, null, null);
			nomination = await repo.NominateAsync(nomination, ct);
			Assert.That(nomination.ReleaseHash, Has.Length.EqualTo(64));
			var exported = await repo.ExportAsync("public", "test", null, ct);
			Assert.That(exported.Entries.Single().Release.Items.Select(i => i.Key), Is.EqualTo(new[] { "ordinary" }));
			Assert.That(exported.Entries.Single().Release.Title["en"], Is.EqualTo("Public title"));
			var publicItem = exported.Entries.Single().Release.Items.Single();
			Assert.That(publicItem.SourceBuildIds, Is.Empty);
			Assert.That(publicItem.SuggestionFingerprint, Is.Null);
			Assert.That(exported.Entries.Single().Release.Sboms, Is.EqualTo(new[] { liveSbom with { BuildId = Guid.Empty } }),
				"the feed publishes the SBOM list without the private build reference");
			Assert.That((await repo.ExportAsync("restricted", "test", null, ct)).Entries.Single(e => e.Version == live.Version).Release.Sboms.Single().BuildId, Is.EqualTo(Guid.Empty));

			live = await repo.SaveAsync(live with
			{
				Items = [live.Items[0] with { SuggestionFingerprint = "private-rewrite" },
					live.Items[1] with { Title = new() { ["en"] = "changed admin copy" } }, live.Items[2]]
			}, Write(), ct);
			Assert.That((await repo.ExportAsync("public", "test", null, ct)).Through, Is.EqualTo(exported.Through));
			var withdrawn = await repo.SaveAsync(live with { Status = ReleaseNoteStatus.Withdrawn }, Write(), ct);
			await repo.RevokeAsync(nomination.Id, "test-staff", "Test revocation", ct);
			Assert.That((await repo.ListNominationsAsync(ct)).Single().RevokedReason, Is.EqualTo("Test revocation"));
			await repo.SaveAsync(withdrawn with { Status = ReleaseNoteStatus.Draft }, Write(), ct);
			var delta = await repo.ExportAsync("public", "test", exported.Through, ct);
			Assert.That(delta.Entries.Single().Op, Is.EqualTo("delete"));
			await repo.ApplyAsync(exported, await repo.GetCheckpointAsync(ct), ct);
			await repo.ApplyAsync(delta, await repo.GetCheckpointAsync(ct), ct);
			Assert.That((await repo.ReadAsync(false, ct)).Releases, Is.Empty);
			Assert.That((await repo.PendingAuditAsync(ct)).Count, Is.EqualTo(5));

			runner.MigrateDown(0);
			runner.MigrateUp();
			Assert.That((await repo.ReadAsync(false, ct)).Releases.Single().Version, Is.EqualTo("2026.12.1"));
		}
		finally
		{
			await master.ExecuteAsync("DROP DATABASE " + database);
		}
	}
}
