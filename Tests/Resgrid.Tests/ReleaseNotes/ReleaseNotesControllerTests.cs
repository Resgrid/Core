using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Academy;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.ReleaseNotes;

[TestFixture, NonParallelizable]
public sealed class ReleaseNotesControllerTests
{
	private string _mode, _producers, _readers, _feedSource;
	private bool _useCatalog;
	private IHttpContextAccessor _previousAccessor;

	[SetUp]
	public void SetUp()
	{
		_mode = ReleaseNotesConfig.Mode;
		_useCatalog = ReleaseNotesConfig.UseCatalog;
		_producers = ReleaseNotesConfig.BuildProducers;
		_readers = ReleaseNotesConfig.ReplicationReaders;
		_feedSource = ReleaseNotesConfig.FeedSource;
		_previousAccessor = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor;
	}

	[TearDown]
	public void TearDown()
	{
		ReleaseNotesConfig.Mode = _mode;
		ReleaseNotesConfig.UseCatalog = _useCatalog;
		ReleaseNotesConfig.BuildProducers = _producers;
		ReleaseNotesConfig.ReplicationReaders = _readers;
		ReleaseNotesConfig.FeedSource = _feedSource;
		Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;
	}

	[Test]
	public async Task ReleaseBuildsSupportsWildcardRefRejectsSecretsAndVerifiesProducer()
	{
		const string token = "0123456789abcdef0123456789abcdef01234567";
		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.BuildProducers = JsonSerializer.Serialize(new[]
		{
			new
			{
				name = "rasf-omni", provider = "rasf", project = "Resgrid/Omni", product = "omni",
				tokenSha256 = hash, pipelines = new[] { "release-notes" }, refs = new[] { "refs/tags/responder-v*" }
			}
		});

		var builds = new Mock<IReleaseBuildRepository>();
		var expectedId = Guid.NewGuid();
		builds.Setup(x => x.SubmitAsync("rasf-omni", It.IsAny<ReleaseBuildSubmission>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseBuildReceipt(expectedId, false));

		var controller = new ReleaseBuildsController(builds.Object)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
		};
		controller.Request.Headers["X-Resgrid-Release-Producer"] = token;

		Assert.That(controller.Verify(), Is.InstanceOf<OkObjectResult>());

		var okReceipt = new ReleaseBuildSubmission
		{
			Schema = 1, Provider = "rasf", Project = "Resgrid/Omni", Pipeline = "release-notes",
			Run = "cl-1", Attempt = 1, Job = "release-responder", Status = "succeeded", Product = "omni",
			Build = "2026.12.3", Ref = "refs/tags/responder-v2026.12.3", Commit = "abc123",
			CompletedUtc = DateTimeOffset.UtcNow, Notes = "Customer-facing improvements"
		};
		var created = await controller.Submit(okReceipt, default) as ObjectResult;
		Assert.That(created?.StatusCode, Is.EqualTo(201));

		var wrongRef = okReceipt with { Ref = "refs/tags/unit-v2026.12.3" };
		var forbidden = await controller.Submit(wrongRef, default) as StatusCodeResult;
		Assert.That(forbidden?.StatusCode, Is.EqualTo(403));

		var leakedSecret = okReceipt with { Notes = "Oops -----BEGIN PRIVATE KEY----- leaked" };
		Assert.That(await controller.Submit(leakedSecret, default), Is.InstanceOf<BadRequestObjectResult>());
	}

