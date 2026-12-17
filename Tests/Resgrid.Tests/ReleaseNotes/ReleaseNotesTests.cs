using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Academy;
using Resgrid.Model.Lms;
using Resgrid.Model.Providers;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Tests.ReleaseNotes;

[TestFixture, NonParallelizable]
public sealed class ReleaseNotesTests
{
	private string _mode, _runningBuild, _hosting, _allowedHosts, _feedSource, _feedScope, _previewIds, _resgridBaseUrl;
	private bool _useCatalog, _devNewest, _cacheEnabled;

	[SetUp]
	public void SetUp()
	{
		_mode = ReleaseNotesConfig.Mode;
		_useCatalog = ReleaseNotesConfig.UseCatalog;
		_runningBuild = ReleaseNotesConfig.RunningBuild;
		_devNewest = ReleaseNotesConfig.DevelopmentBuildIsNewest;
		_hosting = ReleaseNotesConfig.Hosting;
		_allowedHosts = ReleaseNotesConfig.AllowedLinkHosts;
		_feedSource = ReleaseNotesConfig.FeedSource;
		_feedScope = ReleaseNotesConfig.FeedScope;
		_previewIds = ReleaseNotesConfig.PreviewDepartmentIds;
		_cacheEnabled = SystemBehaviorConfig.CacheEnabled;
		_resgridBaseUrl = SystemBehaviorConfig.ResgridBaseUrl;
	}

	[TearDown]
	public void TearDown()
	{
		ReleaseNotesConfig.Mode = _mode;
		ReleaseNotesConfig.UseCatalog = _useCatalog;
		ReleaseNotesConfig.RunningBuild = _runningBuild;
		ReleaseNotesConfig.DevelopmentBuildIsNewest = _devNewest;
		ReleaseNotesConfig.Hosting = _hosting;
		ReleaseNotesConfig.AllowedLinkHosts = _allowedHosts;
		ReleaseNotesConfig.FeedSource = _feedSource;
		ReleaseNotesConfig.FeedScope = _feedScope;
		ReleaseNotesConfig.PreviewDepartmentIds = _previewIds;
		SystemBehaviorConfig.CacheEnabled = _cacheEnabled;
		SystemBehaviorConfig.ResgridBaseUrl = _resgridBaseUrl;
	}

	[TestCase("2026.12.03", "2026.12.3", 20261203)]
	[TestCase("2027.1.1", "2027.1.1", 20270101)]
	[TestCase("2099.12.99", "2099.12.99", 20991299)]
	public void ParseNormalizesValidVersion(string input, string canonical, int key)
	{
		Assert.That(ReleaseVersion.TryParse(input, out var number), Is.True);
		Assert.That(number.Key, Is.EqualTo(key));
		Assert.That(number.ToString(), Is.EqualTo(canonical));
	}

	[TestCase("2026.12")]
	[TestCase("2026.0.1")]
	[TestCase("2026.03.0")]
	[TestCase("2026.1.100")]
	[TestCase("2100.1.1")]
	[TestCase("2026.2.+1")]
	[TestCase("2026.12.1-beta")]
	public void InvalidVersionsFail(string input) => Assert.That(ReleaseVersion.TryParse(input, out _), Is.False);

	[Test]
	public void OrderAndAllocationAreNumeric()
	{
		Assert.That(new ReleaseVersion(2026, 12, 9).CompareTo(new ReleaseVersion(2026, 12, 10)), Is.LessThan(0));
		Assert.That(ReleaseVersion.Next(2026, 12, 99), Is.Null);
		Assert.That(ReleaseVersion.Next(2027, 1, 0)?.ToString(), Is.EqualTo("2027.1.1"));
	}

	[Test]
	public void PublicMarkdownDoesNotRenderInternalOrUnsafeLinks()
	{
		var fixture = "**bold** [private](/User/Help/WhatsNew) [external](https://example.invalid/a) [unsafe](javascript:alert%281%29) <script>alert(1)</script>";
		Assert.That(ReleaseNoteRendering.HasAllowedLinks(fixture, false), Is.False);
		var rendered = ReleaseNoteRendering.Render(fixture, false);
		Assert.That(rendered.Html, Does.Contain("<strong>bold</strong>"));
		Assert.That(rendered.Html, Does.Not.Contain("href=").And.Not.Contain("<script>"));
		Assert.That(rendered.Text, Does.Contain("private").And.Contain("external"));
	}

