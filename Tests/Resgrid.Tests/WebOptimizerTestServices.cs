using System;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using WebOptimizer;

namespace Resgrid.Tests
{
	/// <summary>
	/// WebOptimizer for an in-process MVC harness. <c>WebOptimizer.Asset.GenerateCacheKey</c> builds its
	/// <c>FileVersionProvider</c> on first use and keeps it in a static field for the rest of the process, holding the
	/// first host's <c>IMemoryCache</c> and web-root file provider. Production has one host per process; the test run builds
	/// dozens. Once the first host that rendered a pipeline asset (a <c>&lt;link href="~/....css"&gt;</c> or
	/// <c>&lt;script src="~/....js"&gt;</c> the default pipeline minifies) is disposed, every later harness that renders one
	/// fails with <c>ObjectDisposedException</c> on <c>MemoryCache</c>, so the result depended on fixture order. Clearing
	/// the field before each host is built makes that host create its own provider.
	/// </summary>
	internal static class WebOptimizerTestServices
	{
		public static IServiceCollection AddWebOptimizerForTests(this IServiceCollection services)
		{
			ResetFileVersionProvider();
			return services.AddWebOptimizer();
		}

		/// <summary>The same with the caller's own pipeline in place of the default one.</summary>
		public static IServiceCollection AddWebOptimizerForTests(this IServiceCollection services, Action<IAssetPipeline> assetPipeline)
		{
			ResetFileVersionProvider();
			return services.AddWebOptimizer(assetPipeline);
		}

		internal static void ResetFileVersionProvider()
		{
			var field = typeof(IAsset).Assembly.GetType("WebOptimizer.Asset", throwOnError: true)
				.GetField("_fileVersionProvider", BindingFlags.Static | BindingFlags.NonPublic)
				?? throw new InvalidOperationException("WebOptimizer.Asset no longer has the static _fileVersionProvider field. Re-check how this WebOptimizer version caches file versions and update AddWebOptimizerForTests.");
			field.SetValue(null, null);
		}
	}
}
