using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Helpers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Public conditions page (lifeguard use case G1). Department admins set the board up; members with
	/// <see cref="PermissionTypes.UpdatePublicConditions"/> set conditions and publish notices (a group admin, by default, for their own
	/// station's location only); the anonymous page is built from an explicit allowlist (<see cref="PublicConditionsPage"/>): location names,
	/// levels, hazards, public notes, notices, a staffed / not staffed answer with counts and the weather alerts the department chose. It never
	/// carries member names, unit names, unit statuses or call data. The page is cached in-process for <see cref="PageCacheSeconds"/> seconds
	/// (cleared on this node by every change), and the controller lets shared caches keep it for a minute at most.
	/// </summary>
	public class PublicConditionsService : IPublicConditionsService
	{
		public const int PageCacheSeconds = 15;
		private const int MaxCachedPages = 2000;
		private const int MaxWeatherAlerts = 10;
		private const int MaxInstructionLength = 600;

		private static readonly ConcurrentDictionary<string, CachedPage> PageCache = new ConcurrentDictionary<string, CachedPage>(StringComparer.Ordinal);

		private readonly IPublicConditionBoardsRepository _boards;
		private readonly IPublicConditionLocationsRepository _locations;
		private readonly IPublicConditionNoticesRepository _notices;
		private readonly IPublicConditionChangesRepository _changes;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentSettingsService _settings;
		private readonly IUnitsService _units;
		private readonly ICustomStateService _customStates;
		private readonly IWeatherAlertService _weather;
		private readonly IMarineConditionsService _marine;
		private readonly IAuditLogsRepository _audit;
		private readonly TimeProvider _clock;

		public PublicConditionsService(IPublicConditionBoardsRepository boards, IPublicConditionLocationsRepository locations, IPublicConditionNoticesRepository notices,
			IPublicConditionChangesRepository changes, IFeatureToggleService flags, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IPermissionsService permissions, IDepartmentSettingsService settings, IUnitsService units, ICustomStateService customStates,
			IWeatherAlertService weather, IAuditLogsRepository audit, TimeProvider clock, IMarineConditionsService marine)
		{
			_marine = marine;
			_boards = boards;
			_locations = locations;
			_notices = notices;
			_changes = changes;
			_flags = flags;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_settings = settings;
			_units = units;
			_customStates = customStates;
			_weather = weather;
			_audit = audit;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

		/// <summary>Empties this node's page cache (every change does it; tests use it too).</summary>
		public static void ClearPageCache() => PageCache.Clear();

		#region Access

		public async Task<bool> IsAvailableAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				return (await _flags.EvaluateAsync(FeatureFlagKeys.PublicConditions, departmentId))?.IsEnabled == true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public conditions flag evaluation failed.");
				return false;
			}
		}

		/// <summary>What one member may do: configure (department admin), and which locations' conditions and notices they may update.</summary>
		private sealed class Actor
		{
			public string UserId;
			public bool IsAdmin;
			public bool Holds;
			public bool LockedToGroup;
			public int? GroupId;

			public bool CanUpdate(PublicConditionLocation location) =>
				location != null && (IsAdmin || (Holds && (!LockedToGroup || (GroupId.HasValue && GroupId.Value == location.DepartmentGroupId))));

			public bool CanPublishPageNotices => IsAdmin || (Holds && !LockedToGroup);
		}

		private async Task<Actor> GetActorAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				throw new PublicConditionsException(403, "NotAuthorized");
			if (!await IsAvailableAsync(departmentId))
				throw new PublicConditionsException(404, "NotAvailable");

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				throw new PublicConditionsException(403, "NotAuthorized");

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var actor = new Actor { UserId = userId, IsAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true };
			if (actor.IsAdmin)
				return actor;

			var group = await _groups.GetGroupForUserAsync(userId, departmentId);
			if (group != null && group.DepartmentId == departmentId)
				actor.GroupId = group.DepartmentGroupId;
			var isGroupAdmin = group != null && group.DepartmentId == departmentId && group.IsUserGroupAdmin(userId);

			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.UpdatePublicConditions);
			// No row: department and group admins, locked to group (the permission's documented default; the Security screen shows it).
			var action = permission != null ? (PermissionActions)permission.Action : PermissionActions.DepartmentAndGroupAdmins;
			actor.LockedToGroup = permission?.LockToGroup ?? true;
			switch (action)
			{
				case PermissionActions.DepartmentAndGroupAdmins:
					actor.Holds = isGroupAdmin;
					break;
				case PermissionActions.DepartmentAdminsAndSelectRoles:
					var roles = ((await _roles.GetRolesForUserAsync(userId, departmentId)) ?? new List<PersonnelRole>())
						.Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId).ToList();
					actor.Holds = permission != null && PermissionRights.Holds(permission, false, false, roles);
					break;
				case PermissionActions.Everyone:
					actor.Holds = true;
					break;
				default:
					actor.Holds = false;
					break;
			}
			return actor;
		}

		private static void RequireAdmin(Actor actor)
		{
			if (!actor.IsAdmin)
				throw new PublicConditionsException(403, "NotAuthorized");
		}

		#endregion

		#region Staff screens

		public async Task<PublicConditionsStaffView> GetStaffViewAsync(int departmentId, string userId)
		{
			var actor = await GetActorAsync(departmentId, userId);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var board = await _boards.GetByDepartmentIdAsync(departmentId);
			var stations = (await _groups.GetAllStationGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var stationNames = stations.ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			var names = await NamesAsync(departmentId);

			var view = new PublicConditionsStaffView
			{
				Department = department,
				Board = board,
				Stations = stations,
				CanConfigure = actor.IsAdmin,
				CanPublishPageNotices = actor.CanPublishPageNotices
			};

			var units = await _units.GetUnitsForDepartmentAsync(departmentId) ?? new List<Unit>();
			view.UnitTypes = units.Where(u => u != null && !string.IsNullOrWhiteSpace(u.Type)).Select(u => u.Type.Trim())
				.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase).ToList();

			if (board == null)
			{
				view.Defaults = await DefaultsAsync(departmentId, department);
				return view;
			}

			var locations = (await _locations.GetForDepartmentAsync(departmentId) ?? new List<PublicConditionLocation>())
				.Where(l => stationNames.ContainsKey(l.DepartmentGroupId)).ToList();
			var staffing = await StaffingAsync(departmentId, board, locations, units);
			foreach (var location in locations)
			{
				staffing.TryGetValue(location.PublicConditionLocationId, out var counts);
				view.Locations.Add(new PublicConditionStaffLocation
				{
					Location = location,
					StationName = stationNames[location.DepartmentGroupId],
					DisplayName = string.IsNullOrWhiteSpace(location.PublicName) ? stationNames[location.DepartmentGroupId] : location.PublicName,
					CanUpdate = actor.CanUpdate(location),
					UpdatedByName = NameOf(names, location.ConditionUpdatedByUserId),
					Staffed = counts.Posts > 0 && board.StaffingWording != (int)PublicStaffingWordings.Hidden ? counts.Staffed > 0 : (bool?)null,
					StaffedPosts = counts.Staffed,
					Posts = counts.Posts
				});
			}

			var now = UtcNow;
			var byId = view.Locations.ToDictionary(l => l.Location.PublicConditionLocationId);
			foreach (var notice in await _notices.GetCurrentForDepartmentAsync(departmentId, now) ?? new List<PublicConditionNotice>())
			{
				PublicConditionStaffLocation location = null;
				if (notice.PublicConditionLocationId.HasValue && !byId.TryGetValue(notice.PublicConditionLocationId.Value, out location))
					continue;
				view.Notices.Add(new PublicConditionNoticeView
				{
					Notice = notice,
					LocationName = location?.DisplayName,
					CreatedByName = NameOf(names, notice.CreatedByUserId),
					CanRemove = location == null ? actor.CanPublishPageNotices : actor.CanUpdate(location.Location),
					Scheduled = notice.StartsOn > now
				});
			}

			if (board.IsEnabled)
				view.Preview = await BuildPageAsync(board);
			return view;
		}

		/// <summary>A new board's suggested settings: beach flags, "lifeguard on duty" and the coastal weather events for a lifeguard department.</summary>
		private async Task<PublicConditionBoardInput> DefaultsAsync(int departmentId, Department department)
		{
			DepartmentOperatingProfile profile = null;
			try { profile = await _settings.GetOperatingProfileAsync(departmentId); }
			catch (Exception ex) { Logging.LogException(ex, "Public conditions: operating profile read failed."); }

			var lifeguard = profile?.Archetypes?.Any(a => string.Equals(a, "lifeguard", StringComparison.OrdinalIgnoreCase)) == true;
			return new PublicConditionBoardInput
			{
				IsEnabled = false,
				Title = department?.Name,
				LevelSet = lifeguard ? PublicConditionCatalog.BeachFlags : PublicConditionCatalog.OpenCautionClosed,
				StaffingWording = (int)(lifeguard ? PublicStaffingWordings.Lifeguard : PublicStaffingWordings.Staffed),
				StaffingMaxAgeHours = PublicConditionBoard.DefaultStaffingMaxAgeHours,
				WeatherAlertMode = (int)(lifeguard ? PublicWeatherAlertModes.All : PublicWeatherAlertModes.Off),
				WeatherAlertEvents = lifeguard ? string.Join("\n", PublicConditionCatalog.CoastalWeatherEvents) : null,
				ShowMarineConditions = lifeguard
			};
		}

		public async Task<PublicConditionBoard> SaveBoardAsync(int departmentId, string userId, PublicConditionBoardInput input, CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			RequireAdmin(actor);
			if (input == null)
				throw new PublicConditionsException(400, "InvalidInput");

			if (!PublicConditionCatalog.IsLevelSet(input.LevelSet))
				throw new PublicConditionsException(400, "InvalidLevelSet");
			if (!Enum.IsDefined(typeof(PublicStaffingWordings), input.StaffingWording))
				throw new PublicConditionsException(400, "InvalidInput");
			if (!Enum.IsDefined(typeof(PublicWeatherAlertModes), input.WeatherAlertMode))
				throw new PublicConditionsException(400, "InvalidInput");
			if (input.StaffingMaxAgeHours < PublicConditionBoard.MinStaffingMaxAgeHours || input.StaffingMaxAgeHours > PublicConditionBoard.MaxStaffingMaxAgeHours)
				throw new PublicConditionsException(400, "InvalidStaffingAge");

			var origins = ProtocolPublicPages.NormalizeEmbedOrigins(input.EmbedOrigins, out var originsValid);
			if (!originsValid)
				throw new PublicConditionsException(400, "InvalidEmbedOrigins");
			var events = string.Join("\n", PublicConditionCatalog.ParseNames(input.WeatherAlertEvents));
			if (events.Length > PublicConditionBoard.WeatherAlertEventsMaxLength)
				throw new PublicConditionsException(400, "TooManyWeatherEvents");
			var unitTypes = string.Join("\n", PublicConditionCatalog.ParseNames(input.StaffingUnitTypes));
			if (unitTypes.Length > PublicConditionBoard.StaffingUnitTypesMaxLength)
				throw new PublicConditionsException(400, "TooManyUnitTypes");

			var now = UtcNow;
			var board = await _boards.GetByDepartmentIdAsync(departmentId);
			var created = board == null;
			if (created)
				board = new PublicConditionBoard { DepartmentId = departmentId, Token = ProtocolPublicPages.NewToken(), CreatedOn = now, CreatedByUserId = userId };

			var previousLevelSet = board.LevelSet;
			var before = created ? null : Snapshot(board);
			board.IsEnabled = input.IsEnabled;
			board.Title = PublicConditionCatalog.CleanText(input.Title, PublicConditionBoard.TitleMaxLength);
			board.Intro = PublicConditionCatalog.CleanText(input.Intro, PublicConditionBoard.IntroMaxLength, multiline: true);
			board.LevelSet = input.LevelSet;
			board.StaffingWording = input.StaffingWording;
			board.StaffingUnitTypes = unitTypes.Length == 0 ? null : unitTypes;
			board.StaffingMaxAgeHours = input.StaffingMaxAgeHours;
			board.WeatherAlertMode = input.WeatherAlertMode;
			board.WeatherAlertEvents = events.Length == 0 ? null : events;
			board.EmbedEnabled = input.EmbedEnabled;
			board.EmbedOrigins = string.IsNullOrEmpty(origins) ? null : origins;
			board.ShowMarineConditions = input.ShowMarineConditions;
			board.UpdatedOn = now;
			board.UpdatedByUserId = userId;

			board = created ? await _boards.InsertAsync(board, cancellationToken) : await _boards.UpdateAsync(board, cancellationToken);

			// A level the new set does not have is cleared, so the page never shows a flag from another set. Only the level column, and only
			// while it still holds that level: a condition a member sets meanwhile is kept.
			if (!created && previousLevelSet != board.LevelSet)
				foreach (var location in await _locations.GetForDepartmentAsync(departmentId) ?? new List<PublicConditionLocation>())
					if (location.Level != null && PublicConditionCatalog.Level(board.LevelSet, location.Level) == null)
						await _locations.ClearLevelAsync(departmentId, location.PublicConditionLocationId, location.Level, cancellationToken);

			await AuditAsync(departmentId, userId, board.PublicConditionBoardId, created ? "Created" : "Updated", new { Before = before, After = Snapshot(board) });
			ClearPageCache();
			return board;
		}

		public async Task<PublicConditionBoard> ReplaceLinkAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			RequireAdmin(actor);
			var board = await _boards.GetByDepartmentIdAsync(departmentId) ?? throw new PublicConditionsException(404, "NotSetUp");
			board.Token = ProtocolPublicPages.NewToken();
			board.UpdatedOn = UtcNow;
			board.UpdatedByUserId = userId;
			board = await _boards.UpdateAsync(board, cancellationToken);
			await AuditAsync(departmentId, userId, board.PublicConditionBoardId, "LinkReplaced", null);
			ClearPageCache();
			return board;
		}

		public async Task SaveLocationsAsync(int departmentId, string userId, IReadOnlyList<PublicConditionLocationInput> locations, CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			RequireAdmin(actor);
			var board = await _boards.GetByDepartmentIdAsync(departmentId) ?? throw new PublicConditionsException(404, "NotSetUp");

			var stations = (await _groups.GetAllStationGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId).Select(g => g.DepartmentGroupId).ToHashSet();
			var wanted = (locations ?? Array.Empty<PublicConditionLocationInput>()).Where(l => l != null && l.Included && stations.Contains(l.DepartmentGroupId))
				.GroupBy(l => l.DepartmentGroupId).Select(g => g.First()).ToList();
			if (wanted.Count > PublicConditionCatalog.MaxLocations)
				throw new PublicConditionsException(400, "TooManyLocations");

			var existing = (await _locations.GetForDepartmentAsync(departmentId) ?? new List<PublicConditionLocation>()).ToDictionary(l => l.DepartmentGroupId);
			foreach (var input in wanted)
			{
				var name = PublicConditionCatalog.CleanText(input.PublicName, PublicConditionLocation.PublicNameMaxLength);
				if (existing.TryGetValue(input.DepartmentGroupId, out var location))
				{
					existing.Remove(input.DepartmentGroupId);
					if (location.PublicName == name && location.SortOrder == input.SortOrder && location.IsVisible == input.IsVisible)
						continue;
					// Placement columns only: the row's level, hazards and note may have changed since it was read.
					await _locations.UpdatePlacementAsync(departmentId, location.PublicConditionLocationId, name, input.SortOrder, input.IsVisible, cancellationToken);
				}
				else
				{
					await _locations.InsertAsync(new PublicConditionLocation
					{
						DepartmentId = departmentId, DepartmentGroupId = input.DepartmentGroupId, PublicName = name, SortOrder = input.SortOrder, IsVisible = input.IsVisible
					}, cancellationToken);
				}
			}

			// A station taken off the page keeps its row (and its condition log) hidden, so putting it back restores its history.
			foreach (var location in existing.Values.Where(l => l.IsVisible))
				await _locations.UpdatePlacementAsync(departmentId, location.PublicConditionLocationId, location.PublicName, location.SortOrder, false, cancellationToken);

			await AuditAsync(departmentId, userId, board.PublicConditionBoardId, "LocationsChanged",
				new { Locations = wanted.Select(w => new { w.DepartmentGroupId, w.IsVisible, w.SortOrder }).ToList() });
			ClearPageCache();
		}

		public async Task<PublicConditionLocation> UpdateConditionAsync(int departmentId, string userId, int locationId, string level, IEnumerable<string> hazards, string note,
			CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			var board = await _boards.GetByDepartmentIdAsync(departmentId) ?? throw new PublicConditionsException(404, "NotSetUp");
			var location = await _locations.GetByIdForDepartmentAsync(departmentId, locationId);
			if (location == null)
				throw new PublicConditionsException(404, "LocationNotFound");
			if (!actor.CanUpdate(location))
				throw new PublicConditionsException(403, "NotAuthorized");

			var levelKey = string.IsNullOrWhiteSpace(level) ? null : level.Trim();
			if (levelKey != null && PublicConditionCatalog.Level(board.LevelSet, levelKey) == null)
				throw new PublicConditionsException(400, "InvalidLevel");

			var hazardKeys = PublicConditionCatalog.NormalizeHazards(hazards);
			var now = UtcNow;
			location.Level = levelKey;
			location.Hazards = hazardKeys.Count == 0 ? null : string.Join(",", hazardKeys);
			location.Note = PublicConditionCatalog.CleanText(note, PublicConditionLocation.NoteMaxLength, multiline: true);
			location.ConditionUpdatedOn = now;
			location.ConditionUpdatedByUserId = userId;
			// Condition columns only: the row's public name, order and visibility may have changed since it was read.
			if (!await _locations.UpdateConditionAsync(departmentId, location.PublicConditionLocationId, location.Level, location.Hazards, location.Note, now, userId, cancellationToken))
				throw new PublicConditionsException(404, "LocationNotFound");

			await _changes.InsertAsync(new PublicConditionChange
			{
				DepartmentId = departmentId, PublicConditionLocationId = location.PublicConditionLocationId, Level = location.Level, Hazards = location.Hazards,
				Note = location.Note, ChangedOn = now, ChangedByUserId = userId
			}, cancellationToken);

			ClearPageCache();
			return location;
		}

		public async Task<PublicConditionNotice> PublishNoticeAsync(int departmentId, string userId, PublicConditionNoticeInput input, CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			if (await _boards.GetByDepartmentIdAsync(departmentId) == null)
				throw new PublicConditionsException(404, "NotSetUp");
			if (input == null)
				throw new PublicConditionsException(400, "InvalidInput");

			if (input.LocationId.HasValue)
			{
				var location = await _locations.GetByIdForDepartmentAsync(departmentId, input.LocationId.Value);
				if (location == null)
					throw new PublicConditionsException(404, "LocationNotFound");
				if (!actor.CanUpdate(location))
					throw new PublicConditionsException(403, "NotAuthorized");
			}
			else if (!actor.CanPublishPageNotices)
			{
				throw new PublicConditionsException(403, "NotAuthorized");
			}

			if (!Enum.IsDefined(typeof(PublicNoticeSeverities), input.Severity))
				throw new PublicConditionsException(400, "InvalidInput");
			var title = PublicConditionCatalog.CleanText(input.Title, PublicConditionNotice.TitleMaxLength);
			if (title == null)
				throw new PublicConditionsException(400, "NoticeTitleRequired");

			var now = UtcNow;
			var starts = input.StartsOnUtc.HasValue ? DateTime.SpecifyKind(input.StartsOnUtc.Value, DateTimeKind.Utc) : now;
			if (starts < now)
				starts = now;
			DateTime? expires = input.ExpiresOnUtc.HasValue ? DateTime.SpecifyKind(input.ExpiresOnUtc.Value, DateTimeKind.Utc) : (DateTime?)null;
			if (expires.HasValue && expires.Value <= starts)
				throw new PublicConditionsException(400, "NoticeExpiresBeforeStart");
			if ((expires ?? starts) > now.AddDays(PublicConditionCatalog.MaxNoticeDays))
				throw new PublicConditionsException(400, "NoticeTooFar");

			var current = await _notices.GetCurrentForDepartmentAsync(departmentId, now) ?? new List<PublicConditionNotice>();
			if (current.Count >= PublicConditionCatalog.MaxActiveNotices)
				throw new PublicConditionsException(400, "TooManyNotices");

			var notice = await _notices.InsertAsync(new PublicConditionNotice
			{
				DepartmentId = departmentId,
				PublicConditionLocationId = input.LocationId,
				Severity = input.Severity,
				Title = title,
				Body = PublicConditionCatalog.CleanText(input.Body, PublicConditionNotice.BodyMaxLength, multiline: true),
				StartsOn = starts,
				ExpiresOn = expires,
				CreatedOn = now,
				CreatedByUserId = userId
			}, cancellationToken);
			ClearPageCache();
			return notice;
		}

		public async Task RemoveNoticeAsync(int departmentId, string userId, int noticeId, CancellationToken cancellationToken = default)
		{
			var actor = await GetActorAsync(departmentId, userId);
			var notice = await _notices.GetByIdForDepartmentAsync(departmentId, noticeId);
			if (notice == null || notice.RemovedOn.HasValue)
				throw new PublicConditionsException(404, "NoticeNotFound");

			if (notice.PublicConditionLocationId.HasValue)
			{
				var location = await _locations.GetByIdForDepartmentAsync(departmentId, notice.PublicConditionLocationId.Value);
				// A notice whose location is gone is removable by whoever may publish page notices.
				if (location == null ? !actor.CanPublishPageNotices : !actor.CanUpdate(location))
					throw new PublicConditionsException(403, "NotAuthorized");
			}
			else if (!actor.CanPublishPageNotices)
			{
				throw new PublicConditionsException(403, "NotAuthorized");
			}

			await _notices.TryRemoveAsync(departmentId, noticeId, userId, UtcNow, cancellationToken);
			ClearPageCache();
		}

		public async Task<List<PublicConditionChangeView>> GetChangesAsync(int departmentId, string userId, int locationId, int take = 100)
		{
			var actor = await GetActorAsync(departmentId, userId);
			var location = await _locations.GetByIdForDepartmentAsync(departmentId, locationId);
			if (location == null)
				throw new PublicConditionsException(404, "LocationNotFound");
			if (!actor.CanUpdate(location))
				throw new PublicConditionsException(403, "NotAuthorized");

			var names = await NamesAsync(departmentId);
			return (await _changes.GetForLocationAsync(departmentId, locationId, take) ?? new List<PublicConditionChange>())
				.Select(c => new PublicConditionChangeView { Change = c, ChangedByName = NameOf(names, c.ChangedByUserId) }).ToList();
		}

		#endregion

		#region Public page

		public async Task<PublicConditionsPage> GetPublicPageAsync(string token)
		{
			if (!ProtocolPublicPages.IsTokenShape(token))
				return null;

			var now = UtcNow;
			if (!PageCache.TryGetValue(token, out var current) || current.ExpiresUtc <= now)
			{
				if (PageCache.Count >= MaxCachedPages)
					PageCache.Clear();

				// Single flight: concurrent misses for one token share one build (and its repository, staffing, weather and marine reads)
				// instead of each building the page. The entry goes in before the build runs, so a change that clears the cache meanwhile
				// also drops this build's result.
				var building = new CachedPage(new Lazy<Task<PublicConditionsPage>>(() => LoadPageAsync(token)), now.AddSeconds(PageCacheSeconds));
				current = PageCache.AddOrUpdate(token, building, (_, existing) => existing.ExpiresUtc > now ? existing : building);
			}

			try
			{
				return await current.Page.Value;
			}
			catch
			{
				// A failed build is not kept: the next request builds again.
				PageCache.TryRemove(new KeyValuePair<string, CachedPage>(token, current));
				throw;
			}
		}

		/// <summary>The page for a token, or null (no such board, board off, flag off); cached as is, null included.</summary>
		private async Task<PublicConditionsPage> LoadPageAsync(string token)
		{
			var board = await _boards.GetByTokenAsync(token);
			if (board != null && board.IsEnabled && await IsAvailableAsync(board.DepartmentId))
				return await BuildPageAsync(board);
			return null;
		}

		public async Task<PublicConditionsEmbedPolicy> GetEmbedPolicyAsync(string token)
		{
			var off = new PublicConditionsEmbedPolicy { Enabled = false, FrameAncestors = "'none'" };
			if (!ProtocolPublicPages.IsTokenShape(token))
				return off;
			var board = await _boards.GetByTokenAsync(token);
			if (board == null || !board.IsEnabled || !board.EmbedEnabled || !await IsAvailableAsync(board.DepartmentId))
				return off;
			var origins = ProtocolPublicPages.NormalizeEmbedOrigins(board.EmbedOrigins, out var valid);
			return new PublicConditionsEmbedPolicy { Enabled = true, FrameAncestors = valid && !string.IsNullOrEmpty(origins) ? origins : "https:" };
		}

		/// <summary>The allowlisted page for a board (visible locations of existing stations, active notices, staffing, chosen weather alerts).</summary>
		private async Task<PublicConditionsPage> BuildPageAsync(PublicConditionBoard board)
		{
			var departmentId = board.DepartmentId;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false) ?? new Department();
			var now = UtcNow;
			DateTime Local(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);

			var page = new PublicConditionsPage
			{
				DepartmentName = department.Name,
				Title = string.IsNullOrWhiteSpace(board.Title) ? department.Name : board.Title,
				Intro = board.Intro,
				LevelSet = board.LevelSet,
				StaffingWording = board.StaffingWording,
				GeneratedOnUtc = now,
				GeneratedOnLocal = Local(now),
				TimeZoneName = department.TimeZone
			};

			var stations = (await _groups.GetAllStationGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId).ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			var locations = (await _locations.GetForDepartmentAsync(departmentId) ?? new List<PublicConditionLocation>())
				.Where(l => l.IsVisible && stations.ContainsKey(l.DepartmentGroupId)).ToList();

			var staffing = board.StaffingWording == (int)PublicStaffingWordings.Hidden || locations.Count == 0
				? new Dictionary<int, (int Staffed, int Posts)>()
				: await StaffingAsync(departmentId, board, locations, await _units.GetUnitsForDepartmentAsync(departmentId) ?? new List<Unit>());

			var notices = (await _notices.GetCurrentForDepartmentAsync(departmentId, now) ?? new List<PublicConditionNotice>()).Where(n => n.IsActiveAt(now)).ToList();
			var marine = await MarineAsync(board, locations);
			PublicConditionsPageNotice Notice(PublicConditionNotice n) => new PublicConditionsPageNotice
			{
				Severity = n.Severity, Title = n.Title, Body = n.Body, StartsOnUtc = n.StartsOn, ExpiresOnUtc = n.ExpiresOn,
				StartsOnLocal = Local(n.StartsOn), ExpiresOnLocal = n.ExpiresOn.HasValue ? Local(n.ExpiresOn.Value) : (DateTime?)null
			};

			foreach (var location in locations)
			{
				var level = PublicConditionCatalog.Level(board.LevelSet, location.Level);
				staffing.TryGetValue(location.PublicConditionLocationId, out var counts);
				page.Locations.Add(new PublicConditionsPageLocation
				{
					Name = string.IsNullOrWhiteSpace(location.PublicName) ? stations[location.DepartmentGroupId] : location.PublicName,
					Level = level?.Key,
					LevelColor = level?.Color,
					LevelTextColor = level?.TextColor,
					Hazards = PublicConditionCatalog.ParseHazards(location.Hazards),
					Note = location.Note,
					UpdatedOnUtc = location.ConditionUpdatedOn,
					UpdatedOnLocal = location.ConditionUpdatedOn.HasValue ? Local(location.ConditionUpdatedOn.Value) : (DateTime?)null,
					Staffed = counts.Posts > 0 ? counts.Staffed > 0 : (bool?)null,
					StaffedPosts = counts.Staffed,
					Posts = counts.Posts,
					Notices = notices.Where(n => n.PublicConditionLocationId == location.PublicConditionLocationId).Select(Notice).ToList(),
					Marine = marine.TryGetValue(location.DepartmentGroupId, out var conditions) ? PublicMarine(conditions, Local) : null
				});
			}

			page.Notices = notices.Where(n => !n.PublicConditionLocationId.HasValue).Select(Notice).ToList();
			page.WeatherAlerts = await WeatherAlertsAsync(board, department, now);
			return page;
		}

		/// <summary>Marine conditions of the page's locations by station group, when the board shows them. A NOAA failure never fails the page.</summary>
		private async Task<Dictionary<int, MarineConditionsLocation>> MarineAsync(PublicConditionBoard board, List<PublicConditionLocation> locations)
		{
			if (!board.ShowMarineConditions || locations.Count == 0)
				return new Dictionary<int, MarineConditionsLocation>();
			try
			{
				var conditions = await _marine.GetConditionsAsync(board.DepartmentId, locations.Select(l => l.DepartmentGroupId).Distinct().ToList());
				return conditions.GroupBy(c => c.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First());
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public conditions: marine conditions could not be read.");
				return new Dictionary<int, MarineConditionsLocation>();
			}
		}

		/// <summary>The allowlisted public subset of a location's marine conditions; null when nothing current is known.</summary>
		public static PublicConditionsPageMarine PublicMarine(MarineConditionsLocation conditions, Func<DateTime, DateTime> local)
		{
			if (conditions == null) return null;
			var firstPeriod = conditions.Surf?.Periods.FirstOrDefault();
			var marine = new PublicConditionsPageMarine
			{
				WaterTemperatureC = conditions.WaterTemperatureC,
				WaveHeightM = conditions.Buoy?.WaveHeightM,
				WavePeriodS = conditions.Buoy?.DominantWavePeriodS,
				RipCurrentRisk = conditions.RipCurrentRisk,
				SurfHeight = PublicConditionCatalog.CleanText(firstPeriod?.Value("Surf Height") ?? firstPeriod?.Value("Surf"), 100),
				ObservedOnUtc = conditions.Buoy?.ObservedOnUtc ?? conditions.WaterTemperatureObservedOnUtc,
				SurfForecastIssuedOnUtc = conditions.Surf != null ? conditions.SurfIssuedOnUtc : null,
				NextTides = conditions.NextTides.Take(2).Select(t => new PublicConditionsPageTide { High = t.High, HeightM = t.HeightM, TimeUtc = t.TimeUtc, TimeLocal = local(t.TimeUtc) }).ToList()
			};
			marine.ObservedOnLocal = marine.ObservedOnUtc.HasValue ? local(marine.ObservedOnUtc.Value) : (DateTime?)null;
			marine.SurfForecastIssuedOnLocal = marine.SurfForecastIssuedOnUtc.HasValue ? local(marine.SurfForecastIssuedOnUtc.Value) : (DateTime?)null;

			var empty = !marine.WaterTemperatureC.HasValue && !marine.WaveHeightM.HasValue && marine.RipCurrentRisk == null && marine.SurfHeight == null && marine.NextTides.Count == 0;
			return empty ? null : marine;
		}

		/// <summary>
		/// Per location: how many counted units are on duty and how many are counted. A unit counts when it belongs to the location's station
		/// (and, when the board lists unit types, has one of them); it is on duty when its latest status, no older than the board's maximum age,
		/// means available or committed (a custom status by its base type).
		/// </summary>
		private async Task<Dictionary<int, (int Staffed, int Posts)>> StaffingAsync(int departmentId, PublicConditionBoard board, List<PublicConditionLocation> locations, List<Unit> units)
		{
			var result = new Dictionary<int, (int Staffed, int Posts)>();
			if (board.StaffingWording == (int)PublicStaffingWordings.Hidden || locations.Count == 0)
				return result;

			var types = new HashSet<string>(PublicConditionCatalog.ParseNames(board.StaffingUnitTypes), StringComparer.OrdinalIgnoreCase);
			var byGroup = locations.GroupBy(l => l.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().PublicConditionLocationId);
			var counted = units.Where(u => u != null && u.DepartmentId == departmentId && u.StationGroupId.HasValue && byGroup.ContainsKey(u.StationGroupId.Value)
				&& (types.Count == 0 || (u.Type != null && types.Contains(u.Type.Trim())))).ToList();
			if (counted.Count == 0)
				return result;

			var states = (await _units.GetAllLatestStatusForUnitsByDepartmentIdAsync(departmentId) ?? new List<UnitState>())
				.Where(s => s != null).GroupBy(s => s.UnitId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Timestamp).First());
			var oldest = UtcNow.AddHours(-Math.Clamp(board.StaffingMaxAgeHours, PublicConditionBoard.MinStaffingMaxAgeHours, PublicConditionBoard.MaxStaffingMaxAgeHours));

			foreach (var unit in counted)
			{
				var locationId = byGroup[unit.StationGroupId.Value];
				result.TryGetValue(locationId, out var counts);
				counts.Posts++;
				if (states.TryGetValue(unit.UnitId, out var state) && state.Timestamp >= oldest)
				{
					state.Unit ??= unit;
					var detail = await _customStates.GetCustomUnitStateAsync(state);
					var availability = detail == null ? AvailabilityClass.Unknown : AvailabilityMatrix.ForCustomBaseType(detail.BaseType);
					if (availability == AvailabilityClass.Available || availability == AvailabilityClass.Committed)
						counts.Staffed++;
				}
				result[locationId] = counts;
			}
			return result;
		}

		private async Task<List<PublicConditionsPageWeatherAlert>> WeatherAlertsAsync(PublicConditionBoard board, Department department, DateTime now)
		{
			var alerts = new List<PublicConditionsPageWeatherAlert>();
			if (board.WeatherAlertMode == (int)PublicWeatherAlertModes.Off)
				return alerts;

			List<WeatherAlert> active;
			try { active = await _weather.GetActiveAlertsByDepartmentIdAsync(board.DepartmentId) ?? new List<WeatherAlert>(); }
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public conditions: weather alerts failed.");
				return alerts;
			}

			var events = new HashSet<string>(PublicConditionCatalog.ParseNames(board.WeatherAlertEvents), StringComparer.OrdinalIgnoreCase);
			var severeOnly = board.WeatherAlertMode == (int)PublicWeatherAlertModes.SevereAndExtreme;
			foreach (var alert in active.Where(a => a != null && a.DepartmentId == board.DepartmentId && (!a.ExpiresUtc.HasValue || a.ExpiresUtc.Value > now))
				.Where(a => !severeOnly || a.Severity <= (int)WeatherAlertSeverity.Severe)
				.Where(a => events.Count == 0 || (a.Event != null && events.Contains(a.Event.Trim())))
				.OrderBy(a => a.Severity).ThenByDescending(a => a.EffectiveUtc).Take(MaxWeatherAlerts))
			{
				alerts.Add(new PublicConditionsPageWeatherAlert
				{
					Event = alert.Event,
					Headline = alert.Headline,
					Severity = alert.Severity,
					Area = PublicConditionCatalog.CleanText(alert.AreaDescription, 300),
					Instruction = PublicConditionCatalog.CleanText(alert.Instruction, MaxInstructionLength, multiline: true),
					ExpiresOnUtc = alert.ExpiresUtc,
					ExpiresOnLocal = alert.ExpiresUtc.HasValue ? DateTime.SpecifyKind(alert.ExpiresUtc.Value, DateTimeKind.Utc).TimeConverter(department) : (DateTime?)null
				});
			}
			return alerts;
		}

		#endregion

		#region Helpers

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId))
					names[person.UserId] = person.Name?.Trim();
			return names;
		}

		private static string NameOf(Dictionary<string, string> names, string userId) =>
			!string.IsNullOrWhiteSpace(userId) && names.TryGetValue(userId, out var name) ? name : null;

		private static object Snapshot(PublicConditionBoard board) => new
		{
			// Every setting the board save writes, the link token excepted.
			board.IsEnabled, board.Title, board.Intro, board.LevelSet, board.StaffingWording, board.StaffingUnitTypes, board.StaffingMaxAgeHours, board.WeatherAlertMode,
			board.WeatherAlertEvents, board.EmbedEnabled, board.EmbedOrigins, board.ShowMarineConditions
		};

		private Task AuditAsync(int departmentId, string userId, int boardId, string action, object data) => _audit.InsertAsync(new AuditLog
		{
			DepartmentId = departmentId,
			ObjectDepartmentId = departmentId,
			UserId = userId,
			ObjectId = boardId.ToString(),
			LogType = (int)AuditLogTypes.PublicConditionsBoardChanged,
			LoggedOn = UtcNow,
			Successful = true,
			Message = nameof(AuditLogTypes.PublicConditionsBoardChanged),
			ServerName = Environment.MachineName,
			Data = JsonConvert.SerializeObject(new { Action = action, Details = data })
		}, CancellationToken.None);

		/// <summary>One cached page build, shared by concurrent requests: set once, never changed (a newer build replaces the entry).</summary>
		private sealed class CachedPage
		{
			public CachedPage(Lazy<Task<PublicConditionsPage>> page, DateTime expiresUtc)
			{
				Page = page;
				ExpiresUtc = expiresUtc;
			}

			public readonly Lazy<Task<PublicConditionsPage>> Page;
			public readonly DateTime ExpiresUtc;
		}

		#endregion
	}
}
