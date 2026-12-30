using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Web.Helpers;
using WebOptimizer;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// WebOptimizer 3.0.0 stores an asset's file list in an unlocked Dictionary on first use, so pages loading at once right
	/// after a start failed with "Operations that change non-concurrent collections must have exclusive access" (seen in QA
	/// on 2026-12-24), sometimes until the next restart. SynchronizedAssetPipeline lets one request do that first use.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class SynchronizedAssetPipelineTests
	{
		private const int Requests = 8;
		private string _contentRoot;

		[SetUp]
		public void SetUp()
		{
			_contentRoot = Path.Combine(Path.GetTempPath(), "rg-weboptimizer-" + Guid.NewGuid().ToString("N"));
			Write("js/app/page.js", "function add ( first , second ) {\n    // a comment\n    return first + second ;\n}\n");
			Write("css/one.css", "body {\n    color : #ffffff ;\n}\n");
			Write("css/two.css", "p {\n    margin : 0px ;\n}\n");
		}

		[TearDown]
		public void TearDown()
		{
			WebOptimizerTestServices.ResetFileVersionProvider();
			Directory.Delete(_contentRoot, recursive: true);
		}

		[TestCase("/js/app/page.js")]
		[TestCase("/css/bundle.css")]
		public async Task Only_one_request_expands_an_asset(string route)
		{
			await using var app = BuildApp();
			var files = HoldFileLookups(app);

			var keys = RequestTogether(app, route, out var errors);

			files.MostAtOnce.Should().Be(1, "two requests expanding the same asset both write its unlocked dictionary");
			errors.Should().BeEmpty();
			keys.Should().HaveCount(Requests).And.OnlyContain(k => k == keys.First());
		}

		[Test]
		public async Task Many_first_requests_at_once_never_fail()
		{
			await using var app = BuildApp();
			var files = HoldFileLookups(app);
			var allErrors = new ConcurrentBag<Exception>();

			// Every file is a new asset, so each round is another first use.
			for (var round = 0; round < 50; round++)
			{
				Write($"js/app/round{round}.js", "var a = 1;");
				files.Reset();
				RequestTogether(app, $"/js/app/round{round}.js", out var errors);
				foreach (var error in errors) allErrors.Add(error);
			}

			allErrors.Should().BeEmpty();
		}

		[Test]
		public void First_lookups_at_once_copy_the_assets_items_once()
		{
			// Copying them is unlocked: a second copy could run while a request that has the first wrapper expands the asset.
			var copies = 0;
			var asset = new Mock<IAsset>();
			asset.SetupGet(a => a.Items).Returns(() =>
			{
				Interlocked.Increment(ref copies);
				Thread.Sleep(50);
				return new Dictionary<string, object>();
			});
			var shared = asset.Object;
			var inner = new Mock<IAssetPipeline>();
			inner.Setup(p => p.TryGetAssetFromRoute("/js/a.js", out shared)).Returns(true);
			var pipeline = new SynchronizedAssetPipeline(inner.Object);
			var found = new ConcurrentBag<IAsset>();
			using var start = new Barrier(Requests);

			var threads = Enumerable.Range(0, Requests).Select(_ => new Thread(() =>
			{
				start.SignalAndWait();
				pipeline.TryGetAssetFromRoute("/js/a.js", out var wrapped);
				found.Add(wrapped);
			})).ToList();
			threads.ForEach(t => t.Start());
			threads.ForEach(t => t.Join());

			copies.Should().Be(1);
			found.Should().HaveCount(Requests).And.OnlyContain(a => ReferenceEquals(a, found.First()));
		}

		[Test]
		public async Task An_asset_that_failed_once_works_when_its_file_exists()
		{
			await using var app = BuildApp();
			var pipeline = app.Services.GetRequiredService<IAssetPipeline>();
			pipeline.TryGetAssetFromRoute("/js/app/late.js", out var asset).Should().BeTrue();

			asset.Invoking(a => a.GenerateCacheKey(Context(app))).Should().Throw<FileNotFoundException>();
			Write("js/app/late.js", "var late = 1;");

			asset.GenerateCacheKey(Context(app)).Should().NotBeNullOrEmpty();
		}

		[Test]
		public async Task Hashes_match_the_library_and_change_with_the_file()
		{
			string plain, synchronized, changed;
			await using (var app = BuildApp(synchronize: false)) plain = CacheKey(app, "/js/app/page.js");
			await using (var app = BuildApp()) synchronized = CacheKey(app, "/js/app/page.js");
			Write("js/app/page.js", "function add(a, b) { return b + a; }");
			await using (var app = BuildApp()) changed = CacheKey(app, "/js/app/page.js");

			synchronized.Should().Be(plain, "the wrapper must not change the cache-busting hash");
			changed.Should().NotBe(synchronized, "an edited file needs a new hash or browsers keep the old copy");
		}

		[Test]
		public async Task The_middleware_still_serves_minified_files_and_bundles()
		{
			await using var app = BuildApp();
			app.UseWebOptimizer();
			app.Run(context => { context.Response.StatusCode = 404; return Task.CompletedTask; });
			var pipeline = ((IApplicationBuilder)app).Build();

			var script = await Get(app, pipeline, "/js/app/page.js");
			script.Body.Should().NotContain("comment").And.Contain("function add(").And.NotContain("\n    ");
			script.ETag.Should().Be("\"" + CacheKey(app, "/js/app/page.js") + "\"", "the served file carries the hash the page asked for");

			var bundle = await Get(app, pipeline, "/css/bundle.css");
			bundle.Body.Should().Contain("body{color:#fff}").And.Contain("p{margin:0}");
		}

		[Test]
		public void The_website_registers_the_synchronized_pipeline()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var startup = File.ReadAllText(Path.Combine(root!.FullName, "Web", "Resgrid.Web", "Startup.cs"));

			startup.IndexOf("SynchronizeWebOptimizerAssets(services);", StringComparison.Ordinal)
				.Should().BeGreaterThan(startup.IndexOf("AddWebOptimizer(pipeline", StringComparison.Ordinal));
		}

		private WebApplication BuildApp(bool synchronize = true)
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _contentRoot, EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.Services.AddWebOptimizerForTests(pipeline =>
			{
				pipeline.MinifyJsFiles(ScriptMinificationSettings.Create(), "/js/app/**/*.js");
				pipeline.AddCssBundle("/css/bundle.css", "css/one.css", "css/two.css");
			});
			if (synchronize)
				builder.Services.SynchronizeWebOptimizerAssets();

			return builder.Build();
		}

		private static HoldingFileProvider HoldFileLookups(WebApplication app)
		{
			var environment = app.Services.GetRequiredService<IWebHostEnvironment>();
			var provider = new HoldingFileProvider(environment.WebRootFileProvider);
			environment.WebRootFileProvider = provider;
			return provider;
		}

		private static ConcurrentBag<string> RequestTogether(WebApplication app, string route, out ConcurrentBag<Exception> errors)
		{
			var pipeline = app.Services.GetRequiredService<IAssetPipeline>();
			// Created up front, so the requests share the asset as they do in every page after the first lookup.
			pipeline.TryGetAssetFromRoute(route, out _).Should().BeTrue();
			var keys = new ConcurrentBag<string>();
			var failures = new ConcurrentBag<Exception>();
			using var start = new Barrier(Requests);

			var threads = Enumerable.Range(0, Requests).Select(_ => new Thread(() =>
			{
				start.SignalAndWait();
				try
				{
					pipeline.TryGetAssetFromRoute(route, out var asset);
					keys.Add(asset.GenerateCacheKey(Context(app)));
				}
				catch (Exception ex)
				{
					failures.Add(ex);
				}
			})).ToList();
			threads.ForEach(t => t.Start());
			threads.ForEach(t => t.Join());

			errors = failures;
			return keys;
		}

		private static string CacheKey(WebApplication app, string route)
		{
			app.Services.GetRequiredService<IAssetPipeline>().TryGetAssetFromRoute(route, out var asset).Should().BeTrue();
			return asset.GenerateCacheKey(Context(app));
		}

		private static async Task<(string Body, string ETag)> Get(WebApplication app, RequestDelegate pipeline, string path)
		{
			using var scope = app.Services.CreateScope();
			using var body = new MemoryStream();
			var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
			context.Request.Method = "GET";
			context.Request.Path = path;
			context.Response.Body = body;

			await pipeline(context);

			context.Response.StatusCode.Should().Be(200);
			return (Encoding.UTF8.GetString(body.ToArray()), context.Response.Headers.ETag.ToString());
		}

		private static HttpContext Context(WebApplication app) => new DefaultHttpContext { RequestServices = app.Services };

		private void Write(string path, string content)
		{
			var file = Path.Combine(_contentRoot, "wwwroot", path);
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			File.WriteAllText(file, content);
		}

		/// <summary>
		/// Holds the first file lookup until a second request joins it (or a short wait passes), so requests that are able to
		/// expand the asset together always do, and leave together for the dictionary write.
		/// </summary>
		private sealed class HoldingFileProvider : IFileProvider
		{
			private readonly IFileProvider _inner;
			private int _inside;
			private int _arrived;
			private int _mostAtOnce;

			public HoldingFileProvider(IFileProvider inner) => _inner = inner;

			public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

			public void Reset() => Volatile.Write(ref _arrived, 0);

			public IFileInfo GetFileInfo(string subpath)
			{
				var inside = Interlocked.Increment(ref _inside);
				try
				{
					int most;
					while (inside > (most = Volatile.Read(ref _mostAtOnce)) && Interlocked.CompareExchange(ref _mostAtOnce, inside, most) != most) { }

					var file = _inner.GetFileInfo(subpath);
					if (Interlocked.Increment(ref _arrived) == 1)
						SpinWait.SpinUntil(() => Volatile.Read(ref _arrived) > 1, TimeSpan.FromMilliseconds(20));

					return file;
				}
				finally
				{
					Interlocked.Decrement(ref _inside);
				}
			}

			public IDirectoryContents GetDirectoryContents(string subpath) => _inner.GetDirectoryContents(subpath);

			public IChangeToken Watch(string filter) => _inner.Watch(filter);
		}
	}
}
