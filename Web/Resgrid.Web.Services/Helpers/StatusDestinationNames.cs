using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Helpers
{
	/// <summary>
	/// Names the destinations of a list of current statuses (unit and personnel rosters), reading calls, stations and POIs once
	/// for the whole list and only when a status points at one. A call outside the caller's dispatch scope, or no longer active,
	/// has no name.
	/// </summary>
	public class StatusDestinationNames
	{
		private readonly ICallsService _calls;
		private readonly IDispatchScopeService _scope;
		private readonly IDepartmentGroupsService _groups;
		private readonly IMappingService _mapping;

		public StatusDestinationNames(ICallsService calls, IDispatchScopeService scope, IDepartmentGroupsService groups, IMappingService mapping)
		{
			_calls = calls;
			_scope = scope;
			_groups = groups;
			_mapping = mapping;
		}

		/// <param name="destination">A row's destination id (as the API writes it) and DestinationEntityTypes value.</param>
		/// <param name="setName">Receives the name of each row whose destination could be named.</param>
		public async Task FillAsync<T>(int departmentId, string userId, IEnumerable<T> rows, Func<T, (string Id, int? Type)> destination, Action<T, string> setName)
		{
			var named = new List<(T Row, int Id, DestinationEntityTypes Type)>();

			foreach (var row in rows)
			{
				var (idText, type) = destination(row);
				var entityType = type.ToDestinationEntityType();

				if (entityType != DestinationEntityTypes.None && int.TryParse(idText, out var id) && id > 0)
					named.Add((row, id, entityType));
			}

			bool Any(DestinationEntityTypes type) => named.Any(x => x.Type == type);

			var calls = Any(DestinationEntityTypes.Call)
				? await _scope.FilterCallsForUserAsync(departmentId, userId, await _calls.GetActiveCallsByDepartmentAsync(departmentId))
				: null;
			var groups = Any(DestinationEntityTypes.Station) ? await _groups.GetAllGroupsForDepartmentAsync(departmentId) : null;
			var pois = Any(DestinationEntityTypes.Poi)
				? await _mapping.GetPOIsByIdsAsync(departmentId, named.Where(x => x.Type == DestinationEntityTypes.Poi).Select(x => (int?)x.Id))
				: null;

			foreach (var (row, id, type) in named)
			{
				var name = DestinationResolutionHelper.Resolve(id, (int)type, null, calls, groups, pois).Name;

				if (!string.IsNullOrWhiteSpace(name))
					setName(row, ProtectedDataEnvelope.SafeDisplay(name));
			}
		}
	}
}
