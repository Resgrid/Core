using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;

namespace Resgrid.Services
{
	/// <summary>
	/// What a roster share shows (shifts plan SM1 VS49, SM2 VS5/VS6/VS7 and the station display). Every read goes through
	/// <see cref="IRosterService"/> (the one roster read model) and is projected by <see cref="SharedRosterProjection"/>, which applies the share's
	/// scope. Names are loaded only when the scope shows them; contact data is never loaded.
	/// </summary>
	public class ShiftRosterPublishingService : IShiftRosterPublishingService
	{
		private const string IcsCacheKey = "RosterShareIcs_{0}";
		private const int StationLookAheadDays = 7;

		private readonly IRosterService _rosterService;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IStaticMapService _staticMapService;
		private readonly ICacheProvider _cacheProvider;

		public ShiftRosterPublishingService(IRosterService rosterService, IUserProfileService userProfileService, IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService, IStaticMapService staticMapService, ICacheProvider cacheProvider)
		{
			_rosterService = rosterService;
			_userProfileService = userProfileService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_staticMapService = staticMapService;
			_cacheProvider = cacheProvider;
		}

		public async Task<SharedRosterView> GetSharedRosterAsync(Department department, RosterShareScope scope, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			scope = (scope ?? new RosterShareScope()).Normalized();
			var today = LocalToday(department, nowUtc);
			var fromUtc = today.DepartmentLocalToUtc(department);
			var toUtc = today.AddDays(scope.DaysAhead + 1).DepartmentLocalToUtc(department);

			var window = await _rosterService.ResolveAsync(department.DepartmentId, fromUtc, toUtc,
				new RosterResolveOptions { IncludeStatic = scope.IncludeStatic, NowUtc = nowUtc }, cancellationToken);
			var lookups = await LookupsAsync(department, scope.IncludeNames);
			return SharedRosterProjection.WithoutEnded(SharedRosterProjection.Build(window, scope, lookups, nowUtc), nowUtc);
		}

