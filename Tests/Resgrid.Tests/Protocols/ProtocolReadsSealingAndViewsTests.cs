using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Signatures;

namespace Resgrid.Tests.Protocols
{
	/// <summary>
	/// Protocols completion: P1 the published version is sealed at publish (the hook and the shared builder), P5 protocol reads (the daily
	/// rollup, once-a-day dedupe that never keys on the member id, the analytics maths) and §18.2 saved views (only allowed filters are kept,
	/// sharing needs a manager, limits, delete rights).
	/// </summary>
	[TestFixture]
	public class ProtocolReadsSealingAndViewsTests
	{
		private const int Dept = 31;

		#region P1: sealing at publish

		private static ProtocolVersion Version(int id = 501, int protocolId = 7, int department = Dept) => new ProtocolVersion
		{
			ProtocolVersionId = id,
			DispatchProtocolId = protocolId,
			DepartmentId = department,
			Major = 3,
			Minor = 1,
			Status = (int)ProtocolVersionStatuses.Published,
			ContentHtml = "<p>Ventilate early.</p>",
			PublishedByUserId = "approver-1"
		};

		private static DispatchProtocol Protocol(int id = 7, int department = Dept) => new DispatchProtocol
		{
			DispatchProtocolId = id,
			DepartmentId = department,
			Code = "SOG-7",
			Name = "Vertical ventilation",
			Kind = (int)ProtocolKinds.Sog
		};

		private static (ProtocolVersionSealingHook Hook, Mock<IDocumentSealingService> Sealing) Hook(bool ready, ProtocolVersion version = null, DispatchProtocol protocol = null)
		{
			var sealing = new Mock<IDocumentSealingService>();
			sealing.Setup(s => s.GetAvailability()).Returns(new SealingAvailability
			{
				SidecarConfigured = ready, TimestampAuthorityConfigured = ready, SigningKeyConfigured = ready, StoreConfigured = ready
			});
			sealing.Setup(s => s.SealHtmlAsync(It.IsAny<SealHtmlRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SealOutcome());

			var library = new Mock<IProtocolLibraryService>();
			library.Setup(l => l.GetVersionAsync(Dept, It.IsAny<int>())).ReturnsAsync(version ?? Version());
			library.Setup(l => l.GetSettingsAsync(Dept)).ReturnsAsync(new ProtocolLibrarySettings());
			var protocols = new Mock<IProtocolsService>();
			protocols.Setup(p => p.GetProtocolHeaderByIdAsync(It.IsAny<int>())).ReturnsAsync(protocol ?? Protocol());
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, Name = "Station 9" });

			return (new ProtocolVersionSealingHook(sealing.Object, protocols.Object, departments.Object, new Lazy<IProtocolLibraryService>(() => library.Object)), sealing);
		}

		private static ContentVersionPublished Published(ContentVersionKinds kind = ContentVersionKinds.ProtocolVersion) => new ContentVersionPublished
		{
			DepartmentId = Dept, Kind = kind, ItemId = 7, VersionId = 501, VersionLabel = "3.1", PublishedOnUtc = DateTime.UtcNow
		};

