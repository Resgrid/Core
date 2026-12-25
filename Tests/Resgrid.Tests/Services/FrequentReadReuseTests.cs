using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Tests.Services
{
	namespace AuthorizationServiceTests
	{
		/// <summary>One matrix read answers a whole list; a matrix that is not there yet is asked for again.</summary>
		[TestFixture]
		public class when_a_list_checks_many_rows_against_the_visibility_matrix : with_the_authorization_service
		{
			[Test]
			public async Task the_matrix_is_read_once()
			{
				const int departmentId = 501;
				var targets = Enumerable.Range(1, 20).Select(i => "person-" + i).ToList();
				_cacheProviderMock.Setup(c => c.GetAsync<VisibilityPayloadUsers>(It.Is<string>(k => k.Contains("501"))))
					.ReturnsAsync(() => new VisibilityPayloadUsers
					{
						GeneratedOn = DateTime.UtcNow,
						Users = targets.ToDictionary(t => t, t => t == "person-7" ? new List<string>() : new List<string> { "viewer" })
					});

				var visible = new List<string>();
				foreach (var target in targets)
				{
					if (await _authorizationService.CanUserViewPersonViaMatrixAsync(target, "viewer", departmentId))
						visible.Add(target);
				}

				visible.Should().Equal(targets.Where(t => t != "person-7"));
				_cacheProviderMock.Verify(c => c.GetAsync<VisibilityPayloadUsers>(It.Is<string>(k => k.Contains("501"))), Times.Once);
			}

			[Test]
			public async Task a_missing_matrix_is_not_remembered()
			{
				const int departmentId = 502;
				VisibilityPayloadUsers cached = null;
				_cacheProviderMock.Setup(c => c.GetAsync<VisibilityPayloadUsers>(It.Is<string>(k => k.Contains("502")))).ReturnsAsync(() => cached);

				// No permission row: the live answer is yes for everyone.
				(await _authorizationService.CanUserViewPersonViaMatrixAsync("person", "viewer", departmentId)).Should().BeTrue();

				cached = new VisibilityPayloadUsers { GeneratedOn = DateTime.UtcNow, Users = new Dictionary<string, List<string>> { ["person"] = new List<string>() } };

				(await _authorizationService.CanUserViewPersonViaMatrixAsync("person", "viewer", departmentId)).Should().BeFalse("the matrix that arrived since is used at once");
			}
		}
	}

	/// <summary>
	/// Reads one page or list used to repeat for every row or menu entry are made once, and the copies that are kept give way
	/// where the value changes.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class FrequentReadReuseTests
	{
		private const int DepartmentId = 7;

		private bool _cacheEnabled, _flagsEnabled, _useCatalog;
		private string _mode;

		[SetUp]
		public void SetUp()
		{
			_cacheEnabled = SystemBehaviorConfig.CacheEnabled;
			_flagsEnabled = FeatureFlagsConfig.FeatureFlagsEnabled;
			_useCatalog = ReleaseNotesConfig.UseCatalog;
			_mode = ReleaseNotesConfig.Mode;
			SystemBehaviorConfig.CacheEnabled = false;
			FeatureFlagsConfig.FeatureFlagsEnabled = true;
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.CacheEnabled = _cacheEnabled;
			FeatureFlagsConfig.FeatureFlagsEnabled = _flagsEnabled;
			ReleaseNotesConfig.UseCatalog = _useCatalog;
			ReleaseNotesConfig.Mode = _mode;
		}

		/// <summary>Two flags in a store that hands out new rows on every read.</summary>
		private static (FeatureToggleService Service, Mock<IFeatureFlagRepository> Flags, Dictionary<int, bool> Stored) Flags()
		{
			var stored = new Dictionary<int, bool> { [1] = true, [2] = false };
			var flags = new Mock<IFeatureFlagRepository>();
			flags.Setup(f => f.GetAllAsync()).ReturnsAsync(() => stored.Select(s => new FeatureFlag { FeatureFlagId = s.Key, FlagKey = "Tests.Flag" + s.Key, IsEnabledGlobally = s.Value }).ToList());
			flags.Setup(f => f.SaveOrUpdateAsync(It.IsAny<FeatureFlag>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((FeatureFlag flag, CancellationToken _, bool _) => { stored[flag.FeatureFlagId] = flag.IsEnabledGlobally; return flag; });

			return (new FeatureToggleService(flags.Object, Mock.Of<IFeatureFlagOverrideRepository>(), Mock.Of<IFeatureFlagTargetingRuleRepository>(),
				Mock.Of<IFeatureFlagPrerequisiteRepository>(), Mock.Of<IFeatureFlagUsageRepository>(), Mock.Of<ICacheProvider>(), Mock.Of<IEventAggregator>(),
				Mock.Of<ISubscriptionsService>(), Mock.Of<IDepartmentsService>()), flags, stored);
		}

		[Test]
		public async Task A_page_asking_about_many_flags_reads_the_flag_list_once()
		{
			var (service, flags, _) = Flags();

			for (var i = 0; i < 10; i++)
			{
				(await service.IsEnabledAsync("Tests.Flag1", DepartmentId)).Should().BeTrue();
				(await service.IsEnabledAsync("Tests.Flag2", DepartmentId)).Should().BeFalse();
			}

			flags.Verify(f => f.GetAllAsync(), Times.Once);
		}

		[Test]
		public async Task A_fresh_flag_evaluation_does_not_use_the_held_list()
		{
			var (service, _, stored) = Flags();
			(await service.IsEnabledAsync("Tests.Flag1", DepartmentId)).Should().BeTrue();

			stored[1] = false;

			(await service.EvaluateFreshAsync("Tests.Flag1", DepartmentId)).IsEnabled.Should().BeFalse();
		}

		[Test]
		public async Task A_flag_change_drops_the_held_list()
		{
			var (service, _, _) = Flags();
			(await service.IsEnabledAsync("Tests.Flag2", DepartmentId)).Should().BeFalse();

			await service.SetGlobalEnabledAsync("Tests.Flag2", true, "admin");

			(await service.IsEnabledAsync("Tests.Flag2", DepartmentId)).Should().BeTrue();
		}

		/// <summary>A cache that keeps strings, as Redis would.</summary>
		private static (Mock<ICacheProvider> Provider, Dictionary<string, string> Entries) StringCache()
		{
			var entries = new Dictionary<string, string>();
			var cache = new Mock<ICacheProvider>();
			cache.Setup(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Func<Task<string>>>(), It.IsAny<TimeSpan>()))
				.Returns(async (string key, Func<Task<string>> load, TimeSpan _) => entries.TryGetValue(key, out var value) ? value : (entries[key] = await load()));
			cache.Setup(c => c.RemoveAsync(It.IsAny<string>())).ReturnsAsync((string key) => entries.Remove(key));
			return (cache, entries);
		}

		[Test]
		public async Task Requiring_two_factor_is_cached_and_applies_as_soon_as_it_is_saved_or_deleted()
		{
			SystemBehaviorConfig.CacheEnabled = true;
			DepartmentSetting stored = null;
			var settings = new Mock<IDepartmentSettingsRepository>();
			settings.Setup(r => r.GetDepartmentSettingByIdTypeAsync(DepartmentId, DepartmentSettingTypes.Require2FAForAdmins)).ReturnsAsync(() => stored);
			settings.Setup(r => r.SaveOrUpdateAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((DepartmentSetting setting, CancellationToken _, bool _) => stored = setting);
			settings.Setup(r => r.DeleteAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => { stored = null; return true; });
			var service = new DepartmentSettingsService(settings.Object, Mock.Of<IAddressService>(), Mock.Of<IGeoLocationProvider>(), StringCache().Provider.Object);

			(await service.GetRequire2FAForAdminsAsync(DepartmentId)).Should().Be(0);
			(await service.GetRequire2FAForAdminsAsync(DepartmentId)).Should().Be(0);
			settings.Verify(r => r.GetDepartmentSettingByIdTypeAsync(DepartmentId, DepartmentSettingTypes.Require2FAForAdmins), Times.Once, "every page asks");

			await service.SaveOrUpdateSettingAsync(DepartmentId, "2", DepartmentSettingTypes.Require2FAForAdmins);
			(await service.GetRequire2FAForAdminsAsync(DepartmentId)).Should().Be(2);

			await service.DeleteSettingAsync(DepartmentId, DepartmentSettingTypes.Require2FAForAdmins);
			(await service.GetRequire2FAForAdminsAsync(DepartmentId)).Should().Be(0);
		}

		[Test]
		public async Task The_release_catalog_is_fetched_once_until_its_generation_changes()
		{
			SystemBehaviorConfig.CacheEnabled = true;
			ReleaseNotesConfig.UseCatalog = true;
			ReleaseNotesConfig.Mode = "Author";
			var generation = 4;
			var repository = new Mock<IReleaseNotesRepository>();
			repository.Setup(r => r.GetGenerationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => generation);
			repository.Setup(r => r.ReadAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(() => new ReleaseNoteEdition(generation, []));
			var (cache, _) = StringCache();
			var service = new ReleaseNotesService(repository.Object, Mock.Of<IAcademyGuidanceStatesRepository>(), Mock.Of<IAcademyEntitlementService>(), cache.Object);

			await service.GetCurrentCoreReleaseAsync(default);
			await service.GetCurrentCoreReleaseAsync(default);
			cache.Verify(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Func<Task<string>>>(), It.IsAny<TimeSpan>()), Times.Once);

			generation = 5;
			await service.GetCurrentCoreReleaseAsync(default);
			repository.Verify(r => r.ReadAsync(false, It.IsAny<CancellationToken>()), Times.Exactly(2), "a new edition is read at once");
		}

		[Test]
		public async Task Only_the_pois_asked_for_are_read()
		{
			var pois = new Mock<IPoisRepository>();
			pois.Setup(p => p.GetByIdsAsync(DepartmentId, It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyCollection<int> ids, CancellationToken _) => ids.Select(id => new Poi { PoiId = id }).ToList());
			var mapping = new MappingService(Mock.Of<IPoiTypesRepository>(), pois.Object, null, null, new Lazy<ISearchProjectionService>(() => Mock.Of<ISearchProjectionService>()));

			(await mapping.GetPOIsByIdsAsync(DepartmentId, new int?[] { null, 0 })).Should().BeEmpty();
			(await mapping.GetPOIsByIdsAsync(DepartmentId, null)).Should().BeEmpty();
			pois.VerifyNoOtherCalls();

			(await mapping.GetPOIsByIdsAsync(DepartmentId, new int?[] { 5, null, 5, 9 })).Select(p => p.PoiId).Should().Equal(5, 9);
		}

		[Test]
		public async Task A_process_log_is_matched_on_its_exact_time()
		{
			var time = new DateTime(2026, 12, 23, 8, 0, 0);
			var logs = new Mock<IProcessLogRepository>();
			logs.Setup(l => l.GetByTypeAndSourcesAsync(ProcessLogTypes.ShiftDayStarting, It.Is<IEnumerable<int>>(ids => ids.Single() == 12), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new[] { new ProcessLog { ProcessLogId = 1, TargetRunTime = time.AddDays(-1) }, new ProcessLog { ProcessLogId = 2, TargetRunTime = time } });
			var service = new LogService(Mock.Of<ILogEntriesRepository>(), logs.Object);

			(await service.GetProcessLogForTypeTimeAsync(ProcessLogTypes.ShiftDayStarting, 12, time)).ProcessLogId.Should().Be(2);
			(await service.GetProcessLogForTypeTimeAsync(ProcessLogTypes.ShiftDayStarting, 12, time.AddHours(1))).Should().BeNull();
			logs.Verify(l => l.GetAllAsync(), Times.Never);
		}

		[Test]
		public async Task A_plans_runs_leave_out_another_departments()
		{
			var runs = new Mock<IRouteInstancesRepository>();
			runs.Setup(r => r.GetInstancesByRoutePlanIdAsync("plan")).ReturnsAsync(new[]
			{
				new RouteInstance { RouteInstanceId = "mine", RoutePlanId = "plan", DepartmentId = DepartmentId },
				new RouteInstance { RouteInstanceId = "theirs", RoutePlanId = "plan", DepartmentId = DepartmentId + 1 }
			});
			var service = new RouteService(null, null, null, runs.Object, null, null, null, null);

			(await service.GetInstancesForPlanAsync(DepartmentId, "plan")).Select(r => r.RouteInstanceId).Should().Equal("mine");
		}
	}
}
