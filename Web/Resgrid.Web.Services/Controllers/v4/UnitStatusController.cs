using Resgrid.Web.Services.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Controllers.Version3.Models.BigBoard.BigBoardX;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.UnitStatus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Units Status (State) information. For example is the unit Responding to a Call, or Available.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class UnitStatusController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly ICallsService _callsService;
		private readonly IUnitsService _unitsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IMappingService _mappingService;
		private readonly IIncidentCommandService _incidentCommandService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly IInboundEmailReceiptsService _inboundEmailReceiptsService;

		public UnitStatusController(
			ICallsService callsService,
			IUnitsService unitsService,
			IDepartmentGroupsService departmentGroupsService,
			IDepartmentSettingsService departmentSettingsService,
			IActionLogsService actionLogsService,
			IMappingService mappingService,
			IIncidentCommandService incidentCommandService,
			IDepartmentsService departmentsService,
			IDispatchScopeService dispatchScopeService,
			Model.Services.IAuthorizationService authorizationService,
			IInboundEmailReceiptsService inboundEmailReceiptsService
			)
		{
			_inboundEmailReceiptsService = inboundEmailReceiptsService;
			_authorizationService = authorizationService;
			_dispatchScopeService = dispatchScopeService;
			_callsService = callsService;
			_unitsService = unitsService;
			_departmentGroupsService = departmentGroupsService;
			_departmentSettingsService = departmentSettingsService;
			_actionLogsService = actionLogsService;
			_mappingService = mappingService;
			_incidentCommandService = incidentCommandService;
			_departmentsService = departmentsService;
		}
		#endregion Members and Constructors

		/// <summary>
		/// Gets all the units in a departments current (latest) status (state) or a default
		/// </summary>
		/// <returns></returns>
		[HttpGet("GetAllUnitStatuses")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Unit_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.UnitsRead)]
		public async Task<ActionResult<UnitStautsesResult>> GetAllUnitStatuses()
		{
			var result = new UnitStautsesResult();

			var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);

			if (units != null && units.Any())
			{
				var unitStates = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId);
				var activeCalls = await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId);
				var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
				var pois = await _mappingService.GetPOIsByIdsAsync(DepartmentId, unitStates?.Select(x => x.DestinationId));
				var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

				var sortedUnits = from u in units
								  let station = u.StationGroup
								  let stationName = station == null ? "" : station.Name
								  orderby stationName, u.Name ascending
								  select new
								  {
									  Unit = u,
									  Station = station,
									  StationName = stationName
								  };

				foreach (var unit in sortedUnits)
				{
					// Security > View Units, the same filter GetAllUnits applies.
					if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.Unit.UnitId, UserId, DepartmentId))
						continue;

					var stateFound = unitStates.FirstOrDefault(x => x.UnitId == unit.Unit.UnitId);
					// One index probe per unit (department + unit); see GetLatestUnitLocationForDepartmentAsync.
					var latestUnitLocation = await _unitsService.GetLatestUnitLocationForDepartmentAsync(DepartmentId, unit.Unit.UnitId);

					if (stateFound != null)
					{
						var customState = await CustomStatesHelper.GetCustomUnitState(stateFound);

						result.Data.Add(await WithLocationIfVisibleAsync(ConvertUnitStatusData(unit.Unit, stateFound, latestUnitLocation, customState, unit.Station, TimeZone, activeCalls, groups, pois, unitTypes?.FirstOrDefault(x => x.Type == unit.Unit.Type)), unit.Unit.UnitId));
					}
					else
					{
						result.Data.Add(await WithLocationIfVisibleAsync(ConvertUnitStatusData(unit.Unit, stateFound, latestUnitLocation, null, unit.Station, TimeZone, activeCalls, groups, pois, unitTypes?.FirstOrDefault(x => x.Type == unit.Unit.Type)), unit.Unit.UnitId));
					}
				}

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Gets the unit status for a specific unit id
		/// </summary>
		/// <returns></returns>
		[HttpGet("GetUnitStatus")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<ActionResult<UnitStatusResult>> GetUnitStatus(string unitId)
		{
			var result = new UnitStatusResult();

			if (!int.TryParse(unitId, out var parsedUnitId))
				return BadRequest();

			var unit = await _unitsService.GetUnitByIdAsync(parsedUnitId);

			if (unit == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (unit.DepartmentId != DepartmentId)
				return Unauthorized();

			// A unit the caller may not see reads as not found, as in GetUnitByName.
			if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			var activeCalls = await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId);
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			var status = await _unitsService.GetLastUnitStateByUnitIdAsync(parsedUnitId);
			var pois = await _mappingService.GetPOIsByIdsAsync(DepartmentId, new[] { status?.DestinationId });
			var unitType = string.IsNullOrWhiteSpace(unit.Type) ? null : await _unitsService.GetUnitTypeByNameAsync(DepartmentId, unit.Type);

			DepartmentGroup group = null;
			if (unit.StationGroupId.HasValue)
				group = await _departmentGroupsService.GetGroupByIdAsync(unit.StationGroupId.Value);

			var latestUnitLocation = await _unitsService.GetLatestUnitLocationForDepartmentAsync(DepartmentId, unit.UnitId);
			if (status != null)
			{
				var customState = await CustomStatesHelper.GetCustomUnitState(status);

				result.Data = await WithLocationIfVisibleAsync(ConvertUnitStatusData(unit, status, latestUnitLocation, customState, group, TimeZone, activeCalls, groups, pois, unitType), unit.UnitId);
			}
			else
			{
				result.Data = await WithLocationIfVisibleAsync(ConvertUnitStatusData(unit, null, latestUnitLocation, null, group, TimeZone, activeCalls, groups, pois, unitType), unit.UnitId);
			}

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Sets the status/action for the current user.
		/// </summary>
		/// <param name="statusInput">StatusInput object with the Status/Action to set.</param>
		/// <returns>Returns HttpStatusCode Created if successful, BadRequest otherwise.</returns>
		[HttpPost("SaveUnitStatus")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<ActionResult<SaveUnitStatusResult>> SaveUnitStatus(UnitStatusInput statusInput, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (!ModelState.IsValid)
				return BadRequest();

			return await ProcessSetUnitState(statusInput, cancellationToken);
		}

		private async Task<ActionResult<SaveUnitStatusResult>> ProcessSetUnitState(UnitStatusInput stateInput, CancellationToken cancellationToken = default(CancellationToken))
		{
			var result = new SaveUnitStatusResult();

			// Validate the unit id up front: this runs before the try/catch and ModelState check below, so a
			// non-numeric id would otherwise throw an unhandled FormatException (HTTP 500) instead of a 400.
			if (!int.TryParse(stateInput.Id, out var unitId))
				return BadRequest();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			var setPersonnelStatus = await _departmentSettingsService.GetPersonnelOnUnitSetUnitStatusAsync(DepartmentId);

			// A deleted unit takes no new statuses (an app may still have it selected).
			if (unit == null || unit.IsDeleted)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (unit.DepartmentId != DepartmentId)
				return Unauthorized();

			// Security > View Units, as on the web Set Status (Units/SetUnitState): a unit the member may not see can't be set.
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			if (this.ModelState.IsValid)
			{
				var receipt = InboundEmailReceiptClaim.Untracked;

				try
				{
					var state = new UnitState();

					state.UnitId = unitId;
					state.LocalTimestamp = stateInput.Timestamp;

					// Parse device-supplied telemetry defensively: a malformed value (e.g. a "lat,lon" pair sent
					// in a single field) must be skipped, not throw FormatException and reject the whole status
					// update. Invalid values are simply omitted from the saved state.
					if (!String.IsNullOrWhiteSpace(stateInput.Latitude) && decimal.TryParse(stateInput.Latitude, out var latitude))
						state.Latitude = latitude;

					if (!String.IsNullOrWhiteSpace(stateInput.Longitude) && decimal.TryParse(stateInput.Longitude, out var longitude))
						state.Longitude = longitude;

					if (!String.IsNullOrWhiteSpace(stateInput.Accuracy) && decimal.TryParse(stateInput.Accuracy, out var accuracy))
						state.Accuracy = accuracy;

					if (!String.IsNullOrWhiteSpace(stateInput.Altitude) && decimal.TryParse(stateInput.Altitude, out var altitude))
						state.Altitude = altitude;

					if (!String.IsNullOrWhiteSpace(stateInput.AltitudeAccuracy) && decimal.TryParse(stateInput.AltitudeAccuracy, out var altitudeAccuracy))
						state.AltitudeAccuracy = altitudeAccuracy;

					if (!String.IsNullOrWhiteSpace(stateInput.Speed) && decimal.TryParse(stateInput.Speed, out var speed))
						state.Speed = speed;

					if (!String.IsNullOrWhiteSpace(stateInput.Heading) && decimal.TryParse(stateInput.Heading, out var heading))
						state.Heading = heading;

					if (!int.TryParse(stateInput.Type, out var stateType))
						return BadRequest();

					state.State = stateType;

					// Timestamp is the device's local time and TimestampUtc the UTC one, as on the personnel status path.
					state.Timestamp = StatusTimestampHelper.ResolveStatusTimeUtc(stateInput.TimestampUtc, stateInput.Timestamp, DateTime.UtcNow);

					state.Note = stateInput.Note;

					if (state.Latitude.HasValue && state.Longitude.HasValue)
					{
						state.GeoLocationData = string.Format("{0},{1}", state.Latitude.Value, state.Longitude.Value);
					}

					if (!string.IsNullOrWhiteSpace(stateInput.RespondingTo) && int.TryParse(stateInput.RespondingTo, out var respondingToId) && respondingToId > 0)
					{
						var destinationType = stateInput.RespondingToType ?? (int)DestinationEntityTypes.Call;
						var destinationId = respondingToId;

						if (!await IsValidDestinationAsync(destinationId, destinationType))
							return BadRequest();

						state.DestinationId = destinationId;
						state.DestinationType = destinationType;
					}

					// An app's offline outbox resends a status whose answer it lost with the same EventId and body
					// (StatusWriteReplayKeys); the replay gets the state the first attempt saved instead of a second status, event,
					// call attribution and auto-close. Claimed only now, once the request is known to be valid, so a rejected
					// request leaves nothing for its retry to trip on. No EventId (or no client timestamp) is untracked, as before.
					receipt = await _inboundEmailReceiptsService.ClaimApiRequestAsync(InboundEmailKinds.ApiUnitStatus, DepartmentId,
						StatusWriteReplayKeys.ForUnitStatus(unitId, stateInput), cancellationToken);

					if (receipt.Outcome == InboundEmailClaimOutcomes.InProgress)
						return StatusCode(StatusCodes.Status409Conflict);

					if (receipt.Outcome == InboundEmailClaimOutcomes.AlreadyProcessed)
						return receipt.EntityId.HasValue ? SavedUnitStatusResult(result, receipt.EntityId.Value) : StatusCode(StatusCodes.Status409Conflict);

					if (receipt.Outcome == InboundEmailClaimOutcomes.Resume)
					{
						// The earlier attempt saved and announced the state, then failed: its protected-data step (when the save
						// itself failed after the insert) and its riding roles can still be owed. A protection refusal throws,
						// leaving the receipt open for the next replay.
						if (receipt.Has(InboundEmailPendingSteps.ProtectedWrite))
						{
							await _unitsService.ProtectUnitStateAsync(DepartmentId, receipt.EntityId.Value, cancellationToken);
							await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.ProtectedWrite);
						}

						// The call close-out, outstanding-requirement fill and navigation end the failed save never reached.
						if (receipt.Has(InboundEmailPendingSteps.StatusFollowUp))
						{
							await _unitsService.FinishUnitStateAsync(DepartmentId, receipt.EntityId.Value, cancellationToken);
							await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.StatusFollowUp);
						}

						if (receipt.Has(InboundEmailPendingSteps.UnitStateRoles) || receipt.Has(InboundEmailPendingSteps.UnitLinkedStatuses))
							await SaveUnitStateRolesAsync(stateInput, unit, receipt.EntityId.Value, setPersonnelStatus, receipt, true, cancellationToken);

						await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);
						return SavedUnitStatusResult(result, receipt.EntityId.Value);
					}

					var owesRoles = stateInput.Roles != null && stateInput.Roles.Count > 0;
					var owedSteps = !owesRoles
						? InboundEmailPendingSteps.None
						: setPersonnelStatus
							? InboundEmailPendingSteps.UnitStateRoles | InboundEmailPendingSteps.UnitLinkedStatuses
							: InboundEmailPendingSteps.UnitStateRoles;

					UnitState savedState;
					try
					{
						savedState = await _unitsService.SetUnitStateAsync(state, DepartmentId);
					}
					catch
					{
						// The state row commits before the service's later work (protection, the status event, call close-out):
						// keep the id a failure left behind, so the replay protects and answers with this state instead of saving a
						// second one.
						if (state.UnitStateId > 0)
							await _inboundEmailReceiptsService.MarkSavedAsync(receipt, state.UnitStateId,
								owedSteps | InboundEmailPendingSteps.ProtectedWrite | InboundEmailPendingSteps.StatusFollowUp);

						throw;
					}

					// Recorded as soon as the row exists, so a failure below is resumed by the replay rather than saved twice.
					await _inboundEmailReceiptsService.MarkSavedAsync(receipt, savedState.UnitStateId, owedSteps);

					// Entity-need response: a unit that command requested answering the call lands on the
					// incident log. Best-effort — never blocks the status save.
					if (state.DestinationType == (int)DestinationEntityTypes.Call && state.DestinationId > 0)
					{
						try
						{
							var stateLabel = Enum.IsDefined(typeof(UnitStateTypes), state.State) ? ((UnitStateTypes)state.State).ToString() : $"status {state.State}";
							await _incidentCommandService.RecordNeedEntityStatusAsync(DepartmentId, state.DestinationId.Value, NeedEntityKind.Unit, state.UnitId.ToString(), stateLabel, UserId, cancellationToken);
						}
						catch (Exception ex)
						{
							Resgrid.Framework.Logging.LogException(ex);
						}
					}

					if (owesRoles)
						await SaveUnitStateRolesAsync(stateInput, unit, savedState.UnitStateId, setPersonnelStatus, receipt, false, cancellationToken);

					await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);

					//OutboundEventProvider.UnitStatusTopicHandler handler = new OutboundEventProvider.UnitStatusTopicHandler();
					//handler.Handle(new UnitStatusEvent() { DepartmentId = DepartmentId, Status = savedState });
					// NOTE: UnitStatusEvent is now fired inside SetUnitStateAsync with PreviousStatus populated.

					if (savedState.UnitStateId > 0)
						return SavedUnitStatusResult(result, savedState.UnitStateId);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
					// Gives the claim back so the app's next replay is handled at once (resumed when the state was saved).
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return BadRequest();
				}
			}

			return BadRequest();
		}

		private ActionResult<SaveUnitStatusResult> SavedUnitStatusResult(SaveUnitStatusResult result, int unitStateId)
		{
			result.Id = unitStateId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Created;

			ResponseHelper.PopulateV4ResponseData(result);

			return CreatedAtAction("GetAllUnitStatuses", result);
		}

		/// <summary>
		/// The members riding the unit for a saved state, and (when the department links them) their personnel statuses. Each
		/// part is checked off on the receipt once written. A replay resuming a failed attempt (<paramref name="resuming"/>)
		/// runs only the parts still owed and skips the riders that attempt already wrote, so nobody is seated or set twice.
		/// </summary>
		private async Task SaveUnitStateRolesAsync(UnitStatusInput stateInput, Unit unit, int unitStateId, bool setPersonnelStatus,
			InboundEmailReceiptClaim receipt, bool resuming, CancellationToken cancellationToken)
		{
			var unitRoles = await _unitsService.GetRolesForUnitAsync(unit.UnitId);
			var roles = new List<UnitStateRole>();
			foreach (var role in stateInput.Roles)
			{
				// Skip roles with a non-numeric RoleId rather than throwing and rejecting the whole
				// status update (TryParse also covers the null/empty check).
				if (!string.IsNullOrWhiteSpace(role.UserId) && int.TryParse(role.RoleId, out var unitStateRoleId))
				{
					// Only users that are members of this department can be placed in unit roles;
					// otherwise status action logs could be written for arbitrary users.
					var roleMember = await _departmentsService.GetDepartmentMemberAsync(role.UserId, DepartmentId);

					if (roleMember == null)
						continue;

					var unitRole = new UnitStateRole();
					unitRole.UnitStateId = unitStateId;
					unitRole.UserId = role.UserId;
					unitRole.UnitStateRoleId = unitStateRoleId;

					if (String.IsNullOrWhiteSpace(role.Name))
					{
						var savedRole = unitRoles.FirstOrDefault(x => x.UnitRoleId == unitRole.UnitStateRoleId);

						if (savedRole != null)
							unitRole.Role = savedRole.Name;
					}
					else
					{
						unitRole.Role = role.Name;
					}

					unitRole.IdValue = 0;
					unitRole.UnitStateRoleId = 0;

					roles.Add(unitRole);
					//_unitsService.AddUnitStateRoleForEvent(savedState.UnitStateId, role.Uid, role.Rid, savedState.Unit.Name, savedState.Timestamp);
				}
			}

			if (!resuming || receipt.Has(InboundEmailPendingSteps.UnitStateRoles))
			{
				var toSeat = roles;
				if (resuming)
				{
					// Roles are saved one by one, so the failed attempt may have seated some of them already. Each saved seat (rider
					// and role) answers for one requested seat, so a rider holding two roles still gets the one that was not saved.
					var seated = (await _unitsService.GetRolesForUnitStateAsync(unitStateId) ?? new List<UnitStateRole>()).ToList();
					toSeat = new List<UnitStateRole>();

					foreach (var role in roles)
					{
						var saved = seated.FirstOrDefault(s => string.Equals(s.UserId, role.UserId, StringComparison.OrdinalIgnoreCase) &&
						                                       string.Equals(s.Role, role.Role, StringComparison.OrdinalIgnoreCase));
						if (saved != null)
							seated.Remove(saved);
						else
							toSeat.Add(role);
					}
				}

				await _unitsService.AddAllUnitStateRolesAsync(toSeat);
				await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.UnitStateRoles);
			}

			// A resumed request finishes what its receipt says it owes, even if the department setting changed since.
			var setLinkedStatuses = resuming ? receipt.Has(InboundEmailPendingSteps.UnitLinkedStatuses) : setPersonnelStatus;
			if (setLinkedStatuses)
			{
				foreach (var role in roles)
				{
					// A rider whose latest status is already this state's linked one was set by the failed attempt.
					if (resuming && (await _actionLogsService.GetLastActionLogForUserNoLimitAsync(role.UserId))?.UnitStateId == unitStateId)
						continue;

					await _actionLogsService.CreateUnitLinkedStatus(role.UserId, DepartmentId, unitStateId, unit.Name, cancellationToken);
				}

				await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.UnitLinkedStatuses);
			}
		}


		private async Task<UnitStatusResultData> WithLocationIfVisibleAsync(UnitStatusResultData data, int unitId)
		{
			if (!await UnitLocationVisibility.CanSeeAsync(_authorizationService, unitId, UserId, DepartmentId))
				UnitLocationVisibility.Withhold(data);

			return data;
		}

		public static UnitStatusResultData ConvertUnitStatusData(Unit unit, UnitState stateFound, UnitsLocation latestUnitLocation,
			CustomStateDetail customState, DepartmentGroup group, string timeZone, List<Call> activeCalls, List<DepartmentGroup> groups, List<Poi> pois,
			UnitType unitType = null)
		{
			var state = "Unknown";
			var stateId = 0;
			var stateCss = "";
			var stateStyle = "";
			int? destinationId = 0;
			int? destinationType = 0;
			decimal? latitude = 0;
			decimal? longitude = 0;
			var destinationName = "";
			var destinationAddress = "";
			var destinationTypeName = "";
			DateTime timestamp = DateTime.UtcNow;

			if (stateFound != null)
			{
				stateId = stateFound.State;

				if (customState != null)
				{
					state = customState.ButtonText;
					stateCss = customState.ButtonColor;
					stateStyle = customState.ButtonColor;
				}
				else
				{
					state = stateFound.ToStateDisplayText();
					stateCss = stateFound.ToStateCss();
				}

				var resolvedDestination = DestinationResolutionHelper.Resolve(stateFound.DestinationId, stateFound.DestinationType, customState?.DetailType, activeCalls, groups, pois);
				destinationId = resolvedDestination.DestinationId;
				destinationType = resolvedDestination.DestinationType;
				destinationName = resolvedDestination.Name;
				destinationAddress = resolvedDestination.Address;
				destinationTypeName = resolvedDestination.TypeName;
				latitude = stateFound.Latitude;
				longitude = stateFound.Longitude;
				timestamp = stateFound.Timestamp;
			}

			string groupName = "";
			int groupId = 0;
			if (group != null)
			{
				groupId = group.DepartmentGroupId;
				groupName = group.Name;
			}

			if (latestUnitLocation != null)
			{
				latitude = latestUnitLocation.Latitude;
				longitude = latestUnitLocation.Longitude;
			}

			var unitViewModel = new UnitStatusResultData
			{
				UnitId = unit.UnitId.ToString(),
				Name = unit.Name,
				Type = unit.Type,
				TypeIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, unitType),
				TypeMapIcon = TypeIcons.BuiltInIconName(unitType),
				State = state,
				StateId = stateId,
				StateCss = stateCss,
				StateStyle = stateStyle,
				TimestampUtc = timestamp,
				Timestamp = timestamp.TimeConverter(new Department() { TimeZone = timeZone }),
				DestinationId = destinationId,
				DestinationType = destinationType,
				Latitude = latitude,
				Longitude = longitude,
				GroupId = groupId,
				GroupName = groupName,
				DestinationName = destinationName,
				DestinationAddress = destinationAddress,
				DestinationTypeName = destinationTypeName
			};

			return unitViewModel;
		}

		private async Task<bool> IsValidDestinationAsync(int destinationId, int destinationType)
		{
			var entityType = (DestinationEntityTypes)destinationType;

			switch (entityType)
			{
				case DestinationEntityTypes.Station:
					var station = await _departmentGroupsService.GetGroupByIdAsync(destinationId);
					return station != null && station.DepartmentId == DepartmentId;
				case DestinationEntityTypes.Call:
					var call = await _callsService.GetCallByIdAsync(destinationId);
					// Group-scoped dispatch (off by default): a call outside the caller's area can't be picked by id either.
					return call != null && call.DepartmentId == DepartmentId
						&& await _dispatchScopeService.CanUserAccessCallAsync(DepartmentId, UserId, call);
				case DestinationEntityTypes.Poi:
					return await _mappingService.GetDestinationPOIByIdAsync(DepartmentId, destinationId) != null;
				default:
					return false;
			}
		}
	}
}
