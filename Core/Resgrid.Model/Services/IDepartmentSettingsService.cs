using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;

namespace Resgrid.Model.Services
{
	public interface IDepartmentSettingsService
	{
		Task<AdminAssist.DepartmentOperatingProfile> GetOperatingProfileAsync(int departmentId);
		Task<DepartmentSetting> SetOperatingProfileAsync(int departmentId, AdminAssist.DepartmentOperatingProfile profile, string actingUserId, CancellationToken cancellationToken = default);
		/// <summary>Documents the operating profile's policy pickers offer: this department's unexpired documents, without file contents.</summary>
		Task<IReadOnlyList<Document>> GetOperatingProfileDocumentOptionsAsync(int departmentId, CancellationToken cancellationToken = default);
		/// <summary>
		/// Saves the or update setting asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="setting">The setting.</param>
		/// <param name="type">The type.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;DepartmentSetting&gt;.</returns>
		Task<DepartmentSetting> SaveOrUpdateSettingAsync(int departmentId, string setting, DepartmentSettingTypes type, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the big board map zoom level for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetBigBoardMapZoomLevelForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the big board refresh time for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetBigBoardRefreshTimeForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the big board center address department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;Address&gt;.</returns>
		Task<Address> GetBigBoardCenterAddressDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the big board center GPS coordinates department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetBigBoardCenterGpsCoordinatesDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the big board hide unavailable department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Boolean&gt;&gt;.</returns>
		Task<bool?> GetBigBoardHideUnavailableDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department identifier for RSS key asynchronous.
		/// </summary>
		/// <param name="key">The key.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetDepartmentIdForRssKeyAsync(string key);

		/// <summary>
		/// Gets the RSS key for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetRssKeyForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the stripe customer identifier for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetStripeCustomerIdForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department identifier for stripe customer identifier asynchronous.
		/// </summary>
		/// <param name="stripeCustomerId">The stripe customer identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetDepartmentIdForStripeCustomerIdAsync(string stripeCustomerId, bool bypassCache = false);

		/// <summary>
		/// Determines whether [is testing enabled for department asynchronous] [the specified department identifier].
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> IsTestingEnabledForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department's new-call field policy: which built-in fields the call form shows and
		/// which it requires. Returns an empty policy (everything visible, nothing required) when the
		/// department has not configured one, which is how Resgrid behaved before the setting existed.
		/// </summary>
		/// <summary>
		/// Gets how long a unit may sit in a status before the board highlights it. Returns an empty set
		/// (no highlighting) when the department has not configured any, which is the pre-feature
		/// behaviour.
		/// </summary>
		Task<UnitStatusThresholds> GetUnitStatusThresholdsAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Saves the department's time-in-status thresholds, returning the normalised set that was stored.
		/// </summary>
		Task<UnitStatusThresholds> SaveUnitStatusThresholdsAsync(int departmentId, UnitStatusThresholds thresholds,
			CancellationToken cancellationToken = default(CancellationToken));

		Task<NewCallFieldPolicy> GetNewCallFieldPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Saves the department's new-call field policy, returning the normalised policy that was stored.
		/// </summary>
		Task<NewCallFieldPolicy> SaveNewCallFieldPolicyAsync(int departmentId, NewCallFieldPolicy policy,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 115: the department's call number pattern and digits; a new (legacy) config when none is saved or the blob is corrupt.</summary>
		Task<CallNumberingConfig> GetCallNumberingConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Setting 117: work order, invoice, bid and daily time report number patterns and their numbering year start. Missing = the built-in numbers.</summary>
		/// <summary>Setting 123: offline map packs (response area, included data, download policy); the defaults when unset.</summary>
		Task<OfflineMapPacksConfig> GetOfflineMapPacksConfigAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetOfflineMapPacksConfigAsync(int departmentId, OfflineMapPacksConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 160: the layers the call maps start with; an empty config (as on the other maps) when unset.</summary>
		Task<CallMapLayersConfig> GetCallMapLayersAsync(int departmentId, bool bypassCache = false);

		/// <summary>Saves setting 160; a config with nothing chosen deletes it.</summary>
		Task SaveCallMapLayersAsync(int departmentId, CallMapLayersConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 122: navigation defaults and route deviation thresholds; the defaults when unset.</summary>
		Task<MappingNavigationConfig> GetMappingNavigationConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Setting 125: the department's own map provider accounts (keys still encrypted). Empty object when none.</summary>
		Task<MappingProviderOverrides> GetMappingProviderOverridesAsync(int departmentId, bool bypassCache = false);

		/// <summary>Saves setting 125; an empty object deletes it.</summary>
		Task<DepartmentSetting> SetMappingProviderOverridesAsync(int departmentId, MappingProviderOverrides config,
			CancellationToken cancellationToken = default(CancellationToken));

		Task<DepartmentSetting> SetMappingNavigationConfigAsync(int departmentId, MappingNavigationConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		Task<DocumentNumberingConfig> GetDocumentNumberingConfigAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDocumentNumberingConfigAsync(int departmentId, DocumentNumberingConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 118: the department's own names for modules and built-in record types. Missing or corrupt = an empty config (shipped names).</summary>
		Task<DepartmentTerminologyConfig> GetDepartmentTerminologyAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDepartmentTerminologyAsync(int departmentId, DepartmentTerminologyConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 83: the department's Import &amp; Migration policy; never null (missing = plan defaults).</summary>
		Task<Onboarding.DepartmentImportConfig> GetDepartmentImportConfigAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDepartmentImportConfigAsync(int departmentId, Onboarding.DepartmentImportConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		Task<DepartmentSetting> SetCallNumberingConfigAsync(int departmentId, CallNumberingConfig config,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the map center coordinates asynchronous.
		/// </summary>
		/// <param name="department">The department.</param>
		/// <returns>Task&lt;Coordinates&gt;.</returns>
		Task<Coordinates> GetMapCenterCoordinatesAsync(Department department);

		/// <summary>
		/// Persists the department's default map center.
		/// </summary>
		/// <remarks>
		/// Supplied coordinates always win and are stored verbatim. When both are blank the department's
		/// own address is geocoded and the result stored instead, so a department that never touches
		/// these fields still gets its maps centred on itself rather than on the system default. An
		/// operator who has set coordinates by hand is never overwritten by a geocode.
		/// </remarks>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="latitude">Operator-supplied latitude, or null/blank to geocode the address.</param>
		/// <param name="longitude">Operator-supplied longitude, or null/blank to geocode the address.</param>
		/// <param name="address">The department's address, used only when no coordinates were supplied.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>The coordinates that were stored, or null when nothing could be resolved.</returns>
		Task<Coordinates> SaveMapCenterCoordinatesAsync(int departmentId, string latitude, string longitude, Address address,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the disable automatic available for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> GetDisableAutoAvailableForDepartmentAsync(int departmentId, bool bypassCache = true);

		/// <summary>
		/// Gets the text to call number for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetTextToCallNumberForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the text to call import format for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetTextToCallImportFormatForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department identifier by text to call number asynchronous.
		/// </summary>
		/// <param name="phoneNumber">The phone number.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetDepartmentIdByTextToCallNumberAsync(string phoneNumber);

		/// <summary>
		/// Gets the text to call source numbers for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetTextToCallSourceNumbersForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department is text call import enabled asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> GetDepartmentIsTextCallImportEnabledAsync(int departmentId);

		/// <summary>
		/// Gets the department is text command enabled asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> GetDepartmentIsTextCommandEnabledAsync(int departmentId);

		/// <summary>
		/// Deletes the setting asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="type">The type.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteSettingAsync(int departmentId, DepartmentSettingTypes type, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the department identifier for dispatch email asynchronous.
		/// </summary>
		/// <param name="emailAddress">The email address.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetDepartmentIdForDispatchEmailAsync(string emailAddress);

		/// <summary>
		/// Gets the dispatch email for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetDispatchEmailForDepartmentAsync(int departmentId);

		Task<string> GetTtsLanguageForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the disable automatic available for department by user identifier asynchronous.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> GetDisableAutoAvailableForDepartmentByUserIdAsync(string userId);

		/// <summary>
		/// Gets the department update timestamp asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;DateTime&gt;.</returns>
		Task<DateTime> GetDepartmentUpdateTimestampAsync(int departmentId);

		/// <summary>
		/// Gets the brain tree customer identifier for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetBrainTreeCustomerIdForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the department identifier for brain tree customer identifier asynchronous.
		/// </summary>
		/// <param name="stripeCustomerId">The stripe customer identifier.</param>
		/// <returns>Task&lt;System.Nullable&lt;System.Int32&gt;&gt;.</returns>
		Task<int?> GetDepartmentIdForBrainTreeCustomerIdAsync(string stripeCustomerId);

		/// <summary>
		/// Gets the department personnel sort order asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;PersonnelSortOrders&gt;.</returns>
		Task<PersonnelSortOrders> GetDepartmentPersonnelSortOrderAsync(int departmentId);

		/// <summary>
		/// Gets the department units sort order asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;UnitSortOrders&gt;.</returns>
		Task<UnitSortOrders> GetDepartmentUnitsSortOrderAsync(int departmentId);

		/// <summary>
		/// Gets the department call sort order asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;CallSortOrders&gt;.</returns>
		Task<CallSortOrders> GetDepartmentCallSortOrderAsync(int departmentId);

		/// <summary>
		/// Gets all department manager information asynchronous.
		/// </summary>
		/// <returns>Task&lt;List&lt;DepartmentManagerInfo&gt;&gt;.</returns>
		Task<List<DepartmentManagerInfo>> GetAllDepartmentManagerInfoAsync();

		/// <summary>
		/// Gets the department manager information by email asynchronous.
		/// </summary>
		/// <param name="emailAddress">The email address.</param>
		/// <returns>Task&lt;List&lt;DepartmentManagerInfo&gt;&gt;.</returns>
		Task<DepartmentManagerInfo> GetDepartmentManagerInfoByEmailAsync(string emailAddress);

		/// <summary>
		/// Gets the department personnel list status sort order asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;PersonnelListStatusOrder&gt;&gt;.</returns>
		Task<List<PersonnelListStatusOrder>> GetDepartmentPersonnelListStatusSortOrderAsync(int departmentId);

		/// <summary>
		/// Sets the department personnel list status sort order asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="orders">The orders.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;DepartmentSetting&gt;.</returns>
		Task<DepartmentSetting> SetDepartmentPersonnelListStatusSortOrderAsync(int departmentId, List<PersonnelListStatusOrder> orders, CancellationToken cancellationToken = default(CancellationToken));

		Task<bool> GetDispatchShiftInsteadOfGroupAsync(int departmentId);

		Task<bool> GetAutoSetStatusForShiftDispatchPersonnelAsync(int departmentId);

		Task<int> GetShiftCallDispatchPersonnelStatusToSetAsync(int departmentId);

		Task<int> GetShiftCallReleasePersonnelStatusToSetAsync(int departmentId);

		Task<bool> GetAllowSignupsForMultipleShiftGroupsAsync(int departmentId);

		/// <summary>Members may sign up for a shift group past its role slots (<see cref="DepartmentSettingTypes.AllowShiftOverSignup"/>); false when unset.</summary>
		Task<bool> GetAllowShiftOverSignupAsync(int departmentId);

		/// <summary>Who may decide shift trade requests; the default when the department has not set it.</summary>
		Task<ShiftTradeApproverSettings> GetShiftTradeApproverSettingsAsync(int departmentId);

		Task<DepartmentSetting> SaveShiftTradeApproverSettingsAsync(int departmentId, ShiftTradeApproverSettings settings, CancellationToken cancellationToken = default(CancellationToken));

		Task<DepartmentSuppressStaffingInfo> GetDepartmentStaffingSuppressInfoAsync(int departmentId, bool bypassCache = false);

		Task<int> GetMappingPersonnelLocationTTLAsync(int departmentId);

		Task<int> GetMappingUnitLocationTTLAsync(int departmentId);

		Task<bool> GetMappingPersonnelAllowStatusWithNoLocationToOverwriteAsync(int departmentId);

		Task<bool> GetMappingUnitAllowStatusWithNoLocationToOverwriteAsync(int departmentId);

		Task<bool> GetMappingUseMapboxOverrideAsync(int departmentId);

		Task<string> GetMappingMapboxStyleUrlAsync(int departmentId);

		Task<string> GetMappingMapboxAccessTokenAsync(int departmentId);

		/// <summary>The department's day (light theme) base map choice. Missing row = Automatic.</summary>
		Task<MapStyleTypes> GetMappingMapStyleAsync(int departmentId, bool bypassCache = false);

		/// <summary>The department's night (dark theme) base map choice. Missing row = Automatic.</summary>
		Task<MapStyleTypes> GetMappingMapStyleNightAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Persists both base map choices. Automatic removes the row rather than storing 0, so "has this
		/// department chosen a style" stays a presence check.
		/// </summary>
		Task SaveMappingMapStylesAsync(int departmentId, MapStyleTypes dayStyle, MapStyleTypes nightStyle, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// The map a surface renders for a department. Precedence: the department's own Mapbox account
		/// override, then the department's chosen day style on the system Mapbox token for that surface
		/// (when the surface has one), then the system default.
		/// </summary>
		Task<ResolvedMapConfig> GetMapConfigForDepartmentAsync(int departmentId, string key = null);

		/// <summary>
		/// The Mapbox token and day/night styles a native app (Unit, Responder, Dispatch, IC, BigBoard) renders
		/// with. Precedence: the department's own Mapbox override (its token, and its custom style day and
		/// night), then the system token for that app with the department's chosen preset styles. An empty
		/// token tells the app to keep its built-in one. departmentId 0 (an unauthenticated caller) never gets
		/// a token.
		/// </summary>
		Task<ResolvedAppMapConfig> GetAppMapConfigForDepartmentAsync(int departmentId, string key);

		Task<DepartmentModuleSettings> GetDepartmentModuleSettingsAsync(int departmentId, bool bypassCache = false);

		Task<bool> GetUnitDispatchAlsoDispatchToAssignedPersonnelAsync(int departmentId);

		Task<bool> GetUnitDispatchAlsoDispatchToGroupAsync(int departmentId);

		Task<int> GetUnitCallDispatchStatusToSetAsync(int departmentId);

		Task<int> GetUnitCallReleaseStatusToSetAsync(int departmentId);

		/// <summary>
		/// The department-wide unit status to set on dispatch (setting 50) as a target that works for built-in and custom
		/// status sets: default, leave unchanged, a base type, or a built-in value saved before base types existed.
		/// </summary>
		Task<StatusTarget> GetUnitCallDispatchStatusTargetAsync(int departmentId);

		/// <summary>The department-wide unit status to set on release (setting 51); see <see cref="GetUnitCallDispatchStatusTargetAsync"/>.</summary>
		Task<StatusTarget> GetUnitCallReleaseStatusTargetAsync(int departmentId);

		Task<List<UnitTypeCallStatusOverride>> GetUnitCallStatusOverridesByUnitTypeAsync(int departmentId);

		Task<DepartmentSetting> SetUnitCallStatusOverridesByUnitTypeAsync(int departmentId,
			List<UnitTypeCallStatusOverride> overrides, CancellationToken cancellationToken = default(CancellationToken));

		Task<bool> GetPersonnelOnUnitSetUnitStatusAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Whether the Unit and Responder apps set a status with a press and hold instead of tap + Next/Submit
		/// (<see cref="DepartmentSettingTypes.StatusHoldToConfirm"/>). False when unset. Cached.
		/// </summary>
		Task<bool> GetStatusHoldToConfirmAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Whether an active call closes itself when its last dispatched unit reports back in service or out of service
		/// (<see cref="DepartmentSettingTypes.CloseCallWhenUnitsClear"/>). False when unset. Cached.
		/// </summary>
		Task<bool> GetCloseCallWhenUnitsClearAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Whether the apps require a reason when a unit's transport status goes to a destination other than its call's
		/// assigned one, and Resgrid records the change as a call note (<see cref="DepartmentSettingTypes.TransportDestinationChecks"/>).
		/// False when unset. Cached.
		/// </summary>
		Task<bool> GetTransportDestinationChecksAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Whether units and people in external groups are paged about calls
		/// (<see cref="DepartmentSettingTypes.PageExternalResources"/>); off by default.
		/// </summary>
		Task<bool> GetPageExternalResourcesAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Destination suggestions (<see cref="DepartmentSettingTypes.DestinationSuggestions"/>): off, suggest, or suggest and fill,
		/// and the preferred-capability near-tie window. Defaults (off) when unset or unreadable. Cached.
		/// </summary>
		Task<DestinationSuggestionConfig> GetDestinationSuggestionConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the destination suggestion setting (mode limited to the known ones, window clamped).</summary>
		Task<DepartmentSetting> SetDestinationSuggestionConfigAsync(int departmentId, DestinationSuggestionConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// The CAD email update behaviour (<see cref="DepartmentSettingTypes.EmailCallUpdates"/>) for an email in
		/// <paramref name="formatType"/>: the saved setting, else that format's built-in preset (<see cref="EmailCallUpdatePresets"/>,
		/// flagged <see cref="EmailCallUpdateConfig.IsBuiltInPreset"/>), else off. Cached.
		/// </summary>
		Task<EmailCallUpdateConfig> GetEmailCallUpdateConfigAsync(int departmentId, int? formatType, bool bypassCache = false);

		/// <summary>The saved CAD email update setting, or null when the department never saved one. Cached.</summary>
		Task<EmailCallUpdateConfig> GetStoredEmailCallUpdateConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the CAD email update setting (normalised; a saved row replaces any built-in preset).</summary>
		Task<DepartmentSetting> SetEmailCallUpdateConfigAsync(int departmentId, EmailCallUpdateConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>The labels for the Labeled Fields email format (<see cref="DepartmentSettingTypes.EmailLabeledFields"/>); empty when unset. Cached.</summary>
		Task<EmailLabeledFieldsConfig> GetEmailLabeledFieldsConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the Labeled Fields email format's labels (normalised).</summary>
		Task<DepartmentSetting> SetEmailLabeledFieldsConfigAsync(int departmentId, EmailLabeledFieldsConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Whether email-created calls also page units (<see cref="DepartmentSettingTypes.EmailCallUnitDispatch"/>); Off when unset or
		/// unreadable. Cached.
		/// </summary>
		Task<EmailCallUnitDispatchConfig> GetEmailCallUnitDispatchConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores whether email-created calls also page units (normalised).</summary>
		Task<DepartmentSetting> SetEmailCallUnitDispatchConfigAsync(int departmentId, EmailCallUnitDispatchConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Shift-driven staffing (<see cref="DepartmentSettingTypes.ShiftStaffingAutomation"/>, shifts plan §13); off when unset or
		/// unreadable. Cached.
		/// </summary>
		Task<ShiftStaffingAutomationConfig> GetShiftStaffingAutomationConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores shift-driven staffing (normalised).</summary>
		Task<DepartmentSetting> SetShiftStaffingAutomationConfigAsync(int departmentId, ShiftStaffingAutomationConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Shift-driven staffing as stored (uncached) and its revision (<see cref="ShiftStaffingAutomationConfig.RevisionOf"/>; null when none
		/// is stored).
		/// </summary>
		Task<(ShiftStaffingAutomationConfig Config, string Revision)> GetShiftStaffingAutomationConfigWithRevisionAsync(int departmentId);

		/// <summary>
		/// The roster resolver's department options (<see cref="DepartmentSettingTypes.ShiftRosterPolicy"/>, shifts plan §4.3); defaults when
		/// unset or unreadable.
		/// </summary>
		Task<Resgrid.Model.Roster.ShiftRosterPolicy> GetShiftRosterPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the roster options (normalized); the cached value is invalidated.</summary>
		Task<DepartmentSetting> SetShiftRosterPolicyAsync(int departmentId, Resgrid.Model.Roster.ShiftRosterPolicy policy, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Callback and recall delivery (<see cref="DepartmentSettingTypes.VacancyDeliveryPolicy"/>, shifts plan §4.10, SM5); defaults (push only)
		/// when unset or unreadable.
		/// </summary>
		Task<VacancyDeliveryPolicy> GetVacancyDeliveryPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the delivery policy (normalized); the cached value is invalidated.</summary>
		Task<DepartmentSetting> SetVacancyDeliveryPolicyAsync(int departmentId, VacancyDeliveryPolicy policy, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Shift notices (<see cref="DepartmentSettingTypes.ShiftNotificationPolicy"/>, shifts plan SM1, SF-19); defaults when unset or
		/// unreadable.
		/// </summary>
		Task<Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy> GetShiftNotificationPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the shift notification policy (normalized); the cached value is invalidated.</summary>
		Task<DepartmentSetting> SetShiftNotificationPolicyAsync(int departmentId, Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy policy, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Changes shift-driven staffing against the stored value under the department lock, so concurrent changes (two admins, two shifts'
		/// checkboxes) all keep. <paramref name="change"/> gets the stored setting and its revision and returns the setting to store, or
		/// null to store nothing. Returns what is stored afterwards.
		/// </summary>
		Task<ShiftStaffingAutomationConfig> UpdateShiftStaffingAutomationConfigAsync(int departmentId,
			Func<ShiftStaffingAutomationConfig, string, ShiftStaffingAutomationConfig> change, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Training record settings (<see cref="DepartmentSettingTypes.TrainingRecordSettings"/>, T1); defaults when unset. Cached.</summary>
		Task<TrainingRecordSettings> GetTrainingRecordSettingsAsync(int departmentId, bool bypassCache = false);

		/// <summary>Stores the training record settings (normalised).</summary>
		Task<DepartmentSetting> SetTrainingRecordSettingsAsync(int departmentId, TrainingRecordSettings settings, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Wellness settings (<see cref="DepartmentSettingTypes.WellnessSettings"/>, §13b WL0); defaults when unset. Not cached.</summary>
		Task<WellnessSettings> GetWellnessSettingsAsync(int departmentId);

		/// <summary>Stores the wellness settings (normalised: retention never below 30 years).</summary>
		Task<DepartmentSetting> SetWellnessSettingsAsync(int departmentId, WellnessSettings settings, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Department-wide dispatch recommendation mode (Off / StationBased / ClosestUnit). Cached.</summary>
		Task<DispatchRecommendationModes> GetDispatchRecommendationModeAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDispatchRecommendationModeAsync(int departmentId, DispatchRecommendationModes mode, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>True = matched run cards auto-dispatch; false = recommendations pre-populate for dispatcher review. Cached.</summary>
		Task<bool> GetDispatchRecommendationAutoDispatchAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDispatchRecommendationAutoDispatchAsync(int departmentId, bool enabled, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Engine tuning (location age/radius, ETA re-rank, rest period, staffing gate, move-up). Never null. Cached.</summary>
		Task<DispatchRecommendationConfig> GetDispatchRecommendationConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>The department's optional response code catalog (conditional run cards). Missing = no codes.</summary>
		Task<DispatchResponseCodesConfig> GetDispatchResponseCodesAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Setting 134 (Protocols → Settings), cached like the other dispatch settings and dropped on save: the dispatch paths (push, text,
		/// voice prompt) read its P4 <see cref="ProtocolLibrarySettings.ShowDeterminantInDispatch"/> on every send. A missing or unreadable
		/// blob is the defaults (everything off).
		/// </summary>
		Task<ProtocolLibrarySettings> GetProtocolLibrarySettingsAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDispatchResponseCodesAsync(int departmentId, DispatchResponseCodesConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Re-notify dispatched personnel and units until they acknowledge (<see cref="DepartmentSettingTypes.DispatchRenotifyConfig"/>).
		/// Never null; missing or unreadable = off. Cached.
		/// </summary>
		Task<DispatchRenotifyConfig> GetDispatchRenotifyConfigAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetDispatchRenotifyConfigAsync(int departmentId, DispatchRenotifyConfig config, CancellationToken cancellationToken = default(CancellationToken));

		Task<DepartmentSetting> SetDispatchRecommendationConfigAsync(int departmentId, DispatchRecommendationConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Group-scoped dispatch switch and its department-wide roles. Never null; defaults to off. Cached on the security-setting window.</summary>
		Task<GroupDispatchScopeConfig> GetGroupDispatchScopeConfigAsync(int departmentId, bool bypassCache = false);

		Task<DepartmentSetting> SetGroupDispatchScopeConfigAsync(int departmentId, GroupDispatchScopeConfig config, CancellationToken cancellationToken = default(CancellationToken));

		Task<DepartmentSetting> SetDepartmentModuleSettingsAsync(int departmentId, DepartmentModuleSettings settings, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the 2FA enforcement scope for department admins.
		/// Returns 0 = disabled, 1 = dept admins + managing user, 2 = dept admins + managing user + group admins.
		/// </summary>
		Task<int> GetRequire2FAForAdminsAsync(int departmentId);

		Task<int?> GetDepartmentIdForPaddleCustomerIdAsync(string paddleCustomerId, bool bypassCache = false);

		Task<string> GetPaddleCustomerIdForDepartmentAsync(int departmentId);

		Task<bool> GetCheckInTimersAutoEnableForNewCallsAsync(int departmentId);

		/// <summary>
		/// Gets a department setting by type. Returns null if the setting does not exist.
		/// </summary>
		Task<DepartmentSetting> GetSettingByTypeAsync(int departmentId, DepartmentSettingTypes type);

		/// <summary>
		/// True when administrator-initiated password resets must send the member a single-use email
		/// link instead of allowing the administrator to choose the new password.
		/// </summary>
		Task<bool> GetRequirePasswordResetViaEmailAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// True when the department forces every member to use their security PIN for dangerous
		/// chatbot/SMS actions (overrides the per-user opt-in).
		/// </summary>
		Task<bool> GetForceChatbotSecurityPinAsync(int departmentId, bool bypassCache = false);

		Task<int> GetHardwareTrackingStaleAfterSecondsAsync(int departmentId, bool bypassCache = false);

		Task<bool> GetHardwareTrackingMobileFallbackEnabledAsync(int departmentId, bool bypassCache = false);

		Task<int> GetHardwareTrackingLocationRetentionDaysAsync(int departmentId, bool bypassCache = false);

		// -- Records (RMS) department settings 70-77 (RMS plan section 4.9) --------------------------------
		Task<RmsLifecyclePreset> GetRecordsDefaultLifecyclePresetAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsDefaultLifecyclePresetAsync(int departmentId, RmsLifecyclePreset preset, CancellationToken cancellationToken = default(CancellationToken));
		Task<int> GetRecordsReviewDueHoursAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsReviewDueHoursAsync(int departmentId, int hours, CancellationToken cancellationToken = default(CancellationToken));
		Task<RecordsNumberingConfig> GetRecordsNumberingConfigAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsNumberingConfigAsync(int departmentId, RecordsNumberingConfig config, CancellationToken cancellationToken = default(CancellationToken));
		Task<RecordsSearchConfig> GetRecordsSearchConfigAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsSearchConfigAsync(int departmentId, RecordsSearchConfig config, CancellationToken cancellationToken = default(CancellationToken));
		Task<RecordsRetentionPolicy> GetRecordsRetentionPolicyAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsRetentionPolicyAsync(int departmentId, RecordsRetentionPolicy policy, CancellationToken cancellationToken = default(CancellationToken));
		Task<RecordsGroupVisibilityMode> GetRecordsGroupVisibilityModeAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsGroupVisibilityModeAsync(int departmentId, RecordsGroupVisibilityMode mode, CancellationToken cancellationToken = default(CancellationToken));
		Task<RecordsDisclosureConfig> GetRecordsDisclosureConfigAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsDisclosureConfigAsync(int departmentId, RecordsDisclosureConfig config, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Setting 111: false when the department has turned its NERIS workflows off. Missing or unreadable means on.</summary>
		Task<bool> GetRecordsNerisWorkflowsEnabledAsync(int departmentId, bool bypassCache = false);
		Task<DepartmentSetting> SetRecordsNerisWorkflowsEnabledAsync(int departmentId, bool enabled, CancellationToken cancellationToken = default(CancellationToken));
	}
}
