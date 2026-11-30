using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository.Queries.AuditLogs
{
	/// <summary>
	/// One page of the department's audit rows in a time window as of a snapshot (AuditLogId at most MaxAuditLogId, the highest id when the
	/// export started), newest first with the id breaking ties. The audit export pages through it: rows written after the snapshot never shift
	/// a later page, and the total order keeps rows with the same LoggedOn on one side of a page boundary.
	/// </summary>
	public class SelectAuditLogsForDepartmentAsOfPagedQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public SelectAuditLogsForDepartmentAsOfPagedQuery(SqlConfiguration sqlConfiguration) => _sqlConfiguration = sqlConfiguration;

		public string GetQuery()
		{
			var p = _sqlConfiguration.ParameterNotation;
			if (DataConfig.DatabaseType == DatabaseTypes.Postgres)
				return $"SELECT * FROM {_sqlConfiguration.SchemaName}.auditlogs WHERE departmentid = {p}DepartmentId AND auditlogid <= {p}MaxAuditLogId AND loggedon >= {p}StartDate AND loggedon < {p}EndDate ORDER BY loggedon DESC, auditlogid DESC LIMIT {p}PageSize OFFSET {p}Offset";

			return $"SELECT * FROM {_sqlConfiguration.SchemaName}.[AuditLogs] WHERE [DepartmentId] = {p}DepartmentId AND [AuditLogId] <= {p}MaxAuditLogId AND [LoggedOn] >= {p}StartDate AND [LoggedOn] < {p}EndDate ORDER BY [LoggedOn] DESC, [AuditLogId] DESC OFFSET {p}Offset ROWS FETCH NEXT {p}PageSize ROWS ONLY";
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity => GetQuery();
	}

	/// <summary><see cref="SelectAuditLogsForDepartmentAsOfPagedQuery"/> for one audit log type.</summary>
	public class SelectAuditLogsForDepartmentByTypeAsOfPagedQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public SelectAuditLogsForDepartmentByTypeAsOfPagedQuery(SqlConfiguration sqlConfiguration) => _sqlConfiguration = sqlConfiguration;

		public string GetQuery()
		{
			var p = _sqlConfiguration.ParameterNotation;
			if (DataConfig.DatabaseType == DatabaseTypes.Postgres)
				return $"SELECT * FROM {_sqlConfiguration.SchemaName}.auditlogs WHERE departmentid = {p}DepartmentId AND logtype = {p}LogType AND auditlogid <= {p}MaxAuditLogId AND loggedon >= {p}StartDate AND loggedon < {p}EndDate ORDER BY loggedon DESC, auditlogid DESC LIMIT {p}PageSize OFFSET {p}Offset";

			return $"SELECT * FROM {_sqlConfiguration.SchemaName}.[AuditLogs] WHERE [DepartmentId] = {p}DepartmentId AND [LogType] = {p}LogType AND [AuditLogId] <= {p}MaxAuditLogId AND [LoggedOn] >= {p}StartDate AND [LoggedOn] < {p}EndDate ORDER BY [LoggedOn] DESC, [AuditLogId] DESC OFFSET {p}Offset ROWS FETCH NEXT {p}PageSize ROWS ONLY";
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity => GetQuery();
	}

	/// <summary>The highest AuditLogId stored (null when there is none): the snapshot an audit export pages up to.</summary>
	public class SelectMaxAuditLogIdQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public SelectMaxAuditLogIdQuery(SqlConfiguration sqlConfiguration) => _sqlConfiguration = sqlConfiguration;

		public string GetQuery()
		{
			if (DataConfig.DatabaseType == DatabaseTypes.Postgres)
				return $"SELECT MAX(auditlogid) FROM {_sqlConfiguration.SchemaName}.auditlogs";

			return $"SELECT MAX([AuditLogId]) FROM {_sqlConfiguration.SchemaName}.[AuditLogs]";
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity => GetQuery();
	}
}
