using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Scan labels (Industrial ERT G5 M3, readiness RDY2; core, free). A label is a random 10-character code printed as a QR code of
	/// <c>{base}/r/{code}</c>. Resolving needs a signed-in active member of the label's department; a code from another department reads
	/// as not found, so a label never discloses another department's data. Department admins create and retire every label; Manage fire
	/// protection covers checkpoint labels and Adjust inventory covers asset and location labels.
	/// </summary>
	public sealed class ReadinessLabelService : IReadinessLabelService
	{
		/// <summary>Crockford base32 without I, L, O and U: unambiguous when read aloud or typed from a worn label.</summary>
		public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
		public const int CodeLength = 10;
		public const int MaxLabelsPerTarget = 20;

		private readonly IReadinessRowRepository _rows;
		private readonly IDepartmentsService _departments;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IAuditLogsRepository _audit;
		private readonly IInventoryAuthorizationService _inventory;
		private readonly IUnitOfWork _uow;

		public ReadinessLabelService(IReadinessRowRepository rows, IDepartmentsService departments, IPermissionsService permissions, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IAuditLogsRepository audit, IInventoryAuthorizationService inventory, IUnitOfWork uow)
		{
			_rows = rows; _departments = departments; _permissions = permissions; _groups = groups; _roles = roles; _audit = audit; _inventory = inventory; _uow = uow;
		}

		/// <summary>
		/// A label write and its audit record commit together (inside a caller's transaction when one is open), under the department lock so the
		/// per-target limit is counted and enforced in the same serialized write.
		/// </summary>
		private async Task WriteAsync(int departmentId, Func<Task> command)
		{
			if (_uow.Transaction != null) { await _rows.LockDepartmentAsync(departmentId); await command(); return; }
			try { await _uow.CreateOrGetConnectionAsync(CancellationToken.None); await _rows.LockDepartmentAsync(departmentId); await command(); _uow.CommitChanges(); }
			catch { _uow.DiscardChanges(); throw; }
		}

		private async Task<bool> TargetFullAsync(int departmentId, ReadinessLabelTarget target, string id) =>
			id != null && await _rows.CountAsync<ReadinessLabel>(departmentId, new { TargetType = (int)target, TargetId = id, RetiredOn = (DateTime?)null }) >= MaxLabelsPerTarget;

		public static string NewCode()
		{
			var chars = new char[CodeLength];
			for (var i = 0; i < CodeLength; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
			return new string(chars);
		}

		/// <summary>A code as typed, scanned or pasted: a full /r/ URL, lower case, spaces or dashes, and the look-alikes O, I and L.</summary>
		public static string NormalizeCode(string value)
		{
			if (string.IsNullOrWhiteSpace(value)) return string.Empty;
			var text = value.Trim();
			// The code is in the path: drop the query and fragment first, so a "/r/" inside a query value is never read as the code.
			var query = text.IndexOfAny(new[] { '?', '#' });
			if (query >= 0) text = text.Substring(0, query);
			var marker = text.LastIndexOf("/r/", StringComparison.OrdinalIgnoreCase);
			if (marker >= 0) text = text.Substring(marker + 3);
			var slash = text.IndexOf('/');
			if (slash >= 0) text = text.Substring(0, slash);
			var normalized = new string(text.ToUpperInvariant().Where(c => c != '-' && c != ' ').Select(c => c == 'O' ? '0' : c == 'I' || c == 'L' ? '1' : c).ToArray());
			return normalized.Length <= 32 ? normalized : string.Empty;
		}

		public static string PathFor(ReadinessLabelTarget target, string targetId) => target switch
		{
			ReadinessLabelTarget.InventoryAsset => "/User/Inventory/Index?tab=Assets&id=" + Uri.EscapeDataString(targetId ?? string.Empty),
			ReadinessLabelTarget.InventoryLocation => "/User/Inventory/Index?tab=Locations&id=" + Uri.EscapeDataString(targetId ?? string.Empty),
			ReadinessLabelTarget.Unit => "/User/Units/ViewEvents?unitId=" + Uri.EscapeDataString(targetId ?? string.Empty),
			ReadinessLabelTarget.ChecklistDefinition => "/User/Checklists/Start?id=" + Uri.EscapeDataString(targetId ?? string.Empty),
			ReadinessLabelTarget.FireWatchCheckpoint => "/User/FireProtection/Index",
			_ => null
		};

		private async Task<bool> IsActiveMemberAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return false;
			return DepartmentMemberStateHelper.IsActiveMember(await _departments.GetDepartmentMemberAsync(userId, departmentId, true), departmentId);
		}

		public async Task<bool> CanManageAsync(int departmentId, string userId, ReadinessLabelTarget target)
		{
			if (!await IsActiveMemberAsync(departmentId, userId)) return false;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member?.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (isAdmin) return true;
			switch (target)
			{
				case ReadinessLabelTarget.FireWatchCheckpoint:
				{
					var group = await _groups.GetGroupForUserAsync(userId, departmentId);
					var roles = ((await _roles.GetRolesForUserAsync(userId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId).ToList();
					return PermissionRights.Holds(await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageFireProtection), false,
						group != null && group.DepartmentId == departmentId && group.IsUserGroupAdmin(userId), roles);
				}
				case ReadinessLabelTarget.InventoryAsset:
				case ReadinessLabelTarget.InventoryLocation:
					try { await _inventory.RequireAsync(new InventoryActor { DepartmentId = departmentId, UserId = userId }, true, PermissionTypes.AdjustInventory); return true; }
					catch (InventoryException) { return false; }
				default:
					return false;
			}
		}

		public async Task<ReadinessLabel> CreateAsync(int departmentId, string userId, ReadinessLabelTarget target, string targetId, string caption)
		{
			if (!Enum.IsDefined(target)) throw new ReadinessLabelException(400, "InvalidInput");
			var id = string.IsNullOrWhiteSpace(targetId) ? null : targetId.Trim();
			if (id != null && id.Length > 64) throw new ReadinessLabelException(400, "InvalidInput");
			if (target != ReadinessLabelTarget.FireWatchCheckpoint && id == null) throw new ReadinessLabelException(400, "InvalidInput");
			var text = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
			if (text != null && text.Length > 200) throw new ReadinessLabelException(400, "TextTooLong");
			if (target == ReadinessLabelTarget.FireWatchCheckpoint && text == null) throw new ReadinessLabelException(400, "CaptionRequired");
			if (!await CanManageAsync(departmentId, userId, target)) throw new ReadinessLabelException(403, "PermissionRequired");
			if (await TargetFullAsync(departmentId, target, id)) throw new ReadinessLabelException(409, "TooManyLabels");
			var now = DateTime.UtcNow;
			for (var attempt = 0; attempt < 5; attempt++)
			{
				var label = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = now, CreatedBy = userId, Code = NewCode(), TargetType = (int)target, TargetId = id, Caption = text };
				if (await _rows.LabelByCodeAsync(label.Code) != null) continue;
				// A duplicate code rolls back this attempt's transaction (PostgreSQL cannot continue in a failed one) and the next code is tried.
				// The limit is counted again under the department lock on every attempt: two creates that both passed the early check above
				// cannot both insert past it.
				try
				{
					await WriteAsync(departmentId, async () =>
					{
						if (await TargetFullAsync(departmentId, target, id)) throw new ReadinessLabelException(409, "TooManyLabels");
						await _rows.InsertAsync(label); await AuditAsync(departmentId, userId, label, "Created");
					});
				}
				catch (Exception ex) when (IsDuplicate(ex)) { continue; }
				return label;
			}
			throw new ReadinessLabelException(503, "LabelCodeUnavailable");
		}

		private static bool IsDuplicate(Exception ex)
		{
			for (var e = ex; e != null; e = e.InnerException)
				if (e.Message.IndexOf("duplicate", StringComparison.OrdinalIgnoreCase) >= 0 || e.Message.IndexOf("unique", StringComparison.OrdinalIgnoreCase) >= 0) return true;
			return false;
		}

		private Task AuditAsync(int departmentId, string userId, ReadinessLabel label, string action) => _audit.InsertAsync(new AuditLog
		{
			DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = userId, ObjectId = label.Id, LogType = (int)AuditLogTypes.ReadinessLabelChanged,
			LoggedOn = DateTime.UtcNow, Successful = true, Message = nameof(AuditLogTypes.ReadinessLabelChanged), ServerName = Environment.MachineName,
			Data = JsonConvert.SerializeObject(new { Action = action, label.Id, label.Code, label.TargetType, label.TargetId, label.Caption })
		}, CancellationToken.None);

		public async Task<List<ReadinessLabel>> ListAsync(int departmentId, ReadinessLabelTarget? target = null, string targetId = null, bool includeRetired = false)
		{
			// The active-only condition is part of the query, so retired labels never take places in the 2000-row page.
			DateTime? active = null;
			object filter;
			if (target.HasValue && targetId != null)
				filter = includeRetired ? new { TargetType = (int)target.Value, TargetId = targetId } : new { TargetType = (int)target.Value, TargetId = targetId, RetiredOn = active };
			else if (target.HasValue)
				filter = includeRetired ? new { TargetType = (int)target.Value } : new { TargetType = (int)target.Value, RetiredOn = active };
			else
				filter = includeRetired ? null : new { RetiredOn = active };
			if (includeRetired) return await _rows.ListAsync<ReadinessLabel>(departmentId, filter, 0, ListPage);
			// Active labels are what pickers and management pages act on (a watch start offers every active checkpoint label), so every page of
			// them is read; history that includes retired labels stays bounded to one page.
			var labels = new List<ReadinessLabel>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var skip = 0; ; skip += ListPage)
			{
				var page = await _rows.ListAsync<ReadinessLabel>(departmentId, filter, skip, ListPage);
				labels.AddRange(page.Where(l => l != null && (l.Id == null || seen.Add(l.Id))));
				if (page.Count < ListPage) return labels;
			}
		}

		/// <summary>One repository page of labels.</summary>
		private const int ListPage = 2000;

		public async Task RetireAsync(int departmentId, string userId, string labelId)
		{
			var label = await _rows.GetAsync<ReadinessLabel>(departmentId, labelId) ?? throw new ReadinessLabelException(404, "LabelNotFound");
			if (!await CanManageAsync(departmentId, userId, (ReadinessLabelTarget)label.TargetType)) throw new ReadinessLabelException(403, "PermissionRequired");
			if (label.RetiredOn != null) return;
			await WriteAsync(departmentId, async () =>
			{
				// Read again under the department lock: a retirement that committed since the first read keeps its RetiredBy / RetiredOn and its
				// single audit entry; this one succeeds without writing.
				var current = await _rows.GetAsync<ReadinessLabel>(departmentId, labelId);
				if (current == null || current.RetiredOn != null) return;
				current.RetiredOn = DateTime.UtcNow; current.RetiredBy = userId;
				await _rows.UpdateAsync(current);
				await AuditAsync(departmentId, userId, current, "Retired");
			});
		}

		public async Task<ReadinessLabelResolution> ResolveAsync(int departmentId, string userId, string code)
		{
			if (!await IsActiveMemberAsync(departmentId, userId)) throw new ReadinessLabelException(403, "MembershipRequired");
			var normalized = NormalizeCode(code);
			if (normalized.Length != CodeLength) throw new ReadinessLabelException(404, "LabelNotFound");
			var label = await _rows.LabelByCodeAsync(normalized);
			// Another department's label reads exactly like a missing one.
			if (label == null || label.DepartmentId != departmentId) throw new ReadinessLabelException(404, "LabelNotFound");
			return new ReadinessLabelResolution
			{
				Code = label.Code, TargetType = label.TargetType, TargetId = label.TargetId, Caption = label.Caption, Retired = label.RetiredOn != null,
				Path = label.RetiredOn != null ? null : PathFor((ReadinessLabelTarget)label.TargetType, label.TargetId)
			};
		}
	}
}
