using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>Shifts SM9 segment packs: flags, access and the per-pack settings row (see <see cref="IShiftPacksService"/>).</summary>
	public class ShiftPacksService : IShiftPacksService
	{
		private readonly IWorkforceRowRepository _rows;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IAuditLogsRepository _audit;
		private readonly IDepartmentGroupsService _groups;
		private readonly IUnitOfWork _unitOfWork;

		public ShiftPacksService(IWorkforceRowRepository rows, IDepartmentsService departments, IDepartmentSettingsService settings, IFeatureToggleService flags,
			IPersonnelRolesService roles, IPermissionsService permissions, IAuditLogsRepository audit, IDepartmentGroupsService groups, IUnitOfWork unitOfWork)
		{
			_groups = groups;
			_unitOfWork = unitOfWork;
			_rows = rows;
			_departments = departments;
			_settings = settings;
			_flags = flags;
			_roles = roles;
			_permissions = permissions;
			_audit = audit;
		}

		public async Task<bool> IsPackEnabledAsync(int departmentId, string packKey)
		{
			if (departmentId <= 0 || !ShiftPackKeys.IsKnown(packKey))
				return false;
			try
			{
				if (!await ShiftsOnAsync(departmentId))
					return false;
				return await _flags.IsEnabledAsync(ShiftPackKeys.FlagOf(packKey), departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shift packs: the module setting or feature flag could not be read; the pack stays off.");
				return false;
			}
		}

		public async Task<ShiftPackAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new ShiftPackAccess();
			if (departmentId <= 0)
				return access;
			try { access.ShiftsEnabled = await ShiftsOnAsync(departmentId); }
			catch (Exception ex) { Logging.LogException(ex, "Shift packs: the module setting could not be read; packs stay off."); }
			if (!access.ShiftsEnabled)
				return access;

			access.ActivityPoints = await IsPackEnabledAsync(departmentId, ShiftPackKeys.ActivityPoints);
			access.ResponseObjectives = await IsPackEnabledAsync(departmentId, ShiftPackKeys.ResponseObjectives);
			access.Ecc = await IsPackEnabledAsync(departmentId, ShiftPackKeys.Ecc);
			access.EmsDemand = await IsPackEnabledAsync(departmentId, ShiftPackKeys.EmsDemand);
			access.Eoc = await IsPackEnabledAsync(departmentId, ShiftPackKeys.Eoc);
			access.DeploymentAlerts = await IsPackEnabledAsync(departmentId, ShiftPackKeys.DeploymentAlerts);
			if (string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
			{
				// Not a member: nothing of the department's packs is theirs to see.
				return new ShiftPackAccess { ShiftsEnabled = access.ShiftsEnabled };
			}
			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (access.IsDepartmentAdmin)
			{
				access.CanManageActivityPoints = true;
				return access;
			}

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageActivityPoints);
			var descriptor = ActivityPointsPermissionCatalog.Get(PermissionTypes.ManageActivityPoints);
			var groupAdmin = false;
			if ((permission?.Action ?? (int)descriptor.NoRowDefault) == (int)PermissionActions.DepartmentAndGroupAdmins
				|| (permission?.Action ?? (int)descriptor.NoRowDefault) == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				groupAdmin = await IsAnyGroupAdminAsync(departmentId, userId);
			access.CanManageActivityPoints = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, groupAdmin, roles);
			return access;
		}

		public async Task<(T Settings, int Revision)> GetSettingsAsync<T>(int departmentId, string packKey) where T : class
		{
			if (departmentId <= 0 || !ShiftPackKeys.IsKnown(packKey))
				return (null, 0);
			var row = await RowAsync(departmentId, packKey);
			return row == null ? (null, 0) : (ShiftPackJson.Read<T>(row.Json), row.Revision);
		}

		public async Task<int> SaveSettingsAsync<T>(int departmentId, string userId, string packKey, T settings, int? expectedRevision, string ipAddress = null,
			string userAgent = null) where T : class
		{
			if (!ShiftPackKeys.IsKnown(packKey) || !await IsPackEnabledAsync(departmentId, packKey))
				throw new ShiftPackException(404, "PackDisabled");
			var access = await GetAccessAsync(departmentId, userId);
			var allowed = packKey == ShiftPackKeys.ActivityPoints ? access.CanManageActivityPoints : access.CanConfigure;
			if (!access.IsMember || !allowed)
				throw new ShiftPackException(403, "PermissionRequired");
			if (settings == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Settings" });
			var errors = Validate(packKey, settings);
			if (errors.Count > 0)
				throw new ShiftPackException(400, "InvalidSettings", errors);

			var json = ShiftPackJson.Write(settings);
			if (json.Length > 200_000)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "TooLarge" });
			var now = DateTime.UtcNow;
			var row = await RowAsync(departmentId, packKey);
			var first = row == null;
			if (first)
			{
				if (expectedRevision.HasValue && expectedRevision.Value > 0)
					throw new ShiftPackException(409, "Conflict");
				row = new ShiftPackSetting
				{
					Id = Guid.NewGuid().ToString(), DepartmentId = departmentId, CreatedOn = now, CreatedBy = userId, PackKey = packKey, Json = json, Revision = 1,
					UpdatedOn = now, UpdatedBy = userId
				};
			}
			else
			{
				var expected = expectedRevision ?? row.Revision;
				if (expected != row.Revision)
					throw new ShiftPackException(409, "Conflict");
			}

			// The settings write (its conditional revision check included) and its audit event commit together: a failed audit insert leaves the
			// old revision in place, so a retry with the same revision succeeds instead of meeting a 409.
			var type = packKey == ShiftPackKeys.ActivityPoints ? AuditLogTypes.ActivityPointsProgramChanged : AuditLogTypes.ShiftPackSettingsChanged;
			return await InTransactionAsync(async () =>
			{
				if (first)
				{
					try { await _rows.InsertAsync(row); }
					catch (Exception ex) when (ShiftPackStoreErrors.IsUniqueViolation(ex))
					{
						// Two first saves at once: the unique (department, pack) index keeps one; the other is a conflict to retry. Any other failure
						// is the store's error, not a conflict a reload would resolve.
						throw new ShiftPackException(409, "Conflict");
					}
				}
				else
				{
					var expected = row.Revision;
					row.Json = json;
					row.Revision = expected + 1;
					row.UpdatedOn = now;
					row.UpdatedBy = userId;
					if (!await _rows.UpdateAsync(row, expected))
						throw new ShiftPackException(409, "Conflict");
				}

				await _audit.InsertAsync(new AuditLog
				{
					DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = userId, ObjectId = row.Id, LogType = (int)type, LoggedOn = now,
					Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(new { Pack = packKey, row.Revision }),
					ServerName = Environment.MachineName, IpAddress = ipAddress, UserAgent = userAgent
				}, CancellationToken.None);
				return row.Revision;
			});
		}

		/// <summary>Runs <paramref name="work"/> in the unit of work's transaction (joining one already open; committing only one it opened).</summary>
		private async Task<int> InTransactionAsync(Func<Task<int>> work)
		{
			var owns = _unitOfWork.Transaction == null;
			await _unitOfWork.CreateOrGetConnectionAsync(CancellationToken.None);
			try
			{
				var result = await work();
				if (owns)
					_unitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		/// <summary>The validation codes of a pack's settings (empty when valid).</summary>
		public static List<string> Validate(string packKey, object settings)
		{
			switch (settings)
			{
				case ActivityPointsProgram program when packKey == ShiftPackKeys.ActivityPoints:
					return program.Validate();
				case ResponseObjectiveSet set when packKey == ShiftPackKeys.ResponseObjectives:
					return set.Validate();
				case EccPackSettings ecc when packKey == ShiftPackKeys.Ecc:
					return ecc.Calculator?.Validate() ?? new List<string>();
				case EmsDemandSettings ems when packKey == ShiftPackKeys.EmsDemand:
					return ems.Validate();
				case EocPackSettings eoc when packKey == ShiftPackKeys.Eoc:
					return eoc.Validate();
				case DeploymentAlertSettings alerts when packKey == ShiftPackKeys.DeploymentAlerts:
					return alerts.Validate();
				default:
					return new List<string> { "SettingsType" };
			}
		}

		private async Task<ShiftPackSetting> RowAsync(int departmentId, string packKey) =>
			(await _rows.ListAsync<ShiftPackSetting>(departmentId, new { PackKey = packKey }, 0, 2)).FirstOrDefault();

		private async Task<bool> ShiftsOnAsync(int departmentId)
		{
			var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
			return modules == null || !modules.ShiftsDisabled;
		}

		private async Task<bool> IsAnyGroupAdminAsync(int departmentId, string userId)
		{
			var admins = await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId) ?? new List<DepartmentGroupMember>();
			return admins.Any(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && string.Equals(a.UserId, userId, StringComparison.OrdinalIgnoreCase));
		}
	}
}