		public async Task<SharedRosterView> GetDayRosterAsync(Department department, DateTime localDate, int? groupId, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var day = localDate.Date;
			var scope = new RosterShareScope
			{
				GroupIds = groupId.HasValue && groupId.Value > 0 ? new List<int> { groupId.Value } : new List<int>(),
				IncludeNames = true,
				IncludeStatic = true,
				DaysAhead = 0,
				DaysBack = 0
			}.Normalized();

			var fromUtc = DateTime.SpecifyKind(day, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
			var toUtc = DateTime.SpecifyKind(day.AddDays(1), DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
			var window = await _rosterService.ResolveAsync(department.DepartmentId, fromUtc, toUtc,
				new RosterResolveOptions { IncludeStatic = true, NowUtc = nowUtc }, cancellationToken);
			var lookups = await LookupsAsync(department, true);

			var view = SharedRosterProjection.Build(window, scope, lookups, nowUtc, internalView: true);
			view.Days = view.Days.Where(d => d.LocalDate == day).ToList();
			return view;
		}

		public async Task<StationDisplayView> GetStationDisplayAsync(Department department, RosterShareScope scope, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			scope = (scope ?? new RosterShareScope()).Normalized();
			var stationGroupId = scope.StationGroupId ?? scope.GroupIds.FirstOrDefault();
			var stationScope = new RosterShareScope
			{
				GroupIds = new List<int> { stationGroupId },
				IncludeNames = scope.IncludeNames,
				IncludeStatic = scope.IncludeStatic,
				StationGroupId = stationGroupId
			}.Normalized();

			var nowUtcValue = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			var window = await _rosterService.ResolveAsync(department.DepartmentId, nowUtcValue, nowUtcValue.AddDays(StationLookAheadDays),
				new RosterResolveOptions { IncludeStatic = stationScope.IncludeStatic, NowUtc = nowUtcValue }, cancellationToken);
			var lookups = await LookupsAsync(department, stationScope.IncludeNames);
			var view = SharedRosterProjection.Build(window, stationScope, lookups, nowUtcValue);
			return SharedRosterProjection.Station(view, stationGroupId, lookups, nowUtcValue);
		}

		public async Task<string> GetMemberCalendarAsync(RosterShareToken token, Department department, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			async Task<string> build()
			{
				var scope = token.Scope;
				var today = LocalToday(department, nowUtc);
				var fromUtc = today.AddDays(-scope.DaysBack).DepartmentLocalToUtc(department);
				var toUtc = today.AddDays(scope.DaysAhead + 1).DepartmentLocalToUtc(department);
				var window = await _rosterService.ResolveAsync(department.DepartmentId, fromUtc, toUtc,
					new RosterResolveOptions { IncludeStatic = true, NowUtc = nowUtc }, cancellationToken);
				var groups = await GroupsAsync(department.DepartmentId);
				return ShiftCalendarIcs.Member(window, token.UserId, department, groups, CalendarName(department, null));
			}

			return await CachedAsync(token, build);
		}

		public async Task<string> GetDepartmentCalendarAsync(RosterShareToken token, Department department, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			async Task<string> build()
			{
				var scope = token.Scope;
				var today = LocalToday(department, nowUtc);
				var fromUtc = today.AddDays(-scope.DaysBack).DepartmentLocalToUtc(department);
				var toUtc = today.AddDays(scope.DaysAhead + 1).DepartmentLocalToUtc(department);
				var window = await _rosterService.ResolveAsync(department.DepartmentId, fromUtc, toUtc,
					new RosterResolveOptions { IncludeStatic = scope.IncludeStatic, NowUtc = nowUtc }, cancellationToken);
				var lookups = await LookupsAsync(department, scope.IncludeNames);
				var view = SharedRosterProjection.Build(window, scope, lookups, nowUtc);
				return ShiftCalendarIcs.Department(view, department, CalendarName(department, token.Name));
			}

			return await CachedAsync(token, build);
		}

		public async Task<StaticMapImage> GetGroupMapAsync(Department department, int groupId, CancellationToken cancellationToken = default)
		{
			if (department == null || groupId <= 0)
				return null;

			var group = await _departmentGroupsService.GetGroupByIdAsync(groupId, false);
			if (group == null || group.DepartmentId != department.DepartmentId)
				return null;

			if (!TryCoordinate(group.Latitude, 85, out var latitude) || !TryCoordinate(group.Longitude, 180, out var longitude))
				return null;

			var image = await _staticMapService.GetStaticMapAsync(department.DepartmentId, InfoConfig.WebsiteKey, latitude, longitude, 15, 480, 270, 1, false, true,
				cancellationToken);
			return image?.Bytes == null || image.Bytes.Length == 0 ? null : image;
		}

		/// <summary>Department-local midnight of today, as an unspecified wall-clock value.</summary>
		public static DateTime LocalToday(Department department, DateTime nowUtc) =>
			DateTime.SpecifyKind(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).TimeConverter(department).Date, DateTimeKind.Unspecified);

		/// <summary>
		/// A feed is cached per token for at most 15 minutes (calendar apps poll it). Rotate and revoke need no invalidation: a revoked or
		/// replaced token never reaches this point, and the content does not depend on the token's value.
		/// </summary>
		private async Task<string> CachedAsync(RosterShareToken token, Func<Task<string>> build)
		{
			if (!SystemBehaviorConfig.CacheEnabled || token == null || token.RosterShareTokenId <= 0)
				return await build();

			var minutes = Math.Min(15, Math.Max(1, CalendarConfig.ICalFeedCacheDurationMinutes));
			return await _cacheProvider.RetrieveAsync(String.Format(CultureInfo.InvariantCulture, IcsCacheKey, token.RosterShareTokenId), build,
				TimeSpan.FromMinutes(minutes));
		}

		private async Task<SharedRosterLookups> LookupsAsync(Department department, bool includeNames)
		{
			var lookups = new SharedRosterLookups
			{
				Department = department,
				Groups = await GroupsAsync(department.DepartmentId)
			};

			if (!includeNames)
				return lookups;

			var profiles = await _userProfileService.GetAllProfilesForDepartmentAsync(department.DepartmentId) ?? new Dictionary<string, UserProfile>();
			lookups.Names = profiles
				.Where(p => p.Value != null && !String.IsNullOrWhiteSpace(p.Key))
				.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First().Value.FullName.AsFirstNameLastName, StringComparer.OrdinalIgnoreCase);

			var roles = await _personnelRolesService.GetRolesForDepartmentAsync(department.DepartmentId) ?? new List<PersonnelRole>();
			lookups.RoleNames = roles.Where(r => r != null).GroupBy(r => r.PersonnelRoleId).ToDictionary(g => g.Key, g => g.First().Name);

			var memberRoles = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(department.DepartmentId)
			                  ?? new Dictionary<string, List<PersonnelRole>>();
			lookups.MemberRoles = memberRoles
				.Where(p => !String.IsNullOrWhiteSpace(p.Key))
				.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.SelectMany(x => x.Value ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId).Distinct().ToList(),
					StringComparer.OrdinalIgnoreCase);
			return lookups;
		}

		private async Task<IReadOnlyDictionary<int, DepartmentGroup>> GroupsAsync(int departmentId)
		{
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>();
			return groups.Where(g => g != null).GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First());
		}

		private static string CalendarName(Department department, string feedName)
		{
			var name = String.IsNullOrWhiteSpace(department?.Name) ? "Resgrid" : department.Name.Trim();
			return String.IsNullOrWhiteSpace(feedName) ? name + " shifts" : name + " - " + feedName.Trim();
		}

		private static bool TryCoordinate(string value, double limit, out double number)
		{
			number = 0;
			if (String.IsNullOrWhiteSpace(value) || !Double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
				return false;
			return Double.IsFinite(number) && Math.Abs(number) <= limit && number != 0;
		}
	}
}
