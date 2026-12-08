using System.Threading.Tasks;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM9 segment packs (free): which packs are on for a department, who may use and configure them, and each pack's settings row
	/// (one JSON row per department and pack, revision-checked). The pack services (activity points, response objectives, ECC, EMS demand, EOC,
	/// deployment alerts) build on it.
	/// </summary>
	public interface IShiftPacksService
	{
		/// <summary>The pack's flag is on and the Shifts module is not turned off for the department.</summary>
		Task<bool> IsPackEnabledAsync(int departmentId, string packKey);

		Task<ShiftPackAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>The saved settings and their revision; (null, 0) when the department never saved any.</summary>
		Task<(T Settings, int Revision)> GetSettingsAsync<T>(int departmentId, string packKey) where T : class;

		/// <summary>
		/// Validates and saves a pack's settings (insert, or update at <paramref name="expectedRevision"/>), audits ShiftPackSettingsChanged (or
		/// ActivityPointsProgramChanged) with ids only, and returns the new revision. Department admins configure every pack; Manage Activity
		/// Points holders also configure activity points. Throws <see cref="ShiftPackException"/>: 404 PackDisabled, 403 PermissionRequired,
		/// 400 InvalidSettings (with the validation codes), 409 Conflict.
		/// </summary>
		Task<int> SaveSettingsAsync<T>(int departmentId, string userId, string packKey, T settings, int? expectedRevision, string ipAddress = null, string userAgent = null) where T : class;
	}
}
