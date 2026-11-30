using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.AuditLogs;
using Resgrid.Repositories.DataRepository.Servers.SqlServer; // PostgreSqlConfiguration lives in this namespace too

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #596 review (CR45): the audit export pages one snapshot (AuditLogId up to the highest id when it started) in a total order (LoggedOn DESC,
	/// AuditLogId DESC), on both dialects, with the same filters as the live pages.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class Pr596ForkCAuditLogQueryTests
	{
		private DatabaseTypes _previous;

		[SetUp]
		public void SetUp() => _previous = DataConfig.DatabaseType;

		[TearDown]
		public void TearDown() => DataConfig.DatabaseType = _previous;

		[Test]
		public void Sql_server_snapshot_pages_are_bounded_and_totally_ordered()
		{
			DataConfig.DatabaseType = DatabaseTypes.SqlServer;
			SqlConfiguration sql = new SqlServerConfiguration();

			var all = new SelectAuditLogsForDepartmentAsOfPagedQuery(sql).GetQuery();
			var typed = new SelectAuditLogsForDepartmentByTypeAsOfPagedQuery(sql).GetQuery();

			foreach (var query in new[] { all, typed })
			{
				query.Should().Contain("[DepartmentId] = @DepartmentId").And.Contain("[AuditLogId] <= @MaxAuditLogId")
					.And.Contain("[LoggedOn] >= @StartDate").And.Contain("[LoggedOn] < @EndDate")
					.And.Contain("ORDER BY [LoggedOn] DESC, [AuditLogId] DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY");
			}
			typed.Should().Contain("[LogType] = @LogType");
			all.Should().NotContain("LogType");
			new SelectMaxAuditLogIdQuery(sql).GetQuery().Should().Contain("SELECT MAX([AuditLogId]) FROM").And.Contain("[AuditLogs]");
		}

		[Test]
		public void Postgres_snapshot_pages_are_bounded_and_totally_ordered()
		{
			DataConfig.DatabaseType = DatabaseTypes.Postgres;
			SqlConfiguration sql = new PostgreSqlConfiguration();

			var all = new SelectAuditLogsForDepartmentAsOfPagedQuery(sql).GetQuery();
			var typed = new SelectAuditLogsForDepartmentByTypeAsOfPagedQuery(sql).GetQuery();

			foreach (var query in new[] { all, typed })
			{
				query.Should().Contain(".auditlogs WHERE departmentid = @DepartmentId").And.Contain("auditlogid <= @MaxAuditLogId")
					.And.Contain("loggedon >= @StartDate").And.Contain("loggedon < @EndDate")
					.And.Contain("ORDER BY loggedon DESC, auditlogid DESC LIMIT @PageSize OFFSET @Offset");
			}
			typed.Should().Contain("logtype = @LogType");
			new SelectMaxAuditLogIdQuery(sql).GetQuery().Should().Contain("SELECT MAX(auditlogid) FROM").And.Contain(".auditlogs");
		}
	}
}
