using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Departments
{
	public class DispatchSettingsView
	{
		/// <summary>
		/// New-call field policy, one row per configurable built-in field. Bound as a list so the screen
		/// can render a Visible/Required grid without a per-field property explosion.
		/// </summary>
		public List<NewCallFieldPolicyRow> NewCallFields { get; set; } = new List<NewCallFieldPolicyRow>();

		public SelectList StatusLevels { get; set; }
		public SelectList UnitStatusLevels { get; set; }

		/// <summary>The department-wide unit dispatch / release choices: default, leave unchanged, a status meaning (base type).</summary>
		public List<SelectListItem> UnitDispatchStatusTargets { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> UnitReleaseStatusTargets { get; set; } = new List<SelectListItem>();

		/// <summary>Unit types whose status set has no option, or several, for what the dispatch / release setting asks for.</summary>
		public List<string> UnitStatusTargetWarnings { get; set; } = new List<string>();
		public int ShiftDispatchStatus { get; set; }
		public int ShiftClearStatus { get; set; }
		public int UnitDispatchStatus { get; set; }
		public int UnitClearStatus { get; set; }
		public List<UnitTypeDispatchStatusOverrideView> UnitTypeStatusOverrides { get; set; }
		public ActionTypes UserStatusTypes { get; set; }
		public bool DispatchShiftInsteadOfGroup { get; set; }
		public bool AutoSetStatusForShiftPersonnel { get; set; }

		/// <summary>Group-scoped dispatch: limit each user's dispatch view to their group and the groups beneath it.</summary>
		public bool GroupDispatchScopeEnabled { get; set; }

		/// <summary>Personnel roles that keep a department-wide dispatch view while scoping is on.</summary>
		public List<int> GroupDispatchScopeRoleIds { get; set; } = new List<int>();

		public bool UnitDispatchAlsoDispatchToAssignedPersonnel { get; set; }
		public bool UnitDispatchAlsoDispatchToGroup { get; set; }

		/// <summary>Units and people in external groups are paged about calls like everyone else (setting 161).</summary>
		public bool PageExternalResources { get; set; }

		public bool PersonnelOnUnitSetUnitStatus { get; set; }

		/// <summary>Apps set a status with a two-second press and hold (setting 114).</summary>
		public bool StatusHoldToConfirm { get; set; }

		/// <summary>An active call closes when its last dispatched unit reports back in service or out of service (setting 116).</summary>
		public bool CloseCallWhenUnitsClear { get; set; }

		/// <summary>A transport status to a destination other than the call's assigned one needs a reason and is noted on the call (setting 126).</summary>
		public bool TransportDestinationChecks { get; set; }

		/// <summary>Re-notify dispatched personnel and units until they set a status (setting 124, off by default).</summary>
		public bool RenotifyEnabled { get; set; }

		/// <summary>Minutes between re-notifications. Display only while <see cref="RenotifyTimingLocked"/>; a posted value is then ignored.</summary>
		public int RenotifyIntervalMinutes { get; set; } = DispatchRenotifyConfig.DefaultIntervalMinutes;

		/// <summary>Re-notifications after the dispatch. Display only while <see cref="RenotifyTimingLocked"/>; a posted value is then ignored.</summary>
		public int RenotifyMaxRetries { get; set; } = DispatchRenotifyConfig.DefaultMaxRetries;

		/// <summary>DispatchConfig.RenotifyTimingLocked: the interval and retry count are fixed for system stability. Set by the server, never bound.</summary>
		[BindNever]
		public bool RenotifyTimingLocked { get; set; }

		/// <summary>DispatchConfig.RenotifyChannelsLocked: push is the only channel, for system stability. Set by the server, never bound.</summary>
		[BindNever]
		public bool RenotifyChannelsLocked { get; set; }

		/// <summary>The channels shown ticked (<see cref="DispatchRenotifyChannels"/> flags): push only while locked. Set by the server, never bound.</summary>
		[BindNever]
		public int RenotifyChannels { get; set; } = (int)DispatchRenotifyConfig.DefaultChannels;

		/// <summary>The channel checkboxes as posted (<see cref="DispatchRenotifyChannels"/> values). Ignored while the channels are locked.</summary>
		public List<int> RenotifyChannelValues { get; set; } = new List<int>();

		// Check-In Timer Settings
		public bool AutoEnableCheckInTimers { get; set; }
		public List<CheckInTimerConfig> TimerConfigs { get; set; }
		public List<CheckInTimerOverride> TimerOverrides { get; set; }
		public List<UnitType> UnitTypes { get; set; }
		public List<CallType> CallTypes { get; set; }

		public Dictionary<string, string> StateNames { get; set; }

		public bool? SaveSuccess { get; set; }
		public string Message { get; set; }

		// Run Card / Recommendation Settings (feature-flag gated)
		public bool RunCardsFeatureEnabled { get; set; }
		public int DispatchRecommendationMode { get; set; }
		public SelectList DispatchRecommendationModes { get; set; }
		public bool DispatchRecommendationAutoDispatch { get; set; }
		public int RecommendationMaxLocationAgeSeconds { get; set; }
		public int RecommendationMaxRadiusMeters { get; set; }
		public bool RecommendationIncludeStaleLocations { get; set; }
		public int RecommendationPersonnelMaxLocationAgeSeconds { get; set; }
		public bool RecommendationUseRoutedEta { get; set; }
		public int RecommendationClosestUnitRanking { get; set; }
		public bool RecommendationOwnResourcesFirst { get; set; }
		public int RecommendationEtaShortlistSize { get; set; }
		public int RecommendationRestPeriodMinutes { get; set; }
		public int RecommendationUnitMinimumStaffingLevel { get; set; }
		public SelectList StaffingLevelOptions { get; set; }
		public bool RecommendationMoveUpEnabled { get; set; }
		public int RecommendationInQuartersTurnoutSeconds { get; set; }
		public int RecommendationMobileTurnoutSeconds { get; set; }

		// Conditional run cards (Dispatch.RunCardConditions)
		public bool RunCardConditionsFeatureEnabled { get; set; }
		public int RecommendationPersonnelTurnoutSeconds { get; set; }
		public bool RecommendationWaitingCallAutoDispatch { get; set; }
		public int RecommendationWaitingCallMaxResponseSeconds { get; set; }
		public bool ResponseCodesShowToCrews { get; set; }
		/// <summary>The response code catalog as JSON (the page edits it as a table and posts it back whole).</summary>
		public string ResponseCodesJson { get; set; }
		public List<StationCoverageRequirement> StationCoverageRequirements { get; set; }
		public List<DepartmentGroup> StationGroups { get; set; }
		public List<PersonnelRole> PersonnelRoles { get; set; }

		public DispatchSettingsView()
		{
			ShiftDispatchStatus = -1;
			ShiftClearStatus = -1;
			UnitDispatchStatus = -1;
			UnitClearStatus = -1;
			UnitTypeStatusOverrides = new List<UnitTypeDispatchStatusOverrideView>();
			TimerConfigs = new List<CheckInTimerConfig>();
			TimerOverrides = new List<CheckInTimerOverride>();
			UnitTypes = new List<UnitType>();
			CallTypes = new List<CallType>();
			StateNames = new Dictionary<string, string>();
			StationCoverageRequirements = new List<StationCoverageRequirement>();
			StationGroups = new List<DepartmentGroup>();
			PersonnelRoles = new List<PersonnelRole>();
		}
	}

	public class UnitTypeDispatchStatusOverrideView
	{
		public UnitTypeDispatchStatusOverrideView()
		{
			DispatchStatus = -1;
			ReleaseStatus = -1;
			AvailableStatuses = new List<SelectListItem>();
		}

		public int UnitTypeId { get; set; }
		public string UnitTypeName { get; set; }
		public int DispatchStatus { get; set; }
		public int ReleaseStatus { get; set; }
		public List<SelectListItem> AvailableStatuses { get; set; }
	}
}
