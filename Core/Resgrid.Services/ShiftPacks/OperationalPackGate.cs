using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// The one gate of the operational packs (ECC, EMS demand, EOC, deployment alerts; shifts plan SM9): the pack's flag and the Shifts module on,
	/// and the caller a current member who configures packs (department admins). Refusals are <see cref="ShiftPackException"/>s.
	/// </summary>
	public static class OperationalPackGate
	{
		public static bool IsOn(ShiftPackAccess access, string packKey)
		{
			if (access == null)
				return false;
			return packKey switch
			{
				ShiftPackKeys.Ecc => access.Ecc,
				ShiftPackKeys.EmsDemand => access.EmsDemand,
				ShiftPackKeys.Eoc => access.Eoc,
				ShiftPackKeys.DeploymentAlerts => access.DeploymentAlerts,
				ShiftPackKeys.ResponseObjectives => access.ResponseObjectives,
				ShiftPackKeys.ActivityPoints => access.ActivityPoints,
				_ => false
			};
		}

		/// <summary>404 PackDisabled while the pack is off; 403 PermissionRequired unless the caller configures packs.</summary>
		public static async Task<ShiftPackAccess> RequireAsync(IShiftPacksService packs, int departmentId, string userId, string packKey)
		{
			var access = await packs.GetAccessAsync(departmentId, userId);
			if (!IsOn(access, packKey))
				throw new ShiftPackException(404, "PackDisabled");
			if (!access.IsMember || !access.CanConfigure)
				throw new ShiftPackException(403, "PermissionRequired");
			return access;
		}

		/// <summary>400 InvalidSettings with the codes when any.</summary>
		public static void ThrowIfInvalid(IEnumerable<string> errors)
		{
			var list = (errors ?? Enumerable.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct().ToList();
			if (list.Count > 0)
				throw new ShiftPackException(400, "InvalidSettings", list);
		}
	}
}
