using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Interface IDepartmentSettingsRepository
	/// Implements the <see cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.DepartmentSetting}" />
	/// </summary>
	/// <seealso cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.DepartmentSetting}" />
	public interface IDepartmentSettingsRepository: IRepository<DepartmentSetting>
	{
		Task<DepartmentSetting> SaveRecordsRetentionPolicyAsync(int departmentId, RecordsRetentionPolicy policy, System.Threading.CancellationToken cancellationToken = default);

		/// <summary>
		/// Read-modify-write of one setting under the department row lock, so two saves never both build on the same stored value.
		/// <paramref name="change"/> gets the stored text (null when there is none) and returns the text to store, or null to store nothing.
		/// Returns the row as stored (null when there is none and nothing was written).
		/// </summary>
		Task<DepartmentSetting> UpdateSettingLockedAsync(int departmentId, DepartmentSettingTypes type, System.Func<string, string> change,
			System.Threading.CancellationToken cancellationToken = default);
		/// <summary>
		/// Gets the department setting by user identifier type asynchronous.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="type">The type.</param>
		/// <returns>Task&lt;DepartmentSetting&gt;.</returns>
		Task<DepartmentSetting> GetDepartmentSettingByUserIdTypeAsync(string userId, DepartmentSettingTypes type);

		/// <summary>
		/// Gets the department setting by identifier type asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="type">The type.</param>
		/// <returns>Task&lt;DepartmentSetting&gt;.</returns>
		Task<DepartmentSetting> GetDepartmentSettingByIdTypeAsync(int departmentId, DepartmentSettingTypes type);

		/// <summary>
		/// Gets the type of the department setting by setting.
		/// </summary>
		/// <param name="setting">The setting.</param>
		/// <param name="type">The type.</param>
		/// <returns>Task&lt;DepartmentSetting&gt;.</returns>
		Task<DepartmentSetting> GetDepartmentSettingBySettingTypeAsync(string setting, DepartmentSettingTypes type);

		/// <summary>
		/// Gets all department manager information asynchronous.
		/// </summary>
		/// <returns>Task&lt;List&lt;DepartmentManagerInfo&gt;&gt;.</returns>
		Task<List<DepartmentManagerInfo>> GetAllDepartmentManagerInfoAsync();

		/// <summary>
		/// Gets the department manager information by email asynchronous.
		/// </summary>
		/// <param name="emailAddress">The email address.</param>
		/// <returns>Task&lt;DepartmentManagerInfo&gt;.</returns>
		Task<DepartmentManagerInfo> GetDepartmentManagerInfoByEmailAsync(string emailAddress);
	}
}
