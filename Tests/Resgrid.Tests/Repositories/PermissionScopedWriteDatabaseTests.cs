using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Permissions;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof (both engines, the migrated Permissions table) for the Permissions screen's column-scoped writes (PR #595):
	/// the action update leaves the roles, the roles update leaves the action, both set the group lock and the audit columns, and a
	/// department without a row of that type changes nothing (the service then saves the whole row). Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class PermissionScopedWriteDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "permission_scoped_";

		private DatabaseTypes _previousType;
		private string _previousConnection, _master, _connection, _database;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private PermissionsRepository Repository()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			foreach (var query in new[] { typeof(SelectPermissionByDepartmentTypeQuery), typeof(UpdatePermissionActionQuery), typeof(UpdatePermissionDataQuery) })
				queries[query] = (IQuery)Activator.CreateInstance(query, configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return new PermissionsRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
		}

		private ServiceProvider Runner() => new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
		{
			if (IsPostgres) r.AddPostgres11_0().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigrationPg).Assembly).For.All();
			else r.AddSqlServer().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigration).Assembly).For.All();
		}).BuildServiceProvider(false);

		[OneTimeSetUp]
		public async Task Migrate_an_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			if (IsPostgres) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			_previousType = DataConfig.DatabaseType;
			_previousConnection = DataConfig.CoreConnectionString;
			DataConfig.DatabaseType = type;

			_database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master))
				await master.ExecuteAsync("CREATE DATABASE " + _database);
			_connection = IsPostgres
				? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			DataConfig.CoreConnectionString = _connection;

			using (var runner = Runner())
			using (var scope = runner.CreateScope())
				scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

			await using var database = Connect(_connection);
			await database.OpenAsync();
			if (database is NpgsqlConnection postgres)
				await postgres.ReloadTypesAsync();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null) return;
			DataConfig.DatabaseType = _previousType;
			DataConfig.CoreConnectionString = _previousConnection;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? $"DROP DATABASE IF EXISTS {_database} WITH (FORCE)" : $"ALTER DATABASE {_database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {_database}");
		}

		private const string Manager = "6f0e2a1b-3c4d-4e5f-8a9b-0c1d2e3f5951";

		private string T(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";

		/// <summary>Inserts a row filling every other NOT NULL column without a default (the migrated Departments and AspNetUsers have many).</summary>
		private async Task InsertAsync(DbConnection database, string table, object values)
		{
			var row = values.GetType().GetProperties().ToDictionary(p => IsPostgres ? p.Name.ToLowerInvariant() : p.Name, p => p.GetValue(values), StringComparer.OrdinalIgnoreCase);
			var required = IsPostgres
				? await database.QueryAsync<(string Column, string Type)>(
					@"SELECT column_name, data_type FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @Table AND is_nullable = 'NO' AND column_default IS NULL AND is_identity = 'NO'",
					new { Table = table.ToLowerInvariant() })
				: await database.QueryAsync<(string Column, string Type)>(
					@"SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @Table AND IS_NULLABLE = 'NO' AND COLUMN_DEFAULT IS NULL
					  AND COLUMNPROPERTY(OBJECT_ID(TABLE_SCHEMA + '.' + TABLE_NAME), COLUMN_NAME, 'IsIdentity') = 0",
					new { Table = table });
			var parameters = new DynamicParameters();
			var expressions = new List<(string Column, string Value)>();
			foreach (var (column, value) in row)
			{
				parameters.Add(column, value);
				expressions.Add((column, "@" + column));
			}
			foreach (var (column, kind) in required.Where(r => !row.ContainsKey(r.Column)))
				expressions.Add((column, kind switch
				{
					"boolean" => "false",
					"bit" => "0",
					"smallint" or "integer" or "bigint" or "numeric" or "double precision" or "real" or "int" or "tinyint" or "decimal" or "float" or "money" => "0",
					"timestamp without time zone" or "timestamp with time zone" or "date" or "datetime" or "datetime2" or "datetimeoffset" or "smalldatetime" => IsPostgres ? "TIMESTAMP '2026-11-29'" : "'2026-11-29'",
					"json" or "jsonb" => "'{}'",
					"bytea" => "''::bytea",
					"varbinary" or "binary" or "image" => "0x00",
					"uuid" or "uniqueidentifier" => "'" + Guid.NewGuid() + "'",
					_ => "'" + Guid.NewGuid().ToString("N").Substring(0, 12) + "'"
				}));
			var quote = IsPostgres ? (Func<string, string>)(c => "\"" + c + "\"") : c => "[" + c + "]";
			await database.ExecuteAsync(
				$"INSERT INTO {T(table)} ({string.Join(", ", expressions.Select(e => quote(e.Column)))}) VALUES ({string.Join(", ", expressions.Select(e => e.Value))})",
				parameters);
		}

		private async Task<int> SeedAsync(PermissionTypes permissionType, int action, string data, bool lockToGroup)
		{
			await using var database = Connect(_connection);
			await database.OpenAsync();
			if (await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {T("AspNetUsers")} WHERE {T("Id")} = @Id", new { Id = Manager }) == 0)
				await InsertAsync(database, "AspNetUsers", new
				{
					Id = Manager, UserName = "Pat.Permissions", NormalizedUserName = "PAT.PERMISSIONS", Email = "pat@example.com", NormalizedEmail = "PAT@EXAMPLE.COM",
					EmailConfirmed = true, PhoneNumberConfirmed = false, TwoFactorEnabled = false, LockoutEnabled = false, AccessFailedCount = 0
				});
			var code = Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
			await InsertAsync(database, "Departments", new { Name = "Permissions " + code, Code = code, ManagingUserId = Manager, ShowWelcome = false });
			var departmentId = await database.ExecuteScalarAsync<int>($"SELECT {T("DepartmentId")} FROM {T("Departments")} WHERE {T("Code")} = @Code", new { Code = code });
			await database.ExecuteAsync(IsPostgres
				? "INSERT INTO permissions (departmentid, permissiontype, action, data, updatedby, updatedon, locktogroup) VALUES (@D, @T, @A, @Data, 'seed', @On, @L)"
				: "INSERT INTO Permissions (DepartmentId, PermissionType, Action, Data, UpdatedBy, UpdatedOn, LockToGroup) VALUES (@D, @T, @A, @Data, 'seed', @On, @L)",
				new { D = departmentId, T = (int)permissionType, A = action, Data = data, On = new DateTime(2026, 1, 1), L = lockToGroup });
			return departmentId;
		}

		[Test]
		public async Task Each_scoped_update_changes_only_its_own_column_and_the_lock()
		{
			var repository = Repository();
			var departmentId = await SeedAsync(PermissionTypes.CreateCall, (int)PermissionActions.DepartmentAdminsOnly, "3", false);
			var on = new DateTime(2026, 11, 29, 3, 0, 0);

			(await repository.UpdatePermissionDataAsync(departmentId, (int)PermissionTypes.CreateCall, "3,7", true, "roles-admin", on)).Should().Be(1);
			var afterRoles = await repository.GetPermissionByDepartmentTypeAsync(departmentId, (int)PermissionTypes.CreateCall);
			afterRoles.Action.Should().Be((int)PermissionActions.DepartmentAdminsOnly, "the roles write never touches the action");
			afterRoles.Data.Should().Be("3,7");
			afterRoles.LockToGroup.Should().BeTrue();
			afterRoles.UpdatedBy.Should().Be("roles-admin");

			(await repository.UpdatePermissionActionAsync(departmentId, (int)PermissionTypes.CreateCall, (int)PermissionActions.Everyone, false, "action-admin", on)).Should().Be(1);
			var afterAction = await repository.GetPermissionByDepartmentTypeAsync(departmentId, (int)PermissionTypes.CreateCall);
			afterAction.Action.Should().Be((int)PermissionActions.Everyone);
			afterAction.Data.Should().Be("3,7", "the action write never touches the roles");
			afterAction.LockToGroup.Should().BeFalse();
			afterAction.UpdatedBy.Should().Be("action-admin");
		}

		[Test]
		public async Task A_scoped_update_without_a_lock_keeps_the_stored_lock()
		{
			// PR #595: a save that did not post the lock wrote the lock it read, putting back one a concurrent save had just changed.
			var repository = Repository();
			var departmentId = await SeedAsync(PermissionTypes.DeleteCall, (int)PermissionActions.DepartmentAdminsAndSelectRoles, "4", true);
			var on = new DateTime(2026, 11, 29, 6, 0, 0);

			(await repository.UpdatePermissionActionAsync(departmentId, (int)PermissionTypes.DeleteCall, (int)PermissionActions.DepartmentAndGroupAdmins, null, "action-admin", on)).Should().Be(1);
			(await repository.UpdatePermissionDataAsync(departmentId, (int)PermissionTypes.DeleteCall, "4,5", null, "roles-admin", on)).Should().Be(1);
			var stored = await repository.GetPermissionByDepartmentTypeAsync(departmentId, (int)PermissionTypes.DeleteCall);
			stored.Action.Should().Be((int)PermissionActions.DepartmentAndGroupAdmins);
			stored.Data.Should().Be("4,5");
			stored.LockToGroup.Should().BeTrue("neither write carried a lock");

			(await repository.UpdatePermissionActionAsync(departmentId, (int)PermissionTypes.DeleteCall, (int)PermissionActions.DepartmentAndGroupAdmins, false, "action-admin", on)).Should().Be(1);
			(await repository.GetPermissionByDepartmentTypeAsync(departmentId, (int)PermissionTypes.DeleteCall)).LockToGroup.Should().BeFalse("an explicit lock is written");
		}

		[Test]
		public async Task A_department_without_a_row_of_the_type_changes_nothing()
		{
			var repository = Repository();
			var departmentId = await SeedAsync(PermissionTypes.CreateCall, (int)PermissionActions.Everyone, null, false);

			(await repository.UpdatePermissionActionAsync(departmentId, (int)PermissionTypes.AddPersonnel, (int)PermissionActions.Everyone, false, "u", DateTime.UtcNow)).Should().Be(0);
			(await repository.UpdatePermissionDataAsync(departmentId + 1, (int)PermissionTypes.CreateCall, "3", false, "u", DateTime.UtcNow)).Should().Be(0);
			(await repository.GetPermissionByDepartmentTypeAsync(departmentId, (int)PermissionTypes.AddPersonnel)).Should().BeNull();
		}
	}
}
