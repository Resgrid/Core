using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Interface IPermissionsRepository
	/// Implements the <see cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.Permission}" />
	/// </summary>
	/// <seealso cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.Permission}" />
	public interface IPermissionsRepository: IRepository<Permission>
	{
		/// <summary>
		/// Gets the permission by department type asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="type">The type.</param>
		/// <returns>Task&lt;IEnumerable&lt;Permission&gt;&gt;.</returns>
		Task<Permission> GetPermissionByDepartmentTypeAsync(int departmentId, int type);

		/// <summary>
		/// Sets only the action (and the group lock when <paramref name="lockToGroup"/> is given; null keeps the stored lock) of the department's
		/// row of this type, in one statement; returns the rows changed (0 = no row).
		/// </summary>
		Task<int> UpdatePermissionActionAsync(int departmentId, int type, int action, bool? lockToGroup, string updatedBy, DateTime updatedOn);

		/// <summary>
		/// Sets only the roles (Data) (and the group lock when <paramref name="lockToGroup"/> is given; null keeps the stored lock) of the
		/// department's row of this type, in one statement; returns the rows changed (0 = no row).
		/// </summary>
		Task<int> UpdatePermissionDataAsync(int departmentId, int type, string data, bool? lockToGroup, string updatedBy, DateTime updatedOn);
	}
}
