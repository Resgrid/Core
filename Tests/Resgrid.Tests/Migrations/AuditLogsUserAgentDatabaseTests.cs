using System;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Providers.Migrations.Migrations;

namespace Resgrid.Tests.Migrations
{
	/// <summary>
	/// M0505 against a real SQL Server: AuditLogs.UserAgent shaped as M0017 left it (nvarchar(255) NULL, with the optimizer's
	/// auto-created statistics the hosted table carries) widens to nvarchar(1024), stays nullable, keeps its rows, and then
	/// takes the long user agent that SQL error 2628 used to reject. PostgreSQL has nothing to test: the column is citext.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class AuditLogsUserAgentDatabaseTests
	{
		[Test]
		public async Task Widens_UserAgent_keeps_rows_and_nullability()
		{
			var server = Environment.GetEnvironmentVariable("RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(server))
				Assert.Ignore("Set the isolated database test connection.");

			var database = "auditlogs_useragent_" + Guid.NewGuid().ToString("N");
			await using (var master = new SqlConnection(server))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			var connection = new SqlConnectionStringBuilder(server) { InitialCatalog = database, Pooling = false }.ConnectionString;
			var stored = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36 en-US,en;q=0.9";
			var tooLongBefore = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Mobile Safari/537.36 "
				+ "en-US,en;q=0.9,es-US;q=0.8,es;q=0.7,fr-CA;q=0.6,fr;q=0.5,de-DE;q=0.4,de;q=0.3,pt-BR;q=0.2,pt;q=0.1,it-IT;q=0.1,ja-JP;q=0.1,zh-CN;q=0.1,nl-NL;q=0.1,pl-PL;q=0.1";

			try
			{
				await using (var db = new SqlConnection(connection))
				{
					await db.ExecuteAsync(@"CREATE TABLE [AuditLogs] ([AuditLogId] int IDENTITY(1,1) PRIMARY KEY, [DepartmentId] int NOT NULL,
						[UserAgent] nvarchar(255) NULL);");
					await db.ExecuteAsync("INSERT INTO [AuditLogs] ([DepartmentId], [UserAgent]) VALUES (1, @stored), (1, NULL);", new { stored });
					// A predicate on the column makes the optimizer auto-create statistics on it, as the hosted table has (_WA_Sys_...).
					await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM [AuditLogs] WHERE [UserAgent] = N'x';");

					tooLongBefore.Length.Should().BeGreaterThan(255);
					Func<Task> overflow = () => db.ExecuteAsync("INSERT INTO [AuditLogs] ([DepartmentId], [UserAgent]) VALUES (1, @tooLongBefore);",
						new { tooLongBefore });
					await overflow.Should().ThrowAsync<SqlException>("the fixture must reproduce error 2628 before M0505");
				}

				var source = new Mock<IMigrationSource>();
				source.Setup(s => s.GetMigrations()).Returns(new IMigration[] { new M0505_WidenAuditLogsUserAgent() });
				using var provider = new ServiceCollection().AddFluentMigratorCore()
					.ConfigureRunner(r => r.AddSqlServer().WithGlobalConnectionString(connection))
					.AddSingleton(source.Object)
					.BuildServiceProvider();
				using (var scope = provider.CreateScope())
					scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

				await using (var db = new SqlConnection(connection))
				{
					var column = await db.QuerySingleAsync<(string DataType, int Length, string Nullable)>(@"
						SELECT DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS
						WHERE TABLE_NAME = 'AuditLogs' AND COLUMN_NAME = 'UserAgent'");
					column.DataType.Should().Be("nvarchar");
					column.Length.Should().Be(AuditLog.UserAgentMaxLength);
					column.Nullable.Should().Be("YES");

					(await db.QueryAsync<string>("SELECT [UserAgent] FROM [AuditLogs] ORDER BY [AuditLogId]"))
						.Should().Equal(stored, null);

					await db.ExecuteAsync("INSERT INTO [AuditLogs] ([DepartmentId], [UserAgent]) VALUES (1, @tooLongBefore);", new { tooLongBefore });
					(await db.ExecuteScalarAsync<string>("SELECT TOP 1 [UserAgent] FROM [AuditLogs] ORDER BY [AuditLogId] DESC"))
						.Should().Be(tooLongBefore);
				}
			}
			finally
			{
				SqlConnection.ClearAllPools();
				await using var master = new SqlConnection(server);
				await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
			}
		}
	}
}
