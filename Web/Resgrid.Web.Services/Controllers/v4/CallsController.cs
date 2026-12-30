using Resgrid.Web.Services.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Models.v4.Calls;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;
using System;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using Resgrid.Web.Services.Helpers;
using System.Net.Mime;
using System.Threading;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Globalization;
using Resgrid.Model.Events;
using Resgrid.Model.Queue;
using Resgrid.Web.Services.Models.v4.CallProtocols;
using Resgrid.Web.Services.Models.v4.ContactFiles;
using Resgrid.Web.Services.Models.v4.Contacts;
using Resgrid.Web.Helpers;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Calls, also referred to as Dispatches.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class CallsController : V4AuthenticatedApiControllerbaseSystemAuth
	{
		#region Members and Constructors
		private readonly ICallsService _callsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IAuthorizationService _authorizationService;
		private readonly IQueueService _queueService;
		private readonly IUsersService _usersService;
		private readonly IUnitsService _unitsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IProtocolsService _protocolsService;
		private readonly IProtocolUsageService _protocolUsageService;
		private readonly IEventAggregator _eventAggregator;
		private readonly ICustomStateService _customStateService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IShiftsService _shiftsService;
		private readonly IMappingService _mappingService;
		private readonly IUserDefinedFieldsService _userDefinedFieldsService;
		private readonly ICommunicationService _communicationService;
		private readonly IWeatherAlertService _weatherAlertService;
		private readonly ICallDispatchStatusService _callDispatchStatusService;
		private readonly ICallResourceReleaseService _callResourceReleaseService;
		private readonly ICallBroadcastOutboxService _callBroadcastOutboxService;
		private readonly ICallRoutesService _callRoutesService;
		private readonly IRouteService _routeService;
		private readonly IDispatchRecommendationService _dispatchRecommendationService;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly IDepartmentDataProtectionService _dataProtectionService;
		private readonly IProtectedReadService _protectedCallReadService;
		private readonly ICallLocationHistoryService _callLocationHistoryService;
		private readonly IContactsService _contactsService;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly IProtectedWriteService _protectedWriteService;
		private readonly IPendingCallsService _pendingCallsService;
		private readonly ICallClosureService _callClosureService;
		private readonly IInboundEmailReceiptsService _inboundEmailReceiptsService;
		private readonly IIntakeService _intakeService;

		/// <summary>
		/// Optional on SaveCall and SaveCallFile: a client that may send the same request twice (the SMTP relay retries a message
		/// whose answer it never got, keyed by its Message-Id) names it, and a repeat returns the first result instead of a second call.
		/// </summary>
		public const string IdempotencyKeyHeader = "Idempotency-Key";

		/// <summary>
		/// A request's idempotency key: the <see cref="IdempotencyKeyHeader"/> header (the SMTP relay), else the body's
		/// <c>IdempotencyKey</c> (an app's offline outbox sends its event id there). Null when neither is sent.
		/// </summary>
		internal static string ResolveIdempotencyKey(HttpRequest request, string bodyKey)
		{
			var header = request?.Headers[IdempotencyKeyHeader].ToString();
			if (!string.IsNullOrWhiteSpace(header))
				return header;

			return string.IsNullOrWhiteSpace(bodyKey) ? null : bodyKey.Trim();
		}

		/// <summary>
		/// <see cref="ResolveIdempotencyKey"/> for a write to one call (a note, an attachment): the call id is part of the key, so a
		/// key reused for another call is a new request there and can never be answered with, or complete, the first call's receipt.
		/// Null when no key is sent.
		/// </summary>
		internal static string ResolveCallIdempotencyKey(HttpRequest request, string bodyKey, int callId)
		{
			var key = ResolveIdempotencyKey(request, bodyKey);
			return key == null ? null : $"call:{callId}:{key}";
		}

		/// <summary>Everything SaveCall does after the call row is written; each is cleared from the receipt as it completes.</summary>
		private const InboundEmailPendingSteps SaveCallSteps = InboundEmailPendingSteps.RunCardActivation | InboundEmailPendingSteps.WeatherAlerts |
			InboundEmailPendingSteps.CallAddedEvent | InboundEmailPendingSteps.DispatchStatuses | InboundEmailPendingSteps.CallBroadcast |
			InboundEmailPendingSteps.CustomFieldValues;

		/// <summary>
		/// What SaveArchivedCall owes a saved archived call; each is cleared from the receipt as it completes. Nobody is paged for an
		/// archived call, so there is no broadcast, dispatch status or run card step.
		/// </summary>
		private const InboundEmailPendingSteps SaveArchivedCallSteps = InboundEmailPendingSteps.CallAddedEvent | InboundEmailPendingSteps.CustomFieldValues;

		public CallsController(
			ICallsService callsService,
			IDepartmentsService departmentsService,
			IUserProfileService userProfileService,
			IGeoLocationProvider geoLocationProvider,
			IAuthorizationService authorizationService,
			IQueueService queueService,
			IUsersService usersService,
			IUnitsService unitsService,
			IActionLogsService actionLogsService,
			IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService,
			IProtocolsService protocolsService,
			IEventAggregator eventAggregator,
			ICustomStateService customStateService,
			IDepartmentSettingsService departmentSettingsService,
			IShiftsService shiftsService,
			IMappingService mappingService,
			IUserDefinedFieldsService userDefinedFieldsService,
			ICommunicationService communicationService,
			IWeatherAlertService weatherAlertService,
			ICallDispatchStatusService callDispatchStatusService,
			IDispatchRecommendationService dispatchRecommendationService,
			IFeatureToggleService featureToggleService,
			IDepartmentDataProtectionService dataProtectionService,
			IProtectedReadService protectedCallReadService,
			IProtectedWriteService protectedWriteService,
			IContactsService contactsService,
			IDispatchScopeService dispatchScopeService,
			ICallLocationHistoryService callLocationHistoryService,
			IPendingCallsService pendingCallsService,
			ICallClosureService callClosureService,
			IInboundEmailReceiptsService inboundEmailReceiptsService,
			ICallResourceReleaseService callResourceReleaseService,
			ICallBroadcastOutboxService callBroadcastOutboxService,
			ICallRoutesService callRoutesService,
			IRouteService routeService,
			IIntakeService intakeService = null,
			IProtocolUsageService protocolUsageService = null
			)
		{
			_protocolUsageService = protocolUsageService;
			_intakeService = intakeService;
			_callRoutesService = callRoutesService;
			_routeService = routeService;
			_callResourceReleaseService = callResourceReleaseService;
			_callBroadcastOutboxService = callBroadcastOutboxService;
			_inboundEmailReceiptsService = inboundEmailReceiptsService;
			_callClosureService = callClosureService;
			_callLocationHistoryService = callLocationHistoryService;
			_pendingCallsService = pendingCallsService;
			_contactsService = contactsService;
			_dispatchScopeService = dispatchScopeService;
			_dataProtectionService = dataProtectionService;
			_protectedCallReadService = protectedCallReadService;
			_protectedWriteService = protectedWriteService;
			_callsService = callsService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_geoLocationProvider = geoLocationProvider;
			_authorizationService = authorizationService;
			_queueService = queueService;
			_usersService = usersService;
			_unitsService = unitsService;
			_actionLogsService = actionLogsService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_protocolsService = protocolsService;
			_eventAggregator = eventAggregator;
			_customStateService = customStateService;
			_departmentSettingsService = departmentSettingsService;
			_shiftsService = shiftsService;
			_mappingService = mappingService;
			_userDefinedFieldsService = userDefinedFieldsService;
			_communicationService = communicationService;
			_weatherAlertService = weatherAlertService;
			_callDispatchStatusService = callDispatchStatusService;
			_dispatchRecommendationService = dispatchRecommendationService;
			_featureToggleService = featureToggleService;
		}
		#endregion Members and Constructors

		/// <summary>
		/// True when the caller authenticated as the BigBoard client application (numeric
		/// UserSessionClientApplication claim; tokens predating the claim read as ordinary Api).
		/// </summary>
		private bool IsBigBoardSession =>
			string.Equals(User?.FindFirst(Resgrid.Model.Security.SessionClaimTypes.ClientApp)?.Value,
				((int)UserSessionClientApplication.BigBoard).ToString(CultureInfo.InvariantCulture),
				StringComparison.Ordinal);

		/// <summary>
		/// Fills <see cref="CallResultData.IntakeChannelName"/> / <see cref="CallResultData.IntakeChannelType"/> for calls an intake
		/// channel created (CallSource 6 Intake, 7 VoiceIntake) with one lookup for the whole list. Best effort: a failed lookup
		/// leaves them null (clients then show a generic "Intake" label), never fails the read.
		/// </summary>
		private async Task ApplyIntakeSourcesAsync(int departmentId, IEnumerable<CallResultData> calls)
		{
			if (_intakeService == null || calls == null)
				return;

			var intakeCalls = calls.Where(c => c != null && (c.CallSource == (int)CallSources.Intake || c.CallSource == (int)CallSources.VoiceIntake))
				.Select(c => new { Data = c, Id = int.TryParse(c.CallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0 })
				.Where(c => c.Id > 0).ToList();
			if (intakeCalls.Count == 0)
				return;

			try
			{
				var sources = await _intakeService.GetCallSourcesAsync(departmentId, intakeCalls.Select(c => c.Id).Distinct().ToList());
				if (sources == null)
					return;

				foreach (var call in intakeCalls)
				{
					if (sources.TryGetValue(call.Id, out var source) && source != null)
					{
						call.Data.IntakeChannelType = source.ChannelType;
						call.Data.IntakeChannelName = string.IsNullOrWhiteSpace(source.ChannelName) ? null : source.ChannelName;
						call.Data.IntakeScreening = source.Screening > 0 ? source.Screening : (int?)null;
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"v4 Calls: intake source lookup failed for department {departmentId}");
			}
		}

		/// <summary>
		/// ADP plan section 7.3: BigBoard is an unattended display and is structurally stepped down.
		/// For a protection-enforced department it receives a safe shell: the call's operational data — name, type,
		/// number, priority/status/state, address, location, What3Words, destination, identifiers and timestamps — is
		/// not private and survives (2026-10-17); the nature, notes, caller identity, subject identifiers, contacts and
		/// dispatch audio do not. Egress policy can never relax this.
		/// </summary>
		private async Task<bool> ApplyBigBoardSafeShellAsync(IEnumerable<CallResultData> calls)
		{
			if (calls == null || !IsBigBoardSession)
				return false;

			if (!await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId))
				return false;

			foreach (var call in calls)
			{
				if (call == null)
					continue;

				call.Nature = null;
				call.Note = null;
				call.ContactName = null;
				call.ContactInfo = null;
				call.SubjectIdentifiers = null;
				call.AudioFileId = null;
				call.Contacts = new List<CallContactResultData>();
			}

			return true;
		}

		/// <summary>The caller's Protected Data Grant, when presented (plan section 3.1 step 6).</summary>
		private string ProtectedGrantToken => Request.Headers[DataProtectionController.GrantHeader].ToString();

		/// <summary>
		/// Attended protected-read resolution (plan section 7.1), run BEFORE ConvertCall so the DTO
		/// carries broker-decrypted plaintext (valid grant) or the exact REDACTED placeholder —
		/// never ciphertext. One broker round trip per request. BigBoard sessions still get the
		/// safe shell afterwards, which strips everything regardless.
		/// </summary>
		private async Task<Dictionary<int, ProtectedReadResult>> ResolveProtectedReadsAsync(IReadOnlyList<Call> calls)
		{
			var results = await _protectedCallReadService.ResolveForReadAsync(DepartmentId, calls, ProtectedGrantToken, UserId);

			var map = new Dictionary<int, ProtectedReadResult>();
			foreach (var read in results)
			{
				if (read.Call != null)
					map[read.Call.CallId] = read;
			}

			return map;
		}

		/// <summary>Maps a blocked protected write to its value-free problem response (plan 3.3/19.2).</summary>
		private ObjectResult ProtectedWriteProblem(ProtectedWriteResult write) =>
			Problem(type: write.Reason,
				title: write.Reason == "broker_unavailable"
					? "Protected storage is temporarily unavailable; the change was not saved."
					: "Recent multi-factor verification is required to modify protected data.",
				statusCode: write.Reason == "broker_unavailable" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status403Forbidden);

		/// <summary>
		/// A protected write that failed AFTER the call row was inserted. The call exists, so the answer must not say nothing was saved (a
		/// caller would send it again as a second call): it names the saved call, and a retry with the same Idempotency-Key finishes it.
		/// </summary>
		private ObjectResult ProtectedWriteAfterSaveProblem(ProtectedWriteResult write, int callId, bool resumable) =>
			SavedCallUnfinishedProblem(callId, write.Reason,
				write.Reason == "broker_unavailable"
					? "Protected storage is temporarily unavailable; the call was saved but could not be finished."
					: "Recent multi-factor verification is required to finish protecting the saved call.",
				write.Reason == "broker_unavailable" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status403Forbidden,
				resumable: resumable);

		/// <summary>
		/// The call was saved but a step after its insert did not finish. Names the saved call (detail and a <c>callId</c> extension) so
		/// nobody sends it again as a new call. When <paramref name="resumable"/> (its receipt recorded the call), the same request with
		/// the same Idempotency-Key resumes it and runs only what is left, while the receipt is kept (7 days from its first request,
		/// InboundEmailReceiptsService.Retention; a resumable failure does not extend it, so the answer states the window from the first
		/// request, not from this answer): after that the key is unknown and a repeat creates a second call. Otherwise (no key, or
		/// the receipt could not record it) a repeat would create a second call at once, so the answer says not to send it again.
		/// </summary>
		private ObjectResult SavedCallUnfinishedProblem(int callId, string type, string title, int statusCode, string reason = null, bool resumable = true)
		{
			var callNumber = callId.ToString(CultureInfo.InvariantCulture);
			var problem = Problem(type: type, title: title, statusCode: statusCode,
				detail: (string.IsNullOrWhiteSpace(reason) ? "" : reason.TrimEnd('.') + ". ") + (resumable
					? $"Call {callNumber} was saved. Send the same request again with the same Idempotency-Key to finish it; do not send it as a new call. The key is kept for {ReceiptRetentionDays} days from the first request that used it, not from this answer."
					: $"Call {callNumber} was saved. Do not send this request again: nothing recorded it for a retry to finish, so a repeat would create a second call."));

			if (problem.Value is ProblemDetails details)
				details.Extensions["callId"] = callId;

			if (statusCode == StatusCodes.Status503ServiceUnavailable)
				SetRetryAfter();

			return problem;
		}

		/// <summary>How long a saved call can be resumed with its Idempotency-Key: its receipt is purged after this.</summary>
		private static readonly int ReceiptRetentionDays = (int)Resgrid.Services.InboundEmailReceiptsService.Retention.TotalDays;

		/// <summary>A few seconds: long enough for a receipt store or broker blip to pass, short enough that a waiting client is not held up.</summary>
		private void SetRetryAfter()
		{
			if (HttpContext?.Response != null)
				HttpContext.Response.Headers["Retry-After"] = "5";
		}

		/// <summary>
		/// The people, of those given, whose position the caller may see (Security &gt; See Personnel Locations, the
		/// location matrix the map uses). A department system key sees all of them.
		/// </summary>
		private async Task<HashSet<string>> GetLocatablePersonIdsAsync(IEnumerable<string> userIds)
		{
			var locatable = new HashSet<string>(StringComparer.Ordinal);

			foreach (var userId in userIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
			{
				if (IsSystemApiKeyRequest || await _authorizationService.CanUserViewPersonLocationViaMatrixAsync(userId, UserId, DepartmentId))
					locatable.Add(userId);
			}

			return locatable;
		}

		/// <summary>
		/// The units, of those given, whose position the caller may see (Security &gt; See Unit Locations, the location
		/// matrix the map uses). A department system key sees all of them.
		/// </summary>
		private async Task<HashSet<int>> GetLocatableUnitIdsAsync(IEnumerable<int> unitIds)
		{
			var locatable = new HashSet<int>();

			foreach (var unitId in unitIds.Distinct())
			{
				if (IsSystemApiKeyRequest || await UnitLocationVisibility.CanSeeAsync(_authorizationService, unitId, UserId, DepartmentId))
					locatable.Add(unitId);
			}

			return locatable;
		}

		private static void SetUnitTypeIcon(DispatchedEventResultData eventResult, List<UnitType> unitTypes, string unitTypeName)
		{
			var unitType = string.IsNullOrWhiteSpace(unitTypeName) ? null : unitTypes?.FirstOrDefault(x => x.Type == unitTypeName);

			eventResult.TypeIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, unitType);
			eventResult.TypeMapIcon = TypeIcons.BuiltInIconName(unitType);
		}

		private static void ApplyProtectedReadMetadata(CallResultData data, ProtectedReadResult read)
		{
			if (data == null || read == null)
				return;

			data.IsProtected = read.IsProtected;
			data.RedactedFields = read.RedactedFields ?? new List<string>();
			data.ProtectedReason = read.ProtectedReason;
		}

		/// <summary>
		/// Returns all the active calls for the department
		/// </summary>
		/// <returns>Array of CallResult objects for each active call in the department</returns>
		[HttpGet("GetActiveCalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<ActiveCallsResult>> GetActiveCalls()
		{
			var result = new ActiveCallsResult();
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			// Group-scoped dispatch (off by default) trims this to the caller's area and the calls they are on.
			var calls = (await ScopeCallsAsync(await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId)))
				.OrderByDescending(x => x.LoggedOn).ToList();
			var destinationPoiLookup = await GetCallPoisAsync(calls);
			var routePlanNames = await GetRoutePlanNamesAsync(DepartmentId, calls);

			if (calls != null && calls.Any())
			{
				// Resolve BEFORE per-call processing so geocoding and templates see plaintext (or
				// REDACTED), never envelopes.
				var protectedReads = await ResolveProtectedReadsAsync(calls);
				var contactPairs = new List<KeyValuePair<Call, CallResultData>>();
				var contentCounts = await _callsService.GetCallContentCountsAsync(DepartmentId, calls.Select(x => x.CallId));

				foreach (var c in calls)
				{
					// Only the contacts: the apps poll this list, and the attachments would bring every file's bytes along.
					var callWithData = await _callsService.PopulateCallData(c, false, false, false, false, false, false, false, false, true);

					string address = "";
					if (String.IsNullOrWhiteSpace(c.Address) && c.HasValidGeolocationData())
					{
						var geo = c.GeoLocationData.Split(char.Parse(","));

						if (geo.Length == 2)
							address = await _geoLocationProvider.GetAddressFromLatLong(double.Parse(geo[0]), double.Parse(geo[1]));
					}
					else
						address = c.Address;

					destinationPoiLookup.TryGetValue(callWithData.DestinationPoiId.GetValueOrDefault(), out var destinationPoi);
					var callData = ConvertCall(callWithData, null, address, TimeZone, destinationPoi, callTypes, LookupPoi(destinationPoiLookup, callWithData.LocationPoiId),
						RoutePlanName(routePlanNames, callWithData));
					ApplyContentCounts(callData, callWithData.CallId, contentCounts);
					if (protectedReads.TryGetValue(callWithData.CallId, out var protectedRead))
						ApplyProtectedReadMetadata(callData, protectedRead);
					contactPairs.Add(new KeyValuePair<Call, CallResultData>(callWithData, callData));
					result.Data.Add(callData);
				}

				// Linked contacts with pre-plan / alert / hazard indicators (Contacts plan Phase A, 3a).
				await ApplyCallContactsAsync(DepartmentId, contactPairs);

				await ApplyIntakeSourcesAsync(DepartmentId, result.Data);
				await ApplyBigBoardSafeShellAsync(result.Data);
				result.PageSize = result.Data.Count();
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Returns a specific call from the Resgrid System
		/// </summary>
		/// <param name="callId">Id of the call trying to be retrived</param>
		/// <returns>CallResult of the call in the Resgrid system</returns>
		[HttpGet("GetCall")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<GetCallResult>> GetCall(string callId, [FromQuery] string departmentId = null)
		{
			if (!int.TryParse(callId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCallId))
				return BadRequest();

			var result = new CallResult();
			var c = await _callsService.GetCallByIdAsync(parsedCallId);

			if (c == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			var effectiveDepartmentId = GetEffectiveDepartmentId(departmentId);

			if (c.DepartmentId != effectiveDepartmentId)
				return Unauthorized();

			if (!IsSystemApiKeyRequest && !await CanViewOrEditCallAsync(parsedCallId, edit: false))
				return Unauthorized();

			// The call's own department, which a system API key may have named through departmentId.
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(effectiveDepartmentId);

			// Without the attachments: only their number is returned, and loading them reads every file's bytes.
			c = await _callsService.PopulateCallData(c, false, false, true, false, false, false, true, true, true);

			// Attended protected read (plan 7.1), AFTER populate so loaded notes resolve
			// in the same batch, and BEFORE geocoding, protocols and conversion. A system API key
			// carries no grant, so protected values stay REDACTED for it by construction (plan 3.4).
			var protectedRead = await _protectedCallReadService.ResolveForReadAsync(effectiveDepartmentId, c,
				ProtectedGrantToken, UserId);

			var destinationPoi = await GetValidatedDestinationPoiAsync(c.DestinationPoiId, effectiveDepartmentId);

			string address = "";
			if (String.IsNullOrWhiteSpace(c.Address) && c.HasValidGeolocationData())
			{
				var geo = c.GeoLocationData.Split(char.Parse(","));

				if (geo.Length == 2)
					address = await _geoLocationProvider.GetAddressFromLatLong(double.Parse(geo[0]), double.Parse(geo[1]));
			}
			else
				address = c.Address;

			var history = await _protocolsService.GetCallProtocolHistoryAsync(c.DepartmentId, CallProtocolRowsForRead(c.Protocols));

			var callLocationPoi = c.LocationPoiId.HasValue ? await _callRoutesService.GetLocationPoiAsync(effectiveDepartmentId, c.LocationPoiId.Value) : null;
			var callRouteNames = await GetRoutePlanNamesAsync(effectiveDepartmentId, new[] { c });
			result.Data = ConvertCall(c, null, address, TimeZone, destinationPoi, callTypes, callLocationPoi, RoutePlanName(callRouteNames, c));
			ApplyContentCounts(result.Data, c.CallId, await _callsService.GetCallContentCountsAsync(effectiveDepartmentId, new[] { c.CallId }));
			foreach (var citation in history.Where(x => x.Definition.DepartmentId == c.DepartmentId))
				result.Data.Protocols.Add(CallProtocolsController.ConvertCitation(citation, false));
			ApplyProtectedReadMetadata(result.Data, protectedRead);

			// Linked contacts with pre-plan / alert / hazard indicators (Contacts plan Phase A, 3a).
			await ApplyCallContactsAsync(effectiveDepartmentId, new List<KeyValuePair<Call, CallResultData>> { new KeyValuePair<Call, CallResultData>(c, result.Data) });
			await ApplyIntakeSourcesAsync(effectiveDepartmentId, new[] { result.Data });

			// BigBoard shells also suppress UDF submissions — user-authored free text defaults to
			// sensitive in a protected department (plan section 5.2).
			if (await ApplyBigBoardSafeShellAsync(new[] { result.Data }))
			{
				result.PageSize = 1;
				result.Status = ResponseHelper.Success;
				ResponseHelper.PopulateV4ResponseData(result);
				return Ok(result);
			}

			// Populate UDF values the caller may see: the Udf view right (ViewUdfFields) and each field's visibility,
			// the same rule the UserDefinedFields endpoints apply.
			var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(effectiveDepartmentId, (int)UdfEntityType.Call, c.CallId.ToString());
			if (udfValues != null && udfValues.Any())
				udfValues = await _userDefinedFieldsService.FilterValuesVisibleToUserAsync(effectiveDepartmentId, (int)UdfEntityType.Call, udfValues,
					IsSystemApiKeyRequest || HttpContext.User.HasClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View),
					IsSystemApiKeyRequest || ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
					HttpContext.User.Claims.Any(x => x.Type.StartsWith(ResgridClaimTypes.Resources.Group + "/", StringComparison.Ordinal) && x.Value == ResgridClaimTypes.Actions.Update));
			if (udfValues != null && udfValues.Any())
			{
				result.Data.UdfValues = udfValues.Select(v => new UdfFieldValueResultData
				{
					UdfFieldValueId = v.UdfFieldValueId,
					UdfFieldId = v.UdfFieldId,
					UdfDefinitionId = v.UdfDefinitionId,
					EntityId = v.EntityId,
					EntityType = v.EntityType,
					Value = v.Value
				}).ToList();
			}

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Previous calls at this call's location: other calls at the same address however it was typed, nearby calls
		/// without a street address, and calls linked to the same contacts, newest first with their notes. Limited to
		/// the calls the user may see; address matching is off while the department's Advanced Data Protection is on.
		/// </summary>
		/// <param name="callId">Id of the call</param>
		[HttpGet("GetCallLocationHistory")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<LocationHistoryResult>> GetCallLocationHistory(string callId)
		{
			if (!int.TryParse(callId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCallId))
				return BadRequest();

			var result = new LocationHistoryResult();
			var call = await _callsService.GetCallByIdAsync(parsedCallId);
			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!IsSystemApiKeyRequest && !await _authorizationService.CanUserViewCallAsync(UserId, parsedCallId))
				return Unauthorized();

			var history = await _callLocationHistoryService.GetHistoryForCallAsync(DepartmentId, UserId, parsedCallId);
			result.Data = await LocationHistoryResultBuilder.BuildAsync(history, DepartmentId, ProtectedGrantToken, UserId, _protectedCallReadService, _callsService, _departmentsService);
			result.PageSize = result.Data.Calls.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Gets the site information for every contact linked to a call in one round trip: the contact,
		/// its pre-incident plan, premise hazards, live alert notes and file metadata with signed download
		/// links (Contacts plan Phase A, decision 3b). This is the RMS/NERIS authoring prefill contract for
		/// calls linked to a Contact: additive changes only. Signed file links expire; do not persist them.
		/// </summary>
		/// <param name="callId">Id of the call</param>
		[HttpGet("GetCallSiteInfo")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<CallSiteInfoResult>> GetCallSiteInfo(string callId)
		{
			if (!int.TryParse(callId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCallId))
				return BadRequest();

			var result = new CallSiteInfoResult();
			var call = await _callsService.GetCallByIdAsync(parsedCallId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!IsSystemApiKeyRequest && !await _authorizationService.CanUserViewCallAsync(UserId, parsedCallId))
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			// Security > View Contacts: without it the call carries no site information (an empty list, not a refusal).
			var siteInfo = IsSystemApiKeyRequest || User.HasClaim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View)
				? await _contactsService.GetCallSiteInfoAsync(parsedCallId, DepartmentId)
				: null;

			result.Data = new CallSiteInfoData { CallId = parsedCallId.ToString() };

			if (siteInfo != null && siteInfo.Contacts.Any())
			{
				// Attended protected read (plan 7.1): contact identity and note text decrypt with a valid
				// grant or read as REDACTED. Pre-plan and hazard text is not cataloged and passes through.
				var contacts = siteInfo.Contacts.Select(x => x.Contact).ToList();
				var protectedRead = await _protectedCallReadService.ResolveContactsForReadAsync(DepartmentId, contacts, ProtectedGrantToken, UserId);
				result.Data.IsProtected = protectedRead.IsProtected;
				result.Data.ProtectedReason = protectedRead.ProtectedReason;

				var alertNotes = siteInfo.Contacts.SelectMany(x => x.AlertNotes).ToList();
				if (alertNotes.Any())
					await _protectedCallReadService.ResolveContactNotesForReadAsync(DepartmentId, alertNotes, ProtectedGrantToken, UserId);

				// Catalog v12: pre-plan text, hazard text and attachment names resolve in the same request.
				var preplans = siteInfo.Contacts.Where(x => x.Preplan != null).Select(x => x.Preplan).ToList();
				var preplanRead = preplans.Any()
					? await _protectedCallReadService.ResolveContactPreplansForReadAsync(DepartmentId, preplans, ProtectedGrantToken, UserId)
					: new ProtectedReadResult();
				var hazards = siteInfo.Contacts.SelectMany(x => x.Hazards).ToList();
				var hazardRead = hazards.Any()
					? await _protectedCallReadService.ResolveContactPreplanHazardsForReadAsync(DepartmentId, hazards, ProtectedGrantToken, UserId)
					: new ProtectedReadResult();
				var attachments = siteInfo.Contacts.SelectMany(x => x.Attachments).ToList();
				var attachmentRead = attachments.Any()
					? await _protectedCallReadService.ResolveContactAttachmentsForReadAsync(DepartmentId, attachments, ProtectedGrantToken, UserId, includeData: false)
					: new ProtectedReadResult();

				result.Data.IsProtected = result.Data.IsProtected || preplanRead.IsProtected || hazardRead.IsProtected || attachmentRead.IsProtected;
				result.Data.ProtectedReason ??= preplanRead.ProtectedReason ?? hazardRead.ProtectedReason ?? attachmentRead.ProtectedReason;

				var noteTypes = await _contactsService.GetContactNoteTypesByDepartmentIdAsync(DepartmentId);

				foreach (var entry in siteInfo.Contacts)
				{
					var data = new CallSiteContactData
					{
						ContactId = entry.Contact.ContactId,
						Name = SafeContactName(entry.Contact),
						ContactType = entry.Contact.ContactType,
						CallContactType = entry.CallContactType,
						LocationGpsCoordinates = entry.Contact.LocationGpsCoordinates,
						EntranceGpsCoordinates = entry.Contact.EntranceGpsCoordinates,
						PhoneNumber = FirstNonEmpty(entry.Contact.CellPhoneNumber, entry.Contact.OfficePhoneNumber, entry.Contact.HomePhoneNumber)
					};

					if (entry.Preplan != null)
					{
						data.Preplan = ContactsController.ConvertPreplanData(entry.Preplan, department);
						ContactsController.ApplyProtection(data.Preplan, preplanRead, hazardRead);
						if (!string.IsNullOrWhiteSpace(entry.Preplan.ContactPreplanId) && entry.Preplan.ContactPreplanId.StartsWith("occ:", StringComparison.Ordinal))
							data.OccupancyId = entry.Preplan.ContactPreplanId.Substring(4);
					}

					data.Hazards = entry.Hazards.Select(h =>
					{
						var hazardData = ContactsController.ConvertHazardData(h, department);
						hazardData.IsProtected = hazardRead.IsProtected;
						hazardData.ProtectedReason = hazardRead.ProtectedReason;
						return hazardData;
					}).ToList();

					foreach (var note in entry.AlertNotes)
					{
						var noteType = string.IsNullOrWhiteSpace(note.ContactNoteTypeId) ? null : noteTypes.FirstOrDefault(t => t.ContactNoteTypeId == note.ContactNoteTypeId);
						var noteData = new ContactNoteResultData
						{
							ContactNoteId = note.ContactNoteId,
							ContactId = note.ContactId,
							ContactNoteTypeId = note.ContactNoteTypeId,
							NoteType = noteType?.Name,
							Note = note.Note,
							ShouldAlert = note.ShouldAlert,
							Visibility = note.Visibility,
							ExpiresOnUtc = note.ExpiresOn,
							AddedOnUtc = note.AddedOn,
							AddedOn = note.AddedOn.TimeConverterToString(department),
							AddedByUserId = note.AddedByUserId,
							IsProtected = result.Data.IsProtected,
							ProtectedReason = result.Data.ProtectedReason
						};
						if (note.ExpiresOn.HasValue)
							noteData.ExpiresOn = note.ExpiresOn.Value.TimeConverterToString(department);
						data.AlertNotes.Add(noteData);
					}

					data.Attachments = entry.Attachments.Select(a =>
					{
						var fileData = ContactFilesController.ConvertContactFileData(a, department, false);
						fileData.IsProtected = attachmentRead.IsProtected;
						fileData.ProtectedReason = attachmentRead.ProtectedReason;
						return fileData;
					}).ToList();

					result.Data.Contacts.Add(data);
				}
			}

			result.PageSize = result.Data.Contacts.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Gets all the meta-data around a call, dispatched personnel, units, groups and responses
		/// </summary>
		/// <param name="callId">CallId to get data for</param>
		/// <returns></returns>
		[HttpGet("GetCallExtraData")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<CallExtraDataResult>> GetCallExtraData(int callId)
		{
			var result = new CallExtraDataResult();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

			// Attended protected read (plan 7.1): CallFormData is a cataloged field — decrypt with a
			// valid grant or hand back REDACTED, never an envelope.
			await _protectedCallReadService.ResolveForReadAsync(DepartmentId, call, ProtectedGrantToken, UserId);

			// BigBoard step-down: dispatched unit/personnel state below is allowlisted resource
			// state, but submitted call form data is protected content (plan section 7.3).
			if (IsBigBoardSession && await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId))
				result.Data.CallFormData = null;
			else
				result.Data.CallFormData = call.CallFormData;

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			// The call's units as dispatched, deleted ones included.
			var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(call.DepartmentId);
			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(call.DepartmentId);
			var unitStates = (await _unitsService.GetUnitStatesForCallAsync(call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UnitId).ToList();
			var actionLogs = (await _actionLogsService.GetActionLogsForCallAsync(call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UserId).ToList();
			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, true, true, true);
			var priority = await _callsService.GetCallPrioritiesByIdAsync(call.DepartmentId, call.Priority, false);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(call.DepartmentId);

			var customStates = await _customStateService.GetAllCustomStatesForDepartmentAsync(call.DepartmentId);
			var defaultUnitStatuses = _customStateService.GetDefaultUnitStatuses();
			var defaultUserStatuses = _customStateService.GetDefaultPersonStatuses();

			if (priority != null)
			{
				result.Data.Priority = CallPrioritiesController.ConvertPriorityData(priority);
			}

			// The positions each status was set at go out under See Personnel Locations / See Unit Locations, the rules the map applies.
			var locatablePeople = await GetLocatablePersonIdsAsync(actionLogs.Select(x => x.UserId));
			var locatableUnits = await GetLocatableUnitIdsAsync(unitStates.Select(x => x.UnitId));

			foreach (var actionLog in actionLogs)
			{
				var eventResult = new DispatchedEventResultData();
				eventResult.Id = actionLog.ActionLogId.ToString();
				eventResult.Timestamp = actionLog.Timestamp;
				eventResult.Type = "User";

				var name = names.FirstOrDefault(x => x.UserId == actionLog.UserId);
				if (name != null)
				{
					eventResult.Name = name.Name;

					if (name.DepartmentGroupId.HasValue)
					{
						eventResult.GroupId = name.DepartmentGroupId.Value.ToString();
						eventResult.Group = name.DepartmentGroupName;
					}
				}
				else
				{
					eventResult.Name = "Unknown User";
				}

				eventResult.StatusId = actionLog.ActionTypeId;
				eventResult.Location = locatablePeople.Contains(actionLog.UserId) ? actionLog.GeoLocationData : null;
				eventResult.Note = actionLog.Note;
				eventResult.DestinationSource = actionLog.DestinationSource;

				var personnelStatus = ResolveStatusDetail(actionLog.ActionTypeId, defaultUserStatuses, customStates, CustomStateTypes.Personnel);
				if (personnelStatus != null)
				{
					eventResult.StatusText = personnelStatus.ButtonText;
					eventResult.StatusColor = personnelStatus.ButtonColor;
				}
				else if (actionLog.ActionTypeId <= CallStatusLinkage.MaxBuiltInStatusId)
				{
					eventResult.StatusText = actionLog.GetActionText();
				}

				if (String.IsNullOrWhiteSpace(eventResult.StatusText))
					eventResult.StatusText = "Unknown";

				if (String.IsNullOrWhiteSpace(eventResult.StatusColor))
					eventResult.StatusColor = "#ffa500";

				result.Data.Activity.Add(eventResult);
			}

			foreach (var unitLog in unitStates)
			{
				var eventResult = new DispatchedEventResultData();
				eventResult.Id = unitLog.UnitStateId.ToString();
				eventResult.Timestamp = unitLog.Timestamp;
				eventResult.Type = "Unit";
				eventResult.Name = unitLog.Unit.Name;
				SetUnitTypeIcon(eventResult, unitTypes, unitLog.Unit.Type);

				var group = groups.FirstOrDefault(x => x.DepartmentGroupId == unitLog.Unit.StationGroupId);
				if (group != null)
				{
					eventResult.GroupId = group.DepartmentGroupId.ToString();
					eventResult.Group = group.Name;
				}

				eventResult.StatusId = unitLog.State;
				eventResult.Location = locatableUnits.Contains(unitLog.UnitId) ? unitLog.GeoLocationData : null;
				eventResult.Note = unitLog.Note;
				eventResult.DestinationSource = unitLog.DestinationSource;

				var unitStatus = ResolveStatusDetail(unitLog.State, defaultUnitStatuses, customStates, CustomStateTypes.Unit);
				if (unitStatus != null)
				{
					eventResult.StatusText = unitStatus.ButtonText;
					eventResult.StatusColor = unitStatus.ButtonColor;
				}
				else if (unitLog.State <= CallStatusLinkage.MaxBuiltInStatusId)
				{
					eventResult.StatusText = unitLog.GetStatusText();
				}

				if (String.IsNullOrWhiteSpace(eventResult.StatusText))
					eventResult.StatusText = "Unknown";

				if (String.IsNullOrWhiteSpace(eventResult.StatusColor))
					eventResult.StatusColor = "#ffa500";

				result.Data.Activity.Add(eventResult);
			}

			// Members released (stood down) from the call, however they were reached, are listed apart: Dispatches is who is on
			// the call now. A member released from a dispatched group or role still has that group's entry in Dispatches, so a
			// client subtracts ReleasedPersonnel from the members it shows on the call.
			foreach (var release in (call.PersonnelReleases ?? new List<CallPersonnelRelease>()).OrderBy(x => x.ReleasedOn))
			{
				var dispatched = call.Dispatches?.FirstOrDefault(x => string.Equals(x.UserId, release.UserId, StringComparison.OrdinalIgnoreCase));
				var name = names.FirstOrDefault(x => string.Equals(x.UserId, release.UserId, StringComparison.OrdinalIgnoreCase));
				var released = new DispatchedEventResultData
				{
					Id = release.UserId,
					Type = "User",
					Name = name?.Name ?? "Unknown User",
					GroupId = name?.DepartmentGroupId?.ToString(),
					Group = name?.DepartmentGroupId != null ? name.DepartmentGroupName : null,
					ReleasedOn = DateTime.SpecifyKind(release.ReleasedOn, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
					ReleasedBy = string.IsNullOrWhiteSpace(release.ReleasedByUserId) ? null
						: names.FirstOrDefault(x => string.Equals(x.UserId, release.ReleasedByUserId, StringComparison.OrdinalIgnoreCase))?.Name
				};
				if (dispatched?.LastDispatchedOn != null)
					released.Timestamp = dispatched.LastDispatchedOn.Value;

				result.Data.ReleasedPersonnel.Add(released);
			}

			foreach (var dispatch in call.Dispatches.Where(x => !call.IsUserReleased(x.UserId)))
			{
				var eventResult = new DispatchedEventResultData();
				eventResult.Id = dispatch.UserId;
				if (dispatch.LastDispatchedOn.HasValue)
				{
					eventResult.Timestamp = dispatch.LastDispatchedOn.Value;
				}
				eventResult.Type = "User";

				var name = names.FirstOrDefault(x => x.UserId == dispatch.UserId);
				if (name != null)
				{
					eventResult.Name = name.Name;

					if (name.DepartmentGroupId.HasValue)
					{
						eventResult.GroupId = name.DepartmentGroupId.Value.ToString();
						eventResult.Group = name.DepartmentGroupName;
					}
				}
				else
				{
					eventResult.Name = "Unknown User";
				}

				result.Data.Dispatches.Add(eventResult);
			}

			if (call.GroupDispatches != null && call.GroupDispatches.Any())
			{
				foreach (var groupDispatch in call.GroupDispatches)
				{
					var eventResult = new DispatchedEventResultData();
					eventResult.Id = groupDispatch.DepartmentGroupId.ToString();
					if (groupDispatch.LastDispatchedOn.HasValue)
					{
						eventResult.Timestamp = groupDispatch.LastDispatchedOn.Value;
					}
					eventResult.Type = "Group";

					var name = groups.FirstOrDefault(x => x.DepartmentGroupId == groupDispatch.DepartmentGroupId);
					if (name != null)
					{
						eventResult.Name = name.Name;
						eventResult.GroupId = name.DepartmentGroupId.ToString();
						eventResult.Group = name.Name;

					}
					else
					{
						eventResult.Name = "Unknown Group";
					}

					result.Data.Dispatches.Add(eventResult);
				}
			}

			if (call.UnitDispatches != null && call.UnitDispatches.Any())
			{
				// Response codes reach crews only when the department turned that on (conditional run cards).
				var responseCodes = call.UnitDispatches.Any(d => !string.IsNullOrWhiteSpace(d.ResponseCode))
					? await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId)
					: null;

				foreach (var unitDispatch in call.UnitDispatches)
				{
					var eventResult = new DispatchedEventResultData();
					eventResult.Id = unitDispatch.UnitId.ToString();
					if (unitDispatch.LastDispatchedOn.HasValue)
					{
						eventResult.Timestamp = unitDispatch.LastDispatchedOn.Value;
					}
					eventResult.Type = "Unit";

					// A unit released (stood down) from the call is listed apart: Dispatches is who is on the call now.
					if (unitDispatch.IsReleased)
					{
						eventResult.ReleasedOn = DateTime.SpecifyKind(unitDispatch.ReleasedOn.Value, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
						eventResult.ReleasedBy = string.IsNullOrWhiteSpace(unitDispatch.ReleasedByUserId)
							? null
							: names.FirstOrDefault(x => x.UserId == unitDispatch.ReleasedByUserId)?.Name;
					}

					if (responseCodes != null && responseCodes.ShowToCrews && !string.IsNullOrWhiteSpace(unitDispatch.ResponseCode))
					{
						eventResult.ResponseCode = unitDispatch.ResponseCode;
						eventResult.ResponseCodeName = unitDispatch.ResponseCodeName;
						eventResult.ResponseCodeColor = responseCodes.Find(unitDispatch.ResponseCodeId)?.Color;
					}

					var unit = units.FirstOrDefault(x => x.UnitId == unitDispatch.UnitId);
					if (unit != null)
					{
						eventResult.Name = unit.Name;
						SetUnitTypeIcon(eventResult, unitTypes, unit.Type);

						if (unit.StationGroupId.HasValue)
						{
							var group = groups.FirstOrDefault(x => x.DepartmentGroupId == unit.StationGroupId.GetValueOrDefault());
							if (group != null)
							{
								eventResult.GroupId = group.DepartmentGroupId.ToString();
								eventResult.Group = group.Name;

							}
						}

					}
					else
					{
						eventResult.Name = "Unknown Unit";
					}

					if (unitDispatch.IsReleased)
						result.Data.ReleasedUnits.Add(eventResult);
					else
						result.Data.Dispatches.Add(eventResult);
				}
			}

			if (call.RoleDispatches != null && call.RoleDispatches.Any())
			{
				foreach (var roleDispatch in call.RoleDispatches)
				{
					var eventResult = new DispatchedEventResultData();
					eventResult.Id = roleDispatch.RoleId.ToString();
					if (roleDispatch.LastDispatchedOn.HasValue)
					{
						eventResult.Timestamp = roleDispatch.LastDispatchedOn.Value;
					}
					eventResult.Type = "Role";

					var role = roles.FirstOrDefault(x => x.PersonnelRoleId == roleDispatch.RoleId);
					if (role != null)
					{
						eventResult.Name = role.Name;
					}
					else
					{
						eventResult.Name = "Unknown Role";
					}

					result.Data.Dispatches.Add(eventResult);
				}
			}

			var history = await _protocolsService.GetCallProtocolHistoryAsync(call.DepartmentId, CallProtocolRowsForRead(call.Protocols));
			var seenProtocols = new List<(int DispatchProtocolId, int? ProtocolVersionId)>();
			foreach (var citation in history.Where(x => x.Definition.DepartmentId == call.DepartmentId))
			{
				result.Data.Protocols.Add(CallProtocolsController.ConvertCitation(citation, true));
				if (!citation.Row.IsRemoved)
					seenProtocols.Add((citation.Row.DispatchProtocolId, citation.Row.ProtocolVersionId));
			}

			// P5: the member saw the call's protocols (counted once a day per protocol, so an app refreshing the call adds nothing).
			if (_protocolUsageService != null && seenProtocols.Count > 0)
				await _protocolUsageService.RecordCallViewsAsync(DepartmentId, UserId, seenProtocols, ProtocolUsageSurfaces.Api);

			// Runs of the call's route (M0322): which unit is on it and how far it got. Linked by the call itself, so runs stay listed
			// after the call's route is changed or cleared.
			result.Data.RouteInstances = await GetCallRouteInstancesAsync(call);

			result.PageSize = 0;
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Saves a call in the Resgrid system
		/// </summary>
		/// <param name="newCallInput"></param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns></returns>
		/// <summary>
		/// Gets the department's new-call field policy: which built-in fields the call form should show
		/// and which it must require before the call can be created.
		/// </summary>
		/// <remarks>
		/// An empty rule list means the stock form -- every field visible, nothing extra required.
		/// Clients apply this to their new and edit call forms for usability; the same policy is enforced on SaveCall
		/// and EditCall regardless.
		/// </remarks>
		[HttpGet("GetNewCallFieldPolicy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<NewCallFieldPolicyResult>> GetNewCallFieldPolicy()
		{
			var result = new NewCallFieldPolicyResult();
			var policy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(DepartmentId);

			// The effective rule for every key that differs from "shown, optional", not the stored rules: the recipients
			// section's visibility follows its four lists, and a list the department has not set on its own follows a
			// section hidden before the lists could be (NewCallFieldPolicy.IsVisible). Clients then read each key as is.
			if (policy != null && !policy.IsEmpty)
			{
				foreach (var key in NewCallFieldKeys.All)
				{
					var visible = policy.IsVisible(key);
					var required = policy.IsRequired(key);

					if (visible && !required)
						continue;

					result.Data.Rules.Add(new NewCallFieldRuleData
					{
						Key = key,
						Visible = visible,
						Required = required
					});
				}
			}

			result.PageSize = result.Data.Rules.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		[HttpPost("SaveCall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		[Authorize(Policy = ResgridResources.Call_Create)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsCreate)]
		public async Task<ActionResult<SaveCallResult>> SaveCall([FromBody] NewCallInput newCallInput, CancellationToken cancellationToken)
		{
			var result = new SaveCallResult();

			var effectiveDepartmentId = GetEffectiveDepartmentId(newCallInput.DepartmentId);

			if (!IsSystemApiKeyRequest)
			{
				var canDoOperation = await _authorizationService.CanUserCreateCallAsync(UserId, effectiveDepartmentId);
				if (!canDoOperation)
					return Unauthorized();
			}

			if (!ModelState.IsValid)
				return BadRequest();

			// A retry of a request that already saved and finished its call gets that call back before anything is checked again: the
			// department's field policy, custom fields or contacts may have changed since, and refusing the retry would not undo the
			// save (the client would then send it as a new call).
			var idempotencyKey = ResolveIdempotencyKey(Request, newCallInput.IdempotencyKey);
			var earlier = await _inboundEmailReceiptsService.FindSavedApiRequestAsync(InboundEmailKinds.ApiCall, effectiveDepartmentId,
				idempotencyKey, cancellationToken);
			if (earlier?.State == (int)InboundEmailReceiptStates.Completed)
				return SavedCallResult(result, earlier.EntityId.Value);

			// One that saved its call and stopped part way is resumed after the claim below. Its call exists, so the department's
			// settings are not held against it again: a field policy, custom field, POI, linked call or contact changed since the
			// save does not refuse it (a 400 tells the relay to give up on an email whose call is already out). The input is still
			// read for the steps it owes; the custom-field step checks its values against the definition active when it runs.
			var resumable = earlier?.State == (int)InboundEmailReceiptStates.Saved;

			// A refusal a resumable request is spared is kept: if the claim below does not resume it after all, the request is saved as
			// a new call and is held to these checks like any other. True when the request is refused now.
			ActionResult settingsRefusal = null;
			bool Refuse(ActionResult refusal, out ActionResult answer)
			{
				settingsRefusal ??= refusal;
				answer = refusal;
				return !resumable;
			}

			var department = await _departmentsService.GetDepartmentByIdAsync(effectiveDepartmentId);

			if (department == null)
				return BadRequest($"Department not found: {effectiveDepartmentId}");

			var activeUsers = await _departmentsService.GetAllMembersForDepartmentAsync(effectiveDepartmentId);
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(effectiveDepartmentId);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(effectiveDepartmentId);
			var units = await _unitsService.GetUnitsForDepartmentAsync(effectiveDepartmentId);
			var destinationPoi = await GetValidatedDestinationPoiAsync(newCallInput.DestinationPoiId, effectiveDepartmentId);

			if (newCallInput.DestinationPoiId.HasValue && newCallInput.DestinationPoiId.Value > 0 && destinationPoi == null &&
				Refuse(BadRequest(), out var destinationRefusal))
				return destinationRefusal;

			// Call start/destination locations and route (M0322): a location POI of another department or a route the call cannot
			// follow is refused, like an unknown destination POI.
			Poi locationPoi = null;
			if (newCallInput.LocationPoiId.HasValue && newCallInput.LocationPoiId.Value > 0)
			{
				locationPoi = await _callRoutesService.GetLocationPoiAsync(effectiveDepartmentId, newCallInput.LocationPoiId.Value);
				if (locationPoi == null && Refuse(BadRequest("LocationPoiId is not a POI in this department."), out var locationRefusal))
					return locationRefusal;
			}

			// A route that can no longer be followed is refused only once the idempotency receipt says this is a new request (below):
			// a retry of a request whose call was already saved returns or finishes that call whatever the route has become since.
			CallRoutePlan callRoutePlan = null;
			var routePlanRefused = false;
			if (!string.IsNullOrWhiteSpace(newCallInput.RoutePlanId))
			{
				callRoutePlan = await _callRoutesService.GetEligibleRoutePlanAsync(effectiveDepartmentId, newCallInput.RoutePlanId);
				routePlanRefused = callRoutePlan == null;
			}

			var freeDestinationGeolocation = destinationPoi == null ? CallLocations.NormalizePoint(newCallInput.DestinationGeolocation) : null;
			var freeDestinationAddress = destinationPoi == null && !string.IsNullOrWhiteSpace(newCallInput.DestinationAddress) ? newCallInput.DestinationAddress.Trim() : null;

			// A pending call is saved for a dispatcher to send later: nobody is notified, and any scheduled
			// time is ignored because the dispatcher decides when it goes out.
			var isPending = newCallInput.IsPending == true;

			// Resolved before the policy check, so an id from another department cannot satisfy a linked-call requirement.
			Call linkedCall = null;
			if (!string.IsNullOrWhiteSpace(newCallInput.LinkedCallId))
			{
				if (!int.TryParse(newCallInput.LinkedCallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int linkedCallId))
				{
					if (Refuse(BadRequest("LinkedCallId is not a call id."), out var linkedIdRefusal))
						return linkedIdRefusal;
				}
				else
				{
					linkedCall = await _callsService.GetCallByIdAsync(linkedCallId);

					if (linkedCall == null || linkedCall.DepartmentId != effectiveDepartmentId)
					{
						if (Refuse(BadRequest("LinkedCallId is not a call in this department."), out var linkedCallRefusal))
							return linkedCallRefusal;

						linkedCall = null;
					}
				}
			}

			// The server decides which of the sent protocols go on the call (D15, D19): this department's, enabled, matched by a
			// trigger or recorded as picked by hand, with the answers the client collected (ProtocolAnswers) scored here. Ids it
			// refuses are dropped, like unknown entries on the dispatch list. Checked now for the field policy, attached below.
			var protocolRequests = ProtocolRequests(newCallInput.ProtocolIds, newCallInput.ProtocolAnswers, newCallInput.ProtocolCases);
			var protocolsWillAttach = protocolRequests.Count > 0 && (await _protocolsService.PrepareCallProtocolsAsync(effectiveDepartmentId,
				new Resgrid.Model.Call { DepartmentId = effectiveDepartmentId, Priority = newCallInput.Priority, Type = newCallInput.Type, LoggedOn = DateTime.UtcNow },
				protocolRequests, UserId, null, false)).Attached.Count > 0;

			// The department's new-call field policy is enforced here, not only in the clients: an old
			// build, an offline-queued call or a third-party integration must not be able to put an
			// incomplete call in front of the crews. Departments with no policy configured are unaffected.
			var fieldPolicy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(effectiveDepartmentId);
			var fieldValues = new NewCallFieldValues
			{
				Note = newCallInput.Note,
				Address = newCallInput.Address,
				Geolocation = newCallInput.Geolocation,
				What3Words = newCallInput.What3Words,
				ContactName = newCallInput.ContactName,
				ContactInfo = newCallInput.ContactInfo,
				ExternalId = newCallInput.ExternalId,
				IncidentId = newCallInput.IncidentId,
				ReferenceId = newCallInput.ReferenceId,
				MapPage = newCallInput.MapPage,
				PrimaryContactId = newCallInput.ContactId,
				DestinationPoiId = newCallInput.DestinationPoiId,
				DestinationAddress = freeDestinationAddress,
				DestinationGeolocation = freeDestinationGeolocation,
				DestinationW3W = destinationPoi == null ? newCallInput.DestinationWhat3Words : null,
				IndoorMapZoneId = newCallInput.IndoorMapZoneId,
				HasProtocols = protocolsWillAttach,
				HasLinkedCall = linkedCall != null,
				DispatchOn = isPending ? null : (newCallInput.DispatchOnUtc ?? newCallInput.DispatchOn),
				HasDispatchList = DispatchListHelper.HasEntries(newCallInput.DispatchList),
				IsPending = isPending
			};

			// A client that never sends these has no picker for them (older builds, the field apps, integrations); a
			// requirement it cannot meet would stop it creating calls at all.
			if (newCallInput.IndoorMapZoneId == null)
				fieldValues.Unsupported(NewCallFieldKeys.IndoorLocation);

			if (newCallInput.MapPage == null)
				fieldValues.Unsupported(NewCallFieldKeys.MapPage);

			if (newCallInput.ContactId == null)
				fieldValues.Unsupported(NewCallFieldKeys.PrimaryContact);

			if (newCallInput.ProtocolIds == null)
				fieldValues.Unsupported(NewCallFieldKeys.Protocols);

			if (newCallInput.LinkedCallId == null)
				fieldValues.Unsupported(NewCallFieldKeys.LinkedCall);

			var fieldViolations = NewCallFieldPolicyValidator.Validate(fieldPolicy, fieldValues);

			if (fieldViolations.Count > 0 && Refuse(BadRequest(NewCallFieldPolicyValidator.DescribeViolations(fieldViolations)), out var policyRefusal))
				return policyRefusal;

			var subjectIdentifierErrors = CallSubjectIdentifiers.Validate(newCallInput.SubjectIdentifiers);
			if (subjectIdentifierErrors.Count > 0)
				return BadRequest(string.Join("; ", subjectIdentifierErrors));

			// Custom field values are checked before anything is saved, so a call missing one the department requires is
			// refused rather than created with all its values dropped afterwards. A client that sends none (older builds,
			// the field apps, integrations) has no custom fields to fill in and is not held to them, as with the policy.
			// A resumed request is not refused here: its call is saved, and the custom-field step answers for its values.
			var callUdfValues = ToCallUdfValues(newCallInput.UdfValues);
			if (newCallInput.UdfValues != null)
			{
				var customFieldProblem = await ValidateCallCustomFieldsAsync(effectiveDepartmentId, callUdfValues,
					IsSystemApiKeyRequest || ClaimsAuthorizationHelper.IsUserDepartmentAdmin());
				if (customFieldProblem != null && Refuse(BadRequest(customFieldProblem), out var customFieldRefusal))
					return customFieldRefusal;
			}

			var call = new Call
			{
				DepartmentId = effectiveDepartmentId,
				ReportingUserId = UserId,
				Priority = newCallInput.Priority,
				Name = newCallInput.Name,
				NatureOfCall = newCallInput.Nature,
				State = isPending ? (int)CallStates.Pending : (int)CallStates.Active
			};

			if (!string.IsNullOrWhiteSpace(newCallInput.ContactName))
				call.ContactName = newCallInput.ContactName;

			if (!string.IsNullOrWhiteSpace(newCallInput.ContactInfo))
				call.ContactNumber = newCallInput.ContactInfo;

			if (!string.IsNullOrWhiteSpace(newCallInput.ExternalId))
				call.ExternalIdentifier = newCallInput.ExternalId;

			// Plaintext here; the protected-write pass below envelopes it through the no-grant workload lane (or the
			// caller's grant) exactly like every other cataloged call field.
			call.SubjectIdentifiers = CallSubjectIdentifiers.Serialize(newCallInput.SubjectIdentifiers);
			call.Part2ConsentOnFile = newCallInput.Part2ConsentOnFile ?? false;

			if (!string.IsNullOrWhiteSpace(newCallInput.IncidentId))
				call.IncidentNumber = newCallInput.IncidentId;

			if (!string.IsNullOrWhiteSpace(newCallInput.ReferenceId))
				call.ReferenceNumber = newCallInput.ReferenceId;

			if (!string.IsNullOrWhiteSpace(newCallInput.MapPage))
				call.MapPage = newCallInput.MapPage;

			if (!string.IsNullOrWhiteSpace(newCallInput.Address))
				call.Address = newCallInput.Address;

			call.DestinationPoiId = destinationPoi?.PoiId;
			call.LocationPoiId = locationPoi?.PoiId;
			call.RoutePlanId = callRoutePlan?.Plan.RoutePlanId;

			if (destinationPoi == null)
			{
				call.DestinationAddress = freeDestinationAddress;
				call.DestinationGeoLocationData = freeDestinationGeolocation;
				call.DestinationW3W = string.IsNullOrWhiteSpace(newCallInput.DestinationWhat3Words) ? null : newCallInput.DestinationWhat3Words.Trim();
			}

			if (!string.IsNullOrWhiteSpace(newCallInput.What3Words))
				call.W3W = newCallInput.What3Words;

			// Forms module is disabled: CallFormData is read-only now. The input property stays on the
			// contract so older clients keep deserializing, but anything they send is dropped.

			if (!string.IsNullOrWhiteSpace(newCallInput.IndoorMapZoneId))
				call.IndoorMapZoneId = newCallInput.IndoorMapZoneId;

			if (!string.IsNullOrWhiteSpace(newCallInput.IndoorMapFloorId))
				call.IndoorMapFloorId = newCallInput.IndoorMapFloorId;

			if (linkedCall != null)
				call.References = new List<CallReference> { new CallReference { TargetCallId = linkedCall.CallId, AddedOn = DateTime.UtcNow, AddedByUserId = UserId } };

			if (newCallInput.DispatchOnUtc.HasValue && !isPending)
			{
				call.DispatchOn = DateTime.SpecifyKind(newCallInput.DispatchOnUtc.Value.Kind == DateTimeKind.Local
					? newCallInput.DispatchOnUtc.Value.ToUniversalTime() : newCallInput.DispatchOnUtc.Value, DateTimeKind.Utc);
				call.HasBeenDispatched = false;
			}
			else if (newCallInput.DispatchOn.HasValue && !isPending)
			{
				call.DispatchOn = DateTimeHelpers.ConvertToUtc(newCallInput.DispatchOn.Value, department.TimeZone);
				call.HasBeenDispatched = false;
			}

			if (!string.IsNullOrWhiteSpace(newCallInput.Note))
				call.Notes = newCallInput.Note;

			// Clients with no position send "," (or 0,0). Storing that as the location skipped the address and
			// What3Words lookups below, so the call was saved unlocated and run cards could not rank anything.
			if (GeoMath.ParseLatLonString(newCallInput.Geolocation) != null)
				call.GeoLocationData = newCallInput.Geolocation;

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.Address))
				call.GeoLocationData = await _geoLocationProvider.GetLatLonFromAddress(call.Address);

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.W3W))
			{
				var coords = await _geoLocationProvider.GetCoordinatesFromW3WAsync(call.W3W);

				if (coords != null)
				{
					call.GeoLocationData = $"{coords.Latitude},{coords.Longitude}";
				}
			}

			call.LoggedOn = DateTime.UtcNow;

			if (newCallInput.CheckInTimersEnabled.HasValue)
				call.CheckInTimersEnabled = newCallInput.CheckInTimersEnabled.Value;
			else
			{
				var autoEnable = await _departmentSettingsService.GetCheckInTimersAutoEnableForNewCallsAsync(effectiveDepartmentId);
				call.CheckInTimersEnabled = autoEnable;
			}

			if (!String.IsNullOrWhiteSpace(newCallInput.Type) && newCallInput.Type != "No Type")
			{
				var callTypes = await _callsService.GetCallTypesForDepartmentAsync(effectiveDepartmentId);
				var type = callTypes.FirstOrDefault(x => x.Type == newCallInput.Type);

				if (type != null)
				{
					call.Type = type.Type;
				}
			}

			// Once the call's type, priority and logged time are set: the triggers are matched against them.
			if (protocolRequests.Count > 0)
				call.Protocols = (await _protocolsService.PrepareCallProtocolsAsync(effectiveDepartmentId, call, protocolRequests, UserId, null, true, cancellationToken)).Attached;
			var users = await _departmentsService.GetAllUsersForDepartmentAsync(effectiveDepartmentId);
			call.Dispatches = new Collection<CallDispatch>();
			call.GroupDispatches = new List<CallDispatchGroup>();
			call.RoleDispatches = new List<CallDispatchRole>();
			call.UnitDispatches = new List<CallDispatchUnit>();

			// Everyone ("All Call") is only ever explicit: "0". A blank list, or one with no entries ("|"), names nobody
			// -- an informational call, or for a pending call no proposed recipients yet. Older clients that send a
			// blank list when nothing was picked used to page the whole department; they no longer do (2026-11-13). The
			// system key never pages everyone on its own, but a pending call pages nobody until a dispatcher sends it, so
			// "0" is honored there. A run card set to auto-dispatch still adds its resources below, whatever the list
			// names, as it does for a web New Call and an inbound e-mail or text call.
			if (DispatchListHelper.IsEveryone(newCallInput.DispatchList) && (!IsSystemApiKeyRequest || isPending))
			{
				foreach (var u in users)
				{
					var cd = new CallDispatch { UserId = u.UserId };

					call.Dispatches.Add(cd);
				}
			}
			else if (!string.IsNullOrWhiteSpace(newCallInput.DispatchList) && !DispatchListHelper.IsEveryone(newCallInput.DispatchList))
			{
				var dispatch = newCallInput.DispatchList.Split(char.Parse("|"));

				try
				{
					var usersToDispatch = dispatch.Where(x => x.StartsWith("P:")).Select(y => y.Replace("P:", ""));
					foreach (var user in usersToDispatch)
					{
						if (activeUsers.Any(x => x.UserId == user && x.IsDeleted == false && x.IsDisabled == false))
						{
							var cd = new CallDispatch { UserId = user };
							call.Dispatches.Add(cd);
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					var groupsToDispatch = DispatchListHelper.ResolveIds(dispatch,"G:",
						name => groups.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.DepartmentGroupId);
					foreach (var group in groupsToDispatch)
					{
						if (groups.Any(x => x.DepartmentGroupId == group))
						{
							var cd = new CallDispatchGroup { DepartmentGroupId = group };
							call.GroupDispatches.Add(cd);
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					var rolesToDispatch = DispatchListHelper.ResolveIds(dispatch,"R:",
						name => roles.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.PersonnelRoleId);
					foreach (var role in rolesToDispatch)
					{
						if (roles.Any(x => x.PersonnelRoleId == role))
						{
							var cd = new CallDispatchRole { RoleId = role };
							call.RoleDispatches.Add(cd);
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					var unitsToDispatch = DispatchListHelper.ResolveIds(dispatch,"U:",
						name => units.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.UnitId);
					foreach (var unit in unitsToDispatch)
					{
						if (units.Any(x => x.UnitId == unit))
						{
							var cdu = new CallDispatchUnit { UnitId = unit };
							call.UnitDispatches.Add(cdu);
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			var shouldDispatchNow = !isPending && (!call.DispatchOn.HasValue || call.DispatchOn.Value <= DateTime.UtcNow);

			// Call is in the past or is now, were dispatching now (at the end of this func)
			if (call.DispatchOn.HasValue && call.DispatchOn.Value <= DateTime.UtcNow)
				call.HasBeenDispatched = true;

			// Run card auto-dispatch: additively merge recommended resources before save
			// (only applies when the resolved auto-dispatch decision is on). Covers all
			// API-originated calls, including chatbot/MCP sources.
			DispatchRecommendationResult recommendationResult = null;
			if (shouldDispatchNow && await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, effectiveDepartmentId))
				recommendationResult = await _dispatchRecommendationService.EnrichCallForDispatchAsync(call, 1, true, newCallInput.RunCardOutcomeNodeKey, cancellationToken);

			// Per-unit response codes the dispatcher kept, changed or cleared (conditional run cards).
			if (!string.IsNullOrWhiteSpace(newCallInput.UnitResponseCodes))
				ResponseCodeSelections.ApplyAll(call.UnitDispatches, ResponseCodeSelections.Parse(newCallInput.UnitResponseCodes),
					await _departmentSettingsService.GetDispatchResponseCodesAsync(effectiveDepartmentId));

			// ADP write preflight (plan 3.3): refuse BEFORE inserting — attended callers need a
			// current grant; system-key/workload callers pass (broker encrypt-only lane).
			var writePreflight = await _protectedWriteService.PreflightWriteAsync(effectiveDepartmentId,
				ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
			if (!writePreflight.Success)
				return ProtectedWriteProblem(writePreflight);

			// Contacts plan Phase A (A5): API-created calls can link department contacts.
			var contactLinks = await BuildCallContactLinksAsync(effectiveDepartmentId, newCallInput.ContactId, newCallInput.AdditionalContactIds);
			if (contactLinks == null && Refuse(BadRequest("One or more contacts do not belong to this department."), out var contactsRefusal))
				return contactsRefusal;
			if (contactLinks != null && contactLinks.Any())
				call.Contacts = contactLinks;

			// Claimed only now, once the request is known to be valid, so a rejected request leaves nothing for its retry to trip on.
			var receipt = await _inboundEmailReceiptsService.ClaimApiRequestAsync(InboundEmailKinds.ApiCall, effectiveDepartmentId,
				idempotencyKey, cancellationToken);

			// A receipt store that cannot be read (receipt.StoreFailed) is NOT refused here, unlike SaveArchivedCall: this is a live call,
			// and holding its page until the caller retries (the relay's mail server may wait minutes) is worse than the second call a
			// retry during the outage could create (owner decision 2026-12-06, PR #598; the M0271 rule: a duplicate page is tolerable, a
			// blocked dispatch is not). The call is saved untracked, as before receipts existed.
			if (receipt.Outcome == InboundEmailClaimOutcomes.InProgress)
				return StatusCode(StatusCodes.Status409Conflict);

			if (receipt.Outcome == InboundEmailClaimOutcomes.AlreadyProcessed)
				return receipt.EntityId.HasValue ? SavedCallResult(result, receipt.EntityId.Value) : StatusCode(StatusCodes.Status409Conflict);

			// Read as a resume, but the claim is not one: the receipt was purged in between (a new request now), or the receipt store
			// failed at the claim (saved untracked below, fail open). Either way anything saved now is a new call, so the settings checks
			// spared above apply again.
			if (resumable && receipt.Outcome != InboundEmailClaimOutcomes.Resume)
			{
				if (settingsRefusal != null)
				{
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return settingsRefusal;
				}

				// Purged: the call the receipt named exists, so the retry is asked to come back, and is then checked from the start.
				if (receipt.Outcome == InboundEmailClaimOutcomes.Process)
				{
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return StatusCode(StatusCodes.Status409Conflict);
				}
			}

			// A retry of a request whose call was saved before a later step failed finishes that call: only the steps the
			// receipt still lists run again, so nobody gets a second Call Added event or page.
			var resuming = receipt.Outcome == InboundEmailClaimOutcomes.Resume;
			bool Pending(InboundEmailPendingSteps step) => !resuming || receipt.Has(step);

			// Whether a retry can resume this call: a resumed receipt is saved already; a new one is once MarkSavedAsync records it.
			var receiptSaved = resuming;

			if (!resuming && routePlanRefused)
			{
				// A new request: give the claim back so a corrected retry is not held up by it.
				await _inboundEmailReceiptsService.ReleaseAsync(receipt);
				return BadRequest("RoutePlanId is not an active route plan with a start and an end in this department.");
			}

			Call savedCall;
			List<CallProtocol> storedProtocols = new List<CallProtocol>();
			List<CallProtocol> insertedProtocols = new List<CallProtocol>();
			if (resuming)
			{
				savedCall = await _callsService.GetCallByIdAsync(receipt.EntityId.Value);

				// Gone, or closed by a dispatcher who found the half-finished call: there is nothing left to announce.
				if (savedCall == null || savedCall.DepartmentId != effectiveDepartmentId || savedCall.IsDeleted ||
					(savedCall.State != (int)CallStates.Active && savedCall.State != (int)CallStates.Pending))
				{
					await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);
					return SavedCallResult(result, receipt.EntityId.Value);
				}

				// Contact links too: the first save's cascade writes them after the dispatch rows, so the failure that left those out left
				// these out as well. Not the protocols: the cascade rewrites every protocol row the call carries in full, so one a dispatcher
				// removed since this read would come back active. They are read on their own, only the ones the call is still missing ride
				// the saves below, and a stored row the first attempt left in plaintext is enveloped column by column.
				savedCall = await _callsService.PopulateCallData(savedCall, true, false, false, true, true, true, false, false, true);
				storedProtocols = await _callsService.GetCallProtocolsByCallIdAsync(savedCall.CallId) ?? new List<CallProtocol>();
				savedCall.Protocols = new List<CallProtocol>();
			}
			else
			{
				try
				{
					savedCall = await _callsService.SaveCallAsync(call, cancellationToken);
				}
				catch
				{
					// The call row commits before its dispatch rows: keep an id a failure left behind so the retry finishes it, adding
					// the dispatch rows the failure never wrote before anyone is paged.
					if (call.CallId > 0)
						await _inboundEmailReceiptsService.MarkSavedAsync(receipt, call.CallId, SaveCallSteps | InboundEmailPendingSteps.DispatchRecords);

					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					throw;
				}

				receiptSaved = await _inboundEmailReceiptsService.MarkSavedAsync(receipt, savedCall.CallId, SaveCallSteps);
			}

			try
			{
				// The first attempt's call row committed and some of its dispatch rows did not: add the ones this request lists that the
				// call is still missing (matched by person, group, role and unit) before the statuses and the page below, so the call
				// records everyone it pages. The rows it has are left as they are. The protocols, contact links and linked-call
				// reference are written after the dispatch rows, so the same failure left them out too: they are added back the same way.
				if (resuming && receipt.Has(InboundEmailPendingSteps.DispatchRecords))
				{
					var addedRecords = AddMissingDispatchRecords(savedCall, call);
					var addedLinks = AddMissingContactsAndProtocols(savedCall, call, storedProtocols);
					var addedReferences = await SetMissingCallReferencesAsync(savedCall, call);
					if (addedRecords || addedLinks || addedReferences)
						savedCall = await _callsService.SaveCallAsync(savedCall, cancellationToken);

					// The missing protocols are inserted once, by the save above (its own ADP net envelopes them): they leave the call
					// now, so the protected re-save below does not carry them through the cascade again.
					insertedProtocols = TakeSavedProtocols(savedCall);

					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.DispatchRecords);
				}

				// One step for both records, so a retry of a finished request writes neither again.
				if (Pending(InboundEmailPendingSteps.RunCardActivation) && recommendationResult != null)
				{
					if (recommendationResult.MatchedRunCardId.HasValue && recommendationResult.AutoDispatch)
						await _dispatchRecommendationService.RecordActivationAsync(savedCall, recommendationResult, UserId, cancellationToken);
					else if (recommendationResult.Decision != null)
						// Conditional run cards without auto-dispatch: pin what the dispatcher reviewed (never throws).
						await _dispatchRecommendationService.RecordDecisionAsync(savedCall, recommendationResult, UserId, RunCardDecisionSources.SaveTime, cancellationToken);

					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.RunCardActivation);
				}

				if (Pending(InboundEmailPendingSteps.WeatherAlerts))
				{
					// Attach weather alerts as call notes if enabled
					await _weatherAlertService.AttachWeatherAlertsToCallAsync(savedCall, cancellationToken);
					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.WeatherAlerts);
				}

				// ADP two-phase write (plan 19.2): the identity pk is an AAD component, so encryption
				// runs after the insert assigned it, then the enveloped row is persisted. A failure here
				// leaves a LOGGED transient-plaintext row and fails the request (the next migration
				// sweep also envelopes it); downstream broadcast uses the enveloped call, which the
				// notification safe-projections turn into generic content. Already-enveloped fields are
				// skipped, so a retry finishing the call runs it again safely.
				var protectedWrite = await _protectedWriteService.PrepareCallWriteAsync(effectiveDepartmentId, savedCall,
					null, ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
				if (!protectedWrite.Success)
				{
					Logging.LogError($"ADP protected write failed AFTER insert for call {savedCall.CallId} in department {effectiveDepartmentId} ({protectedWrite.Reason}); transient plaintext row pending re-encryption.");
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return ProtectedWriteAfterSaveProblem(protectedWrite, savedCall.CallId, receiptSaved);
				}
				if (protectedWrite.IsProtected)
				{
					savedCall = await _callsService.SaveCallAsync(savedCall, cancellationToken);
					if (storedProtocols.Count > 0)
						await _callsService.ProtectStoredCallProtocolsAsync(savedCall.DepartmentId, storedProtocols, cancellationToken);
				}

				// Every save is done: a resumed call goes out with all of its protocols (the stored ones and the ones this request
				// added), as a first attempt's call does, so the page, the voice prompt and Call Added workflows keep the determinant.
				// Nothing saves the call after this point.
				if (resuming)
					savedCall.Protocols = ResumedProtocols(storedProtocols, insertedProtocols);

				//OutboundEventProvider handler = new OutboundEventProvider.CallAddedTopicHandler();
				//OutboundEventProvider..Handle(new CallAddedEvent() { DepartmentId = DepartmentId, Call = savedCall });
				// A pending call is not live yet: "added" (incident chat channel, Call Added workflows, the field apps'
				// lists) waits until it is dispatched. The update still refreshes dispatcher screens.
				// Sent, THEN checked off (SaveArchivedCall checks off first): on a live call a lost Call Added (workflows, incident chat
				// channel) is worse than a second one, so a receipt that cannot record the step does not hold the call or its page up. A
				// retry after a later failure may then send it again (owner decision 2026-12-06, PR #598).
				if (Pending(InboundEmailPendingSteps.CallAddedEvent))
				{
					if (isPending)
						_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = effectiveDepartmentId, Call = savedCall });
					else
						_eventAggregator.SendMessage<CallAddedEvent>(new CallAddedEvent() { DepartmentId = effectiveDepartmentId, Call = savedCall });

					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.CallAddedEvent);
				}

				if (Pending(InboundEmailPendingSteps.DispatchStatuses) &&
					shouldDispatchNow && ((call.GroupDispatches != null && call.GroupDispatches.Any()) || (call.UnitDispatches != null && call.UnitDispatches.Any())))
				{
					await _callDispatchStatusService.ApplyDispatchStatusesAsync(savedCall,
						call.GroupDispatches?.Select(x => x.DepartmentGroupId),
						call.UnitDispatches?.Select(x => x.UnitId),
						cancellationToken);
					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.DispatchStatuses);
				}

				if (Pending(InboundEmailPendingSteps.CallBroadcast) && shouldDispatchNow)
				{
					await QueueSavedCallBroadcastAsync(call, savedCall, cancellationToken);
					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.CallBroadcast);
				}

				// Save UDF field values if supplied (checked above, before the call was saved). The save checks them again against the
				// definition active now: one an administrator published in between can refuse them, and then nothing was written. Refused
				// values leave their step pending: the claim goes back and the answer names the saved call, so a retry with the same key
				// and corrected values finishes it instead of adding a second call. The call itself is saved and paged by then. A resumed
				// request that sends an empty list still runs the step, so the definition's required fields are checked rather than the
				// refused step being finished with nothing written.
				if (Pending(InboundEmailPendingSteps.CustomFieldValues) && (callUdfValues.Any() || (resuming && newCallInput.UdfValues != null)))
				{
					bool isDeptAdmin = IsSystemApiKeyRequest || ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
					var customFieldErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(effectiveDepartmentId, (int)UdfEntityType.Call,
						savedCall.CallId.ToString(), callUdfValues, UserId, isDeptAdmin, IsCallerGroupAdmin(), cancellationToken);

					if (customFieldErrors != null && customFieldErrors.Count > 0)
					{
						await _inboundEmailReceiptsService.ReleaseAsync(receipt);
						return SavedCallUnfinishedProblem(savedCall.CallId, "custom_fields_refused",
							"The call was saved, but its custom field values were refused.", StatusCodes.Status409Conflict,
							"The department's custom fields changed while the call was saved: " +
								string.Join(" ", customFieldErrors.SelectMany(x => x.Value ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x))),
							receiptSaved);
					}

					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.CustomFieldValues);
				}

				// With the call's id, so a receipt that could not record the save still answers a retry with this call.
				await _inboundEmailReceiptsService.MarkCompletedAsync(receipt, savedCall.CallId);
			}
			catch
			{
				await _inboundEmailReceiptsService.ReleaseAsync(receipt);
				throw;
			}

			return SavedCallResult(result, savedCall.CallId);
		}

		private ActionResult<SaveCallResult> SavedCallResult(SaveCallResult result, int callId)
		{
			result.Id = callId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Created;

			ResponseHelper.PopulateV4ResponseData(result);

			return CreatedAtAction("GetCall", new { callId = result.Id }, result);
		}

		/// <summary>Queues the new call's broadcast to everyone it was dispatched to.</summary>
		private async Task QueueSavedCallBroadcastAsync(Call call, Call savedCall, CancellationToken cancellationToken)
		{
			var profiles = new List<string>();

			if (call.Dispatches != null && call.Dispatches.Any())
			{
				profiles.AddRange(call.Dispatches.Select(x => x.UserId).ToList());
			}

			if (call.GroupDispatches != null && call.GroupDispatches.Any())
			{
				foreach (var groupDispatch in call.GroupDispatches)
				{
					var group = await _departmentGroupsService.GetGroupByIdAsync(groupDispatch.DepartmentGroupId);

					if (group != null && group.Members != null)
					{
						profiles.AddRange(group.Members.Select(x => x.UserId));
					}
				}
			}

			if (call.RoleDispatches != null && call.RoleDispatches.Any())
			{
				foreach (var roleDispatch in call.RoleDispatches)
				{
					var members = await _personnelRolesService.GetAllMembersOfRoleAsync(roleDispatch.RoleId);

					if (members != null)
					{
						profiles.AddRange(members.Select(x => x.UserId).ToList());
					}
				}
			}

			var cqi = new CallQueueItem();
			cqi.Call = savedCall;

			if (profiles.Any())
				cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(profiles);

			await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);
		}

		/// <summary>
		/// Adds an archived call: one that already happened and was closed, entered after the fact (for example from a paper
		/// log), as the web app's Add Archived Call does. The call is saved closed with the times given. Its dispatch list is
		/// recorded on the call only: nobody is notified, no dispatch statuses are set and no run card is activated. Send an
		/// <c>Idempotency-Key</c> header (or the body's IdempotencyKey) and a retried request returns the first call instead of
		/// adding a second one.
		/// </summary>
		/// <param name="input">The archived call</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>OK with the new call's id; Bad Request when the call is not valid; Conflict while the same request is still being handled</returns>
		[HttpPost("SaveArchivedCall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		[Authorize(Policy = ResgridResources.Call_Create)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsCreate)]
		public async Task<ActionResult<SaveCallResult>> SaveArchivedCall([FromBody] NewArchivedCallInput input, CancellationToken cancellationToken)
		{
			var result = new SaveCallResult();
			var departmentId = DepartmentId;

			if (!IsSystemApiKeyRequest)
			{
				var canDoOperation = await _authorizationService.CanUserCreateCallAsync(UserId, departmentId);
				if (!canDoOperation)
					return Unauthorized();
			}

			if (input == null || !ModelState.IsValid)
				return BadRequest();

			// A retry of a request that already saved its archived call gets that call back before anything is checked again: the
			// department's field policy or custom fields may have changed since, and refusing the retry would not undo the save.
			var idempotencyKey = ResolveIdempotencyKey(Request, input.IdempotencyKey);
			var earlier = await _inboundEmailReceiptsService.FindSavedApiRequestAsync(InboundEmailKinds.ApiArchivedCall, departmentId,
				idempotencyKey, cancellationToken);
			if (earlier?.State == (int)InboundEmailReceiptStates.Completed)
				return SavedArchivedCallResult(result, earlier.EntityId.Value);

			// One that saved its call and stopped part way is resumed after the claim below, as on SaveCall: the department's
			// settings (field policy, custom fields, POIs, linked call, contacts) are not held against it again. The request's own
			// shape (state, times, subject identifiers) still is: it has not changed since the save.
			var resumable = earlier?.State == (int)InboundEmailReceiptStates.Saved;
			if (input.RecalculateCallNumbers && !resumable)
				return StatusCode(StatusCodes.Status403Forbidden, "Historical call renumbering is managed through Department Call Settings.");


			// Only a closing state: an archived call is over, so 0 (Active) would put it in front of the crews and 8 (Pending)
			// in the dispatch queue.
			if (input.State < (int)CallStates.Closed || input.State > (int)CallStates.FalseAlarm)
				return BadRequest("State must be a closed call state (1-7).");

			// The times are the point of an archived call. A missing LoggedOnUtc binds to DateTime.MinValue, below the SQL
			// Server datetime floor; a little clock skew between the client and the server is allowed for "now".
			var sqlMinDate = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			var latestAllowed = DateTime.UtcNow.AddMinutes(5);
			var loggedOnUtc = AsUtc(input.LoggedOnUtc);

			if (loggedOnUtc < sqlMinDate)
				return BadRequest("LoggedOnUtc is required and must be a valid date (on or after 1753-01-01).");

			if (loggedOnUtc > latestAllowed)
				return BadRequest("LoggedOnUtc cannot be in the future.");

			DateTime closedOnUtc;
			if (input.ClosedOnUtc.HasValue)
			{
				closedOnUtc = AsUtc(input.ClosedOnUtc.Value);

				if (closedOnUtc < loggedOnUtc)
					return BadRequest("ClosedOnUtc cannot be before LoggedOnUtc.");

				if (closedOnUtc > latestAllowed)
					return BadRequest("ClosedOnUtc cannot be in the future.");
			}
			else
			{
				// Closed now, as the web form does (never before a LoggedOnUtc inside the clock skew allowance).
				var now = DateTime.UtcNow;
				closedOnUtc = loggedOnUtc > now ? loggedOnUtc : now;
			}

			var destinationPoi = await GetValidatedDestinationPoiAsync(input.DestinationPoiId, departmentId);

			if (!resumable && input.DestinationPoiId.HasValue && input.DestinationPoiId.Value > 0 && destinationPoi == null)
				return BadRequest("DestinationPoiId is not a destination in this department.");

			// As on SaveCall (M0322): a location POI of another department is refused, like an unknown destination POI.
			Poi locationPoi = null;
			if (input.LocationPoiId.HasValue && input.LocationPoiId.Value > 0)
			{
				locationPoi = await _callRoutesService.GetLocationPoiAsync(departmentId, input.LocationPoiId.Value);
				if (!resumable && locationPoi == null)
					return BadRequest("LocationPoiId is not a POI in this department.");
			}

			var freeDestinationGeolocation = destinationPoi == null ? CallLocations.NormalizePoint(input.DestinationGeolocation) : null;
			var freeDestinationAddress = destinationPoi == null && !string.IsNullOrWhiteSpace(input.DestinationAddress) ? input.DestinationAddress.Trim() : null;

			// Resolved before the policy check, so an id from another department cannot satisfy a linked-call requirement.
			Call linkedCall = null;
			if (!string.IsNullOrWhiteSpace(input.LinkedCallId))
			{
				if (!int.TryParse(input.LinkedCallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int linkedCallId))
				{
					if (!resumable)
						return BadRequest("LinkedCallId is not a call id.");
				}
				else
				{
					linkedCall = await _callsService.GetCallByIdAsync(linkedCallId);

					if (linkedCall == null || linkedCall.DepartmentId != departmentId)
					{
						if (!resumable)
							return BadRequest("LinkedCallId is not a call in this department.");

						linkedCall = null;
					}
				}
			}

			// The server decides which of the sent protocols go on the call, as on SaveCall and the web form: this department's,
			// enabled, matched against the archived call's own type, priority and logged time. Ids it refuses are dropped.
			var protocolRequests = ProtocolRequests(input.ProtocolIds, null);
			var protocolsWillAttach = protocolRequests.Count > 0 && ((await _protocolsService.PrepareCallProtocolsAsync(departmentId,
				new Call { DepartmentId = departmentId, Priority = input.Priority, Type = input.Type, LoggedOn = loggedOnUtc },
				protocolRequests, UserId, null, false))?.Attached?.Count ?? 0) > 0;

			// The department's new-call field policy covers archived calls too, as on the web form. One has already happened,
			// so it has no dispatch time to require, and this endpoint takes no indoor location or map page. As on SaveCall, a
			// client that never sends the primary contact, the protocols or the linked call has no picker for them.
			var fieldPolicy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(departmentId);
			var fieldValues = new NewCallFieldValues
			{
				Note = input.Note,
				Address = input.Address,
				Geolocation = input.Geolocation,
				What3Words = input.What3Words,
				ContactName = input.ContactName,
				ContactInfo = input.ContactInfo,
				ExternalId = input.ExternalId,
				IncidentId = input.IncidentId,
				ReferenceId = input.ReferenceId,
				PrimaryContactId = input.ContactId,
				DestinationPoiId = input.DestinationPoiId,
				DestinationAddress = freeDestinationAddress,
				DestinationGeolocation = freeDestinationGeolocation,
				DestinationW3W = destinationPoi == null ? input.DestinationWhat3Words : null,
				HasProtocols = protocolsWillAttach,
				HasLinkedCall = linkedCall != null,
				HasDispatchList = DispatchListHelper.HasEntries(input.DispatchList),
				IsPending = false
			}.Unsupported(NewCallFieldKeys.DispatchOn, NewCallFieldKeys.IndoorLocation, NewCallFieldKeys.MapPage);

			if (input.ContactId == null)
				fieldValues.Unsupported(NewCallFieldKeys.PrimaryContact);

			if (input.ProtocolIds == null)
				fieldValues.Unsupported(NewCallFieldKeys.Protocols);

			if (input.LinkedCallId == null)
				fieldValues.Unsupported(NewCallFieldKeys.LinkedCall);

			var fieldViolations = NewCallFieldPolicyValidator.Validate(fieldPolicy, fieldValues);

			if (!resumable && fieldViolations.Count > 0)
				return BadRequest(NewCallFieldPolicyValidator.DescribeViolations(fieldViolations));

			var subjectIdentifierErrors = CallSubjectIdentifiers.Validate(input.SubjectIdentifiers);
			if (subjectIdentifierErrors.Count > 0)
				return BadRequest(string.Join("; ", subjectIdentifierErrors));

			// As on SaveCall: custom field values are checked before anything is saved, and only when the client sends them
			// (and not on a resume, whose custom-field step answers for its values).
			var callUdfValues = ToCallUdfValues(input.UdfValues);
			if (!resumable && input.UdfValues != null)
			{
				var customFieldProblem = await ValidateCallCustomFieldsAsync(departmentId, callUdfValues,
					IsSystemApiKeyRequest || ClaimsAuthorizationHelper.IsUserDepartmentAdmin());
				if (customFieldProblem != null)
					return BadRequest(customFieldProblem);
			}

			var call = new Call
			{
				DepartmentId = departmentId,
				ReportingUserId = UserId,
				Priority = input.Priority,
				Name = input.Name,
				NatureOfCall = input.Nature,
				CallSource = (int)CallSources.User,
				LoggedOn = loggedOnUtc,
				State = input.State,
				ClosedByUserId = UserId,
				ClosedOn = closedOnUtc
			};

			// Plaintext here; the protected-write pass below envelopes these with the call's other cataloged fields.
			if (!string.IsNullOrWhiteSpace(input.ClosedNotes))
				call.CompletedNotes = input.ClosedNotes;

			call.SubjectIdentifiers = CallSubjectIdentifiers.Serialize(input.SubjectIdentifiers);
			call.Part2ConsentOnFile = input.Part2ConsentOnFile ?? false;

			if (!string.IsNullOrWhiteSpace(input.ContactName))
				call.ContactName = input.ContactName;

			if (!string.IsNullOrWhiteSpace(input.ContactInfo))
				call.ContactNumber = input.ContactInfo;

			if (!string.IsNullOrWhiteSpace(input.ExternalId))
				call.ExternalIdentifier = input.ExternalId;

			if (!string.IsNullOrWhiteSpace(input.IncidentId))
				call.IncidentNumber = input.IncidentId;

			if (!string.IsNullOrWhiteSpace(input.ReferenceId))
				call.ReferenceNumber = input.ReferenceId;

			if (!string.IsNullOrWhiteSpace(input.Address))
				call.Address = input.Address;

			call.DestinationPoiId = destinationPoi?.PoiId;
			call.LocationPoiId = locationPoi?.PoiId;

			if (destinationPoi == null)
			{
				call.DestinationAddress = freeDestinationAddress;
				call.DestinationGeoLocationData = freeDestinationGeolocation;
				call.DestinationW3W = string.IsNullOrWhiteSpace(input.DestinationWhat3Words) ? null : input.DestinationWhat3Words.Trim();
			}

			if (!string.IsNullOrWhiteSpace(input.What3Words))
				call.W3W = input.What3Words;

			if (linkedCall != null)
				call.References = new List<CallReference> { new CallReference { TargetCallId = linkedCall.CallId, AddedOn = DateTime.UtcNow, AddedByUserId = UserId } };

			if (!string.IsNullOrWhiteSpace(input.Note))
				call.Notes = input.Note;

			// Located as SaveCall does: a usable pin, else the address, else the What3Words. Clients with no position send
			// "," (or 0,0), which is not a pin.
			if (GeoMath.ParseLatLonString(input.Geolocation) != null)
				call.GeoLocationData = input.Geolocation;

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.Address))
				call.GeoLocationData = await _geoLocationProvider.GetLatLonFromAddress(call.Address);

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.W3W))
			{
				var coords = await _geoLocationProvider.GetCoordinatesFromW3WAsync(call.W3W);

				if (coords != null)
				{
					call.GeoLocationData = $"{coords.Latitude},{coords.Longitude}";
				}
			}

			// A pin with no address gets the place's approximate address, as on the web form.
			var location = GeoMath.ParseLatLonString(call.GeoLocationData);
			if (location != null && string.IsNullOrWhiteSpace(call.Address))
			{
				try
				{
					call.Address = await _geoLocationProvider.GetAproxAddressFromLatLong(location.Value.Latitude, location.Value.Longitude);
				}
				catch { /* If No addy, no addy */ }
			}

			if (!String.IsNullOrWhiteSpace(input.Type) && input.Type != "No Type")
			{
				var callTypes = await _callsService.GetCallTypesForDepartmentAsync(departmentId);
				var type = callTypes?.FirstOrDefault(x => x.Type == input.Type);

				if (type != null)
				{
					call.Type = type.Type;
				}
			}

			// Once the call's type, priority and logged time are set: the triggers are matched against them.
			if (protocolRequests.Count > 0)
				call.Protocols = (await _protocolsService.PrepareCallProtocolsAsync(departmentId, call, protocolRequests, UserId, null, true, cancellationToken))?.Attached;

			// Record only: who was sent is kept on the call, but an archived call is over, so nobody is paged, no dispatch
			// statuses are set and no run card is activated. "0" records everyone; empty records nobody, as on the web form.
			call.Dispatches = new Collection<CallDispatch>();
			call.GroupDispatches = new List<CallDispatchGroup>();
			call.RoleDispatches = new List<CallDispatchRole>();
			call.UnitDispatches = new List<CallDispatchUnit>();

			if (DispatchListHelper.HasEntries(input.DispatchList))
			{
				await ReplaceDispatchListAsync(call, input.DispatchList);

				// The policy check above counted the list as sent; entries that name nobody (an unknown unit, a group of another
				// department, everyone on an empty roster) are dropped by now. A department that requires a dispatch list is held to the
				// recipients that remain, not to the text sent.
				if (!resumable && !call.Dispatches.Any() && !call.GroupDispatches.Any() && !call.RoleDispatches.Any() && !call.UnitDispatches.Any())
				{
					fieldValues.HasDispatchList = false;
					var recipientViolations = NewCallFieldPolicyValidator.Validate(fieldPolicy, fieldValues);
					if (recipientViolations.Count > 0)
						return BadRequest(NewCallFieldPolicyValidator.DescribeViolations(recipientViolations));
				}
			}

			// ADP write preflight (plan 3.3): refuse BEFORE inserting — attended callers need a
			// current grant; system-key/workload callers pass (broker encrypt-only lane).
			var writePreflight = await _protectedWriteService.PreflightWriteAsync(departmentId,
				ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
			if (!writePreflight.Success)
				return ProtectedWriteProblem(writePreflight);

			var contactLinks = await BuildCallContactLinksAsync(departmentId, input.ContactId, input.AdditionalContactIds);
			if (contactLinks == null && !resumable)
				return BadRequest("One or more contacts do not belong to this department.");
			if (contactLinks != null && contactLinks.Any())
				call.Contacts = contactLinks;

			// As on SaveCall: claimed only now, once the request is known to be valid, so a rejected request leaves nothing for
			// its retry to trip on. A repeat returns the first call instead of adding a second one.
			var receipt = await _inboundEmailReceiptsService.ClaimApiRequestAsync(InboundEmailKinds.ApiArchivedCall, departmentId,
				idempotencyKey, cancellationToken);

			// A key was sent but the receipt store could not be read: this may be the retry of a call already saved, so nothing is
			// saved now and the caller is asked to send it again (the email intake fails open here; an archived call is not urgent).
			if (receipt.StoreFailed)
			{
				SetRetryAfter();
				return Problem(type: "receipt_store_unavailable", statusCode: StatusCodes.Status503ServiceUnavailable,
					title: "The request could not be checked against earlier attempts; nothing was saved. Send it again shortly with the same Idempotency-Key.");
			}

			if (receipt.Outcome == InboundEmailClaimOutcomes.InProgress)
				return StatusCode(StatusCodes.Status409Conflict);

			if (receipt.Outcome == InboundEmailClaimOutcomes.AlreadyProcessed)
				return receipt.EntityId.HasValue ? SavedArchivedCallResult(result, receipt.EntityId.Value) : StatusCode(StatusCodes.Status409Conflict);

			// Read as a resume, but the receipt is no longer one (purged in between): the settings checks above were skipped, so it
			// is not saved as a new call. The retry is checked from the start.
			if (resumable && receipt.Outcome != InboundEmailClaimOutcomes.Resume)
			{
				await _inboundEmailReceiptsService.ReleaseAsync(receipt);
				return StatusCode(StatusCodes.Status409Conflict);
			}

			// A retry of a request whose call was saved before a later step failed finishes that call: only the steps the
			// receipt still lists run again, so nobody gets a second Call Added event.
			var resuming = receipt.Outcome == InboundEmailClaimOutcomes.Resume;
			bool Pending(InboundEmailPendingSteps step) => !resuming || receipt.Has(step);

			// Whether a retry can resume this call: a resumed receipt is saved already; a new one is once MarkSavedAsync records it.
			var receiptSaved = resuming;

			Call savedCall;
			List<CallProtocol> storedProtocols = new List<CallProtocol>();
			List<CallProtocol> insertedProtocols = new List<CallProtocol>();
			if (resuming)
			{
				savedCall = await _callsService.GetCallByIdAsync(receipt.EntityId.Value);

				// Gone since: there is nothing left to announce.
				if (savedCall == null || savedCall.DepartmentId != departmentId || savedCall.IsDeleted)
				{
					await _inboundEmailReceiptsService.MarkCompletedAsync(receipt);
					return SavedArchivedCallResult(result, receipt.EntityId.Value);
				}

				// Contact links too: the first save's cascade writes them after the dispatch rows, so the failure that left those out left
				// these out as well. Not the protocols: the cascade rewrites every protocol row the call carries in full, so one a dispatcher
				// removed since this read would come back active. They are read on their own, only the ones the call is still missing ride
				// the saves below, and a stored row the first attempt left in plaintext is enveloped column by column.
				savedCall = await _callsService.PopulateCallData(savedCall, true, false, false, true, true, true, false, false, true);
				storedProtocols = await _callsService.GetCallProtocolsByCallIdAsync(savedCall.CallId) ?? new List<CallProtocol>();
				savedCall.Protocols = new List<CallProtocol>();
			}
			else
			{
				try
				{
					savedCall = await _callsService.SaveCallAsync(call, cancellationToken);
				}
				catch
				{
					// The call row commits before its dispatch rows: keep an id a failure left behind so the retry finishes it, adding
					// the dispatch record rows the failure never wrote.
					if (call.CallId > 0)
						await _inboundEmailReceiptsService.MarkSavedAsync(receipt, call.CallId, SaveArchivedCallSteps | InboundEmailPendingSteps.DispatchRecords);

					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					throw;
				}

				receiptSaved = await _inboundEmailReceiptsService.MarkSavedAsync(receipt, savedCall.CallId, SaveArchivedCallSteps);
			}

			try
			{
				// The first attempt's call row committed and some of its dispatch record rows did not: add the ones this request lists
				// that the call is still missing (matched by person, group, role and unit), as a record only. Nobody is paged.
				if (resuming && receipt.Has(InboundEmailPendingSteps.DispatchRecords))
				{
					// The protocols, contact links and linked-call reference are written after the dispatch rows, so the same failure left
					// them out too.
					var addedRecords = AddMissingDispatchRecords(savedCall, call);
					var addedLinks = AddMissingContactsAndProtocols(savedCall, call, storedProtocols);
					var addedReferences = await SetMissingCallReferencesAsync(savedCall, call);
					if (addedRecords || addedLinks || addedReferences)
						savedCall = await _callsService.SaveCallAsync(savedCall, cancellationToken);

					// The missing protocols are inserted once, by the save above (its own ADP net envelopes them): they leave the call
					// now, so the protected re-save below does not carry them through the cascade again.
					insertedProtocols = TakeSavedProtocols(savedCall);

					await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.DispatchRecords);
				}

				// ADP two-phase write (plan 19.2), as on SaveCall: the identity pk is an AAD component, so the cataloged fields
				// (the closing notes among them) are enveloped after the insert assigned it, then the enveloped row is persisted.
				// Already-enveloped fields are skipped, so a retry finishing the call runs it again safely.
				var protectedWrite = await _protectedWriteService.PrepareCallWriteAsync(departmentId, savedCall,
					null, ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
				if (!protectedWrite.Success)
				{
					Logging.LogError($"ADP protected write failed AFTER insert for archived call {savedCall.CallId} in department {departmentId} ({protectedWrite.Reason}); transient plaintext row pending re-encryption.");
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return ProtectedWriteAfterSaveProblem(protectedWrite, savedCall.CallId, receiptSaved);
				}
				if (protectedWrite.IsProtected)
				{
					savedCall = await _callsService.SaveCallAsync(savedCall, cancellationToken);
					if (storedProtocols.Count > 0)
						await _callsService.ProtectStoredCallProtocolsAsync(savedCall.DepartmentId, storedProtocols, cancellationToken);
				}

				// Every save is done: a resumed call goes out with all of its protocols (the stored ones and the ones this request
				// added), as a first attempt's call does, so the page, the voice prompt and Call Added workflows keep the determinant.
				// Nothing saves the call after this point.
				if (resuming)
					savedCall.Protocols = ResumedProtocols(storedProtocols, insertedProtocols);

				// Call Added still goes out, as on the web form. Checked off BEFORE it is sent: once it has gone, no retry may send it
				// again, and a step already recorded cannot be. A saved receipt that cannot record it (the store failing) gives the claim
				// back and asks for the retry, which resumes and sends it once. A request with no key, or whose receipt never reached
				// Saved, has nothing a retry could resume, so it sends at once.
				if (Pending(InboundEmailPendingSteps.CallAddedEvent))
				{
					if (receiptSaved && !await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.CallAddedEvent))
					{
						await _inboundEmailReceiptsService.ReleaseAsync(receipt);
						return SavedCallUnfinishedProblem(savedCall.CallId, "receipt_store_unavailable",
							"The call was saved but could not be finished.", StatusCodes.Status503ServiceUnavailable);
					}

					// Marked archived on the event itself, not only by the call's state: a retry that finishes this call after someone
					// reopened it must still not start Call Added workflows.
					_eventAggregator.SendMessage<CallAddedEvent>(new CallAddedEvent() { DepartmentId = departmentId, Call = savedCall, IsArchived = true });
				}

				// Save UDF field values if supplied (checked above, before the call was saved). The save checks them again against the
				// definition active now: one an administrator published in between can refuse them, and then nothing was written. A
				// resumed request that sends an empty list still runs the step, so required fields are checked, not skipped.
				Dictionary<string, List<string>> customFieldErrors = null;
				if (Pending(InboundEmailPendingSteps.CustomFieldValues) && (callUdfValues.Any() || (resuming && input.UdfValues != null)))
				{
					bool isDeptAdmin = IsSystemApiKeyRequest || ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
					customFieldErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(departmentId, (int)UdfEntityType.Call, savedCall.CallId.ToString(),
						callUdfValues, UserId, isDeptAdmin, IsCallerGroupAdmin(), cancellationToken);

					if (customFieldErrors == null || customFieldErrors.Count == 0)
						await _inboundEmailReceiptsService.CompleteStepAsync(receipt, InboundEmailPendingSteps.CustomFieldValues);
				}

				// Refused custom fields leave their step pending: the claim goes back and the answer names the saved call, so a retry with
				// the same key and corrected values finishes it instead of adding a second call.
				if (customFieldErrors != null && customFieldErrors.Count > 0)
				{
					await _inboundEmailReceiptsService.ReleaseAsync(receipt);
					return SavedCallUnfinishedProblem(savedCall.CallId, "custom_fields_refused",
						"The call was saved, but its custom field values were refused.", StatusCodes.Status409Conflict,
						"The department's custom fields changed while the call was saved: " +
							string.Join(" ", customFieldErrors.SelectMany(x => x.Value ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x))),
						receiptSaved);
				}

				// With the call's id, so a receipt that could not record the save still answers a retry with this call.
				await _inboundEmailReceiptsService.MarkCompletedAsync(receipt, savedCall.CallId);
			}
			catch
			{
				await _inboundEmailReceiptsService.ReleaseAsync(receipt);
				throw;
			}

			return SavedArchivedCallResult(result, savedCall.CallId);
		}

		private ActionResult<SaveCallResult> SavedArchivedCallResult(SaveCallResult result, int callId)
		{
			result.Id = callId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Sets <paramref name="saved"/>'s references to the linked-call references of <paramref name="requested"/> it does not have yet
		/// (matched by the linked call), so saving it inserts only those; the stored ones are left as they are. True when any is missing.
		/// </summary>
		private async Task<bool> SetMissingCallReferencesAsync(Call saved, Call requested)
		{
			if (requested.References == null || !requested.References.Any())
				return false;

			var stored = (await _callsService.PopulateCallData(new Call { CallId = saved.CallId, DepartmentId = saved.DepartmentId },
				false, false, false, false, false, false, false, true, false))?.References ?? new List<CallReference>();

			var missing = requested.References.Where(r => !stored.Any(x => x.TargetCallId == r.TargetCallId)).ToList();
			if (missing.Count == 0)
				return false;

			saved.References = missing;
			return true;
		}

		/// <summary>
		/// The protocols a resumed save just inserted, taken off the call: they are stored now, so a later save of the call does not
		/// rewrite them through its cascade. <see cref="ResumedProtocols"/> gives the call its whole set back once every save is done.
		/// </summary>
		internal static List<CallProtocol> TakeSavedProtocols(Call saved)
		{
			var taken = (saved?.Protocols ?? Enumerable.Empty<CallProtocol>()).Where(x => x != null).ToList();
			if (saved != null)
				saved.Protocols = new List<CallProtocol>();

			return taken;
		}

		/// <summary>A resumed call's protocols once every save is done: the stored rows plus the ones the resume inserted.</summary>
		internal static List<CallProtocol> ResumedProtocols(IEnumerable<CallProtocol> storedProtocols, IEnumerable<CallProtocol> insertedProtocols) =>
			(storedProtocols ?? Enumerable.Empty<CallProtocol>()).Concat(insertedProtocols ?? Enumerable.Empty<CallProtocol>())
				.Where(x => x != null).Distinct().ToList();

		/// <summary>
		/// Adds to <paramref name="saved"/> (its contacts loaded) the contact links and protocols of <paramref name="requested"/> it does
		/// not have yet: the save's cascade writes them after the dispatch rows, so a failure that left dispatch rows out left these out
		/// too. Contacts match by contact and kind, protocols by protocol against <paramref name="storedProtocols"/> (a removed one counts as
		/// there, so a dispatcher's removal stands); the requested primary contact is added only when the call has no primary yet. Only
		/// the new protocol rows go on the call, never the stored ones, so the save's cascade inserts them and rewrites nothing a dispatcher
		/// changed since; that save's protected write covers them. True when any was added.
		/// </summary>
		internal static bool AddMissingContactsAndProtocols(Call saved, Call requested, IEnumerable<CallProtocol> storedProtocols)
		{
			var added = false;

			saved.Contacts ??= new List<CallContact>();
			foreach (var contact in requested.Contacts ?? Enumerable.Empty<CallContact>())
			{
				// One primary per call: a primary the call already holds (including one a dispatcher set since) is kept, so the
				// request's primary is added only to a call that has none.
				if (contact.CallContactType == 0 && saved.Contacts.Any(x => x.CallContactType == 0))
					continue;

				if (!saved.Contacts.Any(x => string.Equals(x.ContactId, contact.ContactId, StringComparison.OrdinalIgnoreCase) && x.CallContactType == contact.CallContactType))
				{
					saved.Contacts.Add(contact);
					added = true;
				}
			}

			saved.Protocols ??= new List<CallProtocol>();
			var stored = (storedProtocols ?? Enumerable.Empty<CallProtocol>()).Where(x => x != null).ToList();
			foreach (var protocol in requested.Protocols ?? Enumerable.Empty<CallProtocol>())
			{
				if (!stored.Any(x => x.DispatchProtocolId == protocol.DispatchProtocolId) &&
					!saved.Protocols.Any(x => x.DispatchProtocolId == protocol.DispatchProtocolId))
				{
					saved.Protocols.Add(protocol);
					added = true;
				}
			}

			return added;
		}

		/// <summary>
		/// Adds to <paramref name="saved"/> (its dispatch collections loaded) the dispatch record rows of <paramref name="requested"/> it
		/// does not have yet, matched by person, group, role and unit; the rows it has are left as they are. The new rows are unsaved (id
		/// 0), so saving the call inserts them. True when any was added.
		/// </summary>
		internal static bool AddMissingDispatchRecords(Call saved, Call requested)
		{
			var added = false;

			saved.Dispatches ??= new List<CallDispatch>();
			foreach (var dispatch in requested.Dispatches ?? Enumerable.Empty<CallDispatch>())
			{
				if (!saved.Dispatches.Any(x => string.Equals(x.UserId, dispatch.UserId, StringComparison.OrdinalIgnoreCase)))
				{
					saved.Dispatches.Add(dispatch);
					added = true;
				}
			}

			saved.GroupDispatches ??= new List<CallDispatchGroup>();
			foreach (var dispatch in requested.GroupDispatches ?? Enumerable.Empty<CallDispatchGroup>())
			{
				if (!saved.GroupDispatches.Any(x => x.DepartmentGroupId == dispatch.DepartmentGroupId))
				{
					saved.GroupDispatches.Add(dispatch);
					added = true;
				}
			}

			saved.RoleDispatches ??= new List<CallDispatchRole>();
			foreach (var dispatch in requested.RoleDispatches ?? Enumerable.Empty<CallDispatchRole>())
			{
				if (!saved.RoleDispatches.Any(x => x.RoleId == dispatch.RoleId))
				{
					saved.RoleDispatches.Add(dispatch);
					added = true;
				}
			}

			saved.UnitDispatches ??= new List<CallDispatchUnit>();
			foreach (var dispatch in requested.UnitDispatches ?? Enumerable.Empty<CallDispatchUnit>())
			{
				if (!saved.UnitDispatches.Any(x => x.UnitId == dispatch.UnitId))
				{
					saved.UnitDispatches.Add(dispatch);
					added = true;
				}
			}

			return added;
		}

		/// <summary>
		/// A request time documented as UTC: a zone-less value is taken as UTC, and one the JSON reader turned into server
		/// local time (it carried an offset) is converted back.
		/// </summary>
		private static DateTime AsUtc(DateTime value)
		{
			return value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
		}

		/// <summary>
		/// Updates an existing Active Call in the Resgrid system
		/// </summary>
		/// <param name="editCallInput">Data to updated the call</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>OK status code if successful</returns>
		[HttpPut("EditCall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsUpdate)]
		public async Task<ActionResult<EditCallResult>> EditCall([FromBody] EditCallInput editCallInput, CancellationToken cancellationToken)
		{
			var result = new EditCallResult();

			if (editCallInput == null || !ModelState.IsValid ||
				!int.TryParse(editCallInput.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int callId))
				return BadRequest();

			var canDoOperation = await CanViewOrEditCallAsync(callId, edit: true);

			if (!canDoOperation)
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// A pending call can be edited before it is dispatched; nobody is notified of those edits.
			var isPending = call.State == (int)CallStates.Pending;

			if (call.State != (int)CallStates.Active && !isPending)
				return BadRequest();

			// The new-call field policy applies to edits too: a field the department hides is not on the client's edit
			// form, so a blank value for it keeps what is stored, and the call must still have every required field after
			// the edit.
			var fieldPolicy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(DepartmentId) ?? new NewCallFieldPolicy();

			var activeUsers = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId);
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);
			var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			var destinationPoi = await GetValidatedDestinationPoiAsync(editCallInput.DestinationPoiId);

			if (editCallInput.DestinationPoiId.HasValue && editCallInput.DestinationPoiId.Value > 0 && destinationPoi == null)
				return BadRequest();

			// M0322: null keeps the stored location POI / route (older clients never send them), 0 or "" clears.
			Poi editLocationPoi = null;
			if (editCallInput.LocationPoiId.HasValue && editCallInput.LocationPoiId.Value > 0)
			{
				editLocationPoi = await _callRoutesService.GetLocationPoiAsync(DepartmentId, editCallInput.LocationPoiId.Value);
				if (editLocationPoi == null)
					return BadRequest("LocationPoiId is not a POI in this department.");
			}

			CallRoutePlan editRoutePlan = null;
			var routeChanged = editCallInput.RoutePlanId != null && !string.Equals(editCallInput.RoutePlanId.Trim(), call.RoutePlanId ?? "", StringComparison.OrdinalIgnoreCase);
			if (routeChanged && !string.IsNullOrWhiteSpace(editCallInput.RoutePlanId))
			{
				editRoutePlan = await _callRoutesService.GetEligibleRoutePlanAsync(DepartmentId, editCallInput.RoutePlanId);
				if (editRoutePlan == null)
					return BadRequest("RoutePlanId is not an active route plan with a start and an end in this department.");
			}

			// ADP: snapshot the stored cataloged values BEFORE the input overwrites them, so a
			// round-tripped REDACTED sentinel restores the stored envelope instead of persisting
			// the literal placeholder.
			var storedCatalogedValues = Resgrid.Services.ProtectedReadService.SnapshotCatalogedCallFields(call);

			call.Priority = editCallInput.Priority;
			call.Name = editCallInput.Name;
			call.NatureOfCall = editCallInput.Nature;

			if (!string.IsNullOrWhiteSpace(editCallInput.ContactName))
				call.ContactName = editCallInput.ContactName;

			if (!string.IsNullOrWhiteSpace(editCallInput.ContactInfo))
				call.ContactNumber = editCallInput.ContactInfo;

			if (!string.IsNullOrWhiteSpace(editCallInput.ExternalId))
				call.ExternalIdentifier = editCallInput.ExternalId;

			// Null leaves the stored identifiers (usually an envelope) untouched; an object replaces them.
			if (editCallInput.SubjectIdentifiers != null)
			{
				var subjectIdentifierErrors = CallSubjectIdentifiers.Validate(editCallInput.SubjectIdentifiers);
				if (subjectIdentifierErrors.Count > 0)
					return BadRequest(string.Join("; ", subjectIdentifierErrors));
				call.SubjectIdentifiers = CallSubjectIdentifiers.Serialize(editCallInput.SubjectIdentifiers);
			}

			if (editCallInput.Part2ConsentOnFile.HasValue)
				call.Part2ConsentOnFile = editCallInput.Part2ConsentOnFile.Value;

			if (!string.IsNullOrWhiteSpace(editCallInput.IncidentId))
				call.IncidentNumber = editCallInput.IncidentId;

			if (!string.IsNullOrWhiteSpace(editCallInput.ReferenceId))
				call.ReferenceNumber = editCallInput.ReferenceId;

			if (!string.IsNullOrWhiteSpace(editCallInput.MapPage))
				call.MapPage = editCallInput.MapPage;

			var addressChanged = !string.IsNullOrWhiteSpace(editCallInput.Address)
				&& !string.Equals(editCallInput.Address, call.Address, StringComparison.Ordinal);

			if (!string.IsNullOrWhiteSpace(editCallInput.Address))
				call.Address = editCallInput.Address;

			// No destination posted for a hidden destination means the client never showed it, not that it was cleared.
			if (destinationPoi != null || fieldPolicy.IsVisible(NewCallFieldKeys.DestinationPoi))
				call.DestinationPoiId = destinationPoi?.PoiId;

			// Free destination (M0322): null keeps, "" clears; a destination POI clears it when the call saves.
			if (editCallInput.DestinationAddress != null)
				call.DestinationAddress = string.IsNullOrWhiteSpace(editCallInput.DestinationAddress) ? null : editCallInput.DestinationAddress.Trim();

			if (editCallInput.DestinationGeolocation != null)
				call.DestinationGeoLocationData = CallLocations.NormalizePoint(editCallInput.DestinationGeolocation);

			if (editCallInput.DestinationWhat3Words != null)
				call.DestinationW3W = string.IsNullOrWhiteSpace(editCallInput.DestinationWhat3Words) ? null : editCallInput.DestinationWhat3Words.Trim();

			if (editCallInput.LocationPoiId.HasValue)
				call.LocationPoiId = editLocationPoi?.PoiId;

			if (routeChanged)
				call.RoutePlanId = editRoutePlan?.Plan.RoutePlanId;

			if (!string.IsNullOrWhiteSpace(editCallInput.What3Words))
				call.W3W = editCallInput.What3Words;

			// Null leaves the indoor location as it is (a client without an indoor picker); an empty string clears it.
			if (editCallInput.IndoorMapZoneId != null)
			{
				if (string.IsNullOrWhiteSpace(editCallInput.IndoorMapZoneId))
				{
					call.IndoorMapZoneId = null;
					call.IndoorMapFloorId = null;
				}
				else
				{
					call.IndoorMapZoneId = editCallInput.IndoorMapZoneId;
					call.IndoorMapFloorId = string.IsNullOrWhiteSpace(editCallInput.IndoorMapFloorId) ? null : editCallInput.IndoorMapFloorId;
				}
			}

			if (!string.IsNullOrWhiteSpace(editCallInput.LinkedCallId))
			{
				if (!int.TryParse(editCallInput.LinkedCallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int linkedCallId) || linkedCallId == call.CallId)
					return BadRequest("LinkedCallId is not another call's id.");

				var linkedCall = await _callsService.GetCallByIdAsync(linkedCallId);

				if (linkedCall == null || linkedCall.DepartmentId != DepartmentId)
					return BadRequest("LinkedCallId is not a call in this department.");

				if (call.References == null)
					call.References = new List<CallReference>();

				if (!call.References.Any(x => x.TargetCallId == linkedCallId))
					call.References.Add(new CallReference { SourceCallId = call.CallId, TargetCallId = linkedCallId, AddedOn = DateTime.UtcNow, AddedByUserId = UserId });
			}

			// Forms module is disabled: ignoring the posted value leaves whatever form data the call
			// already carries intact, so an edit from an older client can't wipe or replace it.

			if (editCallInput.DispatchOnUtc.HasValue || editCallInput.DispatchOn.HasValue)
			{
				var dispatchOn = editCallInput.DispatchOnUtc.HasValue
					? DateTime.SpecifyKind(editCallInput.DispatchOnUtc.Value.Kind == DateTimeKind.Local
						? editCallInput.DispatchOnUtc.Value.ToUniversalTime() : editCallInput.DispatchOnUtc.Value, DateTimeKind.Utc)
					: DateTimeHelpers.ConvertToUtc(editCallInput.DispatchOn.Value, department.TimeZone);

				if (!isPending)
				{
					call.DispatchOn = dispatchOn;
					call.HasBeenDispatched = false;
				}
				else if (dispatchOn > DateTime.UtcNow)
				{
					// Giving a pending call a future dispatch time turns it into a scheduled call, which the
					// scheduled-calls worker sends at that time. A time that has passed leaves it pending.
					call.State = (int)CallStates.Active;
					call.DispatchOn = dispatchOn;
					call.HasBeenDispatched = false;
					isPending = false;
				}
			}

			if (!string.IsNullOrWhiteSpace(editCallInput.Note))
				call.Notes = editCallInput.Note;

			// "," (or 0,0) from a client with no position is not a location: it neither replaces the stored point
			// nor blocks the lookups below. A new address with no posted point drops the old address's point.
			if (GeoMath.ParseLatLonString(editCallInput.Geolocation) != null)
				call.GeoLocationData = editCallInput.Geolocation;
			else if (addressChanged)
				call.GeoLocationData = null;

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.Address))
				call.GeoLocationData = await _geoLocationProvider.GetLatLonFromAddress(call.Address);

			if (GeoMath.ParseLatLonString(call.GeoLocationData) == null && !string.IsNullOrWhiteSpace(call.W3W))
			{
				var coords = await _geoLocationProvider.GetCoordinatesFromW3WAsync(call.W3W);

				if (coords != null)
				{
					call.GeoLocationData = $"{coords.Latitude},{coords.Longitude}";
				}
			}

			if (!String.IsNullOrWhiteSpace(editCallInput.Type) && editCallInput.Type != "No Type")
			{
				var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);
				var type = callTypes.FirstOrDefault(x => x.Type == editCallInput.Type);

				if (type != null)
				{
					call.Type = type.Type;
				}
			}

			// Added to what the call already has (a protocol already on it, removed or not, is not added again), the same as the
			// web edit form, and decided by the server the same way as SaveCall. Taking one off is CallProtocols/RemoveCallProtocol.
			var editProtocolRequests = ProtocolRequests(editCallInput.ProtocolIds, editCallInput.ProtocolAnswers, editCallInput.ProtocolCases);
			if (editProtocolRequests.Count > 0)
			{
				if (call.Protocols == null)
					call.Protocols = new List<CallProtocol>();

				foreach (var added in (await _protocolsService.PrepareCallProtocolsAsync(DepartmentId, call, editProtocolRequests, UserId, call.Protocols, true, cancellationToken)).Attached)
					call.Protocols.Add(added);
			}

			// Capture existing dispatch snapshots for cancel notification diffing
			var existingDispatches = new List<CallDispatch>(call.Dispatches ?? new List<CallDispatch>());
			// Members released (stood down) from the call: their dispatch rows stay on the record unless the list names them again.
			var releasedUserIds = call.GetReleasedUserIds();
			var redispatchedUserIds = new List<string>();
			var existingGroupDispatches = new List<CallDispatchGroup>(call.GroupDispatches ?? new List<CallDispatchGroup>());
			// Units by id, live ones only: re-dispatching a released unit changes its row in place, and it counts as added.
			var existingUnitIds = CallDispatchUnitReleases.ActiveUnitIds(call.UnitDispatches);
			var existingRoleDispatches = new List<CallDispatchRole>(call.RoleDispatches ?? new List<CallDispatchRole>());

			if (string.IsNullOrWhiteSpace(editCallInput.DispatchList))
			{
				// No list keeps the call's recipients. Everyone ("All Call") is only ever explicit ("0"): a blank list used
				// to page the whole department on an edit from a client with no picker (a hidden list, an older build).
				if (call.Dispatches == null)
					call.Dispatches = new List<CallDispatch>();

				if (call.GroupDispatches == null)
					call.GroupDispatches = new List<CallDispatchGroup>();

				if (call.RoleDispatches == null)
					call.RoleDispatches = new List<CallDispatchRole>();

				if (call.UnitDispatches == null)
					call.UnitDispatches = new List<CallDispatchUnit>();
			}
			else if (DispatchListHelper.IsEveryone(editCallInput.DispatchList))
			{
				if (call.Dispatches == null)
					call.Dispatches = new List<CallDispatch>();

				if (call.GroupDispatches == null)
					call.GroupDispatches = new List<CallDispatchGroup>();

				if (call.RoleDispatches == null)
					call.RoleDispatches = new List<CallDispatchRole>();

				if (call.UnitDispatches == null)
					call.UnitDispatches = new List<CallDispatchUnit>();

				var users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
				// "0": everyone. Someone already on the call stays as they are (an All Call on an edit adds everyone else).
				foreach (var u in users)
				{
					if (call.Dispatches.Any(x => x.UserId == u.UserId))
						continue;

					var cd = new CallDispatch { CallId = call.CallId, UserId = u.UserId };

					call.Dispatches.Add(cd);
				}
			}
			else
			{
				var dispatch = editCallInput.DispatchList.Split(char.Parse("|"));
				var usersToDispatch = dispatch.Where(x => x.StartsWith("P:")).Select(y => y.Replace("P:", "")).ToList();
				var groupsToDispatch = DispatchListHelper.ResolveIds(dispatch,"G:",
					name => groups.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.DepartmentGroupId);
				var rolesToDispatch = DispatchListHelper.ResolveIds(dispatch,"R:",
					name => roles.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.PersonnelRoleId);
				var unitsToDispatch = DispatchListHelper.ResolveIds(dispatch,"U:",
					name => units.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.UnitId);

				// A recipient list the department hides is not on the client's edit form, so the list it sends has none of
				// that kind: the call keeps the ones it has (a run card may have added them) rather than losing them.
				bool KeepsHiddenList(string key, bool sentAny) => !sentAny && !fieldPolicy.IsVisible(key);

				var keepUsers = KeepsHiddenList(NewCallFieldKeys.DispatchPersonnel, usersToDispatch.Any());
				var keepGroups = KeepsHiddenList(NewCallFieldKeys.DispatchGroups, groupsToDispatch.Any());
				var keepRoles = KeepsHiddenList(NewCallFieldKeys.DispatchRoles, rolesToDispatch.Any());
				var keepUnits = KeepsHiddenList(NewCallFieldKeys.DispatchUnits, unitsToDispatch.Any());

				try
				{
					if (call.Dispatches == null)
						call.Dispatches = new List<CallDispatch>();

					var dispatchesToRemove = keepUsers
						? new List<string>()
						: call.Dispatches.Select(x => x.UserId).Where(y => !usersToDispatch.Contains(y) && !releasedUserIds.Contains(y)).ToList();

					foreach (var userId in dispatchesToRemove)
					{
						var item = call.Dispatches.First(x => x.UserId == userId);
						call.Dispatches.Remove(item);
					}

					foreach (var user in usersToDispatch)
					{
						// Named again: a member released from the call goes back to it.
						if (releasedUserIds.Contains(user) && activeUsers.Any(x => x.UserId == user && x.IsDeleted == false && x.IsDisabled == false))
							redispatchedUserIds.Add(user);

						if (!call.Dispatches.Any(x => x.UserId == user))
						{
							if (activeUsers.Any(x => x.UserId == user && x.IsDeleted == false && x.IsDisabled == false))
							{
								var cd = new CallDispatch { CallId = call.CallId, UserId = user };
								call.Dispatches.Add(cd);
							}
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					if (call.GroupDispatches == null)
						call.GroupDispatches = new List<CallDispatchGroup>();

					var dispatchesToRemove = keepGroups
						? new List<int>()
						: call.GroupDispatches.Select(x => x.DepartmentGroupId).Where(y => !groupsToDispatch.Contains(y)).ToList();

					foreach (var id in dispatchesToRemove)
					{
						call.GroupDispatches.Remove(call.GroupDispatches.First(x => x.DepartmentGroupId == id));
					}

					foreach (var group in groupsToDispatch)
					{
						if (!call.GroupDispatches.Any(x => x.DepartmentGroupId == group))
						{
							if (groups.Any(x => x.DepartmentGroupId == group))
							{
								var cdg = new CallDispatchGroup { CallId = call.CallId, DepartmentGroupId = group };
								call.GroupDispatches.Add(cdg);
							}
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					if (call.RoleDispatches == null)
						call.RoleDispatches = new List<CallDispatchRole>();

					var dispatchesToRemove = keepRoles
						? new List<int>()
						: call.RoleDispatches.Select(x => x.RoleId).Where(y => !rolesToDispatch.Contains(y)).ToList();

					foreach (var id in dispatchesToRemove)
					{
						call.RoleDispatches.Remove(call.RoleDispatches.First(x => x.RoleId == id));
					}

					foreach (var role in rolesToDispatch)
					{
						if (!call.RoleDispatches.Any(x => x.RoleId == role))
						{
							if (roles.Any(x => x.PersonnelRoleId == role))
							{
								var cdr = new CallDispatchRole { CallId = call.CallId, RoleId = role };
								call.RoleDispatches.Add(cdr);
							}
						}
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

				try
				{
					if (call.UnitDispatches == null)
						call.UnitDispatches = new List<CallDispatchUnit>();

					// A unit released from the call stays on its record when the list leaves it out (clients never pre-select
					// it: GetCallExtraData lists it apart), and goes back to the call when the list names it.
					CallDispatchUnitReleases.ApplyUnitList(call.UnitDispatches, call.CallId, unitsToDispatch, DateTime.UtcNow,
						canRemove: _ => !keepUnits, canAdd: unit => units.Any(x => x.UnitId == unit));
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			// Codes apply to the units the edit leaves on the call, whichever way the dispatch list was handled above
			// (kept for a pending call or a hidden list, "everyone", or an explicit list).
			if (!string.IsNullOrWhiteSpace(editCallInput.UnitResponseCodes))
				ResponseCodeSelections.ApplyAll(call.UnitDispatches, ResponseCodeSelections.Parse(editCallInput.UnitResponseCodes),
					await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId));

			// Checked against the call as the edit leaves it (a blank input keeps the stored value) and before anything
			// below changes stored data. The dispatch time only means something before a call goes out.
			var fieldValues = new NewCallFieldValues
			{
				Note = call.Notes,
				Address = call.Address,
				Geolocation = call.GeoLocationData,
				What3Words = call.W3W,
				ContactName = call.ContactName,
				ContactInfo = call.ContactNumber,
				ExternalId = call.ExternalIdentifier,
				IncidentId = call.IncidentNumber,
				ReferenceId = call.ReferenceNumber,
				MapPage = call.MapPage,
				PrimaryContactId = editCallInput.ContactId ?? call.Contacts?.FirstOrDefault(x => x.CallContactType == 0)?.ContactId,
				DestinationPoiId = call.DestinationPoiId,
				DestinationAddress = call.DestinationPoiId.HasValue ? null : call.DestinationAddress,
				DestinationGeolocation = call.DestinationPoiId.HasValue ? null : call.DestinationGeoLocationData,
				DestinationW3W = call.DestinationPoiId.HasValue ? null : call.DestinationW3W,
				IndoorMapZoneId = call.IndoorMapZoneId,
				HasProtocols = call.Protocols?.Any(x => !x.IsRemoved) ?? false,
				HasLinkedCall = call.References?.Any() ?? false,
				HasDispatchList = (call.Dispatches?.Any() ?? false) || (call.GroupDispatches?.Any() ?? false) ||
								  (call.UnitDispatches?.Any() ?? false) || (call.RoleDispatches?.Any() ?? false),
				IsPending = isPending
			}.Unsupported(NewCallFieldKeys.DispatchOn);

			// As on SaveCall: a client that never sends these has no picker for them, and a requirement it cannot meet
			// would stop it saving any edit.
			if (editCallInput.IndoorMapZoneId == null)
				fieldValues.Unsupported(NewCallFieldKeys.IndoorLocation);

			if (editCallInput.MapPage == null)
				fieldValues.Unsupported(NewCallFieldKeys.MapPage);

			if (editCallInput.ContactId == null)
				fieldValues.Unsupported(NewCallFieldKeys.PrimaryContact);

			if (editCallInput.ProtocolIds == null)
				fieldValues.Unsupported(NewCallFieldKeys.Protocols);

			if (editCallInput.LinkedCallId == null)
				fieldValues.Unsupported(NewCallFieldKeys.LinkedCall);

			var fieldViolations = NewCallFieldPolicyValidator.Validate(fieldPolicy, fieldValues);

			if (fieldViolations.Count > 0)
				return BadRequest(NewCallFieldPolicyValidator.DescribeViolations(fieldViolations));

			// As on SaveCall: checked before the call is saved, and only when the client sends custom field values. The
			// values sent replace the stored ones, so they are checked as the call's full set. A null entry is refused rather than
			// dropped: [null] would otherwise read as an empty list and clear the stored values.
			if (editCallInput.UdfValues != null && editCallInput.UdfValues.Any(v => v == null))
				return BadRequest("UdfValues cannot contain null entries.");

			var callUdfValues = ToCallUdfValues(editCallInput.UdfValues);
			if (editCallInput.UdfValues != null)
			{
				var customFieldProblem = await ValidateCallCustomFieldsAsync(DepartmentId, callUdfValues,
					ClaimsAuthorizationHelper.IsUserDepartmentAdmin());
				if (customFieldProblem != null)
					return BadRequest(customFieldProblem);
			}

			// Call is in the past or is now, were dispatching now (at the end of this func)
			if (call.DispatchOn.HasValue && call.DispatchOn.Value <= DateTime.UtcNow)
				call.HasBeenDispatched = true;

			// ADP protected write (plan 19.2): cataloged plaintext encrypts in place before
			// persistence; a blocked write persists nothing.
			// Contacts plan Phase A (A5): replace the contact links only when the input carries them.
			if (editCallInput.ContactId != null || editCallInput.AdditionalContactIds != null)
			{
				// A contact picker the department hides is not on the client's edit form: when it sends nothing for it, the
				// call keeps the contact(s) it has of that kind instead of losing them to the other picker's replacement. Those
				// stay as they are, unchecked: a contact deleted since is still part of the call's history, and checking it like
				// a new pick would refuse every edit of the call.
				var keepsPrimary = editCallInput.ContactId == null && !fieldPolicy.IsVisible(NewCallFieldKeys.PrimaryContact);
				var keepsAdditional = editCallInput.AdditionalContactIds == null && !fieldPolicy.IsVisible(NewCallFieldKeys.AdditionalContacts);

				var contactLinks = await BuildCallContactLinksAsync(DepartmentId, keepsPrimary ? null : editCallInput.ContactId,
					keepsAdditional ? null : editCallInput.AdditionalContactIds);
				if (contactLinks == null)
					return BadRequest("One or more contacts do not belong to this department.");

				contactLinks = KeepStoredContactLinks(call, contactLinks, keepsPrimary, keepsAdditional);

				await _callsService.DeleteCallContactsAsync(call.CallId, cancellationToken);
				call.Contacts = contactLinks;
			}

			var protectedWrite = await _protectedWriteService.PrepareCallWriteAsync(DepartmentId, call,
				storedCatalogedValues, ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
			if (!protectedWrite.Success)
				return ProtectedWriteProblem(protectedWrite);

			// Members by id, live ones only: a member still released is off the call, one named again counts as added.
			var stillReleasedUserIds = new HashSet<string>(releasedUserIds.Except(redispatchedUserIds, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
			var currentUserIds = call.Dispatches?.Select(x => x.UserId).Where(x => !stillReleasedUserIds.Contains(x)).ToList() ?? new List<string>();
			var currentGroupIds = call.GroupDispatches?.Select(x => x.DepartmentGroupId).ToList() ?? new List<int>();
			var currentUnitIds = CallDispatchUnitReleases.ActiveUnitIds(call.UnitDispatches);
			var currentRoleIds = call.RoleDispatches?.Select(x => x.RoleId).ToList() ?? new List<int>();

			var cancelledUserIds = existingDispatches.Select(x => x.UserId).Where(x => !releasedUserIds.Contains(x))
				.Where(y => !currentUserIds.Contains(y)).ToList();
			var cancelledGroupIds = existingGroupDispatches.Select(x => x.DepartmentGroupId)
				.Where(y => !currentGroupIds.Contains(y)).ToList();
			var cancelledUnitIds = existingUnitIds.Where(y => !currentUnitIds.Contains(y)).ToList();
			var cancelledRoleIds = existingRoleDispatches.Select(x => x.RoleId)
				.Where(y => !currentRoleIds.Contains(y)).ToList();

			var newUserIds = currentUserIds.Where(id => releasedUserIds.Contains(id) || !existingDispatches.Any(d => d.UserId == id)).ToList();
			var newGroupIds = currentGroupIds.Where(id => !existingGroupDispatches.Any(d => d.DepartmentGroupId == id)).ToList();
			var newUnitIds = currentUnitIds.Where(id => !existingUnitIds.Contains(id)).ToList();
			var newRoleIds = currentRoleIds.Where(id => !existingRoleDispatches.Any(d => d.RoleId == id)).ToList();

			// Only a call that has gone out notifies anyone or moves statuses: a pending call, or a scheduled call
			// before its time, sends the edited list when it is dispatched.
			var isLive = call.State == (int)CallStates.Active &&
				(call.HasBeenDispatched.GetValueOrDefault() || !call.DispatchOn.HasValue || call.DispatchOn.Value <= DateTime.UtcNow);

			// The page for what this edit adds is recorded before the save: it is only owed by this edit (a retry of it sees nothing
			// new), so a failed save, release clearing, queue refusal or anything else below leaves it for worker 12 instead of losing
			// it. Who it pages is decided when it is sent, from the call as stored then, so a save that never happened pages nobody.
			// A full rebroadcast records it too: it covers the page only once the queue accepts it.
			CallBroadcastOutboxEntry addedBroadcast = null;
			if (isLive && (newUserIds.Any() || newGroupIds.Any() || newUnitIds.Any() || newRoleIds.Any()))
				addedBroadcast = await _callBroadcastOutboxService.RecordAsync(call, newUserIds, newGroupIds, newUnitIds, newRoleIds, UserId);

			await _callsService.SaveCallAsync(call, cancellationToken);

			// Members named again are back on the call: their releases go, so the broadcast below pages them.
			if (redispatchedUserIds.Any())
			{
				await _callResourceReleaseService.ClearPersonnelReleasesAsync(call.CallId, redispatchedUserIds, cancellationToken);
				call.PersonnelReleases?.RemoveAll(x => redispatchedUserIds.Contains(x.UserId, StringComparer.OrdinalIgnoreCase));

				// SaveCallAsync rolled the badge version before the releases went: a "calls I'm on" count read in between was
				// cached without this call, so roll it again now.
				await _callsService.InvalidateOpenCallCountsAsync(call.DepartmentId);
			}

			// Attach weather alerts as call notes if enabled (deduplication handled inside)
			await _weatherAlertService.AttachWeatherAlertsToCallAsync(call, cancellationToken);

			var shouldApplyDispatchStatuses = isLive;
			if (shouldApplyDispatchStatuses && (cancelledGroupIds.Any() || cancelledUnitIds.Any()))
			{
				await _callDispatchStatusService.ApplyReleaseStatusesAsync(call, cancelledGroupIds, cancelledUnitIds, cancellationToken);
			}

			if (shouldApplyDispatchStatuses && (newGroupIds.Any() || newUnitIds.Any()))
			{
				await _callDispatchStatusService.ApplyDispatchStatusesAsync(call, newGroupIds, newUnitIds, cancellationToken);
			}

			// Send cancel notifications to removed entities
			if (isLive && editCallInput.NotifyCancelledEntities)
			{
				if (cancelledUserIds.Any() || cancelledGroupIds.Any() || cancelledUnitIds.Any() || cancelledRoleIds.Any())
				{
					var departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);

					// Build set of still-dispatched user IDs for dedup
					var stillDispatchedUserIds = new HashSet<string>(currentUserIds);
					foreach (var gd in call.GroupDispatches)
					{
						var members = await _departmentGroupsService.GetAllMembersForGroupAsync(gd.DepartmentGroupId);
						foreach (var m in members) stillDispatchedUserIds.Add(m.UserId);
					}
					foreach (var rd in call.RoleDispatches)
					{
						var members = await _personnelRolesService.GetAllMembersOfRoleAsync(rd.RoleId);
						foreach (var m in members) stillDispatchedUserIds.Add(m.UserId);
					}

					var notifiedUserIds = new HashSet<string>();

					// Cancel personnel
					foreach (var userId in cancelledUserIds)
					{
						if (!stillDispatchedUserIds.Contains(userId) && notifiedUserIds.Add(userId))
						{
							var cd = new CallDispatch { CallId = call.CallId, UserId = userId };
							await _communicationService.SendCancelCallAsync(call, cd, departmentNumber, DepartmentId);
						}
					}

					// Cancel group members (a member released from the call was stood down already, and told then if asked)
					foreach (var groupId in cancelledGroupIds)
					{
						var members = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);
						foreach (var member in members)
						{
							if (!stillDispatchedUserIds.Contains(member.UserId) && !stillReleasedUserIds.Contains(member.UserId) && notifiedUserIds.Add(member.UserId))
							{
								var cd = new CallDispatch { CallId = call.CallId, UserId = member.UserId };
								await _communicationService.SendCancelCallAsync(call, cd, departmentNumber, DepartmentId);
							}
						}
					}

					// Cancel role members (released members excepted, as for groups)
					foreach (var roleId in cancelledRoleIds)
					{
						var members = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);
						foreach (var member in members)
						{
							if (!stillDispatchedUserIds.Contains(member.UserId) && !stillReleasedUserIds.Contains(member.UserId) && notifiedUserIds.Add(member.UserId))
							{
								var cd = new CallDispatch { CallId = call.CallId, UserId = member.UserId };
								await _communicationService.SendCancelCallAsync(call, cd, departmentNumber, DepartmentId);
							}
						}
					}

					// Cancel units
					foreach (var unitId in cancelledUnitIds)
					{
						var cdu = new CallDispatchUnit { CallId = call.CallId, UnitId = unitId };
						await _communicationService.SendCancelUnitCallAsync(call, cdu, departmentNumber);
					}
				}
			}

			// Auto-dispatch newly added entities when RebroadcastCall is not checked: the page recorded above, plus any an earlier edit
			// of this call left unsent (the queue refused it, or that request failed after saving).
			if (isLive && !editCallInput.RebroadcastCall)
				await _callBroadcastOutboxService.SendPendingForCallAsync(call, addedBroadcast);

			if (isLive && editCallInput.RebroadcastCall)
			{
				var cqi = new CallQueueItem();
				cqi.Call = call;

				// If we have any group, unit or role dispatches just bet the farm and all all profiles for now.
				if (cqi.Call.GroupDispatches.Any() || cqi.Call.UnitDispatches.Any() || cqi.Call.RoleDispatches.Any())
					cqi.Profiles = (await _userProfileService.GetAllProfilesForDepartmentAsync(DepartmentId)).Select(x => x.Value).ToList();
				else if (cqi.Call.Dispatches != null && cqi.Call.Dispatches.Any())
					cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(cqi.Call.Dispatches.Select(x => x.UserId).ToList());
				else
					cqi.Profiles = new List<UserProfile>();


				var broadcastAccepted = (cqi.Call.Dispatches.Any() || cqi.Call.GroupDispatches.Any() || cqi.Call.UnitDispatches.Any() || cqi.Call.RoleDispatches.Any()) &&
					await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);

				// The whole call went out: the pages it covered (this edit's, and any an earlier edit left unsent) are done. Refused, the
				// page this edit owes the resources it added is still kept and sent on its own.
				if (broadcastAccepted)
					await _callBroadcastOutboxService.SupersedeCoveredAsync(call);
				else
					await _callBroadcastOutboxService.SendPendingForCallAsync(call, addedBroadcast);
			}

			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = call });

			// Save UDF field values when the client sent the collection (checked above, before the call was saved). The collection is
			// the full replacement of what the caller can see, so an empty one clears those values; leaving it out keeps them.
			// The save checks them again against the definition active now: one an administrator published since the check above can
			// refuse them, and then none was written. The call's own changes are saved and announced by then, so the answer names the
			// call and says only the custom field values are left.
			if (editCallInput.UdfValues != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				var customFieldErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, call.CallId.ToString(),
					callUdfValues, UserId, isDeptAdmin, IsCallerGroupAdmin(), cancellationToken);

				if (customFieldErrors != null && customFieldErrors.Count > 0)
				{
					var problem = Problem(type: "custom_fields_refused", statusCode: StatusCodes.Status409Conflict,
						title: "The call was updated, but its custom field values were refused.",
						detail: "The department's custom fields changed while the call was saved: " +
							string.Join(" ", customFieldErrors.SelectMany(x => x.Value ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x))).TrimEnd('.') +
							$". Call {call.CallId.ToString(CultureInfo.InvariantCulture)} was updated; send its custom field values again.");
					if (problem.Value is ProblemDetails details)
						details.Extensions["callId"] = call.CallId;

					return problem;
				}
			}

			result.Id = call.CallId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Updates a call's scheduled dispatch time if it has not been dispatched
		/// </summary>
		/// <param name="input">Data to update</param>
		/// <returns></returns>
		[HttpPut("UpdateScheduledDispatchTime")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsUpdate)]
		public async Task<ActionResult<UpdateScheduledDispatchTimeResult>> UpdateScheduledDispatchTime(UpdateDispatchTimeInput input)
		{
			var result = new UpdateScheduledDispatchTimeResult();
			if (input == null || !int.TryParse(input.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scheduledCallId))
				return BadRequest();

			var canDoOperation = await CanViewOrEditCallAsync(scheduledCallId, edit: true);

			if (!canDoOperation)
				return Unauthorized();

			if (!ModelState.IsValid)
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(scheduledCallId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (call.HasBeenDispatched.HasValue && call.HasBeenDispatched.Value)
				return BadRequest();

			var isPending = call.State == (int)CallStates.Pending;

			// A closed call never goes out, and a time on a call that is already live would page everyone on it again.
			if (!isPending && (call.State != (int)CallStates.Active || !call.DispatchOn.HasValue ||
				(!call.HasBeenDispatched.HasValue && call.DispatchOn.Value <= DateTime.UtcNow)))
				return BadRequest("This call is not waiting to be dispatched: it is not pending, or it has already been dispatched or closed.");

			var dispatchOn = DateTimeHelpers.ConvertToUtc(input.Date, department.TimeZone);

			if (isPending)
			{
				if (dispatchOn <= DateTime.UtcNow)
					return BadRequest("A pending call needs a dispatch time in the future.");

				// Now a scheduled call, as in EditCall: the scheduled-calls worker skips calls that are still pending.
				call.State = (int)CallStates.Active;
			}

			call.DispatchOn = dispatchOn;
			call.HasBeenDispatched = false;

			var savedCall = await _callsService.SaveCallAsync(call);
			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = savedCall });

			result.Id = savedCall.CallId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// "Strike Next Alarm": escalates a call to its next alarm level, additively
		/// dispatching the active run card's next-level requirements and notifying only
		/// the newly added resources.
		/// </summary>
		/// <param name="callId">The call to escalate</param>
		/// <returns></returns>
		[HttpPut("EscalateCall")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<ActionResult<EscalateCallResult>> EscalateCall(string callId, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(callId) || !int.TryParse(callId, out var parsedCallId))
				return BadRequest();

			var canDoOperation = await _authorizationService.CanUserEditCallAsync(UserId, parsedCallId);

			if (!canDoOperation)
				return Unauthorized();

			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, DepartmentId))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(parsedCallId);

			if (call == null)
				return NotFound();

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (call.State != (int)CallStates.Active)
				return BadRequest();

			call = await _callsService.PopulateCallData(call, true, false, false, true, true, true, false, false, false);

			var previousAlarmLevel = Math.Max(1, call.AlarmLevel);
			var escalationResult = await _dispatchRecommendationService.EnrichCallForDispatchAsync(call, previousAlarmLevel + 1, false, cancellationToken);

			if (!escalationResult.MatchedRunCardId.HasValue || !escalationResult.HasRecommendations)
			{
				var noopResult = new EscalateCallResult
				{
					Id = parsedCallId.ToString(),
					Success = false,
					NewAlarmLevel = previousAlarmLevel,
					AddedUnits = 0,
					AddedPersonnel = 0,
					PageSize = 0,
					Status = ResponseHelper.Success
				};
				ResponseHelper.PopulateV4ResponseData(noopResult);

				return Ok(noopResult);
			}

			var newUnitIds = escalationResult.Units.Select(u => u.UnitId).ToList();
			var newUserIds = escalationResult.Personnel.Select(p => p.UserId).ToList();

			var escalatedCall = await _callsService.SaveCallAsync(call, cancellationToken);

			await _dispatchRecommendationService.RecordActivationAsync(escalatedCall, escalationResult, UserId, cancellationToken);

			if (newUnitIds.Any())
				await _callDispatchStatusService.ApplyDispatchStatusesAsync(escalatedCall, null, newUnitIds, cancellationToken);

			var escalationCqi = new CallQueueItem();
			escalationCqi.Call = escalatedCall;

			if (newUserIds.Any())
				escalationCqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(newUserIds);
			else
				escalationCqi.Profiles = new List<UserProfile>();

			escalationCqi.SetBroadcastDispatches(newUserIds, new List<int>(), newUnitIds, new List<int>());

			await _queueService.EnqueueCallBroadcastAsync(escalationCqi, cancellationToken);

			_eventAggregator.SendMessage<CallAlarmEscalatedEvent>(new CallAlarmEscalatedEvent
			{
				DepartmentId = DepartmentId,
				CallId = escalatedCall.CallId,
				PreviousAlarmLevel = previousAlarmLevel,
				NewAlarmLevel = escalatedCall.AlarmLevel,
				AddedUnitIds = newUnitIds,
				AddedUserIds = newUserIds
			});

			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = escalatedCall });

			var result = new EscalateCallResult
			{
				Id = escalatedCall.CallId.ToString(),
				Success = true,
				NewAlarmLevel = escalatedCall.AlarmLevel,
				AddedUnits = newUnitIds.Count,
				AddedPersonnel = newUserIds.Count,
				PageSize = 0,
				Status = ResponseHelper.Updated
			};
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Deletes a call
		/// </summary>
		/// <param name="callId">ID of the call</param>
		/// <returns></returns>
		[HttpDelete("DeleteCall")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Delete)]
		public async Task<ActionResult<DeleteCallResult>> DeleteCall(string callId)
		{
			var result = new DeleteCallResult();

			if (!int.TryParse(callId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCallId))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(parsedCallId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			var canDoOperation = await _authorizationService.CanUserDeleteCallAsync(UserId, parsedCallId, DepartmentId);

			if (!canDoOperation)
				return Unauthorized();

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (call.HasBeenDispatched.HasValue && call.HasBeenDispatched.Value)
				return BadRequest();

			call.IsDeleted = true;
			call.DeletedOn = DateTime.UtcNow;
			call.DeletedByUserId = UserId;
			var savedCall = await _callsService.SaveCallAsync(call);

			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = savedCall });

			result.Id = savedCall.CallId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Deleted;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Closes a Resgrid call
		/// </summary>
		/// <param name="closeCallInput">Data to close a call</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>OK status code if successful</returns>
		[HttpPut("CloseCall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsClose)]
		public async Task<ActionResult<CloseCallResult>> CloseCall([FromBody] CloseCallInput closeCallInput, CancellationToken cancellationToken)
		{
			var result = new CloseCallResult();

			if (!ModelState.IsValid)
				return BadRequest();

			// Only a closing state: 0 (Active) or 8 (Pending) here would re-open a call or put it back in the queue.
			if (closeCallInput.Type < (int)CallStates.Closed || closeCallInput.Type > (int)CallStates.FalseAlarm)
				return BadRequest("Type must be a closed call state (1-7).");

			if (!int.TryParse(closeCallInput.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var closeCallId))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(closeCallId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			var canDoOperation = await _authorizationService.CanUserCloseCallAsync(UserId, closeCallId, DepartmentId);

			if (!canDoOperation)
				return Unauthorized();

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// A call run under an active incident command is closed from the command first (IC app: End Command,
			// which can close the call in the same step).
			if (await _callClosureService.GetBlockingIncidentCommandAsync(DepartmentId, call.CallId) != null)
				return BadRequest("This call has an active incident command. Close the incident command first, then close the call.");

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

			// Captured before the state changes: a pending call, or a scheduled call that never went out, had no
			// dispatch statuses applied, so there are none to release.
			var wasLive = call.State == (int)CallStates.Active &&
				(call.HasBeenDispatched.GetValueOrDefault() || !call.DispatchOn.HasValue || call.DispatchOn.Value <= DateTime.UtcNow);

			call.ClosedByUserId = UserId;
			call.ClosedOn = DateTime.UtcNow;
			call.CompletedNotes = closeCallInput.Notes;
			call.State = closeCallInput.Type;

			// ADP protected write (plan 19.2): CompletedNotes is cataloged; encrypt before persisting.
			var protectedWrite = await _protectedWriteService.PrepareCallWriteAsync(DepartmentId, call,
				null, ProtectedGrantToken, UserId, IsUnattendedWriter, cancellationToken);
			if (!protectedWrite.Success)
				return ProtectedWriteProblem(protectedWrite);

			var savedCall = await _callsService.SaveCallAsync(call, cancellationToken);

			_eventAggregator.SendMessage<CallClosedEvent>(new CallClosedEvent() { DepartmentId = DepartmentId, Call = savedCall });

			if (wasLive && ((call.GroupDispatches != null && call.GroupDispatches.Any()) || (call.UnitDispatches != null && call.UnitDispatches.Any())))
			{
				await _callDispatchStatusService.ApplyReleaseStatusesAsync(call, cancellationToken: cancellationToken);
			}

			// Nobody was told about a pending call or a scheduled call that never went out, so there is nobody to tell.
			if (closeCallInput.SendNotification == true && wasLive)
				await _callClosureService.NotifyCallClosedAsync(call, UserId, cancellationToken);

			result.Id = savedCall.CallId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Releases (stands down) one unit from an open call without closing the call: the unit's dispatch stays on the call's
		/// record, marked released, and the unit gets the department's release status unless it is already available, out of
		/// service, or working another open call. Re-dispatching the unit (EditCall with it on the list) sends it back.
		/// </summary>
		/// <param name="input">The call, the unit, and whether to send the unit a cancellation notice</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>The release, or 400 with the reason it could not be made</returns>
		[HttpPost("ReleaseUnit")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ReleaseUnitResult>> ReleaseUnit([FromBody] ReleaseUnitInput input, CancellationToken cancellationToken)
		{
			var result = new ReleaseUnitResult();

			if (input == null || !ModelState.IsValid)
				return BadRequest();

			if (!int.TryParse(input.CallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var callId) ||
				!int.TryParse(input.UnitId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unitId))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.IsDeleted)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// A dispatcher takes a unit off a call as an edit of its dispatch list (the authority of EditCall); the unit's crew
			// stands it down with the right that sets its status (UnitStatus/SaveUnitStatus: Security > View Units), and only
			// on a call they can see (group-scoped dispatch): seeing the unit alone does not reach every call it is on.
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId) &&
				!(await _authorizationService.CanUserViewCallAsync(UserId, callId) && await _authorizationService.CanUserViewUnitAsync(UserId, unitId)))
				return Unauthorized();

			var release = await _callResourceReleaseService.ReleaseUnitAsync(DepartmentId, callId, unitId, UserId, input.Notify, cancellationToken);

			switch (release.Outcome)
			{
				case CallResourceReleaseOutcome.CallNotFound:
					ResponseHelper.PopulateV4ResponseNotFound(result);
					return Ok(result);
				case CallResourceReleaseOutcome.CallNotLive:
					return BadRequest("Only an open call that has been dispatched can have a unit released. Edit the call's dispatch list instead.");
				case CallResourceReleaseOutcome.NotOnCall:
					return BadRequest("That unit is not dispatched to this call.");
				case CallResourceReleaseOutcome.AlreadyReleased:
					return BadRequest("That unit was already released from this call.");
			}

			result.Data.CallId = callId.ToString(CultureInfo.InvariantCulture);
			result.Data.UnitId = unitId.ToString(CultureInfo.InvariantCulture);
			result.Data.ReleasedOn = DateTime.SpecifyKind(release.Dispatch.ReleasedOn.Value, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
			result.Data.StatusApplied = release.StatusApplied;
			result.PageSize = 1;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Releases (stands down) one member from an open call without closing the call, however the call reached them (by
		/// name, a dispatched group or role, a unit's crew, or a status set against it). The release is kept on the call's record;
		/// the member gets the department's personnel release status unless they are already available or unavailable, or
		/// working another open call. Dispatching the member by name again (EditCall) sends them back.
		/// </summary>
		/// <param name="input">The call, the member, and whether to send them a cancellation notice</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>The release, or 400 with the reason it could not be made</returns>
		[HttpPost("ReleasePersonnel")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<ActionResult<ReleasePersonnelResult>> ReleasePersonnel([FromBody] ReleasePersonnelInput input, CancellationToken cancellationToken)
		{
			var result = new ReleasePersonnelResult();

			if (input == null || !ModelState.IsValid || string.IsNullOrWhiteSpace(input.UserId))
				return BadRequest();

			if (!int.TryParse(input.CallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var callId))
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.IsDeleted)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			// A dispatcher releases anyone on the call (the authority of EditCall); a member releases themselves, as they set their
			// own status (PersonnelStatuses/SavePersonStatus); a department admin may do either.
			var isSelf = string.Equals(input.UserId, UserId, StringComparison.OrdinalIgnoreCase);
			if (!isSelf && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && !await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var release = await _callResourceReleaseService.ReleasePersonnelAsync(DepartmentId, callId, input.UserId, UserId, input.Notify, cancellationToken);

			switch (release.Outcome)
			{
				case CallResourceReleaseOutcome.CallNotFound:
					ResponseHelper.PopulateV4ResponseNotFound(result);
					return Ok(result);
				case CallResourceReleaseOutcome.CallNotLive:
					return BadRequest("Only an open call that has been dispatched can have personnel released. Edit the call's dispatch list instead.");
				case CallResourceReleaseOutcome.NotOnCall:
					return BadRequest("That person is not on this call.");
				case CallResourceReleaseOutcome.AlreadyReleased:
					return BadRequest("That person was already released from this call.");
			}

			result.Data.CallId = callId.ToString(CultureInfo.InvariantCulture);
			result.Data.UserId = release.PersonnelRelease.UserId;
			result.Data.ReleasedOn = DateTime.SpecifyKind(release.PersonnelRelease.ReleasedOn, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
			result.Data.StatusApplied = release.StatusApplied;
			result.PageSize = 1;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Returns all the non-dispatched (pending) scheduled calls for the department
		/// </summary>
		/// <returns>Array of CallResult objects for each active call in the department</returns>
		[HttpGet("GetAllPendingScheduledCalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<ScheduledCallsResult>> GetAllPendingScheduledCalls()
		{
			var result = new ScheduledCallsResult();
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			// Scheduled calls are active calls: group-scoped dispatch trims them as it does GetActiveCalls.
			var calls = (await ScopeCallsAsync(await _callsService.GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(DepartmentId)))
				.OrderBy(x => x.DispatchOn).ToList();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var destinationPoiLookup = await GetCallPoisAsync(calls);
			var routePlanNames = await GetRoutePlanNamesAsync(DepartmentId, calls);

			if (calls != null && calls.Any())
			{
				var protectedReads = await ResolveProtectedReadsAsync(calls);

				foreach (var c in calls)
				{
					string address = "";
					if (String.IsNullOrWhiteSpace(c.Address) && c.HasValidGeolocationData())
					{
						var geo = c.GeoLocationData.Split(char.Parse(","));

						if (geo.Length == 2)
							address = await _geoLocationProvider.GetAddressFromLatLong(double.Parse(geo[0]), double.Parse(geo[1]));
					}
					else
						address = c.Address;

					destinationPoiLookup.TryGetValue(c.DestinationPoiId.GetValueOrDefault(), out var destinationPoi);
					var callData = ConvertCall(c, null, address, TimeZone, destinationPoi, callTypes, LookupPoi(destinationPoiLookup, c.LocationPoiId),
						RoutePlanName(routePlanNames, c));
					if (protectedReads.TryGetValue(c.CallId, out var protectedRead))
						ApplyProtectedReadMetadata(callData, protectedRead);
					result.Data.Add(callData);
				}

				await ApplyBigBoardSafeShellAsync(result.Data);
				result.PageSize = result.Data.Count();
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Returns the department's pending calls: saved but not yet dispatched (State 8), oldest first. Pending calls
		/// come from Calls/SaveCall with IsPending, e.g. follow-ups fed in from another system, and wait here for a
		/// dispatcher to send them with Calls/DispatchCallNow.
		/// </summary>
		/// <returns>Array of CallResult objects for each pending call in the department</returns>
		[HttpGet("GetPendingCalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<PendingCallsResult>> GetPendingCalls()
		{
			var result = new PendingCallsResult();
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			var calls = (await ScopeCallsAsync(await _callsService.GetPendingCallsByDepartmentIdAsync(DepartmentId)))
				.OrderBy(x => x.LoggedOn).ToList();
			var destinationPoiLookup = await GetCallPoisAsync(calls);
			var routePlanNames = await GetRoutePlanNamesAsync(DepartmentId, calls);

			if (calls.Any())
			{
				var protectedReads = await ResolveProtectedReadsAsync(calls);

				foreach (var c in calls)
				{
					destinationPoiLookup.TryGetValue(c.DestinationPoiId.GetValueOrDefault(), out var destinationPoi);
					var callData = ConvertCall(c, null, c.Address, TimeZone, destinationPoi, callTypes, LookupPoi(destinationPoiLookup, c.LocationPoiId),
						RoutePlanName(routePlanNames, c));
					if (protectedReads.TryGetValue(c.CallId, out var protectedRead))
						ApplyProtectedReadMetadata(callData, protectedRead);
					result.Data.Add(callData);
				}

				await ApplyIntakeSourcesAsync(DepartmentId, result.Data);
				await ApplyBigBoardSafeShellAsync(result.Data);
				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Returns the years in which the department has calls, newest first.</summary>
		[HttpGet("GetCallYears")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<CallYearsResult>> GetCallYears()
		{
			var years = await _callsService.GetCallYearsByDeptartmentAsync(DepartmentId);
			var result = new CallYearsResult { Data = years, PageSize = years.Count, Status = ResponseHelper.Success };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Most archived calls one GetArchivedCalls page returns.</summary>
		public const int MaxArchivedCallsPageSize = 200;

		/// <summary>
		/// Returns one page of the calls closed in the caller's dispatch scope that were logged in the requested UTC year,
		/// newest first, with their note and attachment counts. Continue with page + 1 while HasMore is true.
		/// </summary>
		/// <param name="year">Year the calls were logged.</param>
		/// <param name="page">Zero-based page number; 0 when omitted.</param>
		/// <param name="pageSize">Calls per page, 1 to 200; 50 when omitted.</param>
		[HttpGet("GetArchivedCalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<ArchivedCallsResult>> GetArchivedCalls(int year, int page = 0, int pageSize = 50)
		{
			if (year is < 1 or > 9999)
				return BadRequest("A valid year is required.");
			if (page < 0)
				return BadRequest("Page starts at 0.");
			if (pageSize is < 1 or > MaxArchivedCallsPageSize)
				return BadRequest($"Page size must be from 1 to {MaxArchivedCallsPageSize}.");

			var closed = await _callsService.GetClosedCallsByDepartmentYearAsync(DepartmentId, year.ToString(CultureInfo.InvariantCulture));
			var ordered = (closed ?? new List<Call>())
				.Where(call => call.State is >= (int)CallStates.Closed and <= (int)CallStates.FalseAlarm)
				.OrderByDescending(call => call.LoggedOn)
				.ThenByDescending(call => call.CallId)
				.ToList();

			// For a group-scoped user, scope can need each call's dispatch rows. So calls are scoped newest first, in chunks
			// that double, only until this page and one call past it are found: the rest of the year is never checked.
			var pageEnd = ((long)page + 1) * pageSize;
			var calls = new List<Call>();
			var start = 0;
			var chunk = pageSize + 1;
			while (start < ordered.Count && calls.Count <= pageEnd)
			{
				var take = Math.Min(chunk, ordered.Count - start);
				calls.AddRange(await ScopeCallsAsync(ordered.GetRange(start, take)));
				start += take;
				chunk = (int)Math.Min(2L * chunk, ordered.Count);
			}

			// Only the page is decrypted, counted and converted.
			var pageCalls = calls.Skip((int)Math.Min((long)page * pageSize, calls.Count)).Take(pageSize).ToList();
			var result = new ArchivedCallsResult { Page = page, HasMore = calls.Count > pageEnd };

			if (pageCalls.Count > 0)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
				var archiveTimeZone = department?.TimeZone;
				var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);
				var destinationPois = await GetCallPoisAsync(pageCalls);
				var protectedReads = await ResolveProtectedReadsAsync(pageCalls);
				// The page's note and attachment counts in one query: loading the rows for ConvertCall to count would load every
				// attachment's file.
				var contentCounts = await _callsService.GetCallContentCountsAsync(DepartmentId, pageCalls.Select(call => call.CallId));

				foreach (var call in pageCalls)
				{
					destinationPois.TryGetValue(call.DestinationPoiId.GetValueOrDefault(), out var destinationPoi);
					var callData = ConvertCall(call, null, call.Address, archiveTimeZone, destinationPoi, callTypes, LookupPoi(destinationPois, call.LocationPoiId));
					if (protectedReads.TryGetValue(call.CallId, out var protectedRead))
						ApplyProtectedReadMetadata(callData, protectedRead);
					ApplyContentCounts(callData, call.CallId, contentCounts);
					result.Data.Add(callData);
				}

				await ApplyBigBoardSafeShellAsync(result.Data);
			}

			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Dispatches a waiting call right now: a pending call, or a scheduled call that has not gone out yet. The call
		/// becomes active and everyone on its dispatch list is notified. Pass DispatchList to replace who it goes to.
		/// </summary>
		/// <param name="input">The call and, optionally, who to send it to</param>
		/// <param name="cancellationToken">The cancellation token</param>
		/// <returns>OK with the call id when it was dispatched; Bad Request when the call is not waiting or has nobody to send it to</returns>
		[HttpPut("DispatchCallNow")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_Update)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsUpdate)]
		public async Task<ActionResult<DispatchCallNowResult>> DispatchCallNow([FromBody] DispatchCallNowInput input, CancellationToken cancellationToken)
		{
			var result = new DispatchCallNowResult();

			if (input == null || !ModelState.IsValid ||
				!int.TryParse(input.CallId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int callId))
				return BadRequest();

			if (!await CanViewOrEditCallAsync(callId, edit: true))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!_pendingCallsService.IsWaitingForDispatch(call))
				return BadRequest("This call is not waiting to be dispatched: it is not pending, or it has already been dispatched or closed.");

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

			if (!string.IsNullOrWhiteSpace(input.DispatchList))
				await ReplaceDispatchListAsync(call, input.DispatchList);

			if (!string.IsNullOrWhiteSpace(input.UnitResponseCodes))
				ResponseCodeSelections.ApplyAll(call.UnitDispatches, ResponseCodeSelections.Parse(input.UnitResponseCodes),
					await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId));

			var outcome = await _pendingCallsService.DispatchNowAsync(call, UserId, cancellationToken);

			if (outcome == DispatchNowOutcome.NoRecipients)
				return BadRequest("Choose who to send this call to (personnel, groups, roles or units) before dispatching it.");

			if (outcome == DispatchNowOutcome.QueueFailed)
				return Problem("The dispatch could not be queued. The call is still waiting; try again.");

			if (outcome != DispatchNowOutcome.Dispatched)
				return BadRequest();

			result.Id = call.CallId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Updated;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Replaces a loaded call's personnel, group, role and unit dispatches with a "P:|G:|R:|U:" list ("0" = everyone),
		/// keeping only ids that belong to the department.
		/// </summary>
		private async Task ReplaceDispatchListAsync(Call call, string dispatchList)
		{
			call.Dispatches ??= new List<CallDispatch>();
			call.GroupDispatches ??= new List<CallDispatchGroup>();
			call.RoleDispatches ??= new List<CallDispatchRole>();
			call.UnitDispatches ??= new List<CallDispatchUnit>();

			var activeUsers = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId);
			List<string> userIds;
			var groupIds = new List<int>();
			var roleIds = new List<int>();
			var unitIds = new List<int>();

			if (dispatchList.Trim() == "0")
			{
				userIds = activeUsers.Where(x => !x.IsDeleted && !x.IsDisabled.GetValueOrDefault()).Select(x => x.UserId).Distinct().ToList();
			}
			else
			{
				var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
				var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);
				var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
				var entries = dispatchList.Split(char.Parse("|"));

				userIds = entries.Where(x => x.StartsWith("P:")).Select(y => y.Substring(2))
					.Where(id => activeUsers.Any(x => x.UserId == id && !x.IsDeleted && !x.IsDisabled.GetValueOrDefault())).Distinct().ToList();
				groupIds = DispatchListHelper.ResolveIds(entries, "G:",
						name => groups.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.DepartmentGroupId)
					.Where(id => groups.Any(x => x.DepartmentGroupId == id)).Distinct().ToList();
				roleIds = DispatchListHelper.ResolveIds(entries, "R:",
						name => roles.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.PersonnelRoleId)
					.Where(id => roles.Any(x => x.PersonnelRoleId == id)).Distinct().ToList();
				unitIds = DispatchListHelper.ResolveIds(entries, "U:",
						name => units.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.UnitId)
					.Where(id => units.Any(x => x.UnitId == id)).Distinct().ToList();
			}

			foreach (var item in call.Dispatches.Where(x => !userIds.Contains(x.UserId)).ToList())
				call.Dispatches.Remove(item);
			foreach (var id in userIds.Where(id => !call.Dispatches.Any(x => x.UserId == id)))
				call.Dispatches.Add(new CallDispatch { CallId = call.CallId, UserId = id });

			foreach (var item in call.GroupDispatches.Where(x => !groupIds.Contains(x.DepartmentGroupId)).ToList())
				call.GroupDispatches.Remove(item);
			foreach (var id in groupIds.Where(id => !call.GroupDispatches.Any(x => x.DepartmentGroupId == id)))
				call.GroupDispatches.Add(new CallDispatchGroup { CallId = call.CallId, DepartmentGroupId = id });

			foreach (var item in call.RoleDispatches.Where(x => !roleIds.Contains(x.RoleId)).ToList())
				call.RoleDispatches.Remove(item);
			foreach (var id in roleIds.Where(id => !call.RoleDispatches.Any(x => x.RoleId == id)))
				call.RoleDispatches.Add(new CallDispatchRole { CallId = call.CallId, RoleId = id });

			CallDispatchUnitReleases.ApplyUnitList(call.UnitDispatches, call.CallId, unitIds, DateTime.UtcNow);
		}

		/// <summary>
		/// Gets all the meta-data around a call, dispatched personnel, units, groups and responses
		/// </summary>
		/// <param name="callId">CallId to get data for</param>
		/// <returns></returns>
		[HttpGet("GetCallHistory")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<CallHistoryResult>> GetCallHistory(int callId)
		{
			var result = new CallHistoryResult();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!IsSystemApiKeyRequest && !await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

			// Attended protected read (plan 7.1): the history entries below embed note text —
			// decrypt with a valid grant or embed REDACTED, never an envelope.
			await _protectedCallReadService.ResolveForReadAsync(DepartmentId, call, ProtectedGrantToken, UserId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			result.Data.Add(new CallHistoryResultData()
			{
				Id = call.CallId.ToString(),
				TimestampUtc = call.LoggedOn,
				Timestamp = call.LoggedOn.TimeConverter(department),
				Type = 0,
				Info = $"Call created"
			});

			if (call.ClosedOn.HasValue)
			{
				result.Data.Add(new CallHistoryResultData()
				{
					Id = call.CallId.ToString(),
					TimestampUtc = call.ClosedOn.Value,
					Timestamp = call.ClosedOn.Value.TimeConverter(department),
					Type = 0,
					Info = $"Call closed"
				});
			}

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			// The call's units as dispatched, deleted ones included.
			var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(call.DepartmentId);
			var unitStates = (await _unitsService.GetUnitStatesForCallAsync(call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UnitId).ToList();
			var actionLogs = (await _actionLogsService.GetActionLogsForCallAsync(call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UserId).ToList();
			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, true, true, true);
			var priority = await _callsService.GetCallPrioritiesByIdAsync(call.DepartmentId, call.Priority, false);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(call.DepartmentId);

			var customStates = await _customStateService.GetAllCustomStatesForDepartmentAsync(call.DepartmentId);
			var defaultUnitStatuses = _customStateService.GetDefaultUnitStatuses();
			var defaultUserStatuses = _customStateService.GetDefaultPersonStatuses();

			// The positions each status was set at go out under See Personnel Locations / See Unit Locations, the rules the map applies.
			var locatablePeople = await GetLocatablePersonIdsAsync(actionLogs.Select(x => x.UserId));
			var locatableUnits = await GetLocatableUnitIdsAsync(unitStates.Select(x => x.UnitId));

			foreach (var actionLog in actionLogs)
			{
				var nameInfo = names.FirstOrDefault(x => x.UserId == actionLog.UserId);
				var state = ResolveStatusDetail(actionLog.ActionTypeId, defaultUserStatuses, customStates, CustomStateTypes.Personnel);
				var statusText = state?.ButtonText ?? (actionLog.ActionTypeId <= CallStatusLinkage.MaxBuiltInStatusId ? actionLog.GetActionText() : "Unknown");

				if (nameInfo != null)
				{
					result.Data.Add(new CallHistoryResultData()
					{
						Id = actionLog.ActionLogId.ToString(),
						TimestampUtc = actionLog.Timestamp,
						Timestamp = actionLog.Timestamp.TimeConverter(department),
						Type = 2,
						Info = $"{nameInfo.LastName},{nameInfo.FirstName} set status to {statusText} at {(locatablePeople.Contains(actionLog.UserId) ? actionLog.GeoLocationData : null)}{LinkSuffix(actionLog.DestinationSource)}",
						DestinationSource = actionLog.DestinationSource
					});
				}
			}

			foreach (var unitLog in unitStates)
			{
				var state = ResolveStatusDetail(unitLog.State, defaultUnitStatuses, customStates, CustomStateTypes.Unit);
				var statusText = state?.ButtonText ?? (unitLog.State <= CallStatusLinkage.MaxBuiltInStatusId ? unitLog.GetStatusText() : "Unknown");
				var unitName = unitLog.Unit?.Name ?? units?.FirstOrDefault(x => x.UnitId == unitLog.UnitId)?.Name ?? "Unknown Unit";

				result.Data.Add(new CallHistoryResultData()
				{
					Id = unitLog.UnitStateId.ToString(),
					TimestampUtc = unitLog.Timestamp,
					Timestamp = unitLog.Timestamp.TimeConverter(department),
					Type = 3,
					Info = $"{unitName} set status to {statusText} at {(locatableUnits.Contains(unitLog.UnitId) ? unitLog.GeoLocationData : null)}{LinkSuffix(unitLog.DestinationSource)}",
					DestinationSource = unitLog.DestinationSource
				});
			}

			foreach (var dispatch in call.Dispatches)
			{
				var nameInfo = names.FirstOrDefault(x => x.UserId == dispatch.UserId);

				if (nameInfo != null)
				{
					result.Data.Add(new CallHistoryResultData()
					{
						TimestampUtc = call.LoggedOn.Add(TimeSpan.FromSeconds(30)),
						Timestamp = call.LoggedOn.Add(TimeSpan.FromSeconds(30)).TimeConverter(department),
						Type = 0,
						Info = $"{nameInfo.LastName}, {nameInfo.FirstName} was dispatched to the call"
					});
				}
			}

			// Members released (stood down) from the call while it stayed open.
			foreach (var release in (call.PersonnelReleases ?? new List<CallPersonnelRelease>()))
			{
				// A member no longer in the department keeps the event, as GetCallExtraData keeps it ("Unknown User").
				var releasedName = names.FirstOrDefault(x => string.Equals(x.UserId, release.UserId, StringComparison.OrdinalIgnoreCase));
				var releasedLabel = releasedName != null ? $"{releasedName.LastName}, {releasedName.FirstName}" : "Unknown User";

				var releasedOn = DateTime.SpecifyKind(release.ReleasedOn, DateTimeKind.Utc);
				result.Data.Add(new CallHistoryResultData()
				{
					TimestampUtc = releasedOn,
					Timestamp = releasedOn.TimeConverter(department),
					Type = 0,
					Info = $"{releasedLabel} was released from the call"
				});
			}

			if (call.GroupDispatches != null && call.GroupDispatches.Any())
			{
				foreach (var groupDispatch in call.GroupDispatches)
				{
					var name = groups.FirstOrDefault(x => x.DepartmentGroupId == groupDispatch.DepartmentGroupId);
					if (name != null)
					{
						result.Data.Add(new CallHistoryResultData()
						{
							TimestampUtc = call.LoggedOn.Add(TimeSpan.FromSeconds(30)),
							Timestamp = call.LoggedOn.Add(TimeSpan.FromSeconds(30)).TimeConverter(department),
							Type = 0,
							Info = $"Group {name.Name} was dispatched to the call"
						});

					}
				}
			}

			if (call.UnitDispatches != null && call.UnitDispatches.Any())
			{
				foreach (var unitDispatch in call.UnitDispatches)
				{
					var unit = units.FirstOrDefault(x => x.UnitId == unitDispatch.UnitId);
					if (unit != null)
					{
						result.Data.Add(new CallHistoryResultData()
						{
							TimestampUtc = call.LoggedOn.Add(TimeSpan.FromSeconds(30)),
							Timestamp = call.LoggedOn.Add(TimeSpan.FromSeconds(30)).TimeConverter(department),
							Type = 0,
							Info = $"Unit {unit.Name} was dispatched to the call"
						});

						if (unitDispatch.IsReleased)
						{
							var releasedOn = DateTime.SpecifyKind(unitDispatch.ReleasedOn.Value, DateTimeKind.Utc);
							result.Data.Add(new CallHistoryResultData()
							{
								TimestampUtc = releasedOn,
								Timestamp = releasedOn.TimeConverter(department),
								Type = 0,
								Info = $"Unit {unit.Name} was released from the call"
							});
						}
					}
				}
			}

			if (call.RoleDispatches != null && call.RoleDispatches.Any())
			{
				foreach (var roleDispatch in call.RoleDispatches)
				{
					var role = roles.FirstOrDefault(x => x.PersonnelRoleId == roleDispatch.RoleId);
					if (role != null)
					{
						result.Data.Add(new CallHistoryResultData()
						{
							TimestampUtc = call.LoggedOn.Add(TimeSpan.FromSeconds(30)),
							Timestamp = call.LoggedOn.Add(TimeSpan.FromSeconds(30)).TimeConverter(department),
							Type = 0,
							Info = $"Role {role.Name} was dispatched to the call"
						});
					}
				}
			}

			if (call.CallNotes != null && call.CallNotes.Any())
			{
				foreach (var note in call.CallNotes)
				{
					var nameInfo = names.FirstOrDefault(x => x.UserId == note.UserId);

					if (nameInfo != null)
					{
						result.Data.Add(new CallHistoryResultData()
						{
							TimestampUtc = note.Timestamp,
							Timestamp = note.Timestamp.TimeConverter(department),
							Type = 1,
							Info = $"{nameInfo.LastName}, {nameInfo.FirstName} added note '{note.Note}'"
						});
					}
				}
			}

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Returns all the calls for the department inclusive in the date range
		/// </summary>
		/// <param name="startDate">Start date as UTC to get calls for</param>
		/// <param name="endDate">End date as UTC to get calls for</param>
		/// <returns>Array of CallResult objects for each call in the department within the range</returns>
		[HttpGet("GetCalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Call_View)]
		[DepartmentApiKeyScope(DepartmentApiKeyScopes.CallsRead)]
		public async Task<ActionResult<ActiveCallsResult>> GetCalls(DateTime startDate, DateTime endDate)
		{
			// Missing query params bind to DateTime.MinValue (0001-01-01), which is below the SQL
			// Server datetime floor (1753-01-01) and throws SqlDateTime overflow at the repository.
			var sqlMinDate = new DateTime(1753, 1, 1);
			if (startDate < sqlMinDate || endDate < sqlMinDate)
				return BadRequest("startDate and endDate are required and must be valid dates (on or after 1753-01-01).");

			if (endDate < startDate)
				return BadRequest("endDate must be on or after startDate.");

			var result = new ActiveCallsResult();
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			// Group-scoped dispatch (off by default) trims this to the caller's area and the calls they are on, as GetCall does.
			var calls = (await ScopeCallsAsync(await _callsService.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, startDate, endDate)))
				.OrderByDescending(x => x.LoggedOn).ToList();
			var destinationPoiLookup = await GetCallPoisAsync(calls);
			var routePlanNames = await GetRoutePlanNamesAsync(DepartmentId, calls);

			if (calls != null && calls.Any())
			{
				var protectedReads = await ResolveProtectedReadsAsync(calls);
				var contentCounts = await _callsService.GetCallContentCountsAsync(DepartmentId, calls.Select(x => x.CallId));

				foreach (var c in calls)
				{
					string address = "";
					if (String.IsNullOrWhiteSpace(c.Address) && c.HasValidGeolocationData())
					{
						var geo = c.GeoLocationData.Split(char.Parse(","));

						if (geo.Length == 2)
						{
							double lat, lng;
							if (double.TryParse(geo[0], out lat) && double.TryParse(geo[1], out lng))
							{
								address = await _geoLocationProvider.GetAddressFromLatLong(lat, lng);
							}
						}
					}
					else
						address = c.Address;

					destinationPoiLookup.TryGetValue(c.DestinationPoiId.GetValueOrDefault(), out var destinationPoi);
					var callData = ConvertCall(c, null, address, TimeZone, destinationPoi, callTypes, LookupPoi(destinationPoiLookup, c.LocationPoiId),
						RoutePlanName(routePlanNames, c));
					ApplyContentCounts(callData, c.CallId, contentCounts);
					if (protectedReads.TryGetValue(c.CallId, out var protectedRead))
						ApplyProtectedReadMetadata(callData, protectedRead);
					result.Data.Add(callData);
				}

				await ApplyIntakeSourcesAsync(DepartmentId, result.Data);
				await ApplyBigBoardSafeShellAsync(result.Data);
				result.PageSize = result.Data.Count();
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// The subject identifiers for a response: only resolved plaintext is returned. An envelope or the REDACTED
		/// placeholder (no grant) comes back as null, with calls.subjectidentifiers in RedactedFields.
		/// </summary>
		private static Dictionary<string, string> ToSubjectIdentifiersResult(string stored)
		{
			if (string.IsNullOrWhiteSpace(stored) || stored == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(stored))
				return null;
			return CallSubjectIdentifiers.TryParse(stored, out var identifiers) && identifiers.Count > 0
				? new Dictionary<string, string>(identifiers, StringComparer.Ordinal)
				: null;
		}

		/// <summary>
		/// The protocols a v4 client asked to attach. Ids alone (the older apps) attach the pick as before; a protocol the client also
		/// sent answers for (ProtocolAnswers) has them scored, and as on the web forms a suggested protocol with questions then
		/// needs them answered and passing.
		/// </summary>
		private static List<ProtocolAttachRequest> ProtocolRequests(List<int> protocolIds, Dictionary<int, List<int>> protocolAnswers,
			Dictionary<int, ProtocolCaseInput> protocolCases = null)
		{
			return (protocolIds ?? new List<int>()).Where(x => x > 0).Distinct().Select(id => new ProtocolAttachRequest
			{
				ProtocolId = id,
				AnswerIds = protocolAnswers != null && protocolAnswers.TryGetValue(id, out var answers) ? answers ?? new List<int>() : null,
				AnswersRequired = protocolAnswers != null && protocolAnswers.ContainsKey(id),
				// P4: the case flow (Omni's dispatch form); null when the client ran none.
				Case = protocolCases != null && protocolCases.TryGetValue(id, out var caseInput) ? caseInput : null
			}).ToList();
		}

		/// <summary>
		/// The call's protocol rows the call reads (GetCall, GetCallExtraData) list: one per protocol, in the call's order. The row
		/// still on the call wins; for a protocol that was only taken off, the latest removal. Removed rows are listed, not hidden:
		/// the store apps read these payloads unchanged, and a protocol the call cited stays part of its record.
		/// </summary>
		public static List<CallProtocol> CallProtocolRowsForRead(IEnumerable<CallProtocol> rows)
		{
			var all = (rows ?? Enumerable.Empty<CallProtocol>()).Where(r => r != null && r.DispatchProtocolId > 0).ToList();
			var chosen = all
				.GroupBy(r => r.DispatchProtocolId)
				.Select(g => g.OrderBy(r => r.IsRemoved ? 1 : 0)
					.ThenByDescending(r => r.RemovedOn ?? DateTime.MaxValue)
					.ThenByDescending(r => r.CallProtocolId)
					.First())
				.ToHashSet();

			return all.Where(chosen.Contains).ToList();
		}

		/// <summary>The note and attachment counts from the grouped query, for calls converted without loading either.</summary>
		private static void ApplyContentCounts(CallResultData callData, int callId, Dictionary<int, CallContentCounts> contentCounts)
		{
			if (contentCounts == null || !contentCounts.TryGetValue(callId, out var counts))
				return;

			callData.NotesCount = counts.NoteCount;
			callData.AudioCount = counts.AudioCount;
			callData.ImgagesCount = counts.ImageCount;
			callData.FileCount = counts.FileCount;
		}

		public static CallResultData ConvertCall(Call call, List<DispatchProtocol> protocol, string geoLocationAddress, string timeZone, Poi destinationPoi = null,
			IEnumerable<CallType> callTypes = null, Poi locationPoi = null, string routePlanName = null)
		{
			var callResult = new CallResultData();

			callResult.CallId = call.CallId.ToString();
			callResult.Priority = call.Priority;
			callResult.Name = StringHelpers.SanitizeHtmlInString(call.Name);

			// Calls created before run cards existed have AlarmLevel 0; normalise to 1 so clients can
			// treat the value as a level number rather than "0 means unknown".
			callResult.AlarmLevel = Math.Max(1, call.AlarmLevel);
			callResult.ActiveRunCardId = call.ActiveRunCardId;

			if (!String.IsNullOrWhiteSpace(call.NatureOfCall))
				callResult.Nature = StringHelpers.SanitizeHtmlInString(call.NatureOfCall);

			if (!String.IsNullOrWhiteSpace(call.Notes))
				callResult.Note = StringHelpers.SanitizeHtmlInString(call.Notes);

			if (call.CallNotes != null)
				callResult.NotesCount = call.CallNotes.Count();
			else
				callResult.NotesCount = 0;

			if (call.Attachments != null)
			{
				callResult.AudioCount = call.Attachments.Count(x => x.CallAttachmentType == (int)CallAttachmentTypes.DispatchAudio);
				callResult.ImgagesCount = call.Attachments.Count(x => x.CallAttachmentType == (int)CallAttachmentTypes.Image);
				callResult.FileCount = call.Attachments.Count(x => x.CallAttachmentType == (int)CallAttachmentTypes.File);
			}
			else
			{
				callResult.AudioCount = 0;
				callResult.ImgagesCount = 0;
				callResult.FileCount = 0;
			}

			if (!String.IsNullOrWhiteSpace(geoLocationAddress))
				callResult.Address = geoLocationAddress;
			else
				callResult.Address = call.Address;

			callResult.DestinationPoiId = call.DestinationPoiId;

			if (destinationPoi != null)
			{
				callResult.DestinationName = PoiDisplayHelper.GetDisplayName(destinationPoi, destinationPoi.Type?.Name);
				callResult.DestinationAddress = destinationPoi.Address;
				callResult.DestinationTypeName = PoiDisplayHelper.GetTypeName(destinationPoi);
				callResult.DestinationPoiTypeId = destinationPoi.Type?.PoiTypeId;
				callResult.DestinationLatitude = destinationPoi.Latitude;
				callResult.DestinationLongitude = destinationPoi.Longitude;
			}
			else if (!call.DestinationPoiId.HasValue && CallLocations.HasFreeDestination(call))
			{
				// A free destination (M0322) fills the same fields clients already read for a POI, so a destination
				// target works without knowing the difference; DestinationPoiId and DestinationName stay null.
				callResult.DestinationAddress = call.DestinationAddress;
				var freePoint = CallLocations.GetFreeDestinationPoint(call);
				if (freePoint.HasValue)
				{
					callResult.DestinationLatitude = freePoint.Value.Latitude;
					callResult.DestinationLongitude = freePoint.Value.Longitude;
				}
			}

			if (!call.DestinationPoiId.HasValue)
			{
				callResult.DestinationGeolocation = call.DestinationGeoLocationData;
				callResult.DestinationWhat3Words = call.DestinationW3W;
			}

			callResult.IndoorMapZoneId = call.IndoorMapZoneId;
			callResult.IndoorMapFloorId = call.IndoorMapFloorId;

			callResult.LocationPoiId = call.LocationPoiId;
			if (locationPoi != null && call.LocationPoiId == locationPoi.PoiId)
				callResult.LocationPoiName = PoiDisplayHelper.GetDisplayName(locationPoi, locationPoi.Type?.Name);

			callResult.RoutePlanId = call.RoutePlanId;
			callResult.RoutePlanName = string.IsNullOrWhiteSpace(call.RoutePlanId) ? null : routePlanName;

			callResult.Geolocation = call.GeoLocationData;
			var displayDepartment = new Department { TimeZone = timeZone };
			callResult.LoggedOn = call.LoggedOn.TimeConverter(displayDepartment);
			callResult.LoggedOnUtc = call.LoggedOn;
			callResult.ReportingUserId = call.ReportingUserId;
			callResult.State = call.State;
			callResult.Number = call.Number;

			if (call.DispatchOn.HasValue)
			{
				callResult.DispatchedOnUtc = call.DispatchOn.Value;
				callResult.DispatchedOn = call.DispatchOn.Value.TimeConverter(displayDepartment);
			}

			if (call.ClosedOn.HasValue)
			{
				callResult.ClosedOnUtc = call.ClosedOn.Value;
				callResult.ClosedOn = call.ClosedOn.Value.TimeConverter(displayDepartment);
				callResult.ClosedByUserId = call.ClosedByUserId;
			}

			callResult.What3Words = call.W3W;
			callResult.ContactName = call.ContactName;
			callResult.ContactInfo = call.ContactNumber;
			callResult.ReferenceId = call.ReferenceNumber;
			callResult.MapPage = call.MapPage;
			callResult.ExternalId = call.ExternalIdentifier;
			callResult.SubjectIdentifiers = ToSubjectIdentifiersResult(call.SubjectIdentifiers);
			callResult.Part2ConsentOnFile = call.Part2ConsentOnFile;
			callResult.IncidentId = call.IncidentNumber;
			callResult.Type = call.Type;
			callResult.TypeId = call.CallTypeId?.ToString();

			callResult.CheckInTimersEnabled = call.CheckInTimersEnabled;
			callResult.RecurringCallId = call.RecurringCallId;
			callResult.CallSource = call.CallSource;

			callResult.Protocols = new List<CallProtocolResultData>();
			if (protocol != null && protocol.Any())
			{
				foreach (var callProtocol in protocol)
				{
					callResult.Protocols.Add(CallProtocolsController.ConvertProtocolData(callProtocol));
				}
			}

			// The call's type icon: the uploaded one, else the built-in map icon the type picked.
			var callType = callTypes == null ? null : CallTypeLink.Find(call, callTypes);
			callResult.TypeIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, callType);
			callResult.TypeMapIcon = TypeIcons.BuiltInIconName(callType);

			return callResult;
		}

		/// <summary>
		/// A call save's custom field values as the service takes them. Entries with no field id name no field and are dropped:
		/// left in, they would fail the check (and the save after the call was written) with a 500 instead of being ignored.
		/// Empty when none were sent.
		/// </summary>
		private static List<UdfFieldValue> ToCallUdfValues(IEnumerable<UdfFieldValueInput> udfValues)
		{
			return udfValues?
				.Where(v => v != null && !string.IsNullOrEmpty(v.UdfFieldId))
				.Select(v => new UdfFieldValue
				{
					UdfFieldId = v.UdfFieldId,
					Value = v.Value
				})
				.ToList() ?? new List<UdfFieldValue>();
		}

		/// <summary>True when the caller administers a group (custom fields shown to group administrators are visible to them).</summary>
		private bool IsCallerGroupAdmin()
		{
			return HttpContext?.User?.Claims
				.Any(c => c.Type.StartsWith(ResgridClaimTypes.Resources.Group + "/", StringComparison.Ordinal)
					&& c.Value == ResgridClaimTypes.Actions.Update) ?? false;
		}

		/// <summary>
		/// Checks a call save's custom field values by the rules the save of those values applies, before the call is
		/// saved. Only the fields visible to the caller are checked. Null when they are acceptable; otherwise the message for
		/// the 400, naming the required fields left blank in the call field policy's wording ("Required call fields are
		/// missing: ...").
		/// </summary>
		private async Task<string> ValidateCallCustomFieldsAsync(int departmentId, List<UdfFieldValue> values, bool isDepartmentAdmin)
		{
			var errors = await _userDefinedFieldsService.ValidateFieldValuesForEntityAsync(departmentId, (int)UdfEntityType.Call, values,
				isDepartmentAdmin, IsCallerGroupAdmin());
			if (errors == null || errors.Count == 0)
				return null;

			var fields = await _userDefinedFieldsService.GetFieldsForActiveDefinitionAsync(departmentId, (int)UdfEntityType.Call);
			return UdfValidationHelper.DescribeFieldErrors(fields, values, errors, "Required call fields are missing: ");
		}

		/// <summary>
		/// The call's contact links after an edit: the stored ones of a kind whose hidden picker sent nothing, as they were, plus
		/// the checked new ones. The primary contact comes first, and a contact is linked once (as primary when it is both).
		/// </summary>
		private static List<CallContact> KeepStoredContactLinks(Call call, List<CallContact> newLinks, bool keepsPrimary, bool keepsAdditional)
		{
			List<CallContact> Stored(int callContactType) => (call.Contacts ?? Enumerable.Empty<CallContact>())
				.Where(x => x != null && x.CallContactType == callContactType && !string.IsNullOrWhiteSpace(x.ContactId))
				.Select(x => new CallContact { DepartmentId = x.DepartmentId, ContactId = x.ContactId, CallContactType = x.CallContactType })
				.ToList();

			var primary = keepsPrimary ? Stored(0).Take(1).ToList() : newLinks.Where(x => x.CallContactType == 0).ToList();
			var additional = keepsAdditional ? Stored(1) : newLinks.Where(x => x.CallContactType == 1).ToList();

			var seen = new HashSet<string>(StringComparer.Ordinal);
			return primary.Concat(additional).Where(x => seen.Add(x.ContactId)).ToList();
		}

		/// <summary>Validates the requested contact links belong to the department; null when any does not, empty when none were requested.</summary>
		private async Task<List<CallContact>> BuildCallContactLinksAsync(int departmentId, string primaryContactId, List<string> additionalContactIds)
		{
			var links = new List<CallContact>();
			var seen = new HashSet<string>(StringComparer.Ordinal);

			async Task<bool> AddAsync(string contactId, int callContactType)
			{
				if (string.IsNullOrWhiteSpace(contactId) || !seen.Add(contactId))
					return true;

				var contact = await _contactsService.GetContactByIdAsync(contactId);
				if (contact == null || contact.IsDeleted || contact.DepartmentId != departmentId)
					return false;

				links.Add(new CallContact { DepartmentId = departmentId, ContactId = contact.ContactId, CallContactType = callContactType });
				return true;
			}

			if (!await AddAsync(primaryContactId, 0))
				return null;

			foreach (var contactId in additionalContactIds ?? new List<string>())
			{
				if (!await AddAsync(contactId, 1))
					return null;
			}

			return links;
		}

		/// <summary>
		/// Fills CallResultData.Contacts for the given calls (Contacts plan Phase A, decision 3a). Contact
		/// names honor the caller's protected-read grant: plaintext with a grant, REDACTED without.
		/// </summary>
		private async Task ApplyCallContactsAsync(int departmentId, IReadOnlyList<KeyValuePair<Call, CallResultData>> pairs)
		{
			var calls = pairs.Select(x => x.Key).Where(x => x?.Contacts != null && x.Contacts.Any()).ToList();
			if (!calls.Any())
				return;

			var summaries = await _contactsService.GetCallContactSummariesAsync(departmentId, calls) ?? new Dictionary<int, List<CallContactSummary>>();
			var contacts = summaries.Values.SelectMany(x => x).Select(x => x.Contact).GroupBy(x => x.ContactId).Select(g => g.First()).ToList();
			if (contacts.Any())
				await _protectedCallReadService.ResolveContactsForReadAsync(departmentId, contacts, ProtectedGrantToken, UserId);

			foreach (var pair in pairs)
			{
				if (pair.Key == null || pair.Value == null || !summaries.TryGetValue(pair.Key.CallId, out var list))
					continue;

				pair.Value.Contacts = list.Select(x => new CallContactResultData
				{
					ContactId = x.Contact.ContactId,
					Name = SafeContactName(x.Contact),
					ContactType = x.Contact.ContactType,
					CallContactType = x.CallContactType,
					HasPreplan = x.HasPreplan,
					AlertNoteCount = x.AlertNoteCount,
					HazardCount = x.HazardCount
				}).ToList();
			}
		}

		/// <summary>A redacted name part collapses the whole display name to the REDACTED placeholder.</summary>
		private static string SafeContactName(Contact contact)
		{
			if (contact == null)
				return null;

			if (contact.FirstName == ProtectedDataEnvelope.RedactionValue || contact.LastName == ProtectedDataEnvelope.RedactionValue ||
				contact.CompanyName == ProtectedDataEnvelope.RedactionValue)
				return ProtectedDataEnvelope.RedactionValue;

			return contact.GetName()?.Trim();
		}

		private static string FirstNonEmpty(params string[] values)
		{
			return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
		}

		/// <summary>
		/// Marks history text for statuses that reached the call without the sender naming it.
		/// </summary>
		private static string LinkSuffix(int? destinationSource)
		{
			if (CallStatusAttribution.IsInferred(destinationSource))
				return " (inferred)";

			if (CallStatusAttribution.IsAutoLinked(destinationSource))
				return " (auto-linked)";

			return string.Empty;
		}

		/// <summary>
		/// Resolves a raw unit state / personnel action type (built-in value or custom status detail id) to its
		/// status detail for labelling. Returns null when the status can't be resolved (e.g. a built-in value with
		/// no default button, or a custom detail from another department).
		/// </summary>
		private static CustomStateDetail ResolveStatusDetail(int rawStatus, List<CustomStateDetail> builtInStatuses, List<CustomState> customStates, CustomStateTypes type)
		{
			// The department's own option of that kind first (deleted ones included), then the built-in value (StatusOptionIds).
			return StatusOptionIds.FindCustom(customStates, type, rawStatus)
				?? builtInStatuses?.FirstOrDefault(x => x.CustomStateDetailId == rawStatus);
		}

		/// <summary>
		/// Group-scoped dispatch for a person's call lists. A department API key acts for its whole department, as
		/// <see cref="CanViewOrEditCallAsync"/> does: its identity is the managing user, whose membership the key does not
		/// depend on, so filtering by that user could hide calls from a valid key.
		/// </summary>
		private async Task<List<Call>> ScopeCallsAsync(List<Call> calls)
		{
			if (IsDepartmentApiKeyRequest)
				return calls ?? new List<Call>();

			return await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, calls);
		}

		/// <summary>
		/// The per-user call check, except for a department API key: the key acts for its department, so the call only has
		/// to belong to it. (The user checks resolve the acting user's active department, which for the managing user need
		/// not be the key's department; the key's scope already limits what it may do.)
		/// </summary>
		private async Task<bool> CanViewOrEditCallAsync(int callId, bool edit)
		{
			if (IsDepartmentApiKeyRequest)
			{
				var call = await _callsService.GetCallByIdAsync(callId, false);
				return call != null && call.DepartmentId == DepartmentId;
			}

			return edit
				? await _authorizationService.CanUserEditCallAsync(UserId, callId)
				: await _authorizationService.CanUserViewCallAsync(UserId, callId);
		}

		/// <summary>Route plan names by id for the calls that name a route (M0322); empty, without a read, when none does.</summary>
		private async Task<Dictionary<string, string>> GetRoutePlanNamesAsync(int departmentId, IEnumerable<Call> calls)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (calls == null || !calls.Any(x => x != null && !string.IsNullOrWhiteSpace(x.RoutePlanId)))
				return names;

			foreach (var plan in await _routeService.GetRoutePlansForDepartmentAsync(departmentId) ?? new List<RoutePlan>())
			{
				if (plan != null && !string.IsNullOrWhiteSpace(plan.RoutePlanId) && plan.DepartmentId == departmentId && !names.ContainsKey(plan.RoutePlanId))
					names[plan.RoutePlanId] = plan.Name;
			}

			return names;
		}

		private static string RoutePlanName(Dictionary<string, string> names, Call call)
		{
			return call != null && !string.IsNullOrWhiteSpace(call.RoutePlanId) && names != null && names.TryGetValue(call.RoutePlanId, out var name) ? name : null;
		}

		/// <summary>The POIs these calls point at (destination and location), by id. A department can hold very many POIs.</summary>
		private async Task<Dictionary<int, Poi>> GetCallPoisAsync(IEnumerable<Call> calls)
		{
			var pois = await _mappingService.GetPOIsByIdsAsync(DepartmentId, calls.SelectMany(x => new[] { x.DestinationPoiId, x.LocationPoiId }));

			return (pois ?? new List<Poi>()).ToDictionary(x => x.PoiId);
		}

		private static Poi LookupPoi(IDictionary<int, Poi> lookup, int? poiId)
		{
			return poiId.HasValue && lookup != null && lookup.TryGetValue(poiId.Value, out var poi) ? poi : null;
		}

		/// <summary>Runs of the call's route (M0322), newest first, with plan and unit names.</summary>
		private async Task<List<CallRouteInstanceResultData>> GetCallRouteInstancesAsync(Call call)
		{
			var results = new List<CallRouteInstanceResultData>();
			if (call == null)
				return results;

			var instances = await _routeService.GetInstancesForCallAsync(call.DepartmentId, call.CallId);
			if (instances == null || instances.Count == 0)
				return results;

			var planNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var planId in instances.Select(x => x.RoutePlanId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				var plan = await _routeService.GetRoutePlanByIdAsync(planId);
				planNames[planId] = plan != null && plan.DepartmentId == call.DepartmentId ? plan.Name : null;
			}

			var units = await _unitsService.GetUnitsForDepartmentAsync(call.DepartmentId) ?? new List<Unit>();

			foreach (var instance in instances)
			{
				results.Add(new CallRouteInstanceResultData
				{
					RouteInstanceId = instance.RouteInstanceId,
					RoutePlanId = instance.RoutePlanId,
					RoutePlanName = instance.RoutePlanId != null && planNames.TryGetValue(instance.RoutePlanId, out var planName) ? planName : null,
					UnitId = instance.UnitId,
					UnitName = units.FirstOrDefault(x => x.UnitId == instance.UnitId)?.Name,
					Status = instance.Status,
					StopsCompleted = instance.StopsCompleted,
					StopsTotal = instance.StopsTotal,
					ActualStartOn = IsoUtc(instance.ActualStartOn),
					ActualEndOn = IsoUtc(instance.ActualEndOn),
					StartReachedOn = IsoUtc(instance.StartReachedOn)
				});
			}

			return results;
		}

		private static string IsoUtc(DateTime? value)
		{
			return value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture) : null;
		}

		private async Task<Poi> GetValidatedDestinationPoiAsync(int? destinationPoiId, int? departmentIdOverride = null)
		{
			if (!destinationPoiId.HasValue || destinationPoiId.Value <= 0)
				return null;

			var deptId = departmentIdOverride ?? DepartmentId;
			return await _mappingService.GetDestinationPOIByIdAsync(deptId, destinationPoiId.Value);
		}
	}
}