	[Test]
	public void ProductDestinationsAllowApprovedStoresAndGitHubWithoutOpeningEditorialLinks()
	{
		ReleaseNotesConfig.AllowedLinkHosts = "resgrid.com,docs.resgrid.com,academy.resgrid.com";

		Assert.That(ReleaseNoteRendering.IsAllowed("https://github.com/Resgrid/Relay/releases/tag/v2026.12.2"), Is.False);
		Assert.That(ReleaseNoteRendering.IsAllowed("https://apps.apple.com/us/app/resgrid-responder/id123456"), Is.False);
		Assert.That(ReleaseNoteRendering.IsAllowedDestination(ReleaseProduct.Relay, "https://github.com/Resgrid/Relay/releases/tag/v2026.12.2"), Is.True);
		Assert.That(ReleaseNoteRendering.IsAllowedDestination(ReleaseProduct.Relay, "https://github.com/evil/repo/releases/tag/v1"), Is.False);
		Assert.That(ReleaseNoteRendering.IsAllowedDestination(ReleaseProduct.Omni, "https://apps.apple.com/us/app/resgrid-responder/id123456"), Is.True);
		Assert.That(ReleaseNoteRendering.IsAllowedDestination(ReleaseProduct.Omni, "https://play.google.com/store/apps/details?id=com.resgrid.responder"), Is.True);
		Assert.That(ReleaseNoteRendering.IsAllowedDestination(ReleaseProduct.Core, "https://play.google.com/store/apps/details?id=com.resgrid.responder"), Is.False);
		Assert.That(ReleaseNoteRendering.IsAllowedRunUrl("https://github.com/Resgrid/Core/actions/runs/123"), Is.True);
		Assert.That(ReleaseNoteRendering.IsAllowedRunUrl("http://localhost/run/1"), Is.False);
	}

	[Test]
	public async Task PublicHistoryRecomputesKindAndSecurityFromPublicItemsOnly()
	{
		ReleaseNotesConfig.Mode = "author";
		ReleaseNotesConfig.UseCatalog = true;
		SystemBehaviorConfig.CacheEnabled = false;

		var note = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.2",
			Status = ReleaseNoteStatus.Live, Kind = ReleaseKind.Security, Security = true,
			PublishedOn = DateTimeOffset.UtcNow.AddHours(-1), CoreBuild = "4.1060.0",
			Title = new() { ["en"] = "Private security title" },
			Summary = new() { ["en"] = "Private summary" },
			PublicTitle = new() { ["en"] = "Public maintenance title" },
			PublicSummary = new() { ["en"] = "Public summary" },
			Items =
			[
				new() { Key = "sec-admin", Category = ReleaseCategory.Security, Audience = ReleaseAudience.DepartmentAdmins, Public = false, Title = new() { ["en"] = "Admin security canary" }, Body = new() { ["en"] = "Secret" } },
				new() { Key = "pub-1", Category = ReleaseCategory.Improved, Audience = ReleaseAudience.Everyone, Public = true, Title = new() { ["en"] = "Faster dispatch" }, Body = new() { ["en"] = "Improved speed" } }
			]
		};
		var repo = new Mock<IReleaseNotesRepository>();
		repo.Setup(x => x.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(7, [note]));
		var service = new ReleaseNotesService(repo.Object, Mock.Of<IAcademyGuidanceStatesRepository>(), Mock.Of<IAcademyEntitlementService>(), Mock.Of<ICacheProvider>());

