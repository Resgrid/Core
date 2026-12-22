using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.ReleaseNotes;

/// <summary>SBOMs attached to build receipts and published with releases.</summary>
[TestFixture, NonParallelizable]
public sealed class ReleaseSbomTests
{
	private const string Token = "0123456789abcdef0123456789abcdef01234567";
	private string _mode, _producers, _feedUrl, _apiBaseUrl;
	private bool _useCatalog;

	[SetUp]
	public void SetUp()
	{
		_mode = ReleaseNotesConfig.Mode;
		_producers = ReleaseNotesConfig.BuildProducers;
		_feedUrl = ReleaseNotesConfig.FeedUrl;
		_apiBaseUrl = SystemBehaviorConfig.ResgridApiBaseUrl;
		_useCatalog = ReleaseNotesConfig.UseCatalog;
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;
		ReleaseNotesConfig.BuildProducers = JsonSerializer.Serialize(new[]
		{
			new
			{
				name = "github-relay", provider = "github", project = "Resgrid/Relay", product = "relay",
				tokenSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Token))),
				pipelines = new[] { "Release" }, refs = new[] { "refs/heads/master" }
			}
		});
	}

	[TearDown]
	public void TearDown()
	{
		ReleaseNotesConfig.Mode = _mode;
		ReleaseNotesConfig.BuildProducers = _producers;
		ReleaseNotesConfig.FeedUrl = _feedUrl;
		SystemBehaviorConfig.ResgridApiBaseUrl = _apiBaseUrl;
		ReleaseNotesConfig.UseCatalog = _useCatalog;
	}

	private static byte[] CycloneDx(string spec = "1.6", int components = 2) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
	{
		bomFormat = "CycloneDX", specVersion = spec, version = 1,
		components = Enumerable.Range(0, components).Select(i => new
		{
			type = "library", name = "pkg" + i, version = "1.0." + i,
			components = i == 0 ? new object[] { new { type = "library", name = "nested", version = "2.0" } } : []
		}).ToArray()
	}));

	private static byte[] Gzip(byte[] content)
	{
		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
			gzip.Write(content);
		return output.ToArray();
	}

	private static string Sha(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

	private static ReleaseBuildRecord Relay(Guid id, DateTimeOffset completed, params ReleaseBuildArtifact[] artifacts) =>
		new(id, "github-relay", "h", completed, new ReleaseBuildSubmission
		{
			Product = "relay", Status = "succeeded", Build = "2.1.40", Project = "Resgrid/Relay", Job = "release",
			CompletedUtc = completed, Artifacts = artifacts
		});

	private static ReleaseBuildArtifact Archive(string platform, string arch) =>
		new($"ResgridRelay-Console-2.1.40-{platform}-{arch}.zip", null, platform, arch, "2.1.40", null, "sha256:" + new string('b', 64));

	private static ReleaseBuildSbom Attached(Guid buildId, ReleaseBuildArtifact artifact, string sha) =>
		new(Guid.NewGuid(), buildId, artifact?.Name ?? "", artifact?.Variant ?? "", artifact?.Platform ?? "", artifact?.Architecture ?? "",
			artifact?.Digest, "cyclonedx", "1.6", sha, 10, 3, DateTimeOffset.UtcNow);

	[Test]
	public void FormatReadsCycloneDxAndSpdxAndRejectsOtherDocuments()
	{
		var cdx = ReleaseSbomFormat.Read(CycloneDx(components: 2), out var error);
		Assert.That(error, Is.Null);
		Assert.That(cdx.Format, Is.EqualTo("cyclonedx"));
		Assert.That(cdx.SpecVersion, Is.EqualTo("1.6"));
		Assert.That(cdx.Components, Is.EqualTo(3), "nested components count");

		var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(CycloneDx()).ToArray();
		Assert.That(ReleaseSbomFormat.Read(bom, out _), Is.Not.Null, "a UTF-8 byte order mark is accepted");

		var spdx = ReleaseSbomFormat.Read(Encoding.UTF8.GetBytes(
			"""{"spdxVersion":"SPDX-2.3","SPDXID":"SPDXRef-DOCUMENT","packages":[{"name":"a"},{"name":"b"}]}"""), out error);
		Assert.That(spdx.Format, Is.EqualTo("spdx"));
		Assert.That(spdx.SpecVersion, Is.EqualTo("2.3"));
		Assert.That(spdx.Components, Is.EqualTo(2));

		Assert.That(ReleaseSbomFormat.Read(CycloneDx(spec: "1.1"), out error), Is.Null);
		Assert.That(error, Does.Contain("CycloneDX 1.2"));
		Assert.That(ReleaseSbomFormat.Read(Encoding.UTF8.GetBytes("""{"spdxVersion":"SPDX-2.1"}"""), out _), Is.Null);
		Assert.That(ReleaseSbomFormat.Read(Encoding.UTF8.GetBytes("""{"name":"not an sbom"}"""), out _), Is.Null);
		Assert.That(ReleaseSbomFormat.Read(Encoding.UTF8.GetBytes("[1,2]"), out _), Is.Null);
		Assert.That(ReleaseSbomFormat.Read(Encoding.UTF8.GetBytes("{nope"), out error), Is.Null);
		Assert.That(error, Does.Contain("not valid JSON"));
	}

	private static ReleaseBuildsController Controller(Mock<IReleaseBuildRepository> builds, byte[] body, bool gzip)
	{
		var controller = new ReleaseBuildsController(builds.Object)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
		};
		controller.Request.Headers["X-Resgrid-Release-Producer"] = Token;
		if (gzip)
			controller.Request.Headers.ContentEncoding = "gzip";
		controller.Request.Body = new MemoryStream(gzip ? Gzip(body) : body);
		return controller;
	}

	[Test]
	public async Task AttachBindsTheNamedArtifactFromTheProducersOwnBuild()
	{
		var buildId = Guid.NewGuid();
		var linux = Archive("linux", "x64");
		var record = Relay(buildId, DateTimeOffset.UtcNow, linux, Archive("win", "x64"));
		var builds = new Mock<IReleaseBuildRepository>();
		builds.Setup(x => x.GetAsync(buildId, It.IsAny<CancellationToken>())).ReturnsAsync(record);
		ReleaseBuildSbom captured = null;
		byte[] stored = null;
		builds.Setup(x => x.AttachSbomAsync(It.IsAny<ReleaseBuildSbom>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
			.Callback((ReleaseBuildSbom s, byte[] c, CancellationToken _) => { captured = s; stored = c; })
			.ReturnsAsync(new ReleaseBuildSbomReceipt(Guid.NewGuid(), false));

		var document = CycloneDx();
		var result = await Controller(builds, document, gzip: true).AttachSbom(buildId, linux.Name, null, null, null, default) as ObjectResult;
		Assert.That(result?.StatusCode, Is.EqualTo(201));
		Assert.That(captured.Subject, Is.EqualTo(linux.Name));
		Assert.That(captured.Platform, Is.EqualTo("linux"));
		Assert.That(captured.Architecture, Is.EqualTo("x64"));
		Assert.That(captured.ArtifactDigest, Is.EqualTo(linux.Digest));
		Assert.That(captured.Sha256, Is.EqualTo(Sha(document)), "the hash is of the expanded document");
		Assert.That(ReleaseSbomFormat.Decompress(stored, ReleaseSbomFormat.MaxBytes), Is.EqualTo(document), "stored byte for byte");

		var whole = await Controller(builds, document, gzip: false).AttachSbom(buildId, null, null, null, null, default) as ObjectResult;
		Assert.That(whole?.StatusCode, Is.EqualTo(201));
		Assert.That(captured.Subject, Is.Empty, "no subject is the whole build");

		Assert.That(await Controller(builds, document, false).AttachSbom(buildId, "missing.zip", null, null, null, default),
			Is.InstanceOf<BadRequestObjectResult>());
		Assert.That(await Controller(builds, Encoding.UTF8.GetBytes("{}"), false).AttachSbom(buildId, null, null, null, null, default),
			Is.InstanceOf<BadRequestObjectResult>());
		var secret = Encoding.UTF8.GetBytes("""{"bomFormat":"CycloneDX","specVersion":"1.6","metadata":{"x":"ghp_abcdefghijklmnopqrstuvwxyz0123"}}""");
		Assert.That(await Controller(builds, secret, false).AttachSbom(buildId, null, null, null, null, default),
			Is.InstanceOf<BadRequestObjectResult>());

		var foreign = Guid.NewGuid();
		builds.Setup(x => x.GetAsync(foreign, It.IsAny<CancellationToken>())).ReturnsAsync(record with { Id = foreign, Producer = "github-core" });
		Assert.That(await Controller(builds, document, false).AttachSbom(foreign, null, null, null, null, default), Is.InstanceOf<NotFoundResult>(),
			"another producer's build is not visible");

		builds.Setup(x => x.AttachSbomAsync(It.IsAny<ReleaseBuildSbom>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new ReleaseNoteConflictException("different"));
		Assert.That(await Controller(builds, document, false).AttachSbom(buildId, null, null, null, null, default), Is.InstanceOf<ConflictObjectResult>());
	}

	[Test]
	public async Task AttachAsksToNarrowARepeatedArtifactName()
	{
		var buildId = Guid.NewGuid();
		var record = Relay(buildId, DateTimeOffset.UtcNow,
			new ReleaseBuildArtifact("app", null, "linux", "x64", "2.1.40", null, null),
			new ReleaseBuildArtifact("app", null, "linux", "arm64", "2.1.40", null, null));
		var builds = new Mock<IReleaseBuildRepository>();
		builds.Setup(x => x.GetAsync(buildId, It.IsAny<CancellationToken>())).ReturnsAsync(record);
		builds.Setup(x => x.AttachSbomAsync(It.IsAny<ReleaseBuildSbom>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseBuildSbomReceipt(Guid.NewGuid(), true));

		Assert.That(await Controller(builds, CycloneDx(), false).AttachSbom(buildId, "app", null, null, null, default),
			Is.InstanceOf<BadRequestObjectResult>());
		foreach (var (platform, architecture, variant) in new (string, string, string)[] { ("linux", null, null), (null, "arm64", null), (null, null, "unit") })
			Assert.That(await Controller(builds, CycloneDx(), false).AttachSbom(buildId, null, platform, architecture, variant, default),
				Is.InstanceOf<BadRequestObjectResult>(), "narrowing without a subject must not attach to the whole build");
		builds.Verify(x => x.AttachSbomAsync(It.IsAny<ReleaseBuildSbom>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
		var narrowed = await Controller(builds, CycloneDx(), false).AttachSbom(buildId, "app", null, "arm64", null, default) as ObjectResult;
		Assert.That(narrowed?.StatusCode, Is.EqualTo(200), "a repeated upload of the same document is a duplicate");
	}

	[Test]
	public async Task ReleaseTakesEachArtifactFromItsNewestBuildAndReportsArtifactsWithout()
	{
		var older = Guid.NewGuid();
		var newer = Guid.NewGuid();
		var linux = Archive("linux", "x64");
		var win = Archive("win", "x64");
		var mac = Archive("osx", "arm64");
		var builds = new Mock<IReleaseBuildRepository>();
		builds.Setup(x => x.GetAsync(older, It.IsAny<CancellationToken>())).ReturnsAsync(Relay(older, DateTimeOffset.UtcNow.AddHours(-2), linux, win, mac));
		builds.Setup(x => x.GetAsync(newer, It.IsAny<CancellationToken>())).ReturnsAsync(Relay(newer, DateTimeOffset.UtcNow.AddHours(-1), linux, win));
		builds.Setup(x => x.ListSbomsAsync(It.IsAny<System.Collections.Generic.IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(
			[
				Attached(older, linux, new string('1', 64)), // superseded by the newer build of linux
				Attached(older, mac, new string('2', 64)), // mac shipped only from the older build
				Attached(newer, linux, new string('3', 64))
				// the newer win build has none: the older win SBOM must not stand in for it
			]);
		var note = new ReleaseNote
		{
			Product = ReleaseProduct.Relay, Version = "2026.12.4", BuildIds = [older, newer],
			Shipments = [new(older, "docker", DateTimeOffset.UtcNow, "x"), new(newer, "docker", DateTimeOffset.UtcNow, "x")]
		};

		var plan = await ReleaseSbomSelection.ResolveAsync(note, builds.Object, default);
		Assert.That(plan.Attached.Select(s => s.Sha256), Is.EquivalentTo(new[] { new string('2', 64), new string('3', 64) }));
		Assert.That(plan.Attached.Single(s => s.Platform == "linux").BuildId, Is.EqualTo(newer));
		Assert.That(plan.Missing, Is.EqualTo(new[] { win.Name + " (win/x64)" }));
	}

	[Test]
	public async Task OmniUsesTheWholeBuildSbomAndOnlyItsOwnVariant()
	{
		var unit = Guid.NewGuid();
		var responder = Guid.NewGuid();
		var builds = new Mock<IReleaseBuildRepository>();
		ReleaseBuildRecord Omni(Guid id, string variant) => new(id, "ci", "h", DateTimeOffset.UtcNow, new ReleaseBuildSubmission
		{
			Product = "omni", Status = "succeeded", Build = "2026.12.4", CompletedUtc = DateTimeOffset.UtcNow,
			Artifacts = [new("app-android", variant, "android", null, "2026.12.4", null, null), new("app-web", variant, "web", null, "2026.12.4", null, null)]
		});
		builds.Setup(x => x.GetAsync(unit, It.IsAny<CancellationToken>())).ReturnsAsync(Omni(unit, "unit"));
		builds.Setup(x => x.GetAsync(responder, It.IsAny<CancellationToken>())).ReturnsAsync(Omni(responder, "responder"));
		builds.Setup(x => x.ListSbomsAsync(It.IsAny<System.Collections.Generic.IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync([Attached(unit, null, new string('4', 64)), Attached(responder, null, new string('5', 64))]);
		var note = new ReleaseNote
		{
			Product = ReleaseProduct.Omni, Variant = "unit", Version = "2026.12.4", BuildIds = [unit, responder],
			Shipments = [new(unit, "android", DateTimeOffset.UtcNow, "x"), new(responder, "android", DateTimeOffset.UtcNow, "x")]
		};

		var plan = await ReleaseSbomSelection.ResolveAsync(note, builds.Object, default);
		Assert.That(plan.Attached.Select(s => s.Sha256), Is.EqualTo(new[] { new string('4', 64) }), "one whole-build SBOM, the unit build's");
		Assert.That(plan.Missing, Is.Empty);
	}

	[Test]
	public async Task PublishingSetsTheSbomsAndIgnoresAnyTheEditorSent()
	{
		var buildId = Guid.NewGuid();
		var image = new ReleaseBuildArtifact("relay", null, "docker", null, "2026.12.4", "resgridllc/resgridrelay", "sha256:" + new string('c', 64));
		var record = Relay(buildId, DateTimeOffset.UtcNow.AddMinutes(-30), image) with { };
		record = record with { Source = record.Source with { Build = "2026.12.4" } };
		var draft = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Relay, Version = "2026.12.4", Status = ReleaseNoteStatus.Draft, EditGeneration = 1,
			Title = new() { ["en"] = "Relay" }, Summary = new() { ["en"] = "Summary" },
			Items = [new() { Key = "a", Title = new() { ["en"] = "Item" }, Body = new() { ["en"] = "Body" } }],
			Targets = [new("docker", true, DateTimeOffset.UtcNow.AddMinutes(-10), null)],
			BuildIds = [buildId], Shipments = [new(buildId, "docker", DateTimeOffset.UtcNow.AddMinutes(-5), "Pushed")]
		};
		var notesRepo = new Mock<IReleaseNotesRepository>();
		notesRepo.Setup(x => x.ReadAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(1, [draft]));
		notesRepo.Setup(x => x.SaveAsync(It.IsAny<ReleaseNote>(), It.IsAny<ReleaseNoteWrite>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((ReleaseNote n, ReleaseNoteWrite _, CancellationToken _) => n);
		var builds = new Mock<IReleaseBuildRepository>();
		builds.Setup(x => x.GetAsync(buildId, It.IsAny<CancellationToken>())).ReturnsAsync(record);
		builds.Setup(x => x.ListSbomsAsync(It.IsAny<System.Collections.Generic.IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync([Attached(buildId, image, new string('6', 64))]);
		var admin = new ReleaseNotesAdminService(notesRepo.Object, builds.Object);

		var forged = new ReleaseSbom("x", "", "", "", null, Guid.NewGuid(), "1", "cyclonedx", "1.6", new string('f', 64), 1, 1);
		var live = await admin.SaveAsync(draft with { Status = ReleaseNoteStatus.Live, Sboms = [forged] },
			new(Guid.NewGuid(), "staff", "Ship it", DateTimeOffset.UtcNow, false, true), default);
		Assert.That(live.Sboms.Select(s => s.Sha256), Is.EqualTo(new[] { new string('6', 64) }));
		Assert.That(live.Sboms[0].Subject, Is.EqualTo("relay"));
		Assert.That(live.Sboms[0].Build, Is.EqualTo("2026.12.4"));
	}

	[Test]
	public async Task PublicDownloadServesOnlyPublishedSbomsAndMirrorsRedirectToTheAuthor()
	{
		var document = CycloneDx();
		var sha = Sha(document);
		var notes = new Mock<Resgrid.Model.ReleaseNotes.IReleaseNotesService>();
		notes.Setup(x => x.FindPublishedSbomAsync(sha, It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseSbom("relay", "", "docker", "", null, Guid.Empty, "2026.12.4", "cyclonedx", "1.6", sha, document.Length, 3));
		var builds = new Mock<IReleaseBuildRepository>();
		builds.Setup(x => x.GetSbomDocumentAsync(sha, It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseSbomDocument(sha, "cyclonedx", "1.6", document.Length, ReleaseSbomFormat.Compress(document)));
		PublicReleaseNotesController Public(string acceptEncoding = null)
		{
			var controller = new PublicReleaseNotesController(notes.Object, null, builds.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};
			if (acceptEncoding != null)
				controller.Request.Headers.AcceptEncoding = acceptEncoding;
			return controller;
		}

		var gzip = Public("gzip, br");
		var compressed = await gzip.Sbom(sha, default) as FileContentResult;
		Assert.That(compressed, Is.Not.Null);
		Assert.That(gzip.Response.Headers.ContentEncoding.ToString(), Is.EqualTo("gzip"));
		Assert.That(compressed.ContentType, Is.EqualTo("application/vnd.cyclonedx+json"));
		Assert.That(compressed.FileDownloadName, Is.EqualTo("relay-2026.12.4.cdx.json"));
		Assert.That(ReleaseSbomFormat.Decompress(compressed.FileContents, ReleaseSbomFormat.MaxBytes), Is.EqualTo(document));

		var plain = await Public().Sbom(sha, default) as FileContentResult;
		Assert.That(plain?.FileContents, Is.EqualTo(document));

		Assert.That(await Public().Sbom(new string('0', 64), default), Is.InstanceOf<NotFoundResult>(), "not published");
		Assert.That(await Public().Sbom("../etc", default), Is.InstanceOf<BadRequestResult>());

		ReleaseNotesConfig.Mode = "Mirror";
		ReleaseNotesConfig.FeedUrl = "https://api.example.test/api/v4/ReleaseNotes/Feed";
		var redirect = await Public().Sbom(sha, default) as RedirectResult;
		Assert.That(redirect?.Url, Is.EqualTo("https://api.example.test/api/v4/ReleaseNotes/Sboms/" + sha));

		var withoutBuilds = new PublicReleaseNotesController(notes.Object) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
		Assert.That(await withoutBuilds.Sbom(sha, default), Is.InstanceOf<RedirectResult>(), "a Mirror reads no build catalog");
		ReleaseNotesConfig.Mode = "Author";
		Assert.That(await withoutBuilds.Sbom(sha, default), Is.InstanceOf<NotFoundResult>());
	}

	[Test]
	public async Task PublishedSbomUrlsUseTheConfiguredApiAndNotTheCallersHost()
	{
		// PR 610 review: the payload is cached for every reader, so a forged Host header must not reach it.
		SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.example.test/";
		var sha = new string('a', 64);
		var release = new ReleaseView(ReleaseProduct.Core, "", "2026.12.2", ReleaseKind.Maintenance,
			DateTimeOffset.UtcNow.AddHours(-2), "Title", "<p>Public</p>", "Public", false, false, null, true, false, 30, 1, [], [],
			[new ReleaseSbomView("core", "", "docker", "", "cyclonedx", "1.6", sha, 10, 3, ReleaseNotesService.SbomPath(sha))]);
		var notes = new Mock<Resgrid.Model.ReleaseNotes.IReleaseNotesService>();
		notes.Setup(x => x.GetPublicHistoryAsync("en", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseHistory(5, [release]));
		using var cache = new MemoryCache(new MemoryCacheOptions());

		foreach (var host in new[] { "evil.example", "api.example.test" })
		{
			var controller = new PublicReleaseNotesController(notes.Object, cache) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
			controller.Request.Scheme = "http";
			controller.Request.Host = new HostString(host);
			var result = await controller.PublicRelease("core", null, "2026.12.2", "en", default) as OkObjectResult;
			var body = JsonDocument.Parse(JsonSerializer.Serialize(result?.Value)).RootElement;
			Assert.That(body.GetProperty("sboms")[0].GetProperty("url").GetString(),
				Is.EqualTo("https://api.example.test/api/v4/ReleaseNotes/Sboms/" + sha));
		}
	}
}
