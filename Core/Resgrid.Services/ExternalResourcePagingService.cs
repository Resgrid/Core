using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <inheritdoc />
	public class ExternalResourcePagingService : IExternalResourcePagingService
	{
		/// <summary>
		/// One broadcast asks about every recipient, so the answer is kept briefly. Short enough that a group just marked
		/// external, or a unit just moved out of one, is treated correctly on the next call even in a long-lived scope.
		/// </summary>
		private static readonly TimeSpan SnapshotLength = TimeSpan.FromSeconds(20);

		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IDepartmentGroupsRepository _departmentGroupsRepository;
		private readonly IUnitsRepository _unitsRepository;

		private Snapshot _snapshot;

		public ExternalResourcePagingService(IDepartmentSettingsService departmentSettingsService, IDepartmentGroupsRepository departmentGroupsRepository,
			IUnitsRepository unitsRepository)
		{
			_departmentSettingsService = departmentSettingsService;
			_departmentGroupsRepository = departmentGroupsRepository;
			_unitsRepository = unitsRepository;
		}

		public async Task<bool> IsUnitHeldBackAsync(int departmentId, int unitId)
		{
			return unitId > 0 && (await GetSnapshotAsync(departmentId)).UnitIds.Contains(unitId);
		}

		public async Task<bool> IsMemberHeldBackAsync(int departmentId, string userId)
		{
			return !string.IsNullOrWhiteSpace(userId) && (await GetSnapshotAsync(departmentId)).UserIds.Contains(userId);
		}

		public async Task<HashSet<int>> GetHeldBackGroupIdsAsync(int departmentId)
		{
			return new HashSet<int>((await GetSnapshotAsync(departmentId)).GroupIds);
		}

		private async Task<Snapshot> GetSnapshotAsync(int departmentId)
		{
			var current = _snapshot;
			if (current != null && current.DepartmentId == departmentId && DateTime.UtcNow - current.ReadOnUtc < SnapshotLength)
				return current;

			var snapshot = new Snapshot { DepartmentId = departmentId, ReadOnUtc = DateTime.UtcNow };

			if (departmentId <= 0)
				return snapshot;

			try
			{
				if (!await _departmentSettingsService.GetPageExternalResourcesAsync(departmentId))
				{
					var groups = (await _departmentGroupsRepository.GetAllGroupsByDepartmentIdAsync(departmentId) ?? Enumerable.Empty<DepartmentGroup>())
						.Where(g => g != null)
						.ToList();
					var groupIds = DepartmentGroupHierarchy.GetExternalGroupIds(groups);

					if (groupIds.Count > 0)
					{
						// Read in full before any of it is used, so a failure half way holds nobody back.
						var unitIds = (await _unitsRepository.GetAllUnitsByDepartmentIdAsync(departmentId) ?? Enumerable.Empty<Unit>())
							.Where(u => u?.StationGroupId != null && groupIds.Contains(u.StationGroupId.Value))
							.Select(u => u.UnitId)
							.ToList();
						var userIds = groups.Where(g => groupIds.Contains(g.DepartmentGroupId))
							.SelectMany(g => g.Members ?? Enumerable.Empty<DepartmentGroupMember>())
							.Where(m => !string.IsNullOrWhiteSpace(m?.UserId))
							.Select(m => m.UserId)
							.ToList();

						snapshot.GroupIds = groupIds;
						snapshot.UnitIds = new HashSet<int>(unitIds);
						snapshot.UserIds = new HashSet<string>(userIds, StringComparer.OrdinalIgnoreCase);
					}
				}
			}
			catch (Exception ex)
			{
				// An emergency page is never held back because this could not be read: paging another organization by mistake is the
				// lesser harm.
				Logging.LogException(ex, $"The external resources of department {departmentId} could not be read; everyone is paged.");
			}

			_snapshot = snapshot;
			return snapshot;
		}

		private sealed class Snapshot
		{
			public int DepartmentId { get; set; }
			public DateTime ReadOnUtc { get; set; }
			public HashSet<int> GroupIds { get; set; } = new HashSet<int>();
			public HashSet<int> UnitIds { get; set; } = new HashSet<int>();
			public HashSet<string> UserIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
	}
}
