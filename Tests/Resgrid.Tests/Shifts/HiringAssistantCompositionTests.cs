using System;
using System.Linq;
using System.Reflection;
using Autofac;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Autofac composition for the Workforce Pro SM6 Hiring Assistant: the ranking-list service, its seniority and worked-hours sources, the
	/// metrics service, the vacancy service that reaches the lists through Lazy&lt;&gt;, and the SM6 repositories. A missing registration or
	/// a construction cycle must fail here (including when a Lazy is first used), not at app or worker start.
	/// </summary>
	[TestFixture]
	public class HiringAssistantCompositionTests : TestBase
	{
		private static readonly Type[] HiringTypes =
		{
			typeof(ICallbackListService), typeof(IHiringMetricsService), typeof(ICallbackSenioritySource), typeof(ICallbackHoursSource), typeof(IVacancyService),
			typeof(ICallbackListsRepository), typeof(ICallbackListMembersRepository), typeof(ICallbackListChargesRepository),
			typeof(ICallbackChargeChainCheckpointsRepository), typeof(ICallbackListSnapshotsRepository), typeof(IRankWeightsRepository)
		};

		[Test]
		public void Hiring_services_and_repositories_resolve_and_their_lazy_dependencies_activate()
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();

			foreach (var type in HiringTypes)
			{
				var service = scope.Resolve(type);
				service.Should().NotBeNull(type.Name);

				// Force every Lazy<T> field the implementation holds: a cycle or missing registration shows up only here.
				foreach (var field in service.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
					         .Where(f => f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(Lazy<>)))
				{
					var lazy = field.GetValue(service);
					if (lazy == null)
						continue;
					field.FieldType.GetProperty("Value").GetValue(lazy).Should().NotBeNull($"{type.Name}.{field.Name}");
				}
			}

			scope.Resolve<ICallbackListService>().Should().BeOfType<CallbackListService>();
			scope.Resolve<ICallbackSenioritySource>().Should().BeOfType<SeniorityOrderCallbackSenioritySource>("SM6 lists read SM8's seniority order");
		}
	}
}