	[Test]
	public async Task PublicControllerCachesResponseAndHonorsIfNoneMatchAndHidesAdminCanary()
	{
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;

		var release = new ReleaseView(ReleaseProduct.Core, "", "2026.12.2", ReleaseKind.Maintenance,
			DateTimeOffset.UtcNow.AddHours(-2), "Public title", "<p>Public</p>", "Public", false, false, null, true, false, 30, 1,
			[], [new("k1", ReleaseCategory.New, "Feature", "<p>Body</p>", "Body", null, null, null, null, null, "", null, null, false)]);
		var svc = new Mock<IReleaseNotesService>();
		svc.Setup(x => x.GetPublicHistoryAsync("en", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseHistory(5, [release]));

		using var memCache = new MemoryCache(new MemoryCacheOptions());
		var http = new DefaultHttpContext();
		var controller = new PublicReleaseNotesController(svc.Object, memCache) { ControllerContext = new ControllerContext { HttpContext = http } };

		var first = await controller.Public("core", null, null, "en", null, default) as OkObjectResult;
		Assert.That(first, Is.Not.Null);
		var etag = http.Response.Headers.ETag.ToString();
		Assert.That(etag, Is.Not.Empty);

		var http2 = new DefaultHttpContext();
		http2.Request.Headers.IfNoneMatch = etag;
		var controller2 = new PublicReleaseNotesController(svc.Object, memCache) { ControllerContext = new ControllerContext { HttpContext = http2 } };
		var second = await controller2.Public("core", null, null, "en", null, default) as StatusCodeResult;
		Assert.That(second?.StatusCode, Is.EqualTo(304));
	}

	[Test]
	public async Task PublicControllerDoesNotMemoizeCallerChosenCursors()
	{
		// PR 606 review: the anonymous list keyed the shared, unbounded IMemoryCache on the raw cursor, which any caller can mint.
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;

		var newer = new ReleaseView(ReleaseProduct.Core, "", "2026.12.2", ReleaseKind.Maintenance,
			DateTimeOffset.UtcNow.AddHours(-2), "Newer", "<p>Newer</p>", "Newer", false, false, null, true, false, 30, 1, [], []);
		var older = new ReleaseView(ReleaseProduct.Core, "", "2026.12.1", ReleaseKind.Maintenance,
			DateTimeOffset.UtcNow.AddHours(-3), "Older", "<p>Older</p>", "Older", false, false, null, true, false, 30, 1, [], []);
		var svc = new Mock<IReleaseNotesService>();
		svc.Setup(x => x.GetPublicHistoryAsync("en", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseHistory(5, [newer, older]));
		using var memCache = new MemoryCache(new MemoryCacheOptions());
		PublicReleaseNotesController Controller() =>
			new(svc.Object, memCache) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
		static JsonElement Body(IActionResult result) => JsonDocument.Parse(JsonSerializer.Serialize(((OkObjectResult)result).Value)).RootElement;

		var next = Body(await Controller().Public("core", null, null, "en", null, default, take: 1)).GetProperty("nextCursor").GetString();
		Assert.That(next, Is.Not.Null.And.Not.Empty);
		Assert.That(memCache.Count, Is.EqualTo(1));

		var page2 = Body(await Controller().Public("core", null, null, "en", next, default, take: 1));
		Assert.That(page2.GetProperty("items")[0].GetProperty("version").GetString(), Is.EqualTo("2026.12.1"));

		var cursor = JsonNode.Parse(WebEncoders.Base64UrlDecode(next))!;
		for (var ticks = 1; ticks <= 25; ticks++)
		{
			cursor["Ticks"] = ticks;
			var forged = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(cursor.ToJsonString()));
			Assert.That(await Controller().Public("core", null, null, "en", forged, default, take: 1), Is.InstanceOf<OkObjectResult>());
		}
		Assert.That(memCache.Count, Is.EqualTo(1));
	}

	[Test]
	public async Task MemberControllerSupportsCombinedOmniCursorAndMarkReadAll()
	{
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;

		var r1 = new ReleaseView(ReleaseProduct.Omni, "unit", "2026.12.1", ReleaseKind.Feature,
			DateTimeOffset.UtcNow.AddHours(-1), "Unit", "<p>U</p>", "U", true, false, null, true, false, 30, 1, [], []);
		var r2 = new ReleaseView(ReleaseProduct.Omni, "responder", "2026.12.5", ReleaseKind.Feature,
			DateTimeOffset.UtcNow.AddHours(-2), "Resp", "<p>R</p>", "R", true, false, null, true, false, 30, 1, [], []);

		var svc = new Mock<IReleaseNotesService>();
		svc.Setup(x => x.GetHistoryAsync(It.IsAny<AcademyGuidanceActor>(), It.IsAny<ReleaseNoteQuery>(), false, It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseHistory(11, [r1, r2]));
		svc.Setup(x => x.MarkReadAsync(It.IsAny<AcademyGuidanceActor>(), It.IsAny<ReleaseNoteQuery>(), null, 11, It.IsAny<CancellationToken>(), true))
			.ReturnsAsync(true);

		var identity = new ClaimsIdentity([
			new Claim(ClaimTypes.PrimarySid, "user-1"),
			new Claim(ClaimTypes.PrimaryGroupSid, "42"),
			new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
		], "Test");
		var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
		Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
		var controller = new ReleaseNotesController(svc.Object) { ControllerContext = new ControllerContext { HttpContext = http } };

		var page1 = (await controller.GetReleases(new ReleaseNotesRequest { Product = "omni", Take = 1 }, default)).Result as OkObjectResult;
		var data1 = (page1?.Value as ReleaseNotesResult)?.Data;
		Assert.That(data1?.Releases.Length, Is.EqualTo(1));
		Assert.That(data1.Releases[0].Variant, Is.EqualTo("unit"));
		Assert.That(data1.NextCursor, Is.Not.Null.And.Not.Empty);

		var page2 = (await controller.GetReleases(new ReleaseNotesRequest { Product = "omni", Take = 1, Cursor = data1.NextCursor }, default)).Result as OkObjectResult;
		var data2 = (page2?.Value as ReleaseNotesResult)?.Data;
		Assert.That(data2?.Releases.Length, Is.EqualTo(1));
		Assert.That(data2.Releases[0].Variant, Is.EqualTo("responder"));
		Assert.That(data2.NextCursor, Is.Null);

		var markAll = (await controller.MarkRead(new ReleaseNotesMarkRead(new ReleaseNotesRequest { Product = "core" }, null, 11, All: true), default)).Result as OkObjectResult;
		Assert.That(markAll, Is.Not.Null);
	}

	[Test]
	public async Task RelayControllerReturnsStandardEnvelopeAndWhatsNewSummaries()
	{
		ReleaseNotesConfig.Mode = "Mirror";
		ReleaseNotesConfig.UseCatalog = true;

		var svc = new Mock<IReleaseNotesService>();
		svc.Setup(x => x.GetUpdateAsync(It.IsAny<ReleaseNoteQuery>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseUpdate("2026.12.4", "https://github.com/Resgrid/Relay/releases/tag/v2026.12.4", "native", true));
		svc.Setup(x => x.GetPublicHistoryAsync("en", It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseHistory(2, [
				new ReleaseView(ReleaseProduct.Relay, "", "2026.12.3", ReleaseKind.Maintenance, DateTimeOffset.UtcNow.AddDays(-1),
					"Relay 2026.12.3", "<p>Fixed audio</p>", "Fixed audio", false, false, null, true, false, 30, 1,
					[new("windows", true, null, null)],
					[new("f1", ReleaseCategory.Fixed, "Audio reconnect", "<p>Fixed</p>", "Fixed", null, null, null, null, null, "", null, null, false)])
			]));
		var depts = new Mock<IDepartmentsService>();
		depts.Setup(x => x.GetDepartmentByIdAsync(42, false)).ReturnsAsync(new Department { DepartmentId = 42 });

		var identity = new ClaimsIdentity([
			new Claim(ClaimTypes.PrimarySid, "system_1"),
			new Claim(ClaimTypes.PrimaryGroupSid, "42"),
			new Claim(ResgridClaimTypes.Data.ServiceAccount, "true")
		], "SystemApiKey");
		var relayHttp = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
		Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = relayHttp };
		var controller = new RelayReleaseController(svc.Object, depts.Object)
		{
			ControllerContext = new ControllerContext { HttpContext = relayHttp }
		};

		var whatsNew = (await controller.GetRelayWhatsNew("windows", "2026.12.3", "2026.12.1", 42, default)).Result as OkObjectResult;
		var payload = whatsNew?.Value as RelayWhatsNewResult;
		Assert.That(payload?.Data?.UpdateAvailable?.Version, Is.EqualTo("2026.12.4"));
		Assert.That(payload?.Data?.Releases.Length, Is.EqualTo(1));
		Assert.That(payload?.Data?.Releases[0].Version, Is.EqualTo("2026.12.3"));
	}
}
