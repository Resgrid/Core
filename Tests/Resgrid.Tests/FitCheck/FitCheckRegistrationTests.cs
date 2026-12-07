using System.Linq;
using Autofac;
using Autofac.Builder;
using Autofac.Core;
using Autofac.Core.Lifetime;
using Autofac.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Providers;
using Resgrid.Web.Services.ApplicationCore.FitCheck;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.ServicesCore;
#pragma warning disable CS0618 // Startup still takes the obsolete IHostingEnvironment.
using IHostingEnvironment = Microsoft.AspNetCore.Hosting.IHostingEnvironment;

namespace Resgrid.Tests.FitCheck
{
	/// <summary>The API host's own container registrations build the fit check controller's dependencies with the intended lifetimes.</summary>
	[TestFixture]
	public class FitCheckRegistrationTests
	{
		[Test]
		public void Api_startup_resolves_the_fit_check_controller_dependencies()
		{
			var environment = new Mock<IHostingEnvironment>();
			environment.SetupGet(e => e.ContentRootPath).Returns(TestContext.CurrentContext.TestDirectory);
			environment.SetupGet(e => e.EnvironmentName).Returns("Testing");

			// The order the host uses: framework services first (AutofacServiceProviderFactory), then Startup.ConfigureContainer.
			var services = new ServiceCollection().AddLogging().AddMemoryCache();
			services.AddHttpClient();
			var builder = new ContainerBuilder();
			builder.Populate(services);
			new Startup(environment.Object).ConfigureContainer(builder);
			// The real Redis provider would try to connect; the limiter only needs something registered as a singleton.
			builder.RegisterInstance(Mock.Of<ICacheProvider>()).As<ICacheProvider>();

			using var container = builder.Build(ContainerBuildOptions.IgnoreStartableComponents);
			using var first = container.BeginLifetimeScope();
			using var second = container.BeginLifetimeScope();

			// MVC activates controllers from the request scope's service provider.
			ActivatorUtilities.CreateInstance<FitCheckController>(new AutofacServiceProvider(first)).Should().NotBeNull();

			first.Resolve<FitCheckRateLimiter>().Should().BeSameAs(second.Resolve<FitCheckRateLimiter>());
			first.Resolve<FitCheckCatalogProvider>().Should().BeSameAs(second.Resolve<FitCheckCatalogProvider>());
			first.Resolve<FitCheckService>().Should().NotBeSameAs(second.Resolve<FitCheckService>());

			// Singletons hold their dependencies for the life of the process, so none of them may be per-scope.
			var registry = container.ComponentRegistry;
			foreach (var singleton in new[] { typeof(FitCheckRateLimiter), typeof(FitCheckCatalogProvider) })
			{
				registry.TryGetRegistration(new TypedService(singleton), out var registration).Should().BeTrue();
				registration.Lifetime.Should().BeOfType<RootScopeLifetime>();
				var scoped = singleton.GetConstructors().Single().GetParameters()
					.Where(p => registry.TryGetRegistration(new TypedService(p.ParameterType), out var dependency) && dependency.Lifetime is CurrentScopeLifetime)
					.Select(p => p.ParameterType.Name);
				scoped.Should().BeEmpty($"{singleton.Name} is a singleton");
			}
		}
	}
}
