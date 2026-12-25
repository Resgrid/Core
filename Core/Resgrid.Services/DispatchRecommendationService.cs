using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public partial class DispatchRecommendationService : IDispatchRecommendationService
	{
		private readonly IRunCardsService _runCardsService;
		private readonly IUnitsService _unitsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUserStateService _userStateService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly ICustomStateService _customStateService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IGeoService _geoService;
		private readonly IPersonnelLocationResolver _personnelLocationResolver;
		private readonly IShiftsService _shiftsService;
		private readonly IRunCardActivationsRepository _runCardActivationsRepository;
		private readonly IEventAggregator _eventAggregator;
		private readonly IDepartmentsService _departmentsService;
		private readonly IResponsePackagesService _responsePackagesService;
		private readonly IRunCardDecisionsRepository _runCardDecisionsRepository;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly IOutstandingRequirementsService _outstandingRequirementsService;

		private readonly IDispatchTriggerFactsService _triggerFacts;
		private readonly ICallsService _callsService;

		public DispatchRecommendationService(IRunCardsService runCardsService, IUnitsService unitsService,
			IActionLogsService actionLogsService, IUserStateService userStateService, IPersonnelRolesService personnelRolesService,
			ICustomStateService customStateService, IDepartmentGroupsService departmentGroupsService,
			IDepartmentSettingsService departmentSettingsService, IGeoService geoService,
			IPersonnelLocationResolver personnelLocationResolver, IShiftsService shiftsService,
			IRunCardActivationsRepository runCardActivationsRepository, IEventAggregator eventAggregator,
			IDepartmentsService departmentsService, IResponsePackagesService responsePackagesService,
			IRunCardDecisionsRepository runCardDecisionsRepository, IFeatureToggleService featureToggleService,
			IOutstandingRequirementsService outstandingRequirementsService, IDispatchTriggerFactsService triggerFacts,
			ICallsService callsService)
		{
			_callsService = callsService;
			_triggerFacts = triggerFacts;
			_responsePackagesService = responsePackagesService;
			_runCardDecisionsRepository = runCardDecisionsRepository;
			_featureToggleService = featureToggleService;
			_outstandingRequirementsService = outstandingRequirementsService;
			_runCardsService = runCardsService;
			_unitsService = unitsService;
			_actionLogsService = actionLogsService;
			_userStateService = userStateService;
			_personnelRolesService = personnelRolesService;
			_customStateService = customStateService;
			_departmentGroupsService = departmentGroupsService;
			_departmentSettingsService = departmentSettingsService;
			_geoService = geoService;
			_personnelLocationResolver = personnelLocationResolver;
			_shiftsService = shiftsService;
			_runCardActivationsRepository = runCardActivationsRepository;
			_eventAggregator = eventAggregator;
			_departmentsService = departmentsService;
		}

		public async Task<DispatchRecommendationResult> GetRecommendationAsync(DispatchRecommendationRequest request, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (request == null)
				throw new ArgumentNullException(nameof(request));

			var result = new DispatchRecommendationResult { AlarmLevel = request.TargetAlarmLevel };

			RunCard card;
			if (request.RunCardId.HasValue)
			{
				card = await _runCardsService.GetRunCardByIdAsync(request.RunCardId.Value);

				if (card != null && card.DepartmentId != request.DepartmentId)
					card = null;
			}
			else
			{
				// Protocols P4: one trigger engine for run cards and protocols, with the same facts (zone, local schedule, keywords, POI
				// type at the location, intake source) besides priority, type and the call's time.
				var facts = new DispatchTriggerFacts
				{
					Priority = request.Priority,
					CallTypeName = request.CallTypeName,
					CallTypeId = request.CallTypeId,
					AtUtc = request.LoggedOnUtc.HasValue && request.LoggedOnUtc.Value > DateTime.MinValue.AddDays(1)
						? DateTime.SpecifyKind(request.LoggedOnUtc.Value, DateTimeKind.Utc) : DateTime.UtcNow
				};

				if (_triggerFacts != null)
				{
					await _triggerFacts.FillAsync(request.DepartmentId, facts, new DispatchTriggerCallInput
					{
						Nature = request.Nature,
						Notes = request.Notes,
						Latitude = request.Latitude,
						Longitude = request.Longitude,
						LocationPoiId = request.LocationPoiId,
						CallSource = request.CallSource
					});
				}

				card = await _runCardsService.GetMatchingRunCardAsync(request.DepartmentId, facts);
			}

			if (card == null)
			{
				result.Notes.Add("No run card matches this call's priority and type; manual dispatch flow applies.");
				return result;
			}

			result.MatchedRunCardId = card.RunCardId;
			result.MatchedRunCardName = card.Name;

			var departmentMode = await _departmentSettingsService.GetDispatchRecommendationModeAsync(request.DepartmentId);
			var mode = request.ModeOverride
				?? (card.DispatchModeOverride.HasValue ? (DispatchRecommendationModes)card.DispatchModeOverride.Value : departmentMode);
			result.ModeUsed = mode;

			var departmentAuto = await _departmentSettingsService.GetDispatchRecommendationAutoDispatchAsync(request.DepartmentId);
			result.AutoDispatch = card.AutoDispatchOverride.HasValue ? card.AutoDispatchOverride.Value == 1 : departmentAuto;

			var level = card.AlarmLevels?.FirstOrDefault(l => l.AlarmLevel == request.TargetAlarmLevel);

			if (level == null)
			{
				result.Notes.Add($"Run card '{card.Name}' has no alarm level {request.TargetAlarmLevel}; nothing to add.");
				return result;
			}

			if (mode == DispatchRecommendationModes.Off)
			{
				result.Notes.Add($"Run card '{card.Name}' matched but automatic resource selection is off; use its requirements as a manual checklist.");
				return result;
			}

			var config = await _departmentSettingsService.GetDispatchRecommendationConfigAsync(request.DepartmentId);
			var staffingGate = card.MinimumStaffingLevelOverride ?? config.UnitMinimumStaffingLevel;
			var now = DateTime.UtcNow;

			var context = new RecommendationContext
			{
				Request = request,
				Card = card,
				Level = level,
				Config = config,
				StaffingGate = staffingGate,
				Now = now,
				Result = result,
				CancellationToken = cancellationToken
			};

			await BuildUnitCandidatesAsync(context);
			await BuildPersonnelCandidatesAsync(context);
			await MarkExternalCandidatesAsync(context);

			// Conditional run cards (decision graph, packages, "any of" targets) take their own fill path; a fixed level with no
			// package, or a department with the feature off, continues below exactly as before.
			if (await IsConditionalLevelAsync(request.DepartmentId, level))
			{
				await RunConditionalLevelAsync(context, mode);

				if (config.MoveUpRecommendationsEnabled)
					await RunMoveUpPassAsync(context);

				await FillDisplayNamesAsync(context);
				MarkExternalPicks(context);

				return result;
			}

			if (request.CountDispatchedTowardRequirements)
			{
				context.Level = CountDispatchedTowardLevel(context);

				if (!(context.Level.UnitRequirements?.Any() ?? false) && !(context.Level.RoleRequirements?.Any() ?? false))
				{
					result.Notes.Add($"The resources on the call already cover alarm level {level.AlarmLevel} of run card '{card.Name}'.");
					return result;
				}
			}

			if (config.RestPeriodMinutes > 0)
			{
				context.UnitLastDispatched = await _runCardsService.GetLastUnitDispatchTimesAsync(request.DepartmentId);
				context.UserLastDispatched = await _runCardsService.GetLastUserDispatchTimesAsync(request.DepartmentId);
			}

			context.CallLocation = ResolveCallLocation(request);

			if (mode == DispatchRecommendationModes.StationBased)
				await FillStationBasedAsync(context);
			else if (mode == DispatchRecommendationModes.ClosestUnit)
				await FillClosestUnitAsync(context);

			if (config.MoveUpRecommendationsEnabled)
				await RunMoveUpPassAsync(context);

			await FillDisplayNamesAsync(context);
			MarkExternalPicks(context);

			return result;
		}

		public Task<DispatchRecommendationResult> EnrichCallForDispatchAsync(Call call, int targetAlarmLevel, bool onlyWhenAutoDispatch = false, CancellationToken cancellationToken = default(CancellationToken))
		{
			return EnrichCallForDispatchAsync(call, targetAlarmLevel, onlyWhenAutoDispatch, null, cancellationToken);
		}

		public async Task<DispatchRecommendationResult> EnrichCallForDispatchAsync(Call call, int targetAlarmLevel, bool onlyWhenAutoDispatch, string forcedLeafNodeKey,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			if (call == null)
				throw new ArgumentNullException(nameof(call));

			var location = GeoMath.ParseLatLonString(call.GeoLocationData);

			var request = new DispatchRecommendationRequest
			{
				DepartmentId = call.DepartmentId,
				Priority = call.Priority,
				CallTypeName = call.Type,
				CallTypeId = call.CallTypeId,
				Latitude = location?.Latitude,
				Longitude = location?.Longitude,
				TargetAlarmLevel = targetAlarmLevel,
				// A unit released (stood down) from the call is not on it any more: it can be recommended again.
				AlreadyDispatchedUnitIds = CallDispatchUnitReleases.ActiveUnitIds(call.UnitDispatches).ToList(),
				AlreadyDispatchedUserIds = call.Dispatches?.Select(d => d.UserId).Where(id => !string.IsNullOrWhiteSpace(id) && !call.IsUserReleased(id)).ToList() ?? new List<string>(),
				// The apply below skips anyone with a dispatch row, so a released member it picked would be reported as added while
				// staying released (and the role it was meant to fill unmet): released members are left out of this pass.
				ExcludedUserIds = call.GetReleasedUserIds().ToList(),
				CallId = call.CallId > 0 ? call.CallId : (int?)null,
				ForcedLeafNodeKey = forcedLeafNodeKey,
				// Protocols P4: the determinants of the protocols attached with the call, and the trigger facts.
				ProtocolDeterminants = CallProtocolDeterminant.From(call.Protocols),
				Nature = call.NatureOfCall,
				Notes = call.Notes,
				LocationPoiId = call.LocationPoiId,
				CallSource = call.CallSource,
				// A scheduled call goes out at its dispatch time: that, not when it was typed in, is what card schedules are matched on.
				LoggedOnUtc = call.DispatchOn ?? (call.LoggedOn > DateTime.MinValue.AddDays(1) ? call.LoggedOn : (DateTime?)null)
			};

			var result = await GetRecommendationAsync(request, cancellationToken);

			if (!result.MatchedRunCardId.HasValue)
				return result;

			call.ActiveRunCardId = result.MatchedRunCardId;

			if (targetAlarmLevel > call.AlarmLevel || call.AlarmLevel <= 0)
				call.AlarmLevel = Math.Max(1, targetAlarmLevel);

			if (onlyWhenAutoDispatch && !result.AutoDispatch)
			{
				result.Notes.Add("Auto-dispatch is off; recommendations were computed but not applied to the call.");
				return result;
			}

			WithholdUnpagedExternal(result);

			if (result.Units.Any())
			{
				if (call.UnitDispatches == null)
					call.UnitDispatches = new Collection<CallDispatchUnit>();

				foreach (var unit in result.Units)
				{
					if (call.IsUnitOnCall(unit.UnitId))
						continue;

					// Recommended again after it was released from the call: the unit goes back on its own dispatch row.
					var released = call.UnitDispatches.Where(d => d != null && d.UnitId == unit.UnitId).OrderByDescending(d => d.DispatchedOn).FirstOrDefault();
					if (released != null)
					{
						released.Redispatch(DateTime.UtcNow);
						released.ResponseCodeId = unit.ResponseCodeId;
						released.ResponseCode = unit.ResponseCode;
						released.ResponseCodeName = unit.ResponseCodeName;
						continue;
					}

					call.UnitDispatches.Add(new CallDispatchUnit
					{
						CallId = call.CallId,
						UnitId = unit.UnitId,
						// Conditional run cards: the optional response code snapshot (shown to crews only when the department's
						// code setting says so; stored either way so the record says what was proposed).
						ResponseCodeId = unit.ResponseCodeId,
						ResponseCode = unit.ResponseCode,
						ResponseCodeName = unit.ResponseCodeName
					});
				}
			}

			if (result.Personnel.Any())
			{
				if (call.Dispatches == null)
					call.Dispatches = new Collection<CallDispatch>();

				foreach (var person in result.Personnel)
				{
					if (call.Dispatches.Any(d => d.UserId == person.UserId))
						continue;

					call.Dispatches.Add(new CallDispatch
					{
						CallId = call.CallId,
						UserId = person.UserId
					});
				}
			}

			return result;
		}

		public async Task RecordActivationAsync(Call call, DispatchRecommendationResult result, string createdByUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (call == null || result == null || !result.MatchedRunCardId.HasValue)
				return;

			var activation = new RunCardActivation
			{
				DepartmentId = call.DepartmentId,
				CallId = call.CallId,
				RunCardId = result.MatchedRunCardId.Value,
				AlarmLevel = result.AlarmLevel,
				ModeUsed = (int)result.ModeUsed,
				WasAutoDispatched = result.AutoDispatch,
				ResultJson = JsonConvert.SerializeObject(result),
				CreatedOn = DateTime.UtcNow,
				CreatedByUserId = createdByUserId
			};

			await _runCardActivationsRepository.SaveOrUpdateAsync(activation, cancellationToken, true);

			_eventAggregator.SendMessage<RunCardActivatedEvent>(new RunCardActivatedEvent
			{
				DepartmentId = call.DepartmentId,
				CallId = call.CallId,
				RunCardId = result.MatchedRunCardId.Value,
				RunCardName = result.MatchedRunCardName,
				AlarmLevel = result.AlarmLevel,
				ModeUsed = (int)result.ModeUsed,
				WasAutoDispatched = result.AutoDispatch,
				UnitIds = result.Units.Select(u => u.UnitId).ToList(),
				UserIds = result.Personnel.Select(p => p.UserId).ToList()
			});

			if (result.HasShortfalls)
			{
				_eventAggregator.SendMessage<DispatchShortfallEvent>(new DispatchShortfallEvent
				{
					DepartmentId = call.DepartmentId,
					CallId = call.CallId,
					RunCardId = result.MatchedRunCardId.Value,
					AlarmLevel = result.AlarmLevel,
					Shortfalls = result.Shortfalls
				});
			}

			if (result.MoveUps.Any())
			{
				_eventAggregator.SendMessage<StationCoverageGapEvent>(new StationCoverageGapEvent
				{
					DepartmentId = call.DepartmentId,
					CallId = call.CallId,
					MoveUps = result.MoveUps
				});
			}

			await RecordDecisionAsync(call, result, createdByUserId, RunCardDecisionSources.SaveTime, cancellationToken);

			await NoteWithheldAsync(call, result, createdByUserId, cancellationToken);
		}

		/// <summary>
		/// Takes the picks that belong to another organization and are not paged out of a result about to be put on a call. A unit on
		/// a call reads as sent, and nobody has asked for this one yet, so it becomes a shortfall for a dispatcher to act on.
		/// </summary>
		private static void WithholdUnpagedExternal(DispatchRecommendationResult result)
		{
			result.WithheldUnits = result.Units.Where(u => u.NotPaged).ToList();
			result.WithheldPersonnel = result.Personnel.Where(p => p.NotPaged).ToList();

			if (!result.HasWithheldResources)
				return;

			result.Units = result.Units.Where(u => !u.NotPaged).ToList();
			result.Personnel = result.Personnel.Where(p => !p.NotPaged).ToList();

			foreach (var row in result.WithheldUnits.GroupBy(u => (u.RequirementScope, u.SatisfiesRequirementId)))
				AddWithheldShortfall(result, true, row.Key.RequirementScope, row.Key.SatisfiesRequirementId, row.First().UnitTypeId,
					row.First().RowLabel ?? row.First().UnitTypeName, row.Count(), row.Count(u => u.SelectionReason != RecommendationSelectionReasons.SubstitutePackage));

			foreach (var row in result.WithheldPersonnel.GroupBy(p => (p.RequirementScope, p.SatisfiesRequirementId)))
				AddWithheldShortfall(result, false, row.Key.RequirementScope, row.Key.SatisfiesRequirementId, row.First().RoleId,
					row.First().RowLabel ?? row.First().RoleName, row.Count(), row.Count(p => p.SelectionReason != RecommendationSelectionReasons.SubstitutePackage));
		}

		/// <param name="count">Resources withheld for the row.</param>
		/// <param name="primaryCount">Those of them picked for the row itself; a substitute's row already counts as short.</param>
		private static void AddWithheldShortfall(DispatchRecommendationResult result, bool isUnit, RequirementScopes scope, int requirementId, int typeOrRoleId,
			string label, int count, int primaryCount)
		{
			var row = result.Decision?.ResolvedRows?.FirstOrDefault(r => r.Scope == scope && r.RequirementId == requirementId);
			var shortfall = result.Shortfalls.FirstOrDefault(s => s.IsUnitRequirement == isUnit && s.RequirementScope == scope && s.RequirementId == requirementId);

			if (shortfall != null)
				shortfall.FilledCount = Math.Max(0, shortfall.FilledCount - primaryCount);
			else
				result.Shortfalls.Add(new RequirementShortfall
				{
					IsUnitRequirement = isUnit,
					RequirementId = requirementId,
					RequirementScope = scope,
					TypeOrRoleId = typeOrRoleId,
					TypeOrRoleName = label,
					AlarmLevel = result.AlarmLevel,
					RequiredCount = count,
					FilledCount = 0,
					Reason = RequirementShortfallReasons.ExternalNotPaged,
					Outstanding = row?.KeepOutstanding == true
				});

			// What the substitute step put in the row's place no longer includes what was withheld.
			var substitute = result.Decision?.Fallbacks?.FirstOrDefault(f => f.RequirementScope == scope && f.RequirementId == requirementId
				&& f.Step == RequirementFallbackSteps.Substitute && !string.IsNullOrWhiteSpace(f.SentInstead));
			if (substitute != null)
			{
				var withheld = isUnit ? result.WithheldUnits.Select(u => u.UnitName) : result.WithheldPersonnel.Select(p => p.Name);
				var sent = substitute.SentInstead.Split(", ").Except(withheld).ToList();
				substitute.SentInstead = sent.Count > 0 ? string.Join(", ", sent) : null;
			}

			// A "keep outstanding" row keeps the call awaiting what was withheld, as if nothing had fitted it.
			if (row?.KeepOutstanding != true || primaryCount == 0)
				return;

			var fallback = result.Decision.Fallbacks.FirstOrDefault(f => f.RequirementScope == scope && f.RequirementId == requirementId && f.Outstanding
				&& (f.Step == RequirementFallbackSteps.Substitute || f.Step == RequirementFallbackSteps.Shortfall));

			if (fallback != null)
				fallback.FilledCount = Math.Max(0, fallback.FilledCount - primaryCount);
			else
				result.Decision.Fallbacks.Add(new RunCardFallbackExplanation
				{
					RowLabel = row.Label,
					RequirementScope = scope,
					RequirementId = requirementId,
					Step = RequirementFallbackSteps.Shortfall,
					Outstanding = true,
					RequiredCount = primaryCount,
					FilledCount = 0
				});
		}

		/// <summary>Tells the dispatcher, on the call itself, what the run card asked for that only another organization can send.</summary>
		private async Task NoteWithheldAsync(Call call, DispatchRecommendationResult result, string createdByUserId, CancellationToken cancellationToken)
		{
			if (!result.HasWithheldResources || call.CallId <= 0)
				return;

			try
			{
				var names = WithNames(result.WithheldUnits, result.WithheldPersonnel);

				await _callsService.SaveCallNoteAsync(new CallNote
				{
					CallId = call.CallId,
					UserId = createdByUserId ?? call.ReportingUserId,
					Note = $"Run card {result.MatchedRunCardName} also calls for {names}, from another organization. Not added to the call and not paged: request it from that organization, then add it to the call.",
					Timestamp = DateTime.UtcNow
				}, cancellationToken);
			}
			catch (Exception ex)
			{
				// The shortfall event and the result still say so.
				Framework.Logging.LogException(ex, $"The withheld external resources of call {call.CallId} could not be noted.");
			}
		}

		private static string WithNames(IEnumerable<UnitRecommendation> units, IEnumerable<PersonnelRecommendation> personnel)
		{
			return string.Join(", ", units.Select(u => string.IsNullOrWhiteSpace(u.StationGroupName) ? u.UnitName : $"{u.UnitName} ({u.StationGroupName})")
				.Concat(personnel.Select(p => p.Name ?? p.RoleName))
				.Where(n => !string.IsNullOrWhiteSpace(n))
				.Distinct());
		}

		#region Candidate pools

		private sealed class UnitCandidate
		{
			public Unit Unit { get; set; }
			public int UnitTypeId { get; set; }
			public string UnitTypeName { get; set; }
			public string StatusText { get; set; }
			public string StatusColor { get; set; }
			public string StatusTextColor { get; set; }
			public int? StaffingLevel { get; set; }
			public bool InRestPeriod { get; set; }
			/// <summary>What the unit's current status says: in quarters or not, the station it was set with, its own turnout.</summary>
			public UnitStatusPlacement Placement { get; set; }
			/// <summary>The station the unit works from now (<see cref="UnitResponseOrigin.OperatingStationId"/>), else its own.</summary>
			public int? StationGroupId { get; set; }
			public string StationGroupName { get; set; }
			public double? Latitude { get; set; }
			public double? Longitude { get; set; }
			public DateTime? LocationTimestamp { get; set; }
			public bool LocationIsStale { get; set; }
			public UnitPositionSources PositionSource { get; set; }
			public int TurnoutSeconds { get; set; }
			/// <summary>The current status's meaning (ActionBaseTypes), built-in statuses included, for row and operand status filters.</summary>
			public int BaseType { get; set; }
			/// <summary>The unit type's meaning (UnitTypeClasses), for "unit class" targets.</summary>
			public int UnitTypeClass { get; set; }
			/// <summary>How the unit travels (its own mode and speed, else its type's); estimates and routed times use it.</summary>
			public UnitTravelProfile Travel { get; set; } = UnitTravelProfile.Default;
			/// <summary>In an external group by the unit's own station, wherever it works from today.</summary>
			public bool IsExternal { get; set; }
		}

		private sealed class PersonnelCandidate
		{
			public string UserId { get; set; }
			public List<int> RoleIds { get; set; } = new List<int>();
			public string StatusText { get; set; }
			public int? StationGroupId { get; set; }
			public string StationGroupName { get; set; }
			public bool InRestPeriod { get; set; }
			public double? Latitude { get; set; }
			public double? Longitude { get; set; }
			public DateTime? LocationTimestamp { get; set; }
			public bool LocationIsStale { get; set; }

			/// <summary>
			/// Released from this call (<see cref="DispatchRecommendationRequest.ExcludedUserIds"/>): never picked for it, but back at
			/// their station, so still counted by station coverage.
			/// </summary>
			public bool ExcludedFromSelection { get; set; }
			/// <summary>In an external group.</summary>
			public bool IsExternal { get; set; }
		}

		private sealed class RecommendationContext
		{
			public DispatchRecommendationRequest Request { get; set; }
			public RunCard Card { get; set; }
			public RunCardAlarmLevel Level { get; set; }
			public DispatchRecommendationConfig Config { get; set; }
			public int StaffingGate { get; set; }
			public DateTime Now { get; set; }
			public DispatchRecommendationResult Result { get; set; }
			/// <summary>
			/// Carried on the context rather than threaded through every private fill
			/// method. Checked at the boundaries that repeat slow external I/O (routed
			/// ETA lookups, per-station geocoding) so an abandoned request stops calling
			/// the mapping provider.
			/// </summary>
			public CancellationToken CancellationToken { get; set; }
			public List<UnitCandidate> UnitCandidates { get; set; } = new List<UnitCandidate>();
			public List<PersonnelCandidate> PersonnelCandidates { get; set; } = new List<PersonnelCandidate>();
			public Dictionary<int, DateTime> UnitLastDispatched { get; set; } = new Dictionary<int, DateTime>();
			public Dictionary<string, DateTime> UserLastDispatched { get; set; } = new Dictionary<string, DateTime>();
			public GeoMath.GeoPoint? CallLocation { get; set; }
			public HashSet<int> UnitTypesWithStaffingExclusions { get; set; } = new HashSet<int>();
			/// <summary>Unit type of each unit already on the call (CountDispatchedTowardRequirements).</summary>
			public Dictionary<int, UnitType> DispatchedUnitTypes { get; set; } = new Dictionary<int, UnitType>();
			/// <summary>Roles of each person already on the call (CountDispatchedTowardRequirements).</summary>
			public Dictionary<string, List<PersonnelRole>> DispatchedUserRoles { get; set; } = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			/// <summary>Department unit type names by id, for naming shortfalls and move-ups.</summary>
			public Dictionary<int, string> UnitTypeNames { get; set; } = new Dictionary<int, string>();
			/// <summary>Personnel role names by id, for naming recommended people, shortfalls and move-ups.</summary>
			public Dictionary<int, string> RoleNames { get; set; } = new Dictionary<int, string>();
			/// <summary>The department's groups by id; loaded once, when a unit's station first has to be looked up.</summary>
			public Dictionary<int, DepartmentGroup> GroupsById { get; set; }
			/// <summary>The department pages external resources about calls like everyone else.</summary>
			public bool PageExternalResources { get; set; }
			/// <summary>Road closures already named in the notes.</summary>
			public HashSet<string> RoadClosuresNoted { get; } = new HashSet<string>(StringComparer.Ordinal);
		}

		private async Task<Dictionary<int, DepartmentGroup>> GetGroupsByIdAsync(RecommendationContext context)
		{
			return context.GroupsById ??= (await _departmentGroupsService.GetAllGroupsForDepartmentUnlimitedAsync(context.Request.DepartmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null)
				.GroupBy(g => g.DepartmentGroupId)
				.ToDictionary(g => g.Key, g => g.First());
		}

		private async Task BuildUnitCandidatesAsync(RecommendationContext context)
		{
			var departmentId = context.Request.DepartmentId;

			var units = await _unitsService.GetUnitsForDepartmentUnlimitedAsync(departmentId) ?? new List<Unit>();
			var states = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(departmentId) ?? new List<UnitState>();
			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(departmentId) ?? new List<UnitType>();
			var customStates = await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(departmentId) ?? new List<CustomState>();

			var stateByUnit = states.GroupBy(s => s.UnitId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Timestamp).First());
			var typeByName = BuildUnitTypeLookup(unitTypes);
			var customDetails = BuildCustomDetailMap(customStates);
			var defaultDetails = UnitStatusColors.BuildDefaultMap(_customStateService.GetDefaultUnitStatuses());

			foreach (var unitType in unitTypes.Where(t => t != null))
				context.UnitTypeNames[unitType.UnitTypeId] = unitType.Type;

			var selections = (context.Card.AvailabilitySelections ?? new List<RunCardAvailabilitySelection>())
				.Where(s => s.SelectionType == (int)RunCardSelectionTypes.UnitStatus)
				.ToList();

			Dictionary<int, UnitRoleStaffingResult> staffing = null;
			if (context.StaffingGate > 0)
				staffing = await _unitsService.GetUnitStaffingForDepartmentAsync(departmentId) ?? new Dictionary<int, UnitRoleStaffingResult>();

			var alreadyDispatched = new HashSet<int>(context.Request.AlreadyDispatchedUnitIds ?? new List<int>());

			foreach (var unit in units)
			{
				if (alreadyDispatched.Contains(unit.UnitId))
				{
					// Kept for every request (only CountDispatchedTowardLevel and conditional levels read it).
					if (!string.IsNullOrWhiteSpace(unit.Type) && typeByName.TryGetValue(unit.Type.Trim(), out var dispatchedType))
						context.DispatchedUnitTypes[unit.UnitId] = dispatchedType;

					continue;
				}

				if (string.IsNullOrWhiteSpace(unit.Type) || !typeByName.TryGetValue(unit.Type.Trim(), out var unitType))
					continue;

				var stateId = stateByUnit.TryGetValue(unit.UnitId, out var unitState) ? unitState.State : (int)UnitStateTypes.Available;
				var isCustom = customDetails.ContainsKey(stateId);

				if (!IsUnitStateDispatchable(stateId, isCustom, unitType.UnitTypeId, selections, customDetails))
					continue;

				int? staffingLevel = null;
				if (staffing != null)
				{
					staffing.TryGetValue(unit.UnitId, out var staffingResult);
					var level = staffingResult?.Level ?? UnitStaffingLevel.Unknown;
					staffingLevel = (int)level;

					// Units with no defined seats (Unknown) always pass — departments not
					// using unit roles shouldn't be locked out by the staffing gate.
					if (level != UnitStaffingLevel.Unknown && (int)level < context.StaffingGate)
					{
						context.UnitTypesWithStaffingExclusions.Add(unitType.UnitTypeId);
						context.Result.Notes.Add($"Unit '{unit.Name}' excluded: staffing {level} is below the required minimum.");
						continue;
					}
				}

				var statusColors = UnitStatusColors.Resolve(stateId, customDetails, defaultDetails);
				var placement = UnitResponseOrigin.ReadStatus(unitState, customDetails);
				var stationGroupId = placement.NamedStationGroupId.HasValue
					? UnitResponseOrigin.OperatingStationId(unit, placement, await GetGroupsByIdAsync(context))
					: unit.StationGroupId;

				context.UnitCandidates.Add(new UnitCandidate
				{
					Unit = unit,
					Placement = placement,
					StationGroupId = stationGroupId,
					StationGroupName = stationGroupId == unit.StationGroupId ? unit.StationGroup?.Name : context.GroupsById[stationGroupId.Value].Name,
					UnitTypeId = unitType.UnitTypeId,
					UnitTypeName = unitType.Type,
					StatusText = GetUnitStatusText(stateId, isCustom, customDetails),
					StatusColor = statusColors.Color,
					StatusTextColor = statusColors.TextColor,
					StaffingLevel = staffingLevel,
					BaseType = isCustom ? customDetails[stateId].BaseType : (int)BuiltInStatusBaseTypes.ForUnitState(stateId),
					UnitTypeClass = unitType.BaseType,
					Travel = UnitTravelProfile.Resolve(unit, unitType)
				});
			}
		}

		/// <summary>The department's active members (not deleted, disabled or hidden), or null when that cannot be read.</summary>
		private async Task<HashSet<string>> GetActiveMembersAsync(int departmentId)
		{
			try
			{
				var active = await _departmentsService.GetActiveMemberUserIdsAsync(departmentId);

				return active == null || active.Count == 0 ? null : new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, $"Active members of department {departmentId} could not be read for a dispatch recommendation.");
				return null;
			}
		}

		private async Task BuildPersonnelCandidatesAsync(RecommendationContext context)
		{
			var departmentId = context.Request.DepartmentId;

			var rolesByUser = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>();
			var actionLogs = await _actionLogsService.GetLastActionLogsForDepartmentAsync(departmentId) ?? new List<ActionLog>();
			var userStates = await _userStateService.GetLatestStatesForDepartmentAsync(departmentId) ?? new List<UserState>();
			var groupByUser = await _departmentGroupsService.GetAllDepartmentGroupsForDepartmentAsync(departmentId) ?? new Dictionary<string, DepartmentGroup>();

			var personnelCustomState = await _customStateService.GetActivePersonnelStateForDepartmentAsync(departmentId);
			var staffingCustomState = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(departmentId);

			var personnelDetails = BuildCustomDetailMap(personnelCustomState);
			var staffingDetails = BuildCustomDetailMap(staffingCustomState);

			foreach (var role in rolesByUser.Values.Where(r => r != null).SelectMany(r => r).Where(r => r != null))
				context.RoleNames[role.PersonnelRoleId] = role.Name;

			var logByUser = actionLogs.Where(l => !string.IsNullOrWhiteSpace(l.UserId))
				.GroupBy(l => l.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Timestamp).First());
			var stateByUser = userStates.Where(s => !string.IsNullOrWhiteSpace(s.UserId))
				.GroupBy(s => s.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Timestamp).First());

			// Crew put On Unit by their unit's status are as available as that unit (PersonnelOnUnit).
			Dictionary<int, AvailabilityClass> latestUnitAvailability = null;
			if (logByUser.Values.Any(l => PersonnelOnUnit.IsLinkedOnUnit(l, personnelDetails.ContainsKey(l.ActionTypeId))))
			{
				latestUnitAvailability = PersonnelOnUnit.LatestUnitAvailability(
					await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(departmentId),
					CallStatusLinkage.BuildUnitBaseTypeMap(await _customStateService.GetAllCustomStatesForDepartmentAsync(departmentId)));
			}

			var allSelections = context.Card.AvailabilitySelections ?? new List<RunCardAvailabilitySelection>();
			var statusSelections = allSelections.Where(s => s.SelectionType == (int)RunCardSelectionTypes.PersonnelStatus).ToList();
			var staffingSelections = allSelections.Where(s => s.SelectionType == (int)RunCardSelectionTypes.PersonnelStaffing).ToList();

			var alreadyDispatched = new HashSet<string>(context.Request.AlreadyDispatchedUserIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
			var excluded = new HashSet<string>(context.Request.ExcludedUserIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

			// Disabled and hidden members keep their roles and station but are never paged, so one must not fill a requirement. Null (it could
			// not be read) leaves the roster as it is: a run card must still pick someone.
			var activeMembers = await GetActiveMembersAsync(departmentId);

			foreach (var pair in rolesByUser)
			{
				var userId = pair.Key;

				if (string.IsNullOrWhiteSpace(userId))
					continue;

				if (alreadyDispatched.Contains(userId))
				{
					context.DispatchedUserRoles[userId] = pair.Value?.Where(r => r != null).ToList() ?? new List<PersonnelRole>();

					continue;
				}

				if (activeMembers != null && !activeMembers.Contains(userId))
					continue;

				logByUser.TryGetValue(userId, out var lastLog);
				stateByUser.TryGetValue(userId, out var lastState);

				if (!IsPersonnelStatusDispatchable(lastLog, statusSelections, personnelDetails, latestUnitAvailability))
					continue;

				if (!IsPersonnelStaffingDispatchable(lastState, staffingSelections, staffingDetails))
					continue;

				groupByUser.TryGetValue(userId, out var group);

				var candidate = new PersonnelCandidate
				{
					UserId = userId,
					RoleIds = pair.Value?.Select(r => r.PersonnelRoleId).ToList() ?? new List<int>(),
					StatusText = GetPersonnelStatusText(lastLog, personnelDetails),
					StationGroupId = group?.DepartmentGroupId,
					StationGroupName = group?.Name,
					ExcludedFromSelection = excluded.Contains(userId)
				};

				if (lastLog != null)
				{
					var coordinates = lastLog.GetCoordinates();
					if (coordinates != null && coordinates.Latitude.HasValue && coordinates.Longitude.HasValue)
					{
						candidate.Latitude = coordinates.Latitude;
						candidate.Longitude = coordinates.Longitude;
						candidate.LocationTimestamp = lastLog.Timestamp;
					}
				}

				context.PersonnelCandidates.Add(candidate);
			}
		}

		/// <summary>
		/// Marks the candidates in external groups. Only the own-resources-first ranking, the move-up pass and a department that
		/// does not page external resources treat them differently; with none of those there is no group read for it.
		/// </summary>
		private async Task MarkExternalCandidatesAsync(RecommendationContext context)
		{
			context.PageExternalResources = await _departmentSettingsService.GetPageExternalResourcesAsync(context.Request.DepartmentId);

			if (!context.Config.OwnResourcesFirst && !context.Config.MoveUpRecommendationsEnabled && context.PageExternalResources)
				return;

			var external = DepartmentGroupHierarchy.GetExternalGroupIds((await GetGroupsByIdAsync(context)).Values);

			if (external.Count == 0)
				return;

			foreach (var candidate in context.UnitCandidates)
				candidate.IsExternal = candidate.Unit.StationGroupId.HasValue && external.Contains(candidate.Unit.StationGroupId.Value);

			foreach (var candidate in context.PersonnelCandidates)
				candidate.IsExternal = candidate.StationGroupId.HasValue && external.Contains(candidate.StationGroupId.Value);
		}

		/// <summary>Says on each pick whether it is another organization's, and whether dispatching it would page anyone.</summary>
		private static void MarkExternalPicks(RecommendationContext context)
		{
			var units = context.UnitCandidates.Where(c => c.IsExternal).Select(c => c.Unit.UnitId).ToHashSet();
			var people = context.PersonnelCandidates.Where(c => c.IsExternal).Select(c => c.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var result = context.Result;

			foreach (var unit in result.Units.Where(u => units.Contains(u.UnitId)))
			{
				unit.IsExternal = true;
				unit.NotPaged = !context.PageExternalResources;
			}

			foreach (var person in result.Personnel.Where(p => people.Contains(p.UserId ?? string.Empty)))
			{
				person.IsExternal = true;
				person.NotPaged = !context.PageExternalResources;
			}

			var names = WithNames(result.Units.Where(u => u.NotPaged), result.Personnel.Where(p => p.NotPaged));
			if (names.Length > 0)
				result.Notes.Add($"From another organization, not paged by Resgrid: {names}. A dispatcher has to request them there.");
		}

		/// <summary>
		/// The first sort key of every selection: 1 for an external resource when the department uses its own first, else 0.
		/// It outranks the rest period: a tired own crew still goes before another organization's.
		/// </summary>
		private static int OwnFirstRank(RecommendationContext context, bool isExternal)
		{
			return isExternal && context.Config.OwnResourcesFirst ? 1 : 0;
		}

		/// <summary>
		/// The passes a station-based fill makes over the cascade, in order: rested before in-rest resources, and the
		/// department's own before external ones when it uses its own first (otherwise external rank with the rest, in one tier).
		/// </summary>
		private static IEnumerable<(int OwnFirstRank, bool AllowRestPeriod)> StationFillPasses(RecommendationContext context)
		{
			for (var rank = 0; rank <= (context.Config.OwnResourcesFirst ? 1 : 0); rank++)
			{
				yield return (rank, false);
				yield return (rank, true);
			}
		}

		/// <summary>
		/// The level with what the call already has taken off each requirement, in requirement order, each unit or person
		/// counted once; requirements already met are dropped. The card's own level is never modified.
		/// </summary>
		private static RunCardAlarmLevel CountDispatchedTowardLevel(RecommendationContext context)
		{
			var level = context.Level;
			var unitPool = context.DispatchedUnitTypes.ToList();
			var userPool = context.DispatchedUserRoles.ToList();

			var unitRequirements = new List<RunCardUnitRequirement>();
			foreach (var requirement in (level.UnitRequirements ?? new List<RunCardUnitRequirement>()).OrderBy(r => r.SortOrder))
			{
				var covering = unitPool.Where(x => x.Value.UnitTypeId == requirement.UnitTypeId).Take(Math.Max(0, requirement.RequiredCount)).ToList();
				unitPool.RemoveAll(x => covering.Any(c => c.Key == x.Key));

				if (covering.Count > 0)
					context.Result.Notes.Add($"{covering.Count} of {requirement.RequiredCount} required '{covering[0].Value.Type}' unit(s) already on the call.");

				var remaining = requirement.RequiredCount - covering.Count;
				if (remaining > 0)
					unitRequirements.Add(new RunCardUnitRequirement
					{
						RunCardUnitRequirementId = requirement.RunCardUnitRequirementId,
						RunCardAlarmLevelId = requirement.RunCardAlarmLevelId,
						UnitTypeId = requirement.UnitTypeId,
						RequiredCount = remaining,
						SortOrder = requirement.SortOrder
					});
			}

			var roleRequirements = new List<RunCardRoleRequirement>();
			foreach (var requirement in (level.RoleRequirements ?? new List<RunCardRoleRequirement>()).OrderBy(r => r.SortOrder))
			{
				var covering = userPool.Where(x => x.Value != null && x.Value.Any(r => r.PersonnelRoleId == requirement.PersonnelRoleId))
					.Take(Math.Max(0, requirement.RequiredCount)).ToList();
				userPool.RemoveAll(x => covering.Any(c => string.Equals(c.Key, x.Key, StringComparison.OrdinalIgnoreCase)));

				if (covering.Count > 0)
					context.Result.Notes.Add($"{covering.Count} of {requirement.RequiredCount} required '{covering[0].Value.First(r => r.PersonnelRoleId == requirement.PersonnelRoleId).Name}' person(s) already on the call.");

				var remaining = requirement.RequiredCount - covering.Count;
				if (remaining > 0)
					roleRequirements.Add(new RunCardRoleRequirement
					{
						RunCardRoleRequirementId = requirement.RunCardRoleRequirementId,
						RunCardAlarmLevelId = requirement.RunCardAlarmLevelId,
						PersonnelRoleId = requirement.PersonnelRoleId,
						RequiredCount = remaining,
						SortOrder = requirement.SortOrder
					});
			}

			return new RunCardAlarmLevel
			{
				RunCardAlarmLevelId = level.RunCardAlarmLevelId,
				RunCardId = level.RunCardId,
				AlarmLevel = level.AlarmLevel,
				Name = level.Name,
				UnitRequirements = unitRequirements,
				RoleRequirements = roleRequirements
			};
		}

		private static Dictionary<string, UnitType> BuildUnitTypeLookup(List<UnitType> unitTypes)
		{
			var lookup = new Dictionary<string, UnitType>(StringComparer.OrdinalIgnoreCase);

			foreach (var unitType in unitTypes)
			{
				if (string.IsNullOrWhiteSpace(unitType?.Type))
					continue;

				lookup[unitType.Type.Trim()] = unitType;
			}

			return lookup;
		}

		private static Dictionary<int, CustomStateDetail> BuildCustomDetailMap(List<CustomState> states)
		{
			var map = new Dictionary<int, CustomStateDetail>();

			foreach (var state in states ?? new List<CustomState>())
				MergeCustomDetails(map, state);

			return map;
		}

		private static Dictionary<int, CustomStateDetail> BuildCustomDetailMap(CustomState state)
		{
			var map = new Dictionary<int, CustomStateDetail>();
			MergeCustomDetails(map, state);
			return map;
		}

		private static void MergeCustomDetails(Dictionary<int, CustomStateDetail> map, CustomState state)
		{
			if (state == null)
				return;

			// Deleted options too: a unit or person still on a since-deleted option is on the department's option, not a
			// built-in status (StatusOptionIds), and its base type still says what it means.
			foreach (var detail in (state.Details ?? new List<CustomStateDetail>()).Where(x => x != null && x.CustomStateDetailId > 0))
				map[detail.CustomStateDetailId] = detail;
		}

		private static bool IsUnitStateDispatchable(int stateId, bool isCustom, int unitTypeId,
			List<RunCardAvailabilitySelection> selections, Dictionary<int, CustomStateDetail> customDetails)
		{
			// Typed selections beat generic (null unit type) selections; either set, when
			// present, is authoritative for this unit type.
			var applicable = selections.Where(s => s.UnitTypeId == unitTypeId).ToList();
			if (!applicable.Any())
				applicable = selections.Where(s => !s.UnitTypeId.HasValue).ToList();

			if (applicable.Any())
				return applicable.Any(s => RunCardSelectionMeaning.Matches(s, stateId, isCustom,
					isCustom ? customDetails[stateId].BaseType : (int)BuiltInStatusBaseTypes.ForUnitState(stateId)));

			// No selections: fall back to the availability matrix; Delayed still counts as
			// dispatchable (mirrors platform reporting's unit availability policy).
			var availability = isCustom
				? AvailabilityMatrix.ForCustomBaseType((int)(customDetails[stateId].BaseType))
				: AvailabilityMatrix.ForUnitStateType(stateId);

			return availability == AvailabilityClass.Available || availability == AvailabilityClass.Delayed;
		}

		private static bool IsPersonnelStatusDispatchable(ActionLog lastLog,
			List<RunCardAvailabilitySelection> selections, Dictionary<int, CustomStateDetail> customDetails,
			IReadOnlyDictionary<int, AvailabilityClass> latestUnitAvailability = null)
		{
			// No status on file means the member never set one — the manual dispatch grids
			// show them, so the engine treats them as standing by.
			if (lastLog == null)
				return !selections.Any() || selections.Any(s => RunCardSelectionMeaning.Matches(s, (int)ActionTypes.StandingBy, false, (int)ActionBaseTypes.Available));

			var stateId = lastLog.ActionTypeId;
			var isCustom = customDetails.ContainsKey(stateId);

			if (selections.Any())
				return selections.Any(s => RunCardSelectionMeaning.Matches(s, stateId, isCustom,
					isCustom ? customDetails[stateId].BaseType : (int)BuiltInStatusBaseTypes.ForPersonnelStatus(stateId)));

			var availability = isCustom
				? AvailabilityMatrix.ForCustomBaseType((int)(customDetails[stateId].BaseType))
				: PersonnelOnUnit.FollowUnit(lastLog, false, latestUnitAvailability) ?? AvailabilityMatrix.ForBuiltInPersonnelActionType(stateId);

			return availability == AvailabilityClass.Available || availability == AvailabilityClass.Delayed;
		}

		private static bool IsPersonnelStaffingDispatchable(UserState lastState,
			List<RunCardAvailabilitySelection> selections, Dictionary<int, CustomStateDetail> customDetails)
		{
			// No staffing row defaults to Available (matches UserStateService semantics).
			if (lastState == null)
				return !selections.Any() || selections.Any(s => RunCardSelectionMeaning.Matches(s, (int)UserStateTypes.Available, false, (int)StaffingBaseTypes.Available));

			var stateId = lastState.State;
			var isCustom = customDetails.ContainsKey(stateId);

			if (selections.Any())
				return selections.Any(s => RunCardSelectionMeaning.Matches(s, stateId, isCustom,
					isCustom ? customDetails[stateId].BaseType : (int)BuiltInStatusBaseTypes.ForStaffing(stateId)));

			if (isCustom)
			{
				var availability = AvailabilityMatrix.ForStaffingBaseType(customDetails[stateId].BaseType);
				return availability == AvailabilityClass.Available || availability == AvailabilityClass.Delayed;
			}

			return stateId == (int)UserStateTypes.Available
				|| stateId == (int)UserStateTypes.OnShift
				|| stateId == (int)UserStateTypes.Delayed;
		}

		private static string GetUnitStatusText(int stateId, bool isCustom, Dictionary<int, CustomStateDetail> customDetails)
		{
			if (isCustom && customDetails.TryGetValue(stateId, out var detail))
				return detail.ButtonText;

			if (Enum.IsDefined(typeof(UnitStateTypes), stateId))
				return ((UnitStateTypes)stateId).ToString();

			return stateId.ToString();
		}

		private static string GetPersonnelStatusText(ActionLog lastLog, Dictionary<int, CustomStateDetail> customDetails)
		{
			if (lastLog == null)
				return ActionTypes.StandingBy.ToString();

			if (customDetails.TryGetValue(lastLog.ActionTypeId, out var detail))
				return detail.ButtonText;

			if (Enum.IsDefined(typeof(ActionTypes), lastLog.ActionTypeId))
				return ((ActionTypes)lastLog.ActionTypeId).ToString();

			return lastLog.ActionTypeId.ToString();
		}

		private static GeoMath.GeoPoint? ResolveCallLocation(DispatchRecommendationRequest request)
		{
			if (request.Latitude.HasValue && request.Longitude.HasValue
				&& !(request.Latitude.Value == 0 && request.Longitude.Value == 0))
				return new GeoMath.GeoPoint(request.Latitude.Value, request.Longitude.Value);

			return null;
		}

		private bool IsUnitInRestPeriod(RecommendationContext context, int unitId)
		{
			if (context.Config.RestPeriodMinutes <= 0)
				return false;

			return context.UnitLastDispatched.TryGetValue(unitId, out var last)
				&& (context.Now - last).TotalMinutes < context.Config.RestPeriodMinutes;
		}

		private bool IsUserInRestPeriod(RecommendationContext context, string userId)
		{
			if (context.Config.RestPeriodMinutes <= 0)
				return false;

			return context.UserLastDispatched.TryGetValue(userId, out var last)
				&& (context.Now - last).TotalMinutes < context.Config.RestPeriodMinutes;
		}

		#endregion

		#region Station-based selection

		private async Task FillStationBasedAsync(RecommendationContext context)
		{
			var request = context.Request;
			var anchor = context.CallLocation;

			if (anchor == null && context.Card.HomeStationGroupId.HasValue)
			{
				var homeStation = await _departmentGroupsService.GetGroupByIdAsync(context.Card.HomeStationGroupId.Value, false);
				var homePoint = await _geoService.GetStationCoordinatesAsync(homeStation);

				if (homePoint != null)
				{
					anchor = homePoint;
					context.Result.Notes.Add($"Call has no location; cascading from the run card's home station '{homeStation?.Name}'.");
				}
			}

			if (anchor == null)
			{
				AddAllRequirementShortfalls(context, RequirementShortfallReasons.NoLocationData);
				context.Result.Notes.Add("Call has no usable location and the run card has no home station; station-based selection cannot run.");
				return;
			}

			var stations = await _geoService.OrderStationsByDistanceAsync(request.DepartmentId, anchor.Value.Latitude, anchor.Value.Longitude);

			if (stations == null || !stations.Any())
			{
				AddAllRequirementShortfalls(context, RequirementShortfallReasons.StationsExhausted);
				context.Result.Notes.Add("No station groups with usable coordinates or geofences exist; station-based selection cannot run.");
				return;
			}

			// Containing stations first (nearest containing wins), then everything else by distance.
			var ordered = stations.Where(s => s.ContainsPoint).Concat(stations.Where(s => !s.ContainsPoint)).ToList();

			if (context.CallLocation != null && !stations.Any(s => s.ContainsPoint))
				context.Result.Notes.Add("Call location is not inside any station's response area; filling from the nearest station outward.");

			var dispatchShift = await _departmentSettingsService.GetDispatchShiftInsteadOfGroupAsync(request.DepartmentId);
			var stationRosters = await BuildStationRostersAsync(context, ordered, dispatchShift);

			foreach (var requirement in context.Level.UnitRequirements ?? new List<RunCardUnitRequirement>())
				FillUnitRequirementFromStations(context, requirement, ordered);

			foreach (var requirement in context.Level.RoleRequirements ?? new List<RunCardRoleRequirement>())
				FillRoleRequirementFromStations(context, requirement, ordered, stationRosters);
		}

		private async Task<Dictionary<int, HashSet<string>>> BuildStationRostersAsync(RecommendationContext context,
			List<StationDistanceResult> stations, bool dispatchShiftInsteadOfGroup)
		{
			if (!dispatchShiftInsteadOfGroup)
				return WholeGroupRosters(context);

			// Shift-based departments dispatch whoever is on duty now instead of the whole group (same policy
			// CallDispatchStatusService applies to group dispatches). This used to read signups for the UTC date, which
			// missed assigned staff and trades and picked the wrong day near midnight.
			var onDuty = await _shiftsService.GetOnDutyUserIdsForGroupsAsync(context.Request.DepartmentId,
				stations.Select(x => x.Station.DepartmentGroupId), context.Now);

			if (onDuty == null)
			{
				// A failed roster read is not an empty station (SF-13): apply the one fallback every dispatch caller uses, the whole group.
				context.Result.Notes.Add("The shift roster could not be read; station personnel fall back to each station's whole group.");
				return WholeGroupRosters(context);
			}

			var rosters = new Dictionary<int, HashSet<string>>();

			foreach (var station in stations)
			{
				onDuty.TryGetValue(station.Station.DepartmentGroupId, out var userIds);
				rosters[station.Station.DepartmentGroupId] = new HashSet<string>(userIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
			}

			return rosters;
		}

		/// <summary>Each station's whole group: the personnel candidates by their station group.</summary>
		private static Dictionary<int, HashSet<string>> WholeGroupRosters(RecommendationContext context)
		{
			var rosters = new Dictionary<int, HashSet<string>>();

			foreach (var candidate in context.PersonnelCandidates)
			{
				if (!candidate.StationGroupId.HasValue)
					continue;

				if (!rosters.TryGetValue(candidate.StationGroupId.Value, out var roster))
					rosters[candidate.StationGroupId.Value] = roster = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				roster.Add(candidate.UserId);
			}

			return rosters;
		}

		private void FillUnitRequirementFromStations(RecommendationContext context, RunCardUnitRequirement requirement, List<StationDistanceResult> stations)
		{
			var picked = new List<UnitCandidate>();
			var pool = context.UnitCandidates
				.Where(c => c.UnitTypeId == requirement.UnitTypeId)
				.Where(c => context.Result.Units.All(u => u.UnitId != c.Unit.UnitId))
				.ToList();

			if (!pool.Any())
			{
				AddUnitShortfall(context, requirement, 0, RequirementShortfallReasons.NoCandidatesAvailable);
				return;
			}

			// Rested resources anywhere in the cascade beat in-rest resources at nearer
			// stations — that's the whole point of the rest period.
			foreach (var (ownFirstRank, allowRestPeriod) in StationFillPasses(context))
			{
				for (int depth = 0; depth < stations.Count && picked.Count < requirement.RequiredCount; depth++)
				{
					var station = stations[depth];
					var stationUnits = pool
						.Where(c => c.StationGroupId == station.Station.DepartmentGroupId)
						.Where(c => picked.All(p => p.Unit.UnitId != c.Unit.UnitId))
						.Where(c => IsUnitInRestPeriod(context, c.Unit.UnitId) == allowRestPeriod)
						.Where(c => OwnFirstRank(context, c.IsExternal) == ownFirstRank)
						.OrderBy(c => c.Unit.Name, StringComparer.OrdinalIgnoreCase)
						.ToList();

					foreach (var candidate in stationUnits)
					{
						if (picked.Count >= requirement.RequiredCount)
							break;

						picked.Add(candidate);

						context.Result.Units.Add(new UnitRecommendation
						{
							UnitId = candidate.Unit.UnitId,
							UnitName = candidate.Unit.Name,
							UnitTypeId = candidate.UnitTypeId,
							UnitTypeName = candidate.UnitTypeName,
							StationGroupId = station.Station.DepartmentGroupId,
							StationGroupName = station.Station.Name,
							SelectionReason = allowRestPeriod
								? RecommendationSelectionReasons.RestPeriodOverridden
								: (station.ContainsPoint && depth == 0 ? RecommendationSelectionReasons.InGeofence : RecommendationSelectionReasons.CascadeStation),
							CascadeDepth = depth,
							DistanceMeters = station.DistanceMeters,
							CurrentStatusText = candidate.StatusText,
							CurrentStatusColor = candidate.StatusColor,
							CurrentStatusTextColor = candidate.StatusTextColor,
							StaffingLevel = candidate.StaffingLevel,
							SatisfiesRequirementId = requirement.RunCardUnitRequirementId
						});

						if (allowRestPeriod)
							context.Result.Notes.Add($"Unit '{candidate.Unit.Name}' is inside its rest period but was needed to fill {candidate.UnitTypeName}.");
					}
				}

				if (picked.Count >= requirement.RequiredCount)
					break;
			}

			if (picked.Count < requirement.RequiredCount)
				AddUnitShortfall(context, requirement, picked.Count, RequirementShortfallReasons.StationsExhausted);
		}

		private void FillRoleRequirementFromStations(RecommendationContext context, RunCardRoleRequirement requirement,
			List<StationDistanceResult> stations, Dictionary<int, HashSet<string>> stationRosters)
		{
			var pickedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var pool = context.PersonnelCandidates
				.Where(c => !c.ExcludedFromSelection && c.RoleIds.Contains(requirement.PersonnelRoleId))
				.Where(c => context.Result.Personnel.All(p => !string.Equals(p.UserId, c.UserId, StringComparison.OrdinalIgnoreCase)))
				.ToList();

			if (!pool.Any())
			{
				AddRoleShortfall(context, requirement, 0, RequirementShortfallReasons.NoCandidatesAvailable);
				return;
			}

			foreach (var (ownFirstRank, allowRestPeriod) in StationFillPasses(context))
			{
				for (int depth = 0; depth < stations.Count && pickedUsers.Count < requirement.RequiredCount; depth++)
				{
					var station = stations[depth];

					if (!stationRosters.TryGetValue(station.Station.DepartmentGroupId, out var roster))
						continue;

					var stationPeople = pool
						.Where(c => roster.Contains(c.UserId) && !pickedUsers.Contains(c.UserId))
						.Where(c => IsUserInRestPeriod(context, c.UserId) == allowRestPeriod)
						.Where(c => OwnFirstRank(context, c.IsExternal) == ownFirstRank)
						.OrderBy(c => c.UserId, StringComparer.OrdinalIgnoreCase)
						.ToList();

					foreach (var candidate in stationPeople)
					{
						if (pickedUsers.Count >= requirement.RequiredCount)
							break;

						pickedUsers.Add(candidate.UserId);

						context.Result.Personnel.Add(new PersonnelRecommendation
						{
							UserId = candidate.UserId,
							RoleId = requirement.PersonnelRoleId,
							StationGroupId = station.Station.DepartmentGroupId,
							StationGroupName = station.Station.Name,
							SelectionReason = allowRestPeriod
								? RecommendationSelectionReasons.RestPeriodOverridden
								: (station.ContainsPoint && depth == 0 ? RecommendationSelectionReasons.InGeofence : RecommendationSelectionReasons.CascadeStation),
							CascadeDepth = depth,
							DistanceMeters = station.DistanceMeters,
							CurrentStatusText = candidate.StatusText,
							SatisfiesRequirementId = requirement.RunCardRoleRequirementId
						});
					}
				}

				if (pickedUsers.Count >= requirement.RequiredCount)
					break;
			}

			if (pickedUsers.Count < requirement.RequiredCount)
				AddRoleShortfall(context, requirement, pickedUsers.Count, RequirementShortfallReasons.StationsExhausted);
		}

		#endregion

		#region Closest-unit selection

		private async Task FillClosestUnitAsync(RecommendationContext context)
		{
			var request = context.Request;
			var anchor = context.CallLocation;

			if (anchor == null && context.Card.HomeStationGroupId.HasValue)
			{
				var homeStation = await _departmentGroupsService.GetGroupByIdAsync(context.Card.HomeStationGroupId.Value, false);
				anchor = await _geoService.GetStationCoordinatesAsync(homeStation);

				if (anchor != null)
					context.Result.Notes.Add($"Call has no location; measuring from the run card's home station '{homeStation?.Name}'.");
			}

			if (anchor == null)
			{
				AddAllRequirementShortfalls(context, RequirementShortfallReasons.NoLocationData);
				context.Result.Notes.Add("Call has no usable location; closest-unit selection cannot run.");
				return;
			}

			await AttachUnitLocationsAsync(context);
			AttachPersonnelLocations(context, await _personnelLocationResolver.GetLatestLocationsAsync(
				request.DepartmentId, context.Config.PersonnelMaxLocationAgeSeconds, context.Now));

			foreach (var requirement in context.Level.UnitRequirements ?? new List<RunCardUnitRequirement>())
				await FillUnitRequirementByProximityAsync(context, requirement, anchor.Value);

			foreach (var requirement in context.Level.RoleRequirements ?? new List<RunCardRoleRequirement>())
				await FillRoleRequirementByProximityAsync(context, requirement, anchor.Value);
		}

		/// <summary>
		/// Places every unit candidate the way the nearest-unit board does (UnitResponseOrigin): an In Quarters status
		/// at its station, else its live fix, else its station. Units with no fix used to be dropped here, so parked
		/// vehicles that report no GPS were never recommended even when they sat in the closest station.
		/// </summary>
		private async Task AttachUnitLocationsAsync(RecommendationContext context)
		{
			var locations = await _unitsService.GetLatestUnitLocationsAsync(context.Request.DepartmentId) ?? new List<UnitsLocation>();

			var latestByUnit = locations
				.Where(l => l != null && l.IsValidFix != false && !(l.Latitude == 0 && l.Longitude == 0))
				.GroupBy(l => l.UnitId)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Timestamp).First());

			var stationPoints = new Dictionary<int, GeoMath.GeoPoint?>();

			async Task<GeoMath.GeoPoint?> stationPointAsync(int? stationGroupId)
			{
				if (!stationGroupId.HasValue)
					return null;

				if (!stationPoints.TryGetValue(stationGroupId.Value, out var point))
				{
					context.CancellationToken.ThrowIfCancellationRequested();

					stationPoints[stationGroupId.Value] = point = (await GetGroupsByIdAsync(context)).TryGetValue(stationGroupId.Value, out var station)
						? await _geoService.GetStationCoordinatesAsync(station)
						: null;
				}

				return point;
			}

			foreach (var candidate in context.UnitCandidates)
			{
				latestByUnit.TryGetValue(candidate.Unit.UnitId, out var location);
				var liveFix = location != null ? new GeoMath.GeoPoint((double)location.Latitude, (double)location.Longitude) : (GeoMath.GeoPoint?)null;

				// Station coordinates can fall through to address geocoding, so they are only looked up when the
				// unit will be placed there, and once per station.
				GeoMath.GeoPoint? stationPoint = null;
				if (candidate.Placement.InQuarters || liveFix == null)
				{
					stationPoint = await stationPointAsync(candidate.StationGroupId);

					// The station named by the status has no coordinates and the unit no fix: its own station still beats
					// leaving the unit off the card.
					if (stationPoint == null && liveFix == null)
						stationPoint = await stationPointAsync(candidate.Unit.StationGroupId);
				}

				var origin = UnitResponseOrigin.Resolve(candidate.Placement.InQuarters, liveFix, stationPoint, context.Config, candidate.Placement.TurnoutSeconds);

				if (!origin.Point.HasValue)
					continue;

				candidate.Latitude = origin.Point.Value.Latitude;
				candidate.Longitude = origin.Point.Value.Longitude;
				candidate.PositionSource = origin.Source;
				candidate.TurnoutSeconds = origin.TurnoutSeconds;

				// A station is where the unit is said to be, not a fix that ages.
				if (origin.Source != UnitPositionSources.Live)
					continue;

				candidate.LocationTimestamp = location.Timestamp;

				if (context.Config.MaxLocationAgeSeconds > 0)
					candidate.LocationIsStale = (context.Now - location.Timestamp).TotalSeconds > context.Config.MaxLocationAgeSeconds;
			}
		}

		private static void AttachPersonnelLocations(RecommendationContext context, Dictionary<string, ResolvedPersonnelLocation> locations)
		{
			foreach (var candidate in context.PersonnelCandidates)
			{
				if (locations == null || !locations.TryGetValue(candidate.UserId, out var location))
					continue;

				// The resolver may be fresher than the candidate's ActionLog fix.
				if (!candidate.LocationTimestamp.HasValue || location.Timestamp > candidate.LocationTimestamp.Value)
				{
					candidate.Latitude = location.Latitude;
					candidate.Longitude = location.Longitude;
					candidate.LocationTimestamp = location.Timestamp;
					candidate.LocationIsStale = location.IsStale;
				}
			}
		}

		private async Task FillUnitRequirementByProximityAsync(RecommendationContext context, RunCardUnitRequirement requirement, GeoMath.GeoPoint anchor)
		{
			var pool = context.UnitCandidates
				.Where(c => c.UnitTypeId == requirement.UnitTypeId)
				.Where(c => context.Result.Units.All(u => u.UnitId != c.Unit.UnitId))
				.ToList();

			if (!pool.Any())
			{
				AddUnitShortfall(context, requirement, 0, RequirementShortfallReasons.NoCandidatesAvailable);
				return;
			}

			var located = pool.Where(c => c.Latitude.HasValue && c.Longitude.HasValue).ToList();
			var unlocated = pool.Count - located.Count;

			if (!context.Config.IncludeStaleLocations)
			{
				var fresh = located.Where(c => !c.LocationIsStale).ToList();

				if (fresh.Count < located.Count)
					context.Result.Notes.Add($"{located.Count - fresh.Count} '{pool.First().UnitTypeName}' candidate location fix(es) were too old and excluded.");

				located = fresh;
			}

			// Ranked on response time by default: the turnout for where the unit is plus estimated travel. With no turnout
			// configured this orders exactly as distance does; with one, a unit already out can beat a nearer unit that
			// still has to leave its station. A department that ranks by distance gets the nearest unit whatever its turnout.
			// Response compares in whole seconds (UnitResponseOrigin.RankingSeconds), as the screens show it: units level
			// on the second go nearest first.
			var byDistance = context.Config.RanksByDistance;
			var ranked = located
				.Select(c =>
				{
					var distance = GeoMath.HaversineMeters(anchor.Latitude, anchor.Longitude, c.Latitude.Value, c.Longitude.Value);

					return new
					{
						Candidate = c,
						Distance = distance,
						EstimatedResponse = c.TurnoutSeconds + c.Travel.EstimateSeconds(distance)
					};
				})
				.Where(x => context.Config.MaxRadiusMeters <= 0 || x.Distance <= context.Config.MaxRadiusMeters)
				.OrderBy(x => OwnFirstRank(context, x.Candidate.IsExternal))
				.ThenBy(x => IsUnitInRestPeriod(context, x.Candidate.Unit.UnitId) ? 1 : 0)
				.ThenBy(x => byDistance ? x.Distance : UnitResponseOrigin.RankingSeconds(x.EstimatedResponse))
				.ThenBy(x => byDistance ? x.EstimatedResponse : x.Distance)
				.ToList();

			var outsideRadius = located.Count - ranked.Count;

			// Drive times re-rank the shortlist on response time. Ranking by distance still looks them up so they are shown,
			// but keeps the nearest first.
			var etaByUnitId = new Dictionary<int, double>();
			if (context.Config.UseRoutedEta && ranked.Any())
			{
				var shortlistSize = Math.Max(1, context.Config.EtaShortlistSize);
				var shortlist = ranked.Take(Math.Max(shortlistSize, requirement.RequiredCount)).ToList();

				foreach (var entry in shortlist)
				{
					context.CancellationToken.ThrowIfCancellationRequested();

					var eta = await UnitEtaAsync(context, entry.Candidate,
						FormatPoint(entry.Candidate.Latitude.Value, entry.Candidate.Longitude.Value),
						FormatPoint(anchor.Latitude, anchor.Longitude));

					if (eta >= 0)
						etaByUnitId[entry.Candidate.Unit.UnitId] = eta;
				}

				if (etaByUnitId.Any() && !byDistance)
				{
					// A unit whose lookup failed keeps its estimate (the ResponseSeconds it reports) rather than
					// dropping to the end of the shortlist, where it would lose to slower units with a route.
					var reranked = shortlist
						.OrderBy(x => OwnFirstRank(context, x.Candidate.IsExternal))
						.ThenBy(x => IsUnitInRestPeriod(context, x.Candidate.Unit.UnitId) ? 1 : 0)
						.ThenBy(x => UnitResponseOrigin.RankingSeconds(etaByUnitId.TryGetValue(x.Candidate.Unit.UnitId, out var eta) ? x.Candidate.TurnoutSeconds + eta : x.EstimatedResponse))
						.ThenBy(x => x.Distance)
						.ToList();

					ranked = reranked.Concat(ranked.Skip(shortlist.Count)).ToList();
				}
			}

			var picked = 0;
			foreach (var entry in ranked)
			{
				if (picked >= requirement.RequiredCount)
					break;

				var inRest = IsUnitInRestPeriod(context, entry.Candidate.Unit.UnitId);
				var hasEta = etaByUnitId.TryGetValue(entry.Candidate.Unit.UnitId, out var etaSeconds);
				picked++;

				context.Result.Units.Add(new UnitRecommendation
				{
					UnitId = entry.Candidate.Unit.UnitId,
					UnitName = entry.Candidate.Unit.Name,
					UnitTypeId = entry.Candidate.UnitTypeId,
					UnitTypeName = entry.Candidate.UnitTypeName,
					StationGroupId = entry.Candidate.StationGroupId,
					StationGroupName = entry.Candidate.StationGroupName,
					SelectionReason = inRest
						? RecommendationSelectionReasons.RestPeriodOverridden
						: (hasEta && !byDistance ? RecommendationSelectionReasons.ClosestByEta : RecommendationSelectionReasons.ClosestByDistance),
					DistanceMeters = entry.Distance,
					EtaSeconds = hasEta ? etaSeconds : (double?)null,
					PositionSource = entry.Candidate.PositionSource,
					TurnoutSeconds = entry.Candidate.TurnoutSeconds,
					ResponseSeconds = hasEta ? entry.Candidate.TurnoutSeconds + etaSeconds : entry.EstimatedResponse,
					LocationTimestamp = entry.Candidate.LocationTimestamp,
					LocationIsStale = entry.Candidate.LocationIsStale,
					CurrentStatusText = entry.Candidate.StatusText,
					CurrentStatusColor = entry.Candidate.StatusColor,
					CurrentStatusTextColor = entry.Candidate.StatusTextColor,
					StaffingLevel = entry.Candidate.StaffingLevel,
					SatisfiesRequirementId = requirement.RunCardUnitRequirementId
				});

				if (inRest)
					context.Result.Notes.Add($"Unit '{entry.Candidate.Unit.Name}' is inside its rest period but was needed to fill {entry.Candidate.UnitTypeName}.");
			}

			if (picked < requirement.RequiredCount)
			{
				var reason = RequirementShortfallReasons.NoCandidatesAvailable;

				if (outsideRadius > 0)
					reason = RequirementShortfallReasons.OutsideRadius;
				else if (unlocated > 0 || pool.Count > located.Count)
					reason = RequirementShortfallReasons.LocationsTooStale;

				AddUnitShortfall(context, requirement, picked, reason);
			}
		}

		private async Task FillRoleRequirementByProximityAsync(RecommendationContext context, RunCardRoleRequirement requirement, GeoMath.GeoPoint anchor)
		{
			var pool = context.PersonnelCandidates
				.Where(c => !c.ExcludedFromSelection && c.RoleIds.Contains(requirement.PersonnelRoleId))
				.Where(c => context.Result.Personnel.All(p => !string.Equals(p.UserId, c.UserId, StringComparison.OrdinalIgnoreCase)))
				.ToList();

			if (!pool.Any())
			{
				AddRoleShortfall(context, requirement, 0, RequirementShortfallReasons.NoCandidatesAvailable);
				return;
			}

			var located = pool.Where(c => c.Latitude.HasValue && c.Longitude.HasValue).ToList();
			var unlocated = pool.Count - located.Count;

			if (!context.Config.IncludeStaleLocations)
				located = located.Where(c => !c.LocationIsStale).ToList();

			var ranked = located
				.Select(c => new
				{
					Candidate = c,
					Distance = GeoMath.HaversineMeters(anchor.Latitude, anchor.Longitude, c.Latitude.Value, c.Longitude.Value)
				})
				.Where(x => context.Config.MaxRadiusMeters <= 0 || x.Distance <= context.Config.MaxRadiusMeters)
				.OrderBy(x => OwnFirstRank(context, x.Candidate.IsExternal))
				.ThenBy(x => IsUserInRestPeriod(context, x.Candidate.UserId) ? 1 : 0)
				.ThenBy(x => x.Distance)
				.ToList();

			var outsideRadius = located.Count - ranked.Count;

			// As for units: ranking by distance looks drive times up to show them but doesn't re-rank on them.
			var byDistance = context.Config.RanksByDistance;
			var etaByUserId = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			if (context.Config.UseRoutedEta && ranked.Any())
			{
				var shortlistSize = Math.Max(1, context.Config.EtaShortlistSize);
				var shortlist = ranked.Take(Math.Max(shortlistSize, requirement.RequiredCount)).ToList();

				foreach (var entry in shortlist)
				{
					context.CancellationToken.ThrowIfCancellationRequested();

					var eta = await PersonEtaAsync(context,
						FormatPoint(entry.Candidate.Latitude.Value, entry.Candidate.Longitude.Value),
						FormatPoint(anchor.Latitude, anchor.Longitude));

					if (eta >= 0)
						etaByUserId[entry.Candidate.UserId] = eta;
				}

				if (etaByUserId.Any() && !byDistance)
				{
					// Same as units: a failed lookup ranks on the straight-line estimate, in seconds like the routed ETAs.
					var reranked = shortlist
						.OrderBy(x => OwnFirstRank(context, x.Candidate.IsExternal))
						.ThenBy(x => IsUserInRestPeriod(context, x.Candidate.UserId) ? 1 : 0)
						.ThenBy(x => UnitResponseOrigin.RankingSeconds(etaByUserId.TryGetValue(x.Candidate.UserId, out var eta) ? eta : UnitResponseOrigin.EstimateTravelSeconds(x.Distance)))
						.ThenBy(x => x.Distance)
						.ToList();

					ranked = reranked.Concat(ranked.Skip(shortlist.Count)).ToList();
				}
			}

			var picked = 0;
			foreach (var entry in ranked)
			{
				if (picked >= requirement.RequiredCount)
					break;

				var inRest = IsUserInRestPeriod(context, entry.Candidate.UserId);
				var hasEta = etaByUserId.TryGetValue(entry.Candidate.UserId, out var etaSeconds);
				picked++;

				context.Result.Personnel.Add(new PersonnelRecommendation
				{
					UserId = entry.Candidate.UserId,
					RoleId = requirement.PersonnelRoleId,
					StationGroupId = entry.Candidate.StationGroupId,
					StationGroupName = entry.Candidate.StationGroupName,
					SelectionReason = inRest
						? RecommendationSelectionReasons.RestPeriodOverridden
						: (hasEta && !byDistance ? RecommendationSelectionReasons.ClosestByEta : RecommendationSelectionReasons.ClosestByDistance),
					DistanceMeters = entry.Distance,
					EtaSeconds = hasEta ? etaSeconds : (double?)null,
					LocationTimestamp = entry.Candidate.LocationTimestamp,
					LocationIsStale = entry.Candidate.LocationIsStale,
					CurrentStatusText = entry.Candidate.StatusText,
					SatisfiesRequirementId = requirement.RunCardRoleRequirementId
				});
			}

			if (picked < requirement.RequiredCount)
			{
				var reason = RequirementShortfallReasons.NoCandidatesAvailable;

				if (outsideRadius > 0)
					reason = RequirementShortfallReasons.OutsideRadius;
				else if (unlocated > 0 || pool.Count > located.Count)
					reason = RequirementShortfallReasons.LocationsTooStale;

				AddRoleShortfall(context, requirement, picked, reason);
			}
		}

		private readonly Dictionary<int, VehicleProfile> _vehicleProfiles = new Dictionary<int, VehicleProfile>();

		/// <summary>
		/// Travel time for a unit the way it travels (M0314): routed driving with its vehicle size and weight when it has
		/// any (plan §10.3, owner Q2) so a unit is never ranked on a road it cannot use, routed cycling or walking, or a
		/// straight line at its air speed; through the department's active road closures for its mode.
		/// </summary>
		private async Task<double> UnitEtaAsync(RecommendationContext context, UnitCandidate candidate, string origin, string destination)
		{
			var vehicle = candidate.Travel.Mode == UnitTravelModes.Driving ? await VehicleProfileForAsync(candidate.Unit) : null;

			var estimate = await _geoService.GetTravelEstimateAsync(origin, destination, new TravelLookup
			{
				DepartmentId = context.Request.DepartmentId,
				Travel = candidate.Travel,
				Vehicle = vehicle
			}, context.CancellationToken);

			NoteRoadClosures(context, estimate);
			return estimate?.Seconds ?? -1;
		}

		/// <summary>A responder's routed drive time, through the department's active road closures for driving.</summary>
		private async Task<double> PersonEtaAsync(RecommendationContext context, string origin, string destination)
		{
			var estimate = await _geoService.GetTravelEstimateAsync(origin, destination, new TravelLookup { DepartmentId = context.Request.DepartmentId }, context.CancellationToken);

			NoteRoadClosures(context, estimate);
			return estimate?.Seconds ?? -1;
		}

		/// <summary>Once per closure: a note that a drive time was measured around or through it.</summary>
		private static void NoteRoadClosures(RecommendationContext context, TravelEstimate estimate)
		{
			if (estimate?.Closures == null)
				return;

			foreach (var effect in estimate.Closures.Where(e => e != null && !string.IsNullOrWhiteSpace(e.ClosureId)))
			{
				if (!context.RoadClosuresNoted.Add(effect.ClosureId))
					continue;

				context.Result.Notes.Add($"Drive times account for the road closure '{effect.Name}'.");
			}
		}

		private async Task<VehicleProfile> VehicleProfileForAsync(Unit unit)
		{
			if (unit == null)
				return null;

			if (_vehicleProfiles.TryGetValue(unit.UnitId, out var profile))
				return profile;

			profile = await _unitsService.GetUnitVehicleProfileAsync(unit);
			_vehicleProfiles[unit.UnitId] = profile;
			return profile;
		}

		private static string FormatPoint(double latitude, double longitude)
		{
			return string.Format(CultureInfo.InvariantCulture, "{0},{1}", latitude, longitude);
		}

		#endregion

		#region Move-up / backfill

		private async Task RunMoveUpPassAsync(RecommendationContext context)
		{
			var requirements = await _runCardsService.GetStationCoverageRequirementsForDepartmentAsync(context.Request.DepartmentId);
			var enabled = requirements?.Where(r => r.IsEnabled).ToList();

			if (enabled == null || !enabled.Any())
				return;

			var committedUnitIds = new HashSet<int>(context.Result.Units.Select(u => u.UnitId)
				.Concat(context.Request.AlreadyDispatchedUnitIds ?? new List<int>()));
			var committedUserIds = new HashSet<string>(context.Result.Personnel.Select(p => p.UserId)
				.Concat(context.Request.AlreadyDispatchedUserIds ?? new List<string>()), StringComparer.OrdinalIgnoreCase);

			foreach (var requirement in enabled)
			{
				// Resolving a station's coordinates can fall through to address geocoding,
				// so this loop is external I/O per requirement.
				context.CancellationToken.ThrowIfCancellationRequested();

				var station = await _departmentGroupsService.GetGroupByIdAsync(requirement.DepartmentGroupId, false);

				if (station == null)
					continue;

				var stationPoint = await _geoService.GetStationCoordinatesAsync(station);

				if (requirement.UnitTypeId.HasValue)
					EvaluateUnitCoverage(context, requirement, station, stationPoint, committedUnitIds);
				else if (requirement.PersonnelRoleId.HasValue)
					EvaluateRoleCoverage(context, requirement, station, stationPoint, committedUserIds);
			}
		}

		private void EvaluateUnitCoverage(RecommendationContext context, StationCoverageRequirement requirement,
			DepartmentGroup station, GeoMath.GeoPoint? stationPoint, HashSet<int> committedUnitIds)
		{
			var typeUnits = context.UnitCandidates.Where(c => c.UnitTypeId == requirement.UnitTypeId.Value).ToList();

			List<UnitCandidate> remaining;
			if (UseRadiusCoverage(context, requirement, stationPoint, typeUnits.Any(c => c.Latitude.HasValue)))
			{
				remaining = typeUnits
					.Where(c => !committedUnitIds.Contains(c.Unit.UnitId))
					.Where(c => c.Latitude.HasValue && c.Longitude.HasValue
						&& GeoMath.HaversineMeters(stationPoint.Value.Latitude, stationPoint.Value.Longitude, c.Latitude.Value, c.Longitude.Value) <= requirement.RadiusMeters.Value)
					.ToList();
			}
			else
			{
				remaining = typeUnits
					.Where(c => !committedUnitIds.Contains(c.Unit.UnitId))
					.Where(c => c.StationGroupId == requirement.DepartmentGroupId)
					.ToList();
			}

			if (remaining.Count >= requirement.MinimumAvailableCount)
				return;

			var donor = context.UnitCandidates
				.Where(c => c.UnitTypeId == requirement.UnitTypeId.Value)
				.Where(c => !committedUnitIds.Contains(c.Unit.UnitId))
				.Where(c => c.StationGroupId != requirement.DepartmentGroupId)
				// Another organization's unit is not the department's to move.
				.Where(c => !c.IsExternal)
				.OrderBy(c => DistanceToStation(c, stationPoint))
				.FirstOrDefault();

			var typeName = context.UnitCandidates.FirstOrDefault(c => c.UnitTypeId == requirement.UnitTypeId.Value)?.UnitTypeName;

			context.Result.MoveUps.Add(new MoveUpRecommendation
			{
				StationGroupId = requirement.DepartmentGroupId,
				StationGroupName = station.Name,
				UnitTypeId = requirement.UnitTypeId,
				UnitTypeName = typeName,
				MinimumRequired = requirement.MinimumAvailableCount,
				AvailableAfterDispatch = remaining.Count,
				SuggestedUnitId = donor?.Unit.UnitId,
				SuggestedUnitName = donor?.Unit.Name,
				FromStationGroupId = donor?.StationGroupId,
				FromStationGroupName = donor?.StationGroupName,
				DistanceMeters = donor != null ? DistanceToStationOrNull(donor, stationPoint) : null
			});

			context.Result.Notes.Add($"Station '{station.Name}' drops below minimum coverage ({remaining.Count}/{requirement.MinimumAvailableCount} {typeName}); move-up recommended.");
		}

		private void EvaluateRoleCoverage(RecommendationContext context, StationCoverageRequirement requirement,
			DepartmentGroup station, GeoMath.GeoPoint? stationPoint, HashSet<string> committedUserIds)
		{
			var roleHolders = context.PersonnelCandidates
				.Where(c => c.RoleIds.Contains(requirement.PersonnelRoleId.Value))
				.ToList();

			List<PersonnelCandidate> remaining;
			if (UseRadiusCoverage(context, requirement, stationPoint, roleHolders.Any(c => c.Latitude.HasValue)))
			{
				remaining = roleHolders
					.Where(c => !committedUserIds.Contains(c.UserId))
					.Where(c => c.Latitude.HasValue && c.Longitude.HasValue
						&& GeoMath.HaversineMeters(stationPoint.Value.Latitude, stationPoint.Value.Longitude, c.Latitude.Value, c.Longitude.Value) <= requirement.RadiusMeters.Value)
					.ToList();
			}
			else
			{
				remaining = roleHolders
					.Where(c => !committedUserIds.Contains(c.UserId))
					.Where(c => c.StationGroupId == requirement.DepartmentGroupId)
					.ToList();
			}

			if (remaining.Count >= requirement.MinimumAvailableCount)
				return;

			var donor = roleHolders
				.Where(c => !committedUserIds.Contains(c.UserId))
				.Where(c => c.StationGroupId != requirement.DepartmentGroupId)
				.Where(c => !c.IsExternal)
				.FirstOrDefault();

			context.Result.MoveUps.Add(new MoveUpRecommendation
			{
				StationGroupId = requirement.DepartmentGroupId,
				StationGroupName = station.Name,
				PersonnelRoleId = requirement.PersonnelRoleId,
				MinimumRequired = requirement.MinimumAvailableCount,
				AvailableAfterDispatch = remaining.Count,
				SuggestedUserId = donor?.UserId,
				FromStationGroupId = donor?.StationGroupId,
				FromStationGroupName = donor?.StationGroupName
			});

			context.Result.Notes.Add($"Station '{station.Name}' drops below minimum role coverage ({remaining.Count}/{requirement.MinimumAvailableCount}); move-up recommended.");
		}

		/// <summary>
		/// Whether a coverage requirement should be measured by distance from the station
		/// rather than by station assignment. RadiusMeters is a closest-unit concept —
		/// station-based departments define "at this station" by assignment/geofence — so
		/// the mode is checked explicitly instead of inferring it from whether candidates
		/// happen to carry a fix (units are only located in closest-unit mode, personnel
		/// carry ActionLog coordinates in both, which would otherwise split the behaviour).
		/// Falls back to assignment when no candidate has a location, so a department with
		/// no position data reports real coverage instead of a phantom gap.
		/// </summary>
		private static bool UseRadiusCoverage(RecommendationContext context, StationCoverageRequirement requirement,
			GeoMath.GeoPoint? stationPoint, bool anyCandidateLocated)
		{
			return context.Result.ModeUsed == DispatchRecommendationModes.ClosestUnit
				&& requirement.RadiusMeters.HasValue
				&& requirement.RadiusMeters.Value > 0
				&& stationPoint.HasValue
				&& anyCandidateLocated;
		}

		private static double DistanceToStation(UnitCandidate candidate, GeoMath.GeoPoint? stationPoint)
		{
			return DistanceToStationOrNull(candidate, stationPoint) ?? double.MaxValue;
		}

		private static double? DistanceToStationOrNull(UnitCandidate candidate, GeoMath.GeoPoint? stationPoint)
		{
			if (!stationPoint.HasValue || !candidate.Latitude.HasValue || !candidate.Longitude.HasValue)
				return null;

			return GeoMath.HaversineMeters(stationPoint.Value.Latitude, stationPoint.Value.Longitude, candidate.Latitude.Value, candidate.Longitude.Value);
		}

		#endregion

		#region Shortfalls

		private void AddAllRequirementShortfalls(RecommendationContext context, RequirementShortfallReasons reason)
		{
			foreach (var requirement in context.Level.UnitRequirements ?? new List<RunCardUnitRequirement>())
				AddUnitShortfall(context, requirement, 0, reason);

			foreach (var requirement in context.Level.RoleRequirements ?? new List<RunCardRoleRequirement>())
				AddRoleShortfall(context, requirement, 0, reason);
		}

		private void AddUnitShortfall(RecommendationContext context, RunCardUnitRequirement requirement, int filled, RequirementShortfallReasons reason)
		{
			// When staffing-gate exclusions thinned this unit type's pool, that is the
			// actionable cause to surface, not the generic exhaustion reason.
			if ((reason == RequirementShortfallReasons.NoCandidatesAvailable || reason == RequirementShortfallReasons.StationsExhausted)
				&& context.UnitTypesWithStaffingExclusions.Contains(requirement.UnitTypeId))
				reason = RequirementShortfallReasons.UnitsNotStaffed;

			context.Result.Shortfalls.Add(new RequirementShortfall
			{
				IsUnitRequirement = true,
				RequirementId = requirement.RunCardUnitRequirementId,
				TypeOrRoleId = requirement.UnitTypeId,
				TypeOrRoleName = context.UnitCandidates.FirstOrDefault(c => c.UnitTypeId == requirement.UnitTypeId)?.UnitTypeName,
				AlarmLevel = context.Level.AlarmLevel,
				RequiredCount = requirement.RequiredCount,
				FilledCount = filled,
				Reason = reason
			});
		}

		private void AddRoleShortfall(RecommendationContext context, RunCardRoleRequirement requirement, int filled, RequirementShortfallReasons reason)
		{
			context.Result.Shortfalls.Add(new RequirementShortfall
			{
				IsUnitRequirement = false,
				RequirementId = requirement.RunCardRoleRequirementId,
				TypeOrRoleId = requirement.PersonnelRoleId,
				AlarmLevel = context.Level.AlarmLevel,
				RequiredCount = requirement.RequiredCount,
				FilledCount = filled,
				Reason = reason
			});
		}

		#endregion

		#region Display names

		/// <summary>
		/// Names the people, roles and unit types the result refers to by id, so a client can show the recommendation without
		/// lookups of its own. A shortfall is often for a role nobody holds or a unit type with no available unit, which the
		/// candidate pools never saw, so those names come from the department's lists.
		/// </summary>
		private async Task FillDisplayNamesAsync(RecommendationContext context)
		{
			var result = context.Result;
			var departmentId = context.Request.DepartmentId;

			var unnamedRoleIds = result.Personnel.Select(p => p.RoleId)
				.Concat(result.Shortfalls.Where(s => !s.IsUnitRequirement).Select(s => s.TypeOrRoleId))
				.Concat(result.MoveUps.Where(m => m.PersonnelRoleId.HasValue).Select(m => m.PersonnelRoleId.Value))
				.Where(id => id > 0 && !context.RoleNames.ContainsKey(id));

			if (unnamedRoleIds.Any())
			{
				foreach (var role in (await _personnelRolesService.GetRolesForDepartmentUnlimitedAsync(departmentId) ?? new List<PersonnelRole>()).Where(r => r != null))
				{
					if (!context.RoleNames.ContainsKey(role.PersonnelRoleId))
						context.RoleNames[role.PersonnelRoleId] = role.Name;
				}
			}

			var personNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (result.Personnel.Any() || result.MoveUps.Any(m => !string.IsNullOrWhiteSpace(m.SuggestedUserId)))
			{
				foreach (var person in (await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>()).Where(n => n != null))
				{
					if (!string.IsNullOrWhiteSpace(person.UserId) && !string.IsNullOrWhiteSpace(person.Name) && !personNames.ContainsKey(person.UserId))
						personNames[person.UserId] = person.Name.Trim();
				}
			}

			foreach (var person in result.Personnel)
			{
				if (string.IsNullOrWhiteSpace(person.Name) && !string.IsNullOrWhiteSpace(person.UserId))
					person.Name = NameOrNull(personNames, person.UserId);

				if (string.IsNullOrWhiteSpace(person.RoleName))
					person.RoleName = NameOrNull(context.RoleNames, person.RoleId);
			}

			foreach (var shortfall in result.Shortfalls.Where(s => string.IsNullOrWhiteSpace(s.TypeOrRoleName)))
				shortfall.TypeOrRoleName = NameOrNull(shortfall.IsUnitRequirement ? context.UnitTypeNames : context.RoleNames, shortfall.TypeOrRoleId);

			foreach (var moveUp in result.MoveUps)
			{
				if (string.IsNullOrWhiteSpace(moveUp.UnitTypeName) && moveUp.UnitTypeId.HasValue)
					moveUp.UnitTypeName = NameOrNull(context.UnitTypeNames, moveUp.UnitTypeId.Value);

				if (string.IsNullOrWhiteSpace(moveUp.PersonnelRoleName) && moveUp.PersonnelRoleId.HasValue)
					moveUp.PersonnelRoleName = NameOrNull(context.RoleNames, moveUp.PersonnelRoleId.Value);

				if (string.IsNullOrWhiteSpace(moveUp.SuggestedUserName) && !string.IsNullOrWhiteSpace(moveUp.SuggestedUserId))
					moveUp.SuggestedUserName = NameOrNull(personNames, moveUp.SuggestedUserId);
			}
		}

		private static string NameOrNull<TKey>(Dictionary<TKey, string> names, TKey key)
		{
			return names.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;
		}

		#endregion
	}
}
