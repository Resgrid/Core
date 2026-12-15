using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using CommonServiceLocator;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Queries.UnitTracking;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// QueryList is registered alongside SqlConfiguration in every Autofac DataModule, so resolving
	/// IQueryFactory inside a container scope must never depend on the global ServiceLocator having
	/// been wired by Startup.Configure. Earlier, hosted services that started before Configure (the
	/// Protected Data Broker's migration sweep in 4.1071.0) and hosts that never set ServiceLocator
	/// (TrackerGateway) received an empty QueryList and failed with "Query ...SelectAllQuery not found."
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class QueryListTests
	{
		private IServiceLocator _previousLocator;
		private DatabaseTypes _previousDatabaseType;
		private string _previousQueryPrefix;

		[SetUp]
		public void SetUp()
		{
			_previousLocator = ServiceLocator.IsLocationProviderSet ? ServiceLocator.Current : null;
			_previousDatabaseType = DataConfig.DatabaseType;
			_previousQueryPrefix = DataConfig.QueryPrefix;
			DataConfig.QueryPrefix = string.Empty;
		}

		[TearDown]
		public void TearDown()
		{
			var previous = _previousLocator;
			ServiceLocator.SetLocatorProvider(previous == null ? null : () => previous);
			DataConfig.DatabaseType = _previousDatabaseType;
			DataConfig.QueryPrefix = _previousQueryPrefix;
		}

		[TestCase(DatabaseTypes.SqlServer, " SELECT * FROM [dbo].DepartmentDataProtectionPolicies")]
		[TestCase(DatabaseTypes.Postgres, " select * from public.DepartmentDataProtectionPolicies")]
		public void DataModule_ResolvesSelectAllQuery_WhenServiceLocatorIsNotConfigured(DatabaseTypes databaseType, string expectedSql)
		{
			ServiceLocator.SetLocatorProvider(null);
			DataConfig.DatabaseType = databaseType;

			var builder = new ContainerBuilder();
			builder.RegisterModule(new DataModule());

			using var container = builder.Build();
			using var scope = container.BeginLifetimeScope();

			var queryFactory = scope.Resolve<IQueryFactory>();
			var sql = queryFactory.GetQuery<SelectAllQuery, DepartmentDataProtectionPolicy>();

			sql.Should().Be(expectedSql);
		}

		[TestCase(typeof(DataModule))]
		[TestCase(typeof(ApiDataModule))]
		[TestCase(typeof(NonWebDataModule))]
		[TestCase(typeof(TestingDataModule))]
		public void AllDataModules_ResolveSelectAllQuery_WhenServiceLocatorIsNotConfigured(Type moduleType)
		{
			ServiceLocator.SetLocatorProvider(null);
			DataConfig.DatabaseType = DatabaseTypes.Postgres;

			var builder = new ContainerBuilder();
			builder.RegisterModule((Autofac.Core.IModule)Activator.CreateInstance(moduleType));

			using var container = builder.Build();
			using var scope = container.BeginLifetimeScope();

			var sql = scope.Resolve<IQueryFactory>().GetQuery<SelectAllQuery, DepartmentDataProtectionPolicy>();

			sql.Should().Be(" select * from public.DepartmentDataProtectionPolicies");
		}

		[Test]
		public void QueryList_ResolvesDependenciesFromItsOwnScope_WithoutCallingServiceLocator()
		{
			var strictLocator = new Mock<IServiceLocator>(MockBehavior.Strict);
			ServiceLocator.SetLocatorProvider(() => strictLocator.Object);
			DataConfig.DatabaseType = DatabaseTypes.Postgres;

			var builder = new ContainerBuilder();
			builder.RegisterModule(new DataModule());

			using var container = builder.Build();
			using var scope = container.BeginLifetimeScope();

			var queryFactory = scope.Resolve<IQueryFactory>();
			var sql = queryFactory.GetQuery<SelectAllQuery, DepartmentDataProtectionPolicy>();

			sql.Should().Be(" select * from public.DepartmentDataProtectionPolicies");
			strictLocator.VerifyNoOtherCalls();
		}

		[Test]
		public void QueryList_RegistersEveryConcreteQueryInDataRepository_WithoutServiceLocator()
		{
			ServiceLocator.SetLocatorProvider(null);
			DataConfig.DatabaseType = DatabaseTypes.Postgres;

			var expectedQueryTypes = typeof(QueryList).Assembly.ExportedTypes
				.Where(t => !t.IsAbstract && typeof(IQuery).IsAssignableFrom(t))
				.ToArray();

			var builder = new ContainerBuilder();
			builder.RegisterModule(new DataModule());

			using var container = builder.Build();
			using var scope = container.BeginLifetimeScope();

			var queries = scope.Resolve<IQueryList>().RetrieveQueryList();

			queries.Should().ContainKey(typeof(SelectAllQuery));
			queries.Should().ContainKey(typeof(SelectByIdQuery));
			queries.Should().ContainKey(typeof(InsertQuery));
			queries.Should().ContainKey(typeof(UpdateQuery));
			queries.Should().ContainKey(typeof(DeleteQuery));
			queries.Should().ContainKey(typeof(SelectUnitTrackingDeviceByProtocolIdentifierQuery));
			queries.Keys.Should().Contain(expectedQueryTypes);
			queries.Values.Should().OnlyContain(q => q != null);
		}

		[Test]
		public async Task QueryList_RetrieveQueryList_ReturnsCompleteDictionaryUnderConcurrentCalls()
		{
			ServiceLocator.SetLocatorProvider(null);
			DataConfig.DatabaseType = DatabaseTypes.Postgres;

			var expectedCount = typeof(QueryList).Assembly.ExportedTypes
				.Count(t => !t.IsAbstract && typeof(IQuery).IsAssignableFrom(t));

			var builder = new ContainerBuilder();
			builder.RegisterModule(new DataModule());

			using var container = builder.Build();
			using var scope = container.BeginLifetimeScope();

			var queryList = scope.Resolve<IQueryList>();
			const int workers = 8;
			using var gate = new Barrier(workers);

			var results = new ConcurrentBag<ConcurrentDictionary<Type, IQuery>>();
			var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
			{
				gate.SignalAndWait();
				var map = queryList.RetrieveQueryList();
				map.Should().ContainKey(typeof(SelectAllQuery));
				map.Count.Should().BeGreaterThanOrEqualTo(expectedCount);
				results.Add(map);
			})).ToArray();

			await Task.WhenAll(tasks);

			results.Should().HaveCount(workers);
		}
	}
}