		var publicHistory = await service.GetPublicHistoryAsync("en", default);
		Assert.That(publicHistory.Generation, Is.EqualTo(7));
		var release = publicHistory.Releases.Single();
		Assert.That(release.Security, Is.False);
		Assert.That(release.Kind, Is.EqualTo(ReleaseKind.Maintenance));
		Assert.That(release.Title, Is.EqualTo("Public maintenance title"));
		Assert.That(release.Items.Select(i => i.Key), Is.EqualTo(new[] { "pub-1" }));
	}

	[Test]
	public async Task GetUpdateComputesCumulativeSecurityAndPreservesApprovedStoreUrlAndOtaMatch()
	{
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;
		SystemBehaviorConfig.CacheEnabled = false;

		var secRelease = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Omni, Variant = "responder", Version = "2026.12.2",
			Status = ReleaseNoteStatus.Live, Kind = ReleaseKind.Security, Security = true,
			PublishedOn = DateTimeOffset.UtcNow.AddDays(-2),
			Targets = [new("ios", true, DateTimeOffset.UtcNow.AddDays(-2), "https://apps.apple.com/us/app/resgrid-responder/id123")],
			Items = [new() { Key = "s", Category = ReleaseCategory.Security, Title = new() { ["en"] = "Fix" }, Body = new() { ["en"] = "Fixed" } }]
		};
		var maintRelease = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Omni, Variant = "responder", Version = "2026.12.3",
			Status = ReleaseNoteStatus.Live, Kind = ReleaseKind.Maintenance, Security = false,
			PublishedOn = DateTimeOffset.UtcNow.AddDays(-1),
			Targets = [new("ios", true, DateTimeOffset.UtcNow.AddDays(-1), "https://apps.apple.com/us/app/resgrid-responder/id123")],
			Items = [new() { Key = "m", Category = ReleaseCategory.Fixed, Title = new() { ["en"] = "Polish" }, Body = new() { ["en"] = "Polished" } }]
		};
		var otaRelease = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Omni, Variant = "responder", Version = "2026.12.4",
			Status = ReleaseNoteStatus.Live, Kind = ReleaseKind.Hotfix, Security = false,
			PublishedOn = DateTimeOffset.UtcNow.AddHours(-1),
			Targets = [new("ios", true, DateTimeOffset.UtcNow.AddHours(-1), null, "ota", "2026.12.3", "production", "fp-abc")],
			Items = [new() { Key = "o", Category = ReleaseCategory.Fixed, Title = new() { ["en"] = "Hotfix" }, Body = new() { ["en"] = "Patched" } }]
		};
		var repo = new Mock<IReleaseNotesRepository>();
		repo.Setup(x => x.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(3, [secRelease, maintRelease, otaRelease]));
		var service = new ReleaseNotesService(repo.Object, Mock.Of<IAcademyGuidanceStatesRepository>(), Mock.Of<IAcademyEntitlementService>(), Mock.Of<ICacheProvider>());

		var nativeUpdate = await service.GetUpdateAsync(new(ReleaseProduct.Omni, "responder", "ios", "2026.12.1", "2026.12.1", "production", "fp-old"), default);
		Assert.That(nativeUpdate, Is.Not.Null);
		Assert.That(nativeUpdate.Version, Is.EqualTo("2026.12.3"));
		Assert.That(nativeUpdate.Security, Is.True);
		Assert.That(nativeUpdate.Destination, Is.EqualTo("https://apps.apple.com/us/app/resgrid-responder/id123"));

		var otaUpdate = await service.GetUpdateAsync(new(ReleaseProduct.Omni, "responder", "ios", "2026.12.3", "2026.12.3", "production", "fp-abc"), default);
		Assert.That(otaUpdate, Is.Not.Null);
		Assert.That(otaUpdate.Version, Is.EqualTo("2026.12.4"));
		Assert.That(otaUpdate.Delivery, Is.EqualTo("ota"));
	}

	// Blank Hosting falls back to "does Resgrid run this deployment?": hosted regions and QA (qaapp.resgrid.dev) are SaaS
	// and never get the self-hosted core update banner; an install on its own domain does.
	[TestCase("https://app.resgrid.com", false)]
	[TestCase("https://qaapp.resgrid.dev", false)]
	[TestCase("https://rg.mylocal", true)]
	public async Task BlankHostingTreatsResgridRunDeploymentsAsSaas(string resgridBaseUrl, bool selfHosted)
	{
		ReleaseNotesConfig.Mode = "Mirror";
		ReleaseNotesConfig.UseCatalog = true;
		ReleaseNotesConfig.RunningBuild = "4.1058.0";
		ReleaseNotesConfig.Hosting = "";
		SystemBehaviorConfig.ResgridBaseUrl = resgridBaseUrl;
		SystemBehaviorConfig.CacheEnabled = false;

		var newer = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.3",
			Status = ReleaseNoteStatus.Live, CoreBuild = "4.1065.0", PublishedOn = DateTimeOffset.UtcNow.AddDays(-1),
			Title = new() { ["en"] = "Maint" }, Summary = new() { ["en"] = "Sum" },
			Items = [new() { Key = "k1", Title = new() { ["en"] = "M" }, Body = new() { ["en"] = "B" } }]
		};
		var repo = new Mock<IReleaseNotesRepository>();
		repo.Setup(x => x.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(9, [newer]));
		var service = new ReleaseNotesService(repo.Object, Mock.Of<IAcademyGuidanceStatesRepository>(),
			Mock.Of<IAcademyEntitlementService>(), Mock.Of<ICacheProvider>());

		var update = await service.GetCoreUpdateAsync(default);

		Assert.That(update != null, Is.EqualTo(selfHosted));
	}

	[Test]
	public async Task GetCoreUpdateReturnsCumulativeSecurityOnlyOnSelfHostedAndMarkReadAllDualWritesAlias()
	{
		ReleaseNotesConfig.Mode = "Mirror";
		ReleaseNotesConfig.UseCatalog = true;
		ReleaseNotesConfig.RunningBuild = "4.1058.0";
		ReleaseNotesConfig.Hosting = "selfhosted";
		SystemBehaviorConfig.CacheEnabled = false;

		var installed = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.1",
			Status = ReleaseNoteStatus.Live, CoreBuild = "4.1058.0", PublishedOn = DateTimeOffset.UtcNow.AddDays(-5),
			Title = new() { ["en"] = "Initial" }, Summary = new() { ["en"] = "Sum" },
			Items = [new() { Key = "k1", Title = new() { ["en"] = "A" }, Body = new() { ["en"] = "B" } }]
		};
		var newerSec = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.2",
			Status = ReleaseNoteStatus.Live, CoreBuild = "4.1060.0", Security = true, Kind = ReleaseKind.Security,
			PublishedOn = DateTimeOffset.UtcNow.AddDays(-2),
			Title = new() { ["en"] = "Sec" }, Summary = new() { ["en"] = "Sum" },
			Items = [new() { Key = "k2", Category = ReleaseCategory.Security, Title = new() { ["en"] = "S" }, Body = new() { ["en"] = "B" } }]
		};
		var newerMaint = new ReleaseNote
		{
			Id = Guid.NewGuid(), Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.3",
			Status = ReleaseNoteStatus.Live, CoreBuild = "4.1065.0", Security = false,
			PublishedOn = DateTimeOffset.UtcNow.AddDays(-1),
			Title = new() { ["en"] = "Maint" }, Summary = new() { ["en"] = "Sum" },
			Items = [new() { Key = "k3", Title = new() { ["en"] = "M" }, Body = new() { ["en"] = "B" } }]
		};

		IReadOnlyCollection<string> savedKeys = null;
		var repo = new Mock<IReleaseNotesRepository>();
		repo.Setup(x => x.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(9, [installed, newerSec, newerMaint]));
		repo.Setup(x => x.SaveReceiptsAsync(7, "user-1", It.IsAny<IReadOnlyCollection<string>>(), 9, It.IsAny<CancellationToken>()))
			.Callback<int, string, IReadOnlyCollection<string>, long, CancellationToken>((_, _, k, _, _) => savedKeys = k)
			.Returns(Task.CompletedTask);
		var states = new Mock<IAcademyGuidanceStatesRepository>();
		states.Setup(x => x.GetForUserAsync(7, "user-1", It.IsAny<CancellationToken>())).ReturnsAsync([]);
		var service = new ReleaseNotesService(repo.Object, states.Object, Mock.Of<IAcademyEntitlementService>(), Mock.Of<ICacheProvider>());

		var update = await service.GetCoreUpdateAsync(default);
		Assert.That(update, Is.Not.Null);
		Assert.That(update.Version, Is.EqualTo("2026.12.3"));
		Assert.That(update.Security, Is.True);

		ReleaseNotesConfig.Hosting = "saas";
		Assert.That(await service.GetCoreUpdateAsync(default), Is.Null);

		var actor = new AcademyGuidanceActor { DepartmentId = 7, UserId = "user-1", Locale = "en", IsDepartmentAdmin = false };
		var marked = await service.MarkReadAsync(actor, new(ReleaseProduct.Core), null, 9, default, all: true);
		Assert.That(marked, Is.True);
		Assert.That(savedKeys, Is.EquivalentTo(new[] { "releases:core:20261201", "whatsnew:2026.12" }));
	}

	[Test]
	public async Task CacheFailureFallsBackToRepositoryWithScopedCacheKey()
	{
		ReleaseNotesConfig.Mode = "Author";
		ReleaseNotesConfig.UseCatalog = true;
		ReleaseNotesConfig.FeedSource = "us-prod-1";
		ReleaseNotesConfig.FeedScope = "restricted";
		SystemBehaviorConfig.CacheEnabled = true;

		string requestedKey = null;
		var cache = new Mock<ICacheProvider>();
		cache.Setup(x => x.RetrieveAsync(It.IsAny<string>(), It.IsAny<Func<Task<string>>>(), It.IsAny<TimeSpan>()))
			.Callback<string, Func<Task<string>>, TimeSpan>((k, _, _) => requestedKey = k)
			.ThrowsAsync(new InvalidOperationException("Redis down"));
		var repo = new Mock<IReleaseNotesRepository>();
		repo.Setup(x => x.GetGenerationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(4);
		repo.Setup(x => x.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(4, []));

		var service = new ReleaseNotesService(repo.Object, Mock.Of<IAcademyGuidanceStatesRepository>(), Mock.Of<IAcademyEntitlementService>(), cache.Object);
		var version = await service.GetCurrentCoreReleaseAsync(default);
		Assert.That(version, Is.Null);
		Assert.That(requestedKey, Is.EqualTo("ReleaseNotes_All:us-prod-1:restricted:Author:4"));
	}

	[Test]
	public async Task SharedChangesCarryForwardWithAliasesDispositionsAndRollbackReversal()
	{
		var first = Build("a", null, "responder", "ios",
			new("shared-1", "Sync resumes", [], [], true, null),
			new("responder-only", "Sign in fix", ["responder"], [], false, null));
		var second = Build("b", "a", "unit", "ios",
			new("shared-2", "Better sync diagnostics", [], [], true, null),
			new("cherry-shared-1", "Backport sync fix", [], [], true, null),
			new("unit-only", "Unit fix", ["unit"], [], false, null));
		ReleaseDelivery[] deliveries =
		[
			new("shared-1", first.Id, "responder", "ios", "native"),
			new("shared-2", second.Id, "unit", "ios", "native", RolledBack: true, ReversalReason: "Reverted in hotfix")
		];
		ReleaseChangeAlias[] aliases = [new("cherry-shared-1", "shared-1")];
		ReleaseChangeDisposition[] dispositions = [new("unit-only", "unit", "ios", "native", "excluded", "Internal refactor only")];

		var repo = new Mock<IReleaseBuildRepository>();
		repo.Setup(x => x.FindCommitAsync("omni", "Resgrid/Omni", "a", It.IsAny<CancellationToken>()))
			.ReturnsAsync([first, first with { Id = Guid.NewGuid() }]);

		var unit = await ReleaseCarryForward.OutstandingAsync(second, repo.Object, deliveries, "unit", "ios", "native", default, aliases, dispositions);
		Assert.That(unit.UnresolvedCommit, Is.Null);
		// shared-1 (aliased by cherry-shared-1) and rolled-back shared-2 remain outstanding; unit-only was excluded with reason.
		Assert.That(unit.Changes.Select(c => c.Key), Is.EquivalentTo(new[] { "shared-1", "shared-2" }));

		var secondResponder = second with { Source = second.Source with { Artifacts = [new("app", "responder", "ios", null, "2026.12.1", null, null)] } };
		var responder = await ReleaseCarryForward.OutstandingAsync(secondResponder, repo.Object, deliveries, "responder", "ios", "native", default, aliases, dispositions);
		Assert.That(responder.Changes.Select(c => c.Key), Is.EquivalentTo(new[] { "responder-only", "shared-2" }));

		repo.Setup(x => x.FindCommitAsync("omni", "Resgrid/Omni", "a", It.IsAny<CancellationToken>()))
			.ReturnsAsync([first, first with { Source = first.Source with { BaseCommit = "different" } }]);
		var ambiguous = await ReleaseCarryForward.OutstandingAsync(second, repo.Object, deliveries, "unit", "ios", "native", default);
		Assert.That(ambiguous.UnresolvedCommit, Is.EqualTo("a"));
	}

	[Test]
	public async Task HistoricalImportSavesLiveWithoutShipmentsButCannotBeNominated()
	{
		ReleaseNotesConfig.Mode = "Author";
		var noteId = Guid.NewGuid();
		var historical = new ReleaseNote
		{
			Id = noteId, Product = ReleaseProduct.Core, Variant = "", Version = "2026.11.1",
			Status = ReleaseNoteStatus.Live, CoreBuild = "4.1040.0", HistoricalImport = true,
			PublishedOn = DateTimeOffset.UtcNow.AddDays(-20),
			Title = new() { ["en"] = "Imported release" }, Summary = new() { ["en"] = "From Changerawr" },
			Items = [new() { Key = "h1", Title = new() { ["en"] = "Item" }, Body = new() { ["en"] = "Body" } }]
		};
		var notesRepo = new Mock<IReleaseNotesRepository>();
		notesRepo.Setup(x => x.ReadAsync(true, It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseNoteEdition(1, [historical with { Status = ReleaseNoteStatus.Draft, EditGeneration = 1 }]));
		notesRepo.Setup(x => x.SaveAsync(It.IsAny<ReleaseNote>(), It.IsAny<ReleaseNoteWrite>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((ReleaseNote n, ReleaseNoteWrite _, CancellationToken _) => n with { EditGeneration = 2 });

		var admin = new ReleaseNotesAdminService(notesRepo.Object, Mock.Of<IReleaseBuildRepository>());
		var saved = await admin.SaveAsync(historical with { EditGeneration = 1 },
			new(Guid.NewGuid(), "staff", "Import reviewed history", DateTimeOffset.UtcNow, false, true), default);
		Assert.That(saved.Status, Is.EqualTo(ReleaseNoteStatus.Live));

		notesRepo.Setup(x => x.ReadAsync(true, It.IsAny<CancellationToken>()))
			.ReturnsAsync(new ReleaseNoteEdition(2, [saved]));
		var nominationService = new ReleaseNominationService(notesRepo.Object, Mock.Of<IReleaseBuildRepository>(), Mock.Of<IReleasePromotionRepository>());
		Assert.ThrowsAsync<ArgumentException>(() => nominationService.NominateAsync(noteId, 2, "operator", DateTimeOffset.UtcNow, "Try nominate", default));
	}

	[Test]
	public async Task NominationCapturesRequiredAndOptionalCoreSidecarsForMatchingCommit()
	{
		ReleaseNotesConfig.Mode = "Author";
		var noteId = Guid.NewGuid();
		var buildId = Guid.NewGuid();
		string[] allImages =
		[
			"resgridwebcore", "resgridwebservices", "resgridwebevents", "resgridwebmcp", "resgridwebtts",
			"resgridworkersconsole", "resgridwebbroker", "resgridtrackergateway", "resgridsealing"
		];
		var digest = "sha256:" + new string('a', 64);
		var build = new ReleaseBuildRecord(buildId, "github", "hash1", DateTimeOffset.UtcNow, new ReleaseBuildSubmission
		{
			Product = "core", Status = "succeeded", Build = "4.1070.0", Commit = "abc123",
			Artifacts = allImages.Select(img => new ReleaseBuildArtifact(img, null, "docker", null, "4.1070.0", "resgridllc/" + img, digest)).ToArray()
		});
		var liveNote = new ReleaseNote
		{
			Id = noteId, Product = ReleaseProduct.Core, Variant = "", Version = "2026.12.5",
			Status = ReleaseNoteStatus.Live, EditGeneration = 3, CoreBuild = "4.1070.0",
			BuildIds = [buildId], Shipments = [new(buildId, "cmprod", DateTimeOffset.UtcNow.AddMinutes(-5), "Fleet deployed")]
		};
		var notesRepo = new Mock<IReleaseNotesRepository>();
		notesRepo.Setup(x => x.ReadAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseNoteEdition(3, [liveNote]));
		var buildsRepo = new Mock<IReleaseBuildRepository>();
		buildsRepo.Setup(x => x.GetAsync(buildId, It.IsAny<CancellationToken>())).ReturnsAsync(build);
		var promosRepo = new Mock<IReleasePromotionRepository>();
		promosRepo.Setup(x => x.NominateAsync(It.IsAny<ReleaseNomination>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((ReleaseNomination n, CancellationToken _) => n);

		var service = new ReleaseNominationService(notesRepo.Object, buildsRepo.Object, promosRepo.Object);
		var nomination = await service.NominateAsync(noteId, 3, "onprem-op", DateTimeOffset.UtcNow, "Verified prod", default);
		Assert.That(nomination.Artifacts.Select(a => a.Component), Is.EquivalentTo(allImages));
	}

	[Test]
	public void CompositionUnwrapsMarkdownJsonFences()
	{
		var fenced = "```json\n{\"title\":\"Dec\",\"summary\":\"Summary\",\"items\":[]}\n```";
		Assert.That(ReleaseCompositionService.UnwrapJson(fenced), Is.EqualTo("{\"title\":\"Dec\",\"summary\":\"Summary\",\"items\":[]}"));
	}

	[Test]
	public async Task OfflineImportValidatesFullSnapshotAndRejectsDeltaOrWrongSource()
	{
		ReleaseNotesConfig.Mode = "Snapshot";
		ReleaseNotesConfig.FeedSource = "us-prod-1";
		ReleaseNotesConfig.FeedScope = "public";
		var feedRepo = new Mock<IReleaseFeedRepository>();
		feedRepo.Setup(x => x.GetCheckpointAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseFeedCheckpoint(null, null, 0));
		var sync = new ReleaseNoteSyncService(feedRepo.Object);

		var valid = new ReleaseFeed(1, "public", "us-prod-1", true, 5, []);
		using var okStream = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(valid)));
		var parsed = await sync.ImportAsync(okStream, apply: false, default);
		Assert.That(parsed.Through, Is.EqualTo(5));

		var wrongSource = new ReleaseFeed(1, "public", "qa-1", true, 5, []);
		using var badStream = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(wrongSource)));
		Assert.ThrowsAsync<InvalidDataException>(() => sync.ImportAsync(badStream, apply: false, default));

		var unsafeTarget = new ReleaseFeed(1, "public", "us-prod-1", true, 6,
		[
			new(6, ReleaseProduct.Omni, "responder", "2026.12.2", "upsert", new ReleaseNote
			{
				Id = Guid.NewGuid(), Product = ReleaseProduct.Omni, Variant = "responder", Version = "2026.12.2",
				Status = ReleaseNoteStatus.Live, PublishedOn = DateTimeOffset.UtcNow,
				Title = new() { ["en"] = "Bad link" }, Summary = new() { ["en"] = "Summary" },
				Targets = [new("ios", true, null, "https://evil.example/app")],
				Items = [new() { Key = "x", Public = true, Title = new() { ["en"] = "Item" }, Body = new() { ["en"] = "Body" } }]
			})
		]);
		using var badUrlStream = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(unsafeTarget)));
		Assert.ThrowsAsync<InvalidDataException>(() => sync.ImportAsync(badUrlStream, apply: false, default));
	}

	private static ReleaseBuildRecord Build(string commit, string previous, string variant, string platform, params ReleaseBuildChange[] changes) =>
		new(Guid.NewGuid(), "ci", "", DateTimeOffset.UtcNow, new ReleaseBuildSubmission
		{
			Product = "omni", Status = "succeeded", Project = "Resgrid/Omni", Ref = "master",
			Commit = commit, BaseCommit = previous, Changes = changes,
			Artifacts = [new("app", variant, platform, null, "2026.12.1", null, null)]
		});
}