		[Test]
		public async Task sealing_hook_seals_the_published_version_as_the_download_subject()
		{
			var (hook, sealing) = Hook(ready: true);

			await hook.OnVersionPublishedAsync(Published());

			sealing.Verify(s => s.SealHtmlAsync(It.Is<SealHtmlRequest>(r =>
				r.DepartmentId == Dept &&
				r.SubjectKind == SignatureSubjectKinds.ProtocolVersion &&
				r.SubjectId == "501" &&
				r.RevisionId == "3.1" &&
				r.RevisionSha256 == ProtocolContentHash.Compute("<p>Ventilate early.</p>") &&
				r.DepartmentName == "Station 9" &&
				r.RequestedByUserId == "approver-1"), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task sealing_hook_does_nothing_when_sealing_is_not_configured()
		{
			var (hook, sealing) = Hook(ready: false);

			await hook.OnVersionPublishedAsync(Published());

			sealing.Verify(s => s.SealHtmlAsync(It.IsAny<SealHtmlRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task sealing_hook_ignores_course_versions_and_versions_of_another_department()
		{
			var (courseHook, courseSealing) = Hook(ready: true);
			await courseHook.OnVersionPublishedAsync(Published(ContentVersionKinds.CourseVersion));
			courseSealing.Verify(s => s.SealHtmlAsync(It.IsAny<SealHtmlRequest>(), It.IsAny<CancellationToken>()), Times.Never);

			var (foreignHook, foreignSealing) = Hook(ready: true, version: Version(department: Dept + 1));
			await foreignHook.OnVersionPublishedAsync(Published());
			foreignSealing.Verify(s => s.SealHtmlAsync(It.IsAny<SealHtmlRequest>(), It.IsAny<CancellationToken>()), Times.Never);

			var (otherProtocolHook, otherProtocolSealing) = Hook(ready: true, protocol: Protocol(department: Dept + 1));
			await otherProtocolHook.OnVersionPublishedAsync(Published());
			otherProtocolSealing.Verify(s => s.SealHtmlAsync(It.IsAny<SealHtmlRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public void seal_request_is_the_same_for_publish_and_download_and_prefers_the_stored_hash()
		{
			var version = Version();
			version.ContentHash = new string('A', 64);
			var culture = CultureInfo.GetCultureInfo("de-DE");

			var first = ProtocolVersionDocument.SealRequest(Protocol(), version, "Station 9", 3650, culture, "u");
			var second = ProtocolVersionDocument.SealRequest(Protocol(), version, "Station 9", 3650, culture, "u");

			first.RevisionSha256.Should().Be(new string('a', 64));
			first.Html.Should().Be(second.Html);
			first.PageSize.Should().Be("A4");
			first.RetentionYears.Should().Be(10);
			first.FileName.Should().Be("protocol-7-v3.1.pdf");
			ProtocolVersionDocument.PageSizeFor(CultureInfo.GetCultureInfo("en-US")).Should().Be("Letter");
		}

		#endregion P1: sealing at publish

		#region P5: protocol reads

		private sealed class Recorded
		{
			public int Protocol;
			public int Version;
			public ProtocolUsageSurfaces Surface;
			public int Opens;
			public int Readers;
			public int Views;
		}

		private static (ProtocolUsageService Service, List<Recorded> Writes) Usage(ICacheProvider cache = null)
		{
			var writes = new List<Recorded>();
			var repository = new Mock<IProtocolUsageDailyRepository>();
			repository.Setup(r => r.RecordAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<ProtocolUsageSurfaces>(), It.IsAny<DateTime>(),
					It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.Callback<int, int, int, ProtocolUsageSurfaces, DateTime, int, int, int, CancellationToken>((d, p, v, s, now, o, r, w, ct) =>
					writes.Add(new Recorded { Protocol = p, Version = v, Surface = s, Opens = o, Readers = r, Views = w }))
				.Returns(Task.CompletedTask);
			return (new ProtocolUsageService(repository.Object, cache), writes);
		}

		[Test]
		public async Task an_open_counts_every_time_and_the_reader_once_a_day()
		{
			var (service, writes) = Usage();
			var member = "reader-" + Guid.NewGuid().ToString("N");

			await service.RecordOpenAsync(Dept, member, 7, 501, ProtocolUsageSurfaces.Web);
			await service.RecordOpenAsync(Dept, member, 7, 501, ProtocolUsageSurfaces.Web);
			await service.RecordOpenAsync(Dept, member, 7, null, ProtocolUsageSurfaces.Api);

			writes.Should().HaveCount(3);
			writes.Sum(w => w.Opens).Should().Be(3);
			writes.Where(w => w.Surface == ProtocolUsageSurfaces.Web).Sum(w => w.Readers).Should().Be(1);
			writes.Single(w => w.Surface == ProtocolUsageSurfaces.Api).Should().Match<Recorded>(w => w.Readers == 1 && w.Version == 0);
		}

		[Test]
		public async Task call_views_count_each_member_once_a_day_and_ignore_repeats_in_one_call()
		{
			var (service, writes) = Usage();
			var member = "dispatcher-" + Guid.NewGuid().ToString("N");
			var protocols = new List<(int, int?)> { (7, 501), (7, 501), (8, null), (0, null) };

			await service.RecordCallViewsAsync(Dept, member, protocols, ProtocolUsageSurfaces.Api);
			await service.RecordCallViewsAsync(Dept, member, protocols, ProtocolUsageSurfaces.Api);

			writes.Should().HaveCount(2);
			writes.Select(w => w.Protocol).Should().BeEquivalentTo(new[] { 7, 8 });
			writes.Should().OnlyContain(w => w.Views == 1 && w.Opens == 0 && w.Readers == 0);
		}

		[Test]
		public async Task the_shared_cache_decides_the_first_read_when_it_is_up()
		{
			var cache = new Mock<ICacheProvider>();
			cache.Setup(c => c.IsConnected()).Returns(true);
			cache.SetupSequence(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(1).ReturnsAsync(2);
			var (service, writes) = Usage(cache.Object);

			await service.RecordOpenAsync(Dept, "m", 7, 501, ProtocolUsageSurfaces.Web);
			await service.RecordOpenAsync(Dept, "m", 7, 501, ProtocolUsageSurfaces.Web);

			writes.Select(w => w.Readers).Should().Equal(1, 0);
			cache.Verify(c => c.IncrementAsync(It.Is<string>(k => !k.Contains("m:") && k.StartsWith("ProtocolRead:o:")), TimeSpan.FromHours(26)), Times.Exactly(2));
		}

		[Test]
		public async Task counting_never_fails_the_read()
		{
			var repository = new Mock<IProtocolUsageDailyRepository>();
			repository.Setup(r => r.RecordAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<ProtocolUsageSurfaces>(), It.IsAny<DateTime>(),
				It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));
			var service = new ProtocolUsageService(repository.Object, null);

			Func<Task> open = () => service.RecordOpenAsync(Dept, "m", 7, 501, ProtocolUsageSurfaces.Web);
			Func<Task> views = () => service.RecordCallViewsAsync(Dept, "m2-" + Guid.NewGuid().ToString("N"), new[] { (7, (int?)501) }, ProtocolUsageSurfaces.Web);

			await open.Should().NotThrowAsync();
			await views.Should().NotThrowAsync();
		}

		[Test]
		public void the_dedupe_key_never_carries_the_member_id()
		{
			var userId = "9f1c2e7a-1111-4a2b-9c3d-abcdefabcdef";
			var day = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

			var key = ProtocolUsageService.DedupeKey("o", Dept, userId, 7, ProtocolUsageSurfaces.Web, day);

			key.Should().NotContain(userId).And.NotContain("9f1c2e7a").And.StartWith("ProtocolRead:o:31:20261207:7:0:");
			ProtocolUsageService.DedupeKey("o", Dept, userId.ToUpperInvariant(), 7, ProtocolUsageSurfaces.Web, day).Should().Be(key);
			ProtocolUsageService.DedupeKey("o", Dept, userId, 7, ProtocolUsageSurfaces.Web, day.AddDays(1)).Should().NotBe(key);
		}

		[Test]
		public void usage_maths_fills_rows_versions_totals_and_every_day_of_the_period()
		{
			var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
			var report = new ProtocolAnalyticsReport
			{
				FromUtc = from,
				ToUtc = from.AddDays(4),
				Rows = new List<ProtocolAnalyticsRow>
				{
					new ProtocolAnalyticsRow { DispatchProtocolId = 7, Versions = new List<ProtocolVersionUsage> { new ProtocolVersionUsage { ProtocolVersionId = 501, Calls = 2 } } },
					new ProtocolAnalyticsRow { DispatchProtocolId = 8 }
				}
			};
			var summary = new[]
			{
				new ProtocolUsageSummaryRow { DispatchProtocolId = 7, ProtocolVersionId = 501, Opens = 5, Readers = 3, Views = 2 },
				new ProtocolUsageSummaryRow { DispatchProtocolId = 7, ProtocolVersionId = 502, Opens = 1, Readers = 1 },
				new ProtocolUsageSummaryRow { DispatchProtocolId = 99, ProtocolVersionId = 0, Opens = 40 }
			};
			var days = new[]
			{
				new ProtocolUsageDayTotal { Day = from.AddDays(1), Opens = 4, Readers = 2 },
				new ProtocolUsageDayTotal { Day = from.AddDays(1), Opens = 2, Readers = 1, Views = 2 }
			};

			ProtocolUsageMath.Apply(report, summary, days);

			var row = report.Rows.Single(r => r.DispatchProtocolId == 7);
			row.Opens.Should().Be(6);
			row.Readers.Should().Be(4);
			row.CallViews.Should().Be(2);
			row.Versions.Single(v => v.ProtocolVersionId == 501).Should().Match<ProtocolVersionUsage>(v => v.Opens == 5 && v.Calls == 2);
			row.Versions.Single(v => v.ProtocolVersionId == 502).Opens.Should().Be(1);
			report.Rows.Single(r => r.DispatchProtocolId == 8).Opens.Should().Be(0);
			report.TotalOpens.Should().Be(6, "a protocol outside the report's rows (removed or unreadable) is not counted");
			report.Daily.Select(d => d.Day).Should().Equal(from, from.AddDays(1), from.AddDays(2), from.AddDays(3));
			report.Daily[1].Should().Match<ProtocolUsageDayTotal>(d => d.Opens == 6 && d.Readers == 3 && d.Views == 2);
			report.Daily[0].Opens.Should().Be(0);
		}

		[Test]
		public void usage_maths_without_reads_leaves_zeroes()
		{
			var report = new ProtocolAnalyticsReport { FromUtc = new DateTime(2026, 12, 1), ToUtc = new DateTime(2026, 12, 2, 12, 0, 0), Rows = new List<ProtocolAnalyticsRow> { new ProtocolAnalyticsRow { DispatchProtocolId = 7 } } };

			ProtocolUsageMath.Apply(report, null, null);

			report.TotalOpens.Should().Be(0);
			report.Daily.Should().HaveCount(2);
		}

		#endregion P5: protocol reads

		#region §18.2: saved views

		[Test]
		public void a_saved_view_keeps_only_the_lists_filters()
		{
			var allowed = SavedListKeys.AllowedKeys(SavedListKeys.Protocols);

			SavedListViewRules.Normalize("?STATUS=published&q=rit+team&returnUrl=https%3A%2F%2Fevil.example&kind=&q=second", allowed)
				.Should().Be("q=rit+team&status=published");
			SavedListViewRules.Normalize("?returnUrl=x&page=2", allowed).Should().BeNull();
			SavedListViewRules.Normalize("", allowed).Should().BeNull();
			SavedListViewRules.Normalize("q=" + new string('x', 1200), allowed).Should().BeNull();
			SavedListViewRules.Normalize("q=a", SavedListKeys.AllowedKeys("unknown")).Should().BeNull();
			SavedListViewRules.Normalize("category=4&review=due&owner=abc&audience=restricted", allowed)
				.Should().Be("category=4&owner=abc&review=due&audience=restricted");
		}

		[Test]
		public void saved_view_names_visibility_and_delete_rights()
		{
			SavedListViewRules.CleanName("   ").Should().BeNull();
			SavedListViewRules.CleanName("  Due this month ").Should().Be("Due this month");
			SavedListViewRules.CleanName(new string('n', 150)).Should().HaveLength(SavedListViewRules.MaxNameLength);

			var views = new[]
			{
				new SavedListView { SavedListViewId = 1, UserId = "me", Name = "b mine" },
				new SavedListView { SavedListViewId = 2, UserId = "other", Name = "z shared", IsShared = true },
				new SavedListView { SavedListViewId = 3, UserId = "other", Name = "a private" }
			};
			SavedListViewRules.Visible(views, "ME").Select(v => v.SavedListViewId).Should().Equal(2, 1);

			SavedListViewRules.CanDelete(views[0], "me", managesList: false).Should().BeTrue();
			SavedListViewRules.CanDelete(views[1], "me", managesList: false).Should().BeFalse();
			SavedListViewRules.CanDelete(views[1], "me", managesList: true).Should().BeTrue();
			SavedListViewRules.CanDelete(views[2], "me", managesList: true).Should().BeFalse("a manager never deletes another member's own view");
		}

		private static (SavedListViewsService Service, Mock<ISavedListViewsRepository> Repository) Views(List<SavedListView> existing)
		{
			var repository = new Mock<ISavedListViewsRepository>();
			repository.Setup(r => r.GetForListAsync(Dept, It.IsAny<string>(), SavedListKeys.Protocols)).ReturnsAsync(existing);
			repository.Setup(r => r.InsertAsync(It.IsAny<SavedListView>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SavedListView v, CancellationToken ct, bool f) => { v.SavedListViewId = 77; return v; });
			repository.Setup(r => r.DeleteViewAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
			return (new SavedListViewsService(repository.Object), repository);
		}

		[Test]
		public async Task saving_a_view_checks_name_filters_sharing_and_limits()
		{
			var (service, repository) = Views(new List<SavedListView>());

			(await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, " ", "q=a", false, false)).Error.Should().Be(SavedListViewErrors.NameRequired);
			(await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "x", "page=2", false, false)).Error.Should().Be(SavedListViewErrors.NothingToSave);
			(await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "x", "q=a", true, false)).Error.Should().Be(SavedListViewErrors.NotAllowedToShare);
			(await service.SaveAsync(Dept, "me", "records", "x", "q=a", false, false)).Error.Should().Be(SavedListViewErrors.UnknownList);

			var saved = await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "Overdue", "?review=overdue&x=1", true, true);
			saved.Error.Should().Be(SavedListViewErrors.None);
			saved.View.Should().Match<SavedListView>(v => v.QueryString == "review=overdue" && v.IsShared && v.UserId == "me" && v.DepartmentId == Dept);
			repository.Verify(r => r.InsertAsync(It.IsAny<SavedListView>(), CancellationToken.None, It.IsAny<bool>()), Times.Once);

			var full = Enumerable.Range(1, SavedListViewRules.MaxPerMember).Select(i => new SavedListView { SavedListViewId = i, UserId = "me", Name = "v" + i }).ToList();
			(await Views(full).Service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "one more", "q=a", false, false)).Error.Should().Be(SavedListViewErrors.TooMany);
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task a_view_can_be_replaced_at_the_limit_but_not_added(bool shared)
		{
			var limit = shared ? SavedListViewRules.MaxSharedPerList : SavedListViewRules.MaxPerMember;
			// The shared limit counts every manager's views; only the first of them is this member's.
			var full = Enumerable.Range(1, limit).Select(i => new SavedListView { SavedListViewId = i, UserId = shared && i > 1 ? "boss" : "me", Name = "v" + i, IsShared = shared }).ToList();
			var (service, repository) = Views(full);

			(await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "V1", "q=new", shared, true)).Error.Should().Be(SavedListViewErrors.None);
			repository.Verify(r => r.DeleteViewAsync(Dept, 1, It.IsAny<CancellationToken>()), Times.Once);
			repository.Verify(r => r.InsertAsync(It.Is<SavedListView>(v => v.QueryString == "q=new"), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);

			(await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "one more", "q=new", shared, true)).Error.Should().Be(SavedListViewErrors.TooMany);
			repository.Verify(r => r.DeleteViewAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once, "a refused save removes nothing");
		}

		[Test]
		public async Task saving_under_a_used_name_replaces_that_view_and_delete_respects_ownership()
		{
			var existing = new List<SavedListView>
			{
				new SavedListView { SavedListViewId = 5, UserId = "me", Name = "Draft work", QueryString = "status=draft" },
				new SavedListView { SavedListViewId = 6, UserId = "boss", Name = "Shared", QueryString = "status=review", IsShared = true }
			};
			var (service, repository) = Views(existing);

			await service.SaveAsync(Dept, "me", SavedListKeys.Protocols, "draft WORK", "status=draft&kind=2", false, false);
			repository.Verify(r => r.DeleteViewAsync(Dept, 5, It.IsAny<CancellationToken>()), Times.Once);

			(await service.DeleteAsync(Dept, "me", SavedListKeys.Protocols, 6, managesList: false)).Should().BeFalse();
			(await service.DeleteAsync(Dept, "me", SavedListKeys.Protocols, 6, managesList: true)).Should().BeTrue();
			(await service.DeleteAsync(Dept, "me", SavedListKeys.Protocols, 404, managesList: true)).Should().BeFalse();
		}

		#endregion §18.2: saved views
	}
}
