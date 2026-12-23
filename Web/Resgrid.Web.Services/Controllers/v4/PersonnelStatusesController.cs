using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using System.Threading.Tasks;
using Resgrid.Web.Services.Helpers;
using Resgrid.Model;
using System;
using System.Net.Mime;
using System.Threading;
using Resgrid.Web.Services.Models.v4.PersonnelStatuses;
using Resgrid.Framework;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Operations to perform against personnel in a department
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class PersonnelStatusesController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IUsersService _usersService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IUserStateService _userStateService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICallsService _callsService;
		private readonly IMappingService _mappingService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly IIncidentCommandService _incidentCommandService;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly ICustomStateService _customStateService;
		private readonly IInboundEmailReceiptsService _inboundEmailReceiptsService;

		public PersonnelStatusesController(
			IUsersService usersService,
			IActionLogsService actionLogsService,
			IDepartmentsService departmentsService,
			IUserProfileService userProfileService,
			IUserStateService userStateService,
			IDepartmentGroupsService departmentGroupsService,
			ICallsService callsService,
			IMappingService mappingService,
			IPersonnelRolesService personnelRolesService,
			IDepartmentSettingsService departmentSettingsService,
			Model.Services.IAuthorizationService authorizationService,
			IIncidentCommandService incidentCommandService,
			IDispatchScopeService dispatchScopeService,
			IInboundEmailReceiptsService inboundEmailReceiptsService,
			ICustomStateService customStateService = null)
		{
			_inboundEmailReceiptsService = inboundEmailReceiptsService;
			_dispatchScopeService = dispatchScopeService;
			_customStateService = customStateService;
			_usersService = usersService;
			_actionLogsService = actionLogsService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_userStateService = userStateService;
			_departmentGroupsService = departmentGroupsService;
			_callsService = callsService;
			_mappingService = mappingService;
			_incidentCommandService = incidentCommandService;
			_personnelRolesService = personnelRolesService;
			_departmentSettingsService = departmentSettingsService;
			_authorizationService = authorizationService;
		}
		#endregion Members and Constructors

		/// <summary>
		/// Gets the current status for a user
		/// </summary>
		/// <param name="userId">UserId to get the status for</param>
		/// <returns></returns>
		[HttpGet("GetCurrentStatus")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Personnel_View)]
		public async Task<ActionResult<GetCurrentStatusResult>> GetCurrentStatus(string userId)
		{
			var result = new GetCurrentStatusResult();

			if (string.IsNullOrEmpty(userId))
				userId = UserId;

			// Someone else's status: only a person the personnel list shows (Security > View Group Users), answered as not
			// found like GetPersonnelInfo.
			if (userId != UserId && !await _authorizationService.CanUserViewPersonViaMatrixAsync(userId, UserId, DepartmentId))
			{
				result.Data = null;
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
				ResponseHelper.PopulateV4ResponseData(result);

				return result;
			}

			var action = await _actionLogsService.GetLastActionLogForUserAsync(userId, DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var activeCalls = await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId);
			var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			var pois = await _mappingService.GetPOIsByIdsAsync(DepartmentId, new[] { action?.DestinationId });

			if (action != null)
			{
				result.Data = ConvertPersonStatus(action, department, userId, activeCalls, stations, pois);

				// The status position needs Security > See Personnel Locations (always true for one's own).
				if (!await _authorizationService.CanUserViewPersonLocationViaMatrixAsync(userId, UserId, DepartmentId))
					result.Data.GeoLocationData = null;

				result.PageSize = 1;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				// No status inside the auto-available hour: the person reads as available, the department's own Available
				// option when it uses custom staff statuses, else the built-in Standing By (what the personnel lists show).
				var defaultStatus = _customStateService != null ? await _customStateService.GetDefaultPersonnelStatusAsync(DepartmentId) : null;
				var available = new ActionLog
				{
					UserId = userId,
					DepartmentId = DepartmentId,
					ActionTypeId = defaultStatus?.CustomStateDetailId ?? (int)ActionTypes.StandingBy,
					Timestamp = DateTime.UtcNow
				};

				result.Data = ConvertPersonStatus(available, department, userId, activeCalls, stations, pois);
				result.PageSize = 1;
				result.Status = ResponseHelper.Success;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Saves a status for a person
		/// </summary>
		/// <param name="input">Status and related data</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>ActionResult.</returns>
		[HttpPost("SavePersonStatus")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<SavePersonStatusResult>> SavePersonStatus(SavePersonStatusInput input, CancellationToken cancellationToken)
		{
			if (!ModelState.IsValid)
				return BadRequest();

			var result = new SavePersonStatusResult();
			var receipt = InboundEmailReceiptClaim.Untracked;

			try
			{
				var userToSetStatusFor = await _departmentsService.GetDepartmentMemberAsync(input.UserId, DepartmentId);

				if (userToSetStatusFor == null)
				{
					ResponseHelper.PopulateV4ResponseNotFound(result);
					return Ok(result);
				}

				if (!await _authorizationService.IsUserValidWithinLimitsAsync(UserId, DepartmentId))
					return Unauthorized();

				if (!await _authorizationService.IsUserValidWithinLimitsAsync(userToSetStatusFor.UserId, DepartmentId))
					return Unauthorized();

				if (DepartmentId != userToSetStatusFor.DepartmentId)
					return Unauthorized();

				if (input.UserId != UserId && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
					return Unauthorized();

				string geolocation = null;
				if (!String.IsNullOrWhiteSpace(input.Latitude) && !String.IsNullOrWhiteSpace(input.Longitude))
					geolocation = $"{input.Latitude},{input.Longitude}";

				if (!int.TryParse(input.Type, out var statusType))
					return BadRequest();

				int? destinationId = null;
				int? destinationType = null;
				if (!String.IsNullOrWhiteSpace(input.RespondingTo) && input.RespondingTo != "0")
				{
					if (!int.TryParse(input.RespondingTo, out var respondingToId))
						return BadRequest();

					var respondingToType = input.RespondingToType ?? (int)DestinationEntityTypes.Call;

					if (!await IsValidDestinationAsync(respondingToId, respondingToType))
						return BadRequest();

					destinationId = respondingToId;
					destinationType = respondingToType;
				}

				// An app's offline outbox resends a status whose answer it lost with the same EventId and body
				// (StatusWriteReplayKeys); the replay gets the status the first attempt saved instead of a second one. Claimed
				// once the request is known to be valid. No EventId (or no client timestamp) is untracked, as before.
				receipt = await _inboundEmailReceiptsService.ClaimApiRequestAsync(InboundEmailKinds.ApiPersonStatus, DepartmentId,
					StatusWriteReplayKeys.ForPersonStatus(input), cancellationToken);

				if (receipt.Outcome == InboundEmailClaimOutcomes.InProgress)
					return StatusCode(StatusCodes.Status409Conflict);

				if (receipt.EntityId.HasValue &&
					(receipt.Outcome == InboundEmailClaimOutcomes.AlreadyProcessed || receipt.Outcome == InboundEmailClaimOutcomes.Resume))
				{
					await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);
					return SavedPersonStatusResult(result, receipt.EntityId.Value);
				}

				if (receipt.Outcome == InboundEmailClaimOutcomes.AlreadyProcessed)
					return StatusCode(StatusCodes.Status409Conflict);

				var pending = NewPersonStatus(input.UserId, statusType, geolocation, destinationId, destinationType, input.Note, input.TimestampUtc, input.Timestamp);
				ActionLog log;
				try
				{
					log = await _actionLogsService.SaveActionLogAsync(pending, cancellationToken);
				}
				catch
				{
					// The status row commits before the service's later work (protection, the status event): keep the id a failure
					// left behind, so the replay answers with this status instead of saving a second one.
					if (pending.ActionLogId > 0)
						await _inboundEmailReceiptsService.MarkSavedAsync(receipt, pending.ActionLogId, InboundEmailPendingSteps.None);

					throw;
				}

				// Nothing else is owed to the saved status: the incident-log line below is best-effort.
				await _inboundEmailReceiptsService.MarkSavedAsync(receipt, log.ActionLogId, InboundEmailPendingSteps.None);
				await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);

				// Entity-need response: a member that command requested answering the call lands on the
				// incident log. Best-effort — never blocks the status save.
				if (destinationType == (int)DestinationEntityTypes.Call)
				{
					try
					{
						var actionLabel = Enum.IsDefined(typeof(ActionTypes), statusType) ? ((ActionTypes)statusType).ToString() : $"status {input.Type}";
						await _incidentCommandService.RecordNeedEntityStatusAsync(DepartmentId, destinationId.Value, NeedEntityKind.User, input.UserId, actionLabel, UserId, cancellationToken);
					}
					catch (Exception ex)
					{
						Resgrid.Framework.Logging.LogException(ex, $"RecordNeedEntityStatusAsync failed for DepartmentId {DepartmentId}, DestinationId {destinationId}, UserId {input.UserId}");
					}
				}

				return SavedPersonStatusResult(result, log.ActionLogId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				// Gives the claim back so the app's next replay is handled at once.
				await _inboundEmailReceiptsService.ReleaseAsync(receipt);
				return BadRequest();
			}
		}

		private ActionResult<SavePersonStatusResult> SavedPersonStatusResult(SavePersonStatusResult result, int actionLogId)
		{
			result.Id = actionLogId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Created;
			ResponseHelper.PopulateV4ResponseData(result);

			return Created($"{Config.SystemBehaviorConfig.ResgridApiBaseUrl}/api/v4/Statuses/GetAllStatusesForPersonnel", result);
		}

		/// <summary>
		/// Saves a status for multiple personnel
		/// </summary>
		/// <param name="input">Status and related data</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>ActionResult.</returns>
		[HttpPost("SavePersonsStatuses")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<SavePersonsStatusesResult>> SavePersonsStatuses(SavePersonsStatusesInput input, CancellationToken cancellationToken)
		{
			var result = new SavePersonsStatusesResult();

			if (!ModelState.IsValid)
				return BadRequest();

			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && input.UserIds.Any(x => x != UserId))
				return Unauthorized();

			if (!int.TryParse(input.Type, out var statusType))
				return BadRequest();

			List<string> logIds = new List<string>();
			foreach (var userId in input.UserIds)
			{
				var userToSetStatusFor = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

				if (userToSetStatusFor == null)
					continue;

				if (!await _authorizationService.IsUserValidWithinLimitsAsync(UserId, DepartmentId))
					continue;

				if (!await _authorizationService.IsUserValidWithinLimitsAsync(userToSetStatusFor.UserId, DepartmentId))
					continue;

				if (DepartmentId != userToSetStatusFor.DepartmentId)
					continue;

				string geolocation = null;
				if (!String.IsNullOrWhiteSpace(input.Latitude) && !String.IsNullOrWhiteSpace(input.Longitude))
					geolocation = $"{input.Latitude},{input.Longitude}";

				ActionLog log = null;
				if (String.IsNullOrWhiteSpace(input.RespondingTo) || input.RespondingTo == "0")
					log = await SavePersonStatusAsync(userId, statusType, geolocation, null, null, input.Note, input.TimestampUtc, input.Timestamp, cancellationToken);
				else
				{
					if (!int.TryParse(input.RespondingTo, out var destinationId))
						continue;

					var destinationType = input.RespondingToType ?? (int)DestinationEntityTypes.Call;

					if (!await IsValidDestinationAsync(destinationId, destinationType))
						continue;

					log = await SavePersonStatusAsync(userId, statusType, geolocation, destinationId, destinationType, input.Note, input.TimestampUtc, input.Timestamp, cancellationToken);
				}

				logIds.Add(log.ActionLogId.ToString());
			}

			result.Ids = logIds;
			result.PageSize = 0;
			result.Status = ResponseHelper.Created;
			ResponseHelper.PopulateV4ResponseData(result);

			return Created($"{Config.SystemBehaviorConfig.ResgridApiBaseUrl}/api/v4/Statuses/GetAllStatusesForPersonnel", result);
		}

		public static GetCurrentStatusResultData ConvertPersonStatus(ActionLog actionLog, Department department, string userId, List<Call> activeCalls, List<DepartmentGroup> stations, List<Poi> pois)
		{
			var statusResult = new GetCurrentStatusResultData
			{
				StatusType = (int)ActionTypes.StandingBy,
				UserId = userId,
				DepartmentId = department.DepartmentId.ToString()
			};

			if (actionLog == null)
			{
				statusResult.TimestampUtc = DateTime.UtcNow;
				statusResult.Timestamp = DateTime.UtcNow.TimeConverter(department);
			}
			else
			{
				statusResult.StatusType = actionLog.ActionTypeId;
				statusResult.TimestampUtc = actionLog.Timestamp;
				statusResult.Timestamp = actionLog.Timestamp.TimeConverter(department);
				statusResult.GeoLocationData = actionLog.GeoLocationData;
				statusResult.Note = actionLog.Note;

				if (actionLog.DestinationId.HasValue)
				{
					var destinationType = actionLog.GetEffectiveDestinationType();
					var destination = DestinationResolutionHelper.Resolve(actionLog.DestinationId, actionLog.DestinationType, null, activeCalls, stations, pois);
					statusResult.DestinationId = destination.DestinationId;
					statusResult.DestinationType = destination.DestinationType;
					statusResult.DestinationName = destination.Name;
					statusResult.DestinationAddress = destination.Address;
					statusResult.DestinationTypeName = destination.TypeName;
				}
			}

			return statusResult;
		}

		/// <summary>
		/// Writes a personnel status. The note is kept whether or not a destination was picked, and the status is
		/// stamped with the time the member set it (so an offline-queued status replayed later keeps its real
		/// time), falling back to now when the client time is missing or implausible.
		/// </summary>
		private async Task<ActionLog> SavePersonStatusAsync(string userId, int statusType, string geolocation, int? destinationId, int? destinationType,
			string note, DateTime? timestampUtc, DateTime? timestamp, CancellationToken cancellationToken)
		{
			return await _actionLogsService.SaveActionLogAsync(NewPersonStatus(userId, statusType, geolocation, destinationId, destinationType, note, timestampUtc, timestamp),
				cancellationToken);
		}

		private ActionLog NewPersonStatus(string userId, int statusType, string geolocation, int? destinationId, int? destinationType,
			string note, DateTime? timestampUtc, DateTime? timestamp)
		{
			return new ActionLog
			{
				UserId = userId,
				DepartmentId = DepartmentId,
				ActionTypeId = statusType,
				GeoLocationData = geolocation,
				DestinationId = destinationId,
				DestinationType = destinationType,
				Note = note,
				Timestamp = StatusTimestampHelper.ResolveStatusTimeUtc(timestampUtc, timestamp, DateTime.UtcNow)
			};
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
