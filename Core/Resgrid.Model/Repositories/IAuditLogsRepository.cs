using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Interface IAuditLogsRepository
	/// Implements the <see cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.AuditLog}" />
	/// </summary>
	/// <seealso cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.AuditLog}" />
	public interface IAuditLogsRepository: IRepository<AuditLog>
	{
		/// <summary>
		/// Gets a date-ranged, optionally type-filtered, paged set of audit logs for a department.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="startDate">Inclusive lower bound on LoggedOn (UTC).</param>
		/// <param name="endDate">Exclusive upper bound on LoggedOn (UTC).</param>
		/// <param name="logType">Optional LogType filter; when null all types are returned.</param>
		/// <param name="page">1-based page number.</param>
		/// <param name="pageSize">Page size.</param>
		/// <returns>Task&lt;IEnumerable&lt;AuditLog&gt;&gt;.</returns>
		Task<IEnumerable<AuditLog>> GetAuditLogsForDepartmentPagedAsync(int departmentId, DateTime startDate, DateTime endDate, int? logType, int page, int pageSize);

		/// <summary>
		/// Counts the audit logs <see cref="GetAuditLogsForDepartmentPagedAsync"/> pages through for the same window and type (the
		/// Audits page's server-side total).
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="startDate">Inclusive lower bound on LoggedOn (UTC).</param>
		/// <param name="endDate">Exclusive upper bound on LoggedOn (UTC).</param>
		/// <param name="logType">Optional LogType filter; when null all types are counted.</param>
		Task<int> GetAuditLogsCountForDepartmentAsync(int departmentId, DateTime startDate, DateTime endDate, int? logType);

		/// <summary>The highest AuditLogId stored, 0 when there is none: the snapshot <see cref="GetAuditLogsForDepartmentPagedAsOfAsync"/> pages up to.</summary>
		Task<int> GetMaxAuditLogIdAsync();

		/// <summary>
		/// <see cref="GetAuditLogsForDepartmentPagedAsync"/> as of a snapshot: only rows with AuditLogId at most <paramref name="maxAuditLogId"/>, newest
		/// first with AuditLogId DESC breaking ties, so a long export pages one fixed, totally ordered set (rows written meanwhile never shift a page).
		/// </summary>
		Task<IEnumerable<AuditLog>> GetAuditLogsForDepartmentPagedAsOfAsync(int departmentId, DateTime startDate, DateTime endDate, int? logType, int maxAuditLogId, int page, int pageSize);
	}
}
