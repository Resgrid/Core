using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.Readiness;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// The readiness registers' store (M0424-M0426): one generic access path for the <see cref="ReadinessRow"/> tables. Filters are
	/// anonymous objects whose property names are columns of the row type (checked against the type; nothing else reaches the SQL):
	/// a value matches by equality, a null value by IS NULL, and an array by IN.
	/// </summary>
	public interface IReadinessRowRepository
	{
		Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow;
		Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow;
		Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow;
		Task InsertAsync<T>(T row) where T : ReadinessRow;
		/// <summary>Writes every column. With <paramref name="expectedRevision"/>, only when the stored Revision still equals it (optimistic
		/// concurrency for impairments and watches); the caller sets the new Revision on the row. False when no row was written.</summary>
		Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow;
		Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow;
		/// <summary>Serializes a department's register writes inside the caller's transaction.</summary>
		Task LockDepartmentAsync(int departmentId);
		/// <summary>Departments with an active or suspended impairment or an active watch (the worker's sweep list), after <paramref name="afterDepartmentId"/>.</summary>
		Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500);
		/// <summary>Departments with a confirmed asset requirement due on or before <paramref name="horizon"/> whose due event is not raised yet (worker 102).</summary>
		Task<List<int>> AssetDueDepartmentsAsync(System.DateTime horizon, int afterDepartmentId, int take = 500);
		/// <summary>A label by its code, in any department (the resolver checks the department).</summary>
		Task<ReadinessLabel> LabelByCodeAsync(string code);
	}
}
