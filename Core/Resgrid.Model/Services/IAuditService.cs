using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	public interface IAuditService
	{
		Task<AuditLog> SaveAuditLogAsync(AuditLog auditLog, CancellationToken cancellationToken = default(CancellationToken));
		Task<List<AuditLog>> GetAllAuditLogsForDepartmentAsync(int departmentId);
		string GetAuditLogTypeString(AuditLogTypes logType);
		Task<AuditLog> GetAuditLogByIdAsync(int auditLogId);

		/// <summary>
		/// Gets a date-ranged, optionally type-filtered, paged set of audit logs for a department.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="startDate">Inclusive lower bound on LoggedOn (UTC).</param>
		/// <param name="endDate">Exclusive upper bound on LoggedOn (UTC).</param>
		/// <param name="logType">Optional LogType filter; when null all types are returned.</param>
		/// <param name="page">1-based page number.</param>
		/// <param name="pageSize">Page size.</param>
		Task<List<AuditLog>> GetAuditLogsForDepartmentPagedAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType, int page, int pageSize);

		/// <summary>
		/// Counts the audit logs <see cref="GetAuditLogsForDepartmentPagedAsync"/> pages through, with the same window normalization
		/// (an unset start is the earliest SQL date; an unset end, or one before the start, is now).
		/// </summary>
		Task<int> GetAuditLogsCountForDepartmentAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType);

		/// <summary>The highest audit log id stored (0 when there is none): the snapshot an export captures before its first page.</summary>
		Task<int> GetMaxAuditLogIdAsync();

		/// <summary>
		/// <see cref="GetAuditLogsForDepartmentPagedAsync"/> as of the snapshot <paramref name="maxAuditLogId"/>, newest first with the id breaking ties: the
		/// export's pages, so every matching row that existed when the export started is written once and rows logged meanwhile shift nothing.
		/// </summary>
		Task<List<AuditLog>> GetAuditLogsForDepartmentPagedAsOfAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType, int maxAuditLogId, int page, int pageSize);
	}
}
