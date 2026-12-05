using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// People Counts (generic people-count ingest; lifeguard use case G2b, also conventions, venues and events). Areas belong to a station
	/// or venue group; counts arrive from counting systems through the v4 API (department API key scope peoplecounts.write) or as head
	/// counts from members holding RecordPeopleCounts. Each count is stored under its area and minute (repeats are harmless), the hours it
	/// touches are recomputed from the readings, the area's newest count moves forward, and a fresh occupancy count that crosses the
	/// area's nearly-full threshold or capacity raises one workflow event per crossing (324-326). Readings are kept 35 days; the hourly rows
	/// stay for the report. Counts only: the API has no field for an image, a device or a person.
	/// </summary>
	public class PeopleCountsService : IPeopleCountsService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.PeopleCounts.PeopleCounts", typeof(SupportedLocales).Assembly);
		private static readonly TimeSpan MenuCache = TimeSpan.FromDays(1);
		private static readonly ConcurrentDictionary<int, DateTime> PruneMarks = new ConcurrentDictionary<int, DateTime>();

		private readonly IPeopleCountsRepository _repository;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPermissionsService _permissions;
		private readonly IPersonnelRolesService _roles;
		private readonly ICacheProvider _cache;
		private readonly IEventAggregator _events;
		private readonly TimeProvider _clock;

		public PeopleCountsService(IPeopleCountsRepository repository, IDepartmentsService departments, IDepartmentGroupsService groups, IPermissionsService permissions,
			IPersonnelRolesService roles, ICacheProvider cache, IEventAggregator events, TimeProvider clock)
		{
			_repository = repository;
			_departments = departments;
			_groups = groups;
			_permissions = permissions;
			_roles = roles;
			_cache = cache;
			_events = events;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

		private static string MenuCacheKey(int departmentId) => "PeopleCountAreasAny:" + departmentId.ToString(CultureInfo.InvariantCulture);

		/// <summary>A PeopleCounts string in <paramref name="culture"/>, or the English fallback.</summary>
		public static string Localized(string key, string fallback, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
		}

		/// <summary>Forgets when each department's old readings were last pruned (tests).</summary>
		public static void ResetPruneMarks() => PruneMarks.Clear();

		#region Areas

		public async Task<List<PeopleCountArea>> GetAreasAsync(int departmentId) =>
			((await _repository.GetAreasForDepartmentAsync(departmentId)) ?? new List<PeopleCountArea>()).Where(a => a != null && a.DepartmentId == departmentId).ToList();

		public async Task<PeopleCountSaveResult> SaveAreaAsync(int departmentId, PeopleCountAreaInput input, string userId, CancellationToken cancellationToken = default)
		{
			if (input == null) return new PeopleCountSaveResult { Error = "ErrorNotFound" };
			var name = input.Name?.Trim();
			if (string.IsNullOrEmpty(name)) return new PeopleCountSaveResult { Error = "ErrorNameRequired" };
			if (name.Length > PeopleCountFormat.NameMaxLength) return new PeopleCountSaveResult { Error = "ErrorNameTooLong" };
			var code = PeopleCountFormat.NormalizeCode(input.Code);
			if (!PeopleCountFormat.IsValidCode(code)) return new PeopleCountSaveResult { Error = "ErrorCode" };
			if (input.Capacity.HasValue && (input.Capacity.Value < 1 || input.Capacity.Value > PeopleCountFormat.MaxCount))
				return new PeopleCountSaveResult { Error = "ErrorCapacity" };
			var warning = input.WarningPercent ?? PeopleCountFormat.DefaultWarningPercent;
			if (warning < PeopleCountFormat.MinWarningPercent || warning > PeopleCountFormat.MaxWarningPercent)
				return new PeopleCountSaveResult { Error = "ErrorWarningPercent" };

			if (input.DepartmentGroupId.HasValue)
			{
				var groups = (await _groups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>();
				if (!groups.Any(g => g != null && g.DepartmentId == departmentId && g.DepartmentGroupId == input.DepartmentGroupId.Value))
					return new PeopleCountSaveResult { Error = "ErrorGroup" };
			}

			var areas = await GetAreasAsync(departmentId);
			PeopleCountArea area;
			if (input.PeopleCountAreaId == 0)
			{
				if (areas.Count >= PeopleCountFormat.MaxAreasPerDepartment) return new PeopleCountSaveResult { Error = "ErrorTooManyAreas" };
				area = new PeopleCountArea { DepartmentId = departmentId, CreatedOn = UtcNow, CreatedByUserId = userId };
			}
			else
			{
				area = areas.FirstOrDefault(a => a.PeopleCountAreaId == input.PeopleCountAreaId);
				if (area == null) return new PeopleCountSaveResult { Error = "ErrorNotFound" };
			}
			if (areas.Any(a => a.PeopleCountAreaId != area.PeopleCountAreaId && string.Equals(a.Code, code, StringComparison.Ordinal)))
				return new PeopleCountSaveResult { Error = "ErrorCodeTaken" };

			area.Name = name;
			area.Code = code;
			area.DepartmentGroupId = input.DepartmentGroupId;
			area.Capacity = input.Capacity;
			area.WarningPercent = warning;
			area.SortOrder = input.SortOrder;
			area.IsActive = input.IsActive;
			area.UpdatedOn = UtcNow;
			area.UpdatedByUserId = userId;

			if (area.PeopleCountAreaId == 0)
			{
				area.AlertLevel = (int)PeopleCountLevels.Normal;
				await _repository.InsertAsync(area, cancellationToken);
			}
			else
			{
				// Settings only: a count stored while the form was open keeps its occupancy, and the level is read again from the newest
				// stored count at the write, quietly (an alert is for a count crossing a line, not a line moving).
				var level = await _repository.UpdateAreaSettingsAsync(area, cancellationToken);
				if (!level.HasValue) return new PeopleCountSaveResult { Error = "ErrorNotFound" };
				area.AlertLevel = level.Value;
			}
			await _cache.RemoveAsync(MenuCacheKey(departmentId));
			return new PeopleCountSaveResult { Area = area };
		}

		public async Task<PeopleCountSaveResult> DeleteAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default)
		{
			var area = (await GetAreasAsync(departmentId)).FirstOrDefault(a => a.PeopleCountAreaId == areaId);
			if (area == null) return new PeopleCountSaveResult { Error = "ErrorNotFound" };
			// The area, its readings and its hours go together or not at all.
			if (!await _repository.DeleteAreaAsync(departmentId, areaId, cancellationToken))
				return new PeopleCountSaveResult { Error = "ErrorNotFound" };
			await _cache.RemoveAsync(MenuCacheKey(departmentId));
			return new PeopleCountSaveResult { Area = area };
		}

		public async Task<bool> ShowInMenuAsync(int departmentId, bool departmentAdmin)
		{
			if (departmentAdmin) return true;
			var cached = Config.SystemBehaviorConfig.CacheEnabled ? await _cache.GetStringAsync(MenuCacheKey(departmentId)) : null;
			if (cached == "1" || cached == "0") return cached == "1";
			var any = (await GetAreasAsync(departmentId)).Any(a => a.IsActive);
			if (Config.SystemBehaviorConfig.CacheEnabled)
				await _cache.SetStringAsync(MenuCacheKey(departmentId), any ? "1" : "0", MenuCache);
			return any;
		}

		#endregion Areas

		#region Counts

		private static PeopleCountRejection Reject(int index, string area, string code, string message) =>
			new PeopleCountRejection { Index = index, Area = area, Code = code, Message = message };

		private static DateTime AsUtc(DateTime value) => value.Kind switch
		{
			DateTimeKind.Utc => value,
			DateTimeKind.Local => value.ToUniversalTime(),
			_ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
		};

		public async Task<PeopleCountSubmitResult> SubmitAsync(int departmentId, IList<PeopleCountInput> counts, PeopleCountSources source, string userId,
			CancellationToken cancellationToken = default)
		{
			var result = new PeopleCountSubmitResult();
			if (counts == null || counts.Count == 0) return result;
			if (counts.Count > PeopleCountFormat.MaxReadingsPerRequest)
				throw new ArgumentException($"Send at most {PeopleCountFormat.MaxReadingsPerRequest} counts in one request.", nameof(counts));

			var areas = (await GetAreasAsync(departmentId)).GroupBy(a => a.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
			var now = UtcNow;
			var oldest = now.AddDays(-PeopleCountFormat.MaxAgeDays);
			var latest = now.AddMinutes(PeopleCountFormat.MaxFutureMinutes);
			var readings = new Dictionary<(int Area, DateTime Minute), PeopleCountReading>();
			// The inputs merged into each reading, so a reading the repository could not store (its area deleted since the list above was
			// read) turns back into rejections of those inputs.
			var inputs = new Dictionary<(int Area, DateTime Minute), List<(int Index, string Code)>>();

			for (var i = 0; i < counts.Count; i++)
			{
				var count = counts[i];
				var code = PeopleCountFormat.NormalizeCode(count?.Area);
				if (code == null || !areas.TryGetValue(code, out var area))
				{
					result.Rejected.Add(Reject(i, count?.Area, PeopleCountRejectionCodes.UnknownArea, "No area of this department has this code."));
					continue;
				}
				if (!area.IsActive)
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.InactiveArea, "The area is switched off."));
					continue;
				}
				if (!count.Time.HasValue)
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.NoTime, "A count needs its time (UTC, ISO 8601)."));
					continue;
				}
				var time = PeopleCountMath.ToMinute(AsUtc(count.Time.Value));
				if (time < PeopleCountMath.ToMinute(oldest))
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.TooOld, $"Counts older than {PeopleCountFormat.MaxAgeDays} days are not accepted."));
					continue;
				}
				if (time > latest)
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.InFuture, "The count's time is in the future; check the sender's clock and time zone."));
					continue;
				}
				var hasFlow = count.Entries.HasValue || count.Exits.HasValue;
				if (!count.Occupancy.HasValue && !hasFlow)
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.NoCount, "A count needs occupancy, entries or exits."));
					continue;
				}
				if (new[] { count.Occupancy, count.Entries, count.Exits }.Any(v => v.HasValue && (v.Value < 0 || v.Value > PeopleCountFormat.MaxCount)))
				{
					result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.OutOfRange, $"Counts run from 0 to {PeopleCountFormat.MaxCount}."));
					continue;
				}
				if (hasFlow)
				{
					if (!count.Minutes.HasValue || !PeopleCountFormat.IntervalMinutes.Contains(count.Minutes.Value))
					{
						result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.BadInterval,
							"Entries and exits need minutes: " + string.Join(", ", PeopleCountFormat.IntervalMinutes) + "."));
						continue;
					}
					if (time.Minute % count.Minutes.Value != 0)
					{
						result.Rejected.Add(Reject(i, code, PeopleCountRejectionCodes.MisalignedInterval,
							$"A {count.Minutes.Value}-minute interval starts on a multiple of {count.Minutes.Value} minutes past the hour."));
						continue;
					}
				}

				// Two counts for the same area and minute in one request: the later one wins, part by part, as it would on a second request.
				// Each input is counted as accepted: its parts are applied, as they would be on a request of their own.
				if (!readings.TryGetValue((area.PeopleCountAreaId, time), out var reading))
				{
					readings[(area.PeopleCountAreaId, time)] = reading = new PeopleCountReading
					{
						PeopleCountAreaId = area.PeopleCountAreaId, DepartmentId = departmentId, ObservedOn = time, Source = (int)source, ReceivedOn = now,
						EnteredByUserId = source == PeopleCountSources.Manual ? userId : null
					};
					inputs[(area.PeopleCountAreaId, time)] = new List<(int Index, string Code)>();
				}
				inputs[(area.PeopleCountAreaId, time)].Add((i, code));
				if (count.Occupancy.HasValue) reading.Occupancy = count.Occupancy;
				if (hasFlow)
				{
					reading.Entries = count.Entries;
					reading.Exits = count.Exits;
					reading.IntervalMinutes = count.Minutes.Value;
				}
				result.Accepted++;
			}

			if (readings.Count == 0) return result;

			// A reading whose area was deleted after the list above was read is not stored: its inputs are rejected, not accepted, and its
			// area gets no hour rebuild, newest count or level change.
			var stored = new List<PeopleCountReading>();
			foreach (var pair in readings)
			{
				if (await _repository.UpsertReadingAsync(pair.Value, cancellationToken))
				{
					stored.Add(pair.Value);
					continue;
				}
				foreach (var input in inputs[pair.Key])
				{
					result.Accepted--;
					result.Rejected.Add(Reject(input.Index, input.Code, PeopleCountRejectionCodes.UnknownArea, "No area of this department has this code."));
				}
			}
			if (stored.Count < readings.Count)
				result.Rejected = result.Rejected.OrderBy(r => r.Index).ToList();
			if (stored.Count == 0) return result;

			// Each touched hour is rebuilt from all of its stored readings, one recompute per area at a time (see RecomputeHourAsync).
			foreach (var touched in stored.Select(r => (r.PeopleCountAreaId, Hour: PeopleCountMath.ToHour(r.ObservedOn))).Distinct())
				await _repository.RecomputeHourAsync(departmentId, touched.PeopleCountAreaId, touched.Hour,
					hourReadings => PeopleCountMath.Hour(departmentId, touched.PeopleCountAreaId, touched.Hour, hourReadings, now), cancellationToken);

			Dictionary<int, string> stationNames = null;
			foreach (var group in stored.GroupBy(r => r.PeopleCountAreaId))
			{
				var newest = group.OrderByDescending(r => r.ObservedOn).First();
				await _repository.UpdateLatestAsync(group.Key, newest.ObservedOn, null, cancellationToken);
				var newestOccupancy = group.Where(r => r.Occupancy.HasValue).OrderByDescending(r => r.ObservedOn).FirstOrDefault();
				if (newestOccupancy == null) continue;
				await _repository.UpdateLatestAsync(group.Key, newestOccupancy.ObservedOn, newestOccupancy.Occupancy, cancellationToken);

				// A late count from the past never alerts. Whether the area has a capacity (no capacity, no levels) is decided by MoveLevelAsync
				// from the area as stored now, not from the copy this request loaded: a capacity set after that load still levels this count.
				if (newestOccupancy.ObservedOn < now.AddMinutes(-PeopleCountFormat.FreshMinutes))
					continue;
				var crossing = await MoveLevelAsync(departmentId, group.Key, newestOccupancy.ObservedOn, newestOccupancy.Occupancy.Value, now, cancellationToken);
				if (crossing == null) continue;

				var (area, change) = crossing.Value;
				string stationName = null;
				if (area.DepartmentGroupId.HasValue)
				{
					stationNames ??= await StationNamesForEventAsync(departmentId);
					stationNames.TryGetValue(area.DepartmentGroupId.Value, out stationName);
				}
				ContentWorkflowContext.Publish(_events, new PeopleCountWorkflowEvent
				{
					DepartmentId = departmentId, Change = change, AreaId = area.PeopleCountAreaId, AreaName = area.Name, AreaCode = area.Code,
					StationGroupId = area.DepartmentGroupId ?? 0, StationName = stationName, Occupancy = newestOccupancy.Occupancy.Value, Capacity = area.Capacity.Value,
					WarningPercent = area.WarningPercent, PercentOfCapacity = Math.Round(newestOccupancy.Occupancy.Value * 100m / area.Capacity.Value, 1),
					CountedOn = newestOccupancy.ObservedOn, OccurredOn = now
				});
			}

			await PruneAsync(departmentId, now, cancellationToken);
			return result;
		}

		/// <summary>How many times a level change is tried again after the area moved under it (another count, a settings save).</summary>
		private const int LevelAttempts = 3;

		/// <summary>
		/// Moves the area's level for the count <paramref name="occupancy"/> at <paramref name="observedOn"/>, from the area as stored now
		/// (its level, capacity and threshold, not the copy this request loaded). Only while that count is still the area's newest: a newer
		/// count, or a replacement in the same minute, decides instead in its own request. The change is written only if the level and the
		/// newest count are still what was read, and the capacity and threshold it was judged against are still the stored ones, so two
		/// requests never both alert one crossing, an older count never leaves its level beside a newer count, and a settings save made
		/// meanwhile never has a level from the old capacity written over the one it set. Returns the area and the workflow change to raise,
		/// or null when nothing is to be raised.
		/// </summary>
		private async Task<(PeopleCountArea Area, PeopleCountWorkflowChanges Change)?> MoveLevelAsync(int departmentId, int areaId, DateTime observedOn, int occupancy,
			DateTime now, CancellationToken cancellationToken)
		{
			for (var attempt = 0; attempt < LevelAttempts; attempt++)
			{
				var area = await _repository.GetAreaAsync(departmentId, areaId, cancellationToken);
				if (area == null || !area.Capacity.HasValue || area.LastOccupancyOn != observedOn || area.LastOccupancy != occupancy)
					return null;
				var current = (PeopleCountLevels)area.AlertLevel;
				var next = PeopleCountMath.NextLevel(current, occupancy, area.Capacity, area.WarningPercent);
				if (next == current)
					return null;
				if (!await _repository.TrySetAlertLevelAsync(areaId, (int)current, (int)next, now, observedOn, occupancy, area.Capacity.Value, area.WarningPercent,
						cancellationToken))
					continue;
				area.AlertLevel = (int)next;

				PeopleCountWorkflowChanges? change = next == PeopleCountLevels.Full ? PeopleCountWorkflowChanges.Full
					: next == PeopleCountLevels.NearlyFull && current == PeopleCountLevels.Normal ? PeopleCountWorkflowChanges.NearlyFull
					: next == PeopleCountLevels.Normal ? PeopleCountWorkflowChanges.BackToNormal : (PeopleCountWorkflowChanges?)null;
				return change.HasValue ? (area, change.Value) : null;
			}
			return null;
		}

		/// <summary>Station names for a workflow event; a failed lookup leaves the name out rather than losing an event whose level is already stored.</summary>
		private async Task<Dictionary<int, string>> StationNamesForEventAsync(int departmentId)
		{
			try
			{
				return await GroupNamesAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "People counts: station names could not be read for a capacity alert.");
				return new Dictionary<int, string>();
			}
		}

		/// <summary>After a failed prune, the next one is tried this much later rather than the next day.</summary>
		private static readonly TimeSpan PruneRetry = TimeSpan.FromMinutes(10);

		/// <summary>Deletes readings past retention, at most once a day per department (the hourly rows built from them stay).</summary>
		private async Task PruneAsync(int departmentId, DateTime now, CancellationToken cancellationToken)
		{
			if (PruneMarks.TryGetValue(departmentId, out var last) && now - last < TimeSpan.FromDays(1)) return;
			// The mark is taken before the delete so concurrent requests do not all prune at once; a failed delete moves it back so the
			// next attempt comes after PruneRetry, not a day later.
			PruneMarks[departmentId] = now;
			try
			{
				await _repository.DeleteReadingsBeforeAsync(departmentId, now.AddDays(-PeopleCountFormat.ReadingRetentionDays), cancellationToken);
			}
			catch (Exception ex)
			{
				PruneMarks.TryUpdate(departmentId, now - TimeSpan.FromDays(1) + PruneRetry, now);
				Logging.LogException(ex, "People counts: old readings could not be pruned.");
			}
		}

		/// <summary>Who may enter head counts: department admins everywhere; otherwise RecordPeopleCounts (no row: group admins, own group).</summary>
		public async Task<HashSet<int>> GetRecordableAreaIdsAsync(int departmentId, string userId)
		{
			var allowed = new HashSet<int>();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return allowed;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) return allowed;
			var areas = (await GetAreasAsync(departmentId)).Where(a => a.IsActive).ToList();
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true)
			{
				allowed.UnionWith(areas.Select(a => a.PeopleCountAreaId));
				return allowed;
			}

			var group = await _groups.GetGroupForUserAsync(userId, departmentId);
			var groupId = group != null && group.DepartmentId == departmentId ? group.DepartmentGroupId : (int?)null;
			var isGroupAdmin = groupId.HasValue && group.IsUserGroupAdmin(userId);
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.RecordPeopleCounts);
			var action = permission != null ? (PermissionActions)permission.Action : PermissionActions.DepartmentAndGroupAdmins;
			var lockedToGroup = permission?.LockToGroup ?? true;
			bool holds;
			switch (action)
			{
				case PermissionActions.DepartmentAndGroupAdmins:
					holds = isGroupAdmin;
					break;
				case PermissionActions.DepartmentAdminsAndSelectRoles:
					var roles = ((await _roles.GetRolesForUserAsync(userId, departmentId)) ?? new List<PersonnelRole>())
						.Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId).ToList();
					holds = permission != null && PermissionRights.Holds(permission, false, false, roles);
					break;
				case PermissionActions.Everyone:
					holds = true;
					break;
				default:
					holds = false;
					break;
			}
			if (!holds) return allowed;
			allowed.UnionWith(areas.Where(a => !lockedToGroup || (groupId.HasValue && a.DepartmentGroupId == groupId.Value)).Select(a => a.PeopleCountAreaId));
			return allowed;
		}

		public async Task<PeopleCountSubmitResult> RecordHeadCountAsync(int departmentId, string userId, int areaId, int occupancy, CancellationToken cancellationToken = default)
		{
			if (!(await GetRecordableAreaIdsAsync(departmentId, userId)).Contains(areaId))
				throw new UnauthorizedAccessException("Recording people counts for this area is not authorized.");
			var area = (await GetAreasAsync(departmentId)).First(a => a.PeopleCountAreaId == areaId);
			return await SubmitAsync(departmentId, new List<PeopleCountInput> { new PeopleCountInput { Area = area.Code, Time = UtcNow, Occupancy = occupancy } },
				PeopleCountSources.Manual, userId, cancellationToken);
		}

		#endregion Counts

		#region Live

		private async Task<Dictionary<int, string>> GroupNamesAsync(int departmentId) =>
			((await _groups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId).GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);

		private async Task<Department> DepartmentAsync(int departmentId) =>
			await _departments.GetDepartmentByIdAsync(departmentId, false) ?? new Department { DepartmentId = departmentId };

		public async Task<PeopleCountLiveView> GetLiveAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var now = UtcNow;
			var view = new PeopleCountLiveView { GeneratedOnUtc = now };
			var areas = (await GetAreasAsync(departmentId)).Where(a => a.IsActive).ToList();
			if (areas.Count == 0) return view;

			var department = await DepartmentAsync(departmentId);
			var names = await GroupNamesAsync(departmentId);
			var todayStart = now.TimeConverter(department).Date.DepartmentLocalToUtc(department);
			var hours = await _repository.GetHoursAsync(departmentId, PeopleCountMath.ToHour(todayStart), now.AddHours(1), cancellationToken);
			var today = hours.Where(h => h.HourStart.AddHours(1) > todayStart).ToLookup(h => h.PeopleCountAreaId);

			foreach (var stationAreas in areas.GroupBy(a => a.DepartmentGroupId)
				.OrderBy(g => g.Key.HasValue && names.ContainsKey(g.Key.Value) ? 0 : 1)
				.ThenBy(g => g.Key.HasValue && names.TryGetValue(g.Key.Value, out var n) ? n : null, StringComparer.CurrentCultureIgnoreCase))
			{
				var station = new PeopleCountLiveStation
				{
					DepartmentGroupId = stationAreas.Key,
					Name = stationAreas.Key.HasValue && names.TryGetValue(stationAreas.Key.Value, out var stationName) ? stationName : null
				};
				foreach (var area in stationAreas.OrderBy(a => a.SortOrder).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
				{
					var rows = today[area.PeopleCountAreaId].ToList();
					var stale = !area.LastOccupancyOn.HasValue || area.LastOccupancyOn.Value < now.AddMinutes(-PeopleCountFormat.FreshMinutes);
					var live = new PeopleCountLiveArea
					{
						Area = area,
						StationName = station.Name,
						Occupancy = area.LastOccupancy,
						OccupancyOn = area.LastOccupancyOn,
						Stale = stale,
						EntriesToday = rows.Any(r => r.Entries.HasValue) ? rows.Sum(r => r.Entries ?? 0) : (int?)null,
						ExitsToday = rows.Any(r => r.Exits.HasValue) ? rows.Sum(r => r.Exits ?? 0) : (int?)null,
						PeakToday = rows.Any(r => r.OccupancyPeak.HasValue) ? rows.Max(r => r.OccupancyPeak ?? 0) : (int?)null
					};
					if (area.Capacity.HasValue && area.LastOccupancy.HasValue && !stale)
					{
						live.Level = (PeopleCountLevels)area.AlertLevel;
						live.PercentOfCapacity = Math.Round(area.LastOccupancy.Value * 100m / area.Capacity.Value, 1);
					}
					station.Areas.Add(live);
				}
				view.Stations.Add(station);
			}
			return view;
		}

		#endregion Live

		#region Report

		public async Task<(DateTime From, DateTime To)> DefaultPeriodAsync(int departmentId)
		{
			var today = UtcNow.TimeConverter(await DepartmentAsync(departmentId)).Date;
			return (today.AddDays(-29), today);
		}

		/// <summary>
		/// Running sums for one UTC hour across the areas. <see cref="Local"/> is its department-time label: the hour repeated when the clock
		/// falls back gives two slots with one label, kept apart so neither hour's occupancy is added to the other's.
		/// </summary>
		private sealed class Slot
		{
			public DateTime Local;
			public decimal Occupancy;
			public bool HasOccupancy;
			public int Entries;
			public bool HasEntries;
			public int Exits;
			public bool HasExits;
		}

		public async Task<PeopleCountReport> BuildReportAsync(int departmentId, DateTime from, DateTime to, int? stationGroupId, int? areaId, CancellationToken cancellationToken = default)
		{
			var department = await DepartmentAsync(departmentId);
			var today = UtcNow.TimeConverter(department).Date;
			from = from.Date;
			to = to.Date;
			if (from.Year < 2000 || to < from || to > today || (to - from).Days + 1 > PeopleCountReport.MaxPeriodDays)
				throw new ArgumentOutOfRangeException(nameof(to), "Choose a period of at most " + PeopleCountReport.MaxPeriodDays + " days that ends today or earlier.");

			var granularity = PeopleCountMath.GranularityFor(from, to);
			var report = new PeopleCountReport
			{
				From = from, To = to, StationGroupId = stationGroupId, AreaId = areaId, GeneratedOnUtc = UtcNow, Granularity = granularity,
				Trend = PeopleCountMath.Buckets(from, to, granularity), Days = PeopleCountMath.Buckets(from, to, PeopleCountGranularity.Day)
			};
			var names = await GroupNamesAsync(departmentId);
			if (stationGroupId.HasValue) report.StationName = names.TryGetValue(stationGroupId.Value, out var stationName) ? stationName : null;

			var areas = (await GetAreasAsync(departmentId))
				.Where(a => (!stationGroupId.HasValue || a.DepartmentGroupId == stationGroupId) && (!areaId.HasValue || a.PeopleCountAreaId == areaId)).ToList();
			if (areaId.HasValue) report.AreaName = areas.FirstOrDefault()?.Name;
			if (areas.Count == 0)
			{
				for (var hour = 0; hour < 24; hour++) report.ByHour.Add(new PeopleCountReportHour { Hour = hour });
				return report;
			}
			var areaIds = areas.Select(a => a.PeopleCountAreaId).ToHashSet();
			var hours = (await _repository.GetHoursAsync(departmentId, from.DepartmentLocalToUtc(department), to.AddDays(1).DepartmentLocalToUtc(department), cancellationToken))
				.Where(h => areaIds.Contains(h.PeopleCountAreaId)).ToList();

			var slots = new Dictionary<DateTime, Slot>();
			foreach (var areaGroup in hours.GroupBy(h => h.PeopleCountAreaId))
			{
				var area = areas.First(a => a.PeopleCountAreaId == areaGroup.Key);
				var row = new PeopleCountReportArea { Area = area, StationName = area.DepartmentGroupId.HasValue && names.TryGetValue(area.DepartmentGroupId.Value, out var n) ? n : null };
				long samples = 0;
				decimal weighted = 0m;
				var dates = new HashSet<DateTime>();
				foreach (var hour in areaGroup)
				{
					var local = hour.HourStart.TimeConverter(department);
					var key = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0);
					if (key.Date < from || key.Date > to) continue;
					if (!slots.TryGetValue(hour.HourStart, out var slot)) slots[hour.HourStart] = slot = new Slot { Local = key };
					var counted = false;
					if (hour.Samples > 0 && hour.OccupancyAverage.HasValue)
					{
						slot.Occupancy += hour.OccupancyAverage.Value;
						slot.HasOccupancy = true;
						samples += hour.Samples;
						weighted += hour.OccupancyAverage.Value * hour.Samples;
						if (!row.Peak.HasValue || hour.OccupancyPeak > row.Peak) { row.Peak = hour.OccupancyPeak; row.PeakAt = key; }
						if (area.Capacity.HasValue) row.HoursAtCapacity = (row.HoursAtCapacity ?? 0) + (hour.OccupancyPeak >= area.Capacity ? 1 : 0);
						counted = true;
					}
					if (hour.Entries.HasValue) { slot.Entries += hour.Entries.Value; slot.HasEntries = true; row.Entries = (row.Entries ?? 0) + hour.Entries.Value; counted = true; }
					if (hour.Exits.HasValue) { slot.Exits += hour.Exits.Value; slot.HasExits = true; row.Exits = (row.Exits ?? 0) + hour.Exits.Value; counted = true; }
					if (!counted) continue;
					row.HoursWithCounts++;
					dates.Add(key.Date);
				}
				row.DaysWithCounts = dates.Count;
				row.AverageOccupancy = samples > 0 ? Math.Round(weighted / samples, 1) : null;
				if (row.HoursWithCounts > 0) report.Areas.Add(row);
			}
			foreach (var area in areas.Where(a => report.Areas.All(r => r.Area.PeopleCountAreaId != a.PeopleCountAreaId)))
				report.Areas.Add(new PeopleCountReportArea { Area = area, StationName = area.DepartmentGroupId.HasValue && names.TryGetValue(area.DepartmentGroupId.Value, out var n) ? n : null });
			report.Areas = report.Areas.OrderBy(a => a.StationName == null ? 1 : 0).ThenBy(a => a.StationName, StringComparer.CurrentCultureIgnoreCase)
				.ThenBy(a => a.Area.SortOrder).ThenBy(a => a.Area.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

			void AddTo(PeopleCountTotals totals, Slot slot)
			{
				if (slot.HasEntries) totals.Entries = (totals.Entries ?? 0) + slot.Entries;
				if (slot.HasExits) totals.Exits = (totals.Exits ?? 0) + slot.Exits;
				if (slot.HasOccupancy && (!totals.BusiestHourOccupancy.HasValue || slot.Occupancy > totals.BusiestHourOccupancy))
				{
					totals.BusiestHourOccupancy = slot.Occupancy;
					totals.BusiestHourAt = slot.Local;
				}
			}

			var byDate = slots.Values.GroupBy(s => s.Local.Date).ToDictionary(g => g.Key, g => g.ToList());
			foreach (var bucket in report.Trend.Concat(report.Days).Append(new PeopleCountReportBucket { Start = from, End = to, Totals = report.Totals }))
			{
				foreach (var date in byDate.Keys.Where(d => d >= bucket.Start && d <= bucket.End))
				{
					bucket.Totals.DaysWithCounts++;
					foreach (var slot in byDate[date]) AddTo(bucket.Totals, slot);
				}
			}

			// Averages are over the hours observed (each UTC hour once; the repeated hour of a fall-back day counts as two); "days" counts
			// the department-local days among them.
			for (var hour = 0; hour < 24; hour++)
			{
				var atHour = slots.Values.Where(s => s.Local.Hour == hour).ToList();
				var occupancy = atHour.Where(s => s.HasOccupancy).ToList();
				var entries = atHour.Where(s => s.HasEntries).ToList();
				var entryDays = entries.Select(s => s.Local.Date).Distinct().Count();
				report.ByHour.Add(new PeopleCountReportHour
				{
					Hour = hour,
					Days = occupancy.Select(s => s.Local.Date).Distinct().Count(),
					AverageOccupancy = occupancy.Count > 0 ? Math.Round(occupancy.Sum(s => s.Occupancy) / occupancy.Count, 1) : null,
					Entries = entries.Count > 0 ? entries.Sum(s => s.Entries) : null,
					AverageEntriesPerDay = entryDays > 0 ? Math.Round((decimal)entries.Sum(s => s.Entries) / entryDays, 1) : null
				});
			}

			foreach (var cell in slots.Values.Where(s => s.HasOccupancy).GroupBy(s => (Weekday: ((int)s.Local.DayOfWeek + 6) % 7, s.Local.Hour)).OrderBy(g => g.Key.Weekday).ThenBy(g => g.Key.Hour))
				report.Heat.Add(new PeopleCountHeatCell
				{
					Weekday = cell.Key.Weekday, Hour = cell.Key.Hour, Days = cell.Select(s => s.Local.Date).Distinct().Count(),
					AverageOccupancy = Math.Round(cell.Sum(s => s.Occupancy) / cell.Count(), 1)
				});

			return report;
		}

		public static string Amount(decimal? value, CultureInfo culture) =>
			value.HasValue ? value.Value.ToString(value.Value == decimal.Truncate(value.Value) ? "N0" : "N1", culture) : "—";

		public static string BucketLabel(PeopleCountReportBucket bucket, PeopleCountGranularity granularity, CultureInfo culture) => granularity switch
		{
			PeopleCountGranularity.Day => bucket.Start.ToString("d", culture),
			PeopleCountGranularity.Month => bucket.Start.ToString("Y", culture),
			_ => bucket.Start.ToString("d", culture) + " – " + bucket.End.ToString("d", culture)
		};

		public static string HourLabel(int hour, CultureInfo culture) =>
			new DateTime(2000, 1, 1, hour, 0, 0).ToString(culture.DateTimeFormat.ShortTimePattern.Contains("H") ? "HH:mm" : "h tt", culture);

		public string ToCsv(PeopleCountReport report, CultureInfo culture)
		{
			culture ??= CultureInfo.InvariantCulture;
			string L(string key, string fallback) => Localized(key, fallback, culture);
			string Cell(string value)
			{
				value ??= string.Empty;
				if (value.Length > 0 && "=+-@\t\r".IndexOf(value[0]) >= 0) value = "'" + value;
				return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
			}
			string Plain(decimal? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty;
			string Whole(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
			string Day(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
			string Hour(DateTime? value) => value?.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture) ?? string.Empty;
			var sb = new StringBuilder();
			sb.Append((char)0xFEFF);
			void Line(params string[] cells) => sb.AppendLine(string.Join(",", cells.Select(Cell)));
			void Section(string title) { sb.AppendLine(); Line(title); }

			Line(L("ReportTitle", "People counts"), Day(report.From), Day(report.To), report.AreaName ?? report.StationName ?? L("AllAreas", "All areas"));
			Section(L("Summary", "Summary"));
			Line(L("Measure", "Measure"), L("Value", "Value"));
			Line(L("DaysWithCounts", "Days with counts"), report.Totals.DaysWithCounts.ToString(CultureInfo.InvariantCulture));
			Line(L("Entries", "Entries"), Whole(report.Totals.Entries));
			Line(L("Exits", "Exits"), Whole(report.Totals.Exits));
			Line(L("BusiestHour", "Busiest hour"), Hour(report.Totals.BusiestHourAt));
			Line(L("BusiestHourOccupancy", "Occupancy in the busiest hour"), Plain(report.Totals.BusiestHourOccupancy));

			Section(L("ByArea", "By area"));
			Line(L("Area", "Area"), L("Code", "Code"), L("Station", "Station or venue"), L("Capacity", "Capacity"), L("DaysWithCounts", "Days with counts"),
				L("Peak", "Highest count"), L("PeakAt", "Highest count at"), L("AverageOccupancy", "Average occupancy"), L("Entries", "Entries"), L("Exits", "Exits"),
				L("HoursAtCapacity", "Hours at capacity"));
			foreach (var area in report.Areas)
				Line(area.Area.Name, area.Area.Code, area.StationName ?? string.Empty, Whole(area.Area.Capacity), area.DaysWithCounts.ToString(CultureInfo.InvariantCulture),
					Whole(area.Peak), Hour(area.PeakAt), Plain(area.AverageOccupancy), Whole(area.Entries), Whole(area.Exits), Whole(area.HoursAtCapacity));

			Section(L("ByDay", "By day"));
			Line(L("Date", "Date"), L("Entries", "Entries"), L("Exits", "Exits"), L("BusiestHour", "Busiest hour"), L("BusiestHourOccupancy", "Occupancy in the busiest hour"));
			foreach (var day in report.Days)
				Line(Day(day.Start), Whole(day.Totals.Entries), Whole(day.Totals.Exits), day.Totals.BusiestHourAt?.ToString("HH:00", CultureInfo.InvariantCulture) ?? string.Empty,
					Plain(day.Totals.BusiestHourOccupancy));

			Section(L("ByHour", "By hour of day"));
			Line(L("Hour", "Hour"), L("DaysCounted", "Days counted"), L("AverageOccupancy", "Average occupancy"), L("Entries", "Entries"), L("AverageEntriesPerDay", "Average entries per day"));
			foreach (var hour in report.ByHour)
				Line(hour.Hour.ToString("00", CultureInfo.InvariantCulture) + ":00", hour.Days.ToString(CultureInfo.InvariantCulture), Plain(hour.AverageOccupancy), Whole(hour.Entries),
					Plain(hour.AverageEntriesPerDay));

			if (report.Heat.Count > 0)
			{
				Section(L("HeatMap", "Average occupancy by day of the week and hour"));
				Line(new[] { L("Weekday", "Day of the week") }.Concat(Enumerable.Range(0, 24).Select(h => h.ToString("00", CultureInfo.InvariantCulture))).ToArray());
				for (var weekday = 0; weekday < 7; weekday++)
					Line(new[] { culture.DateTimeFormat.GetDayName((DayOfWeek)((weekday + 1) % 7)) }
						.Concat(Enumerable.Range(0, 24).Select(h => Plain(report.Heat.FirstOrDefault(c => c.Weekday == weekday && c.Hour == h)?.AverageOccupancy))).ToArray());
			}
			return sb.ToString();
		}

		#endregion Report
	}
}
