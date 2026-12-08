using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using WebOptimizer;

namespace Resgrid.Tests.Web
{
	[TestFixture, NonParallelizable]
	public class WebOptimizerTestServicesTests
	{
		[Test]
		public async Task Each_harness_host_builds_its_own_file_version_cache()
		{
			// Two hosts in turn, like two render fixtures in one test run. WebOptimizer keeps the file version provider it
			// builds first in a static field, so without the reset the second host read the first host's disposed MemoryCache.
			for (var i = 0; i < 2; i++)
			{
				var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(RepositoryRoot(), "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
				builder.Logging.ClearProviders();
				builder.Services.AddWebOptimizerForTests();
				await using var app = builder.Build();

				app.Services.GetRequiredService<IAssetPipeline>().TryGetAssetFromRoute("/css/workspace.css", out var asset).Should().BeTrue();
				asset.GenerateCacheKey(new DefaultHttpContext { RequestServices = app.Services }).Should().NotBeNullOrEmpty($"host {i + 1} renders a pipeline asset");
			}
		}

		[Test]
		public void Test_harnesses_register_WebOptimizer_through_the_test_helper()
		{
			var testsRoot = Path.Combine(RepositoryRoot(), "Tests", "Resgrid.Tests");
			var direct = Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
				.Where(p => !p.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s == "bin" || s == "obj"))
				.Where(p => Path.GetFileName(p) is not ("WebOptimizerTestServices.cs" or "WebOptimizerTestServicesTests.cs"))
				.Where(p => File.ReadAllText(p).Contains(".AddWebOptimizer("))
				.Select(p => Path.GetRelativePath(testsRoot, p))
				.ToList();

			direct.Should().BeEmpty("a harness that calls AddWebOptimizer directly inherits an earlier host's disposed MemoryCache and fails depending on fixture order; use AddWebOptimizerForTests");
		}

		private static string RepositoryRoot()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			return root!.FullName;
		}
	}
}
