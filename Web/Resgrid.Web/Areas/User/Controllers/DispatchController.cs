using Resgrid.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.BigBoardX;
using Resgrid.Web.Areas.User.Models.Calls;
using Resgrid.Web.Areas.User.Models.Dispatch;
using Resgrid.Model.Identity;
using Resgrid.Web.Areas.User.Models.Home;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using RestSharp;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Resgrid.WebCore.Areas.User.Models.Dispatch;
using System.Text;
using Resgrid.Localization.Areas.User.Dispatch;
using Resgrid.Localization.Areas.User.ScreenText;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class DispatchController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly ICallsService _callsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICommunicationService _communicationService;
		private readonly IQueueService _queueService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly IWorkLogsService _workLogsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IUnitsService _unitsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IEventAggregator _eventAggregator;
		private readonly ICustomStateService _customStateService;
		private readonly ITemplatesService _templatesService;
		private readonly IPdfProvider _pdfProvider;
		private readonly IProtocolsService _protocolsService;
		private readonly IShiftsService _shiftsService;
		private readonly IContactsService _contactsService;
		private readonly IMappingService _mappingService;
		private readonly IUserDefinedFieldsService _userDefinedFieldsService;
		private readonly IUdfRenderingService _udfRenderingService;
		private readonly ICheckInTimerService _checkInTimerService;
		private readonly IWeatherAlertService _weatherAlertService;
		private readonly ICallDispatchStatusService _callDispatchStatusService;
		private readonly ICallResourceReleaseService _callResourceReleaseService;
		private readonly ICallBroadcastOutboxService _callBroadcastOutboxService;
		private readonly IPendingCallsService _pendingCallsService;
		private readonly ICallClosureService _callClosureService;
		private readonly IModerationService _moderationService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Dispatch.Call> _dispatchLocalizer;
		private readonly IStringLocalizer<Resgrid.Localization.Common> _commonLocalizer;
		private readonly ICallLocationHistoryService _callLocationHistoryService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Dispatch.LocationHistory> _locationHistoryLocalizer;
		private readonly IDispatchRecommendationService _dispatchRecommendationService;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly INearestUnitService _nearestUnitService;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IRecordsCutoverService _recordsCutoverService;
		private readonly IRecordsProtectionService _recordsProtection;
		private readonly IIndoorMapService _indoorMapService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Department.Department> _departmentLocalizer;
		private readonly IOutstandingRequirementsService _outstandingRequirementsService;
		private readonly ICallRoutesService _callRoutesService;
		private readonly IProtocolUsageService _protocolUsageService;
		private readonly IRouteService _routeService;
		private readonly IPublicFormRateLimiter _formLimits;

		private readonly ICompositeViewEngine _viewEngine;
		private readonly IWebHostEnvironment _hostEnvironment;
		private readonly ICallPrintDirectionsService _callPrintDirections;
		private readonly IDepartmentAbuseLimiter _abuseLimiter;
		private readonly ISubscriptionsService _subscriptionsService;

		/// <summary>Station printout renders running at once on this server; each one is a wkhtmltopdf process.</summary>
		private static readonly SemaphoreSlim CallExportPdfRenders = new SemaphoreSlim(2, 2);

		public DispatchController(IDepartmentsService departmentsService, IUsersService usersService, ICallsService callsService,
			IDepartmentGroupsService departmentGroupsService, ICommunicationService communicationService, IQueueService queueService,
			Model.Services.IAuthorizationService authorizationService, IWorkLogsService workLogsService, IGeoLocationProvider geoLocationProvider,
						IPersonnelRolesService personnelRolesService, IDepartmentSettingsService departmentSettingsService, IUserProfileService userProfileService,
						IUnitsService unitsService, IActionLogsService actionLogsService, IEventAggregator eventAggregator, ICustomStateService customStateService,
						ITemplatesService templatesService, IPdfProvider pdfProvider, IProtocolsService protocolsService,
						IShiftsService shiftsService, IContactsService contactsService, IMappingService mappingService,
			IUserDefinedFieldsService userDefinedFieldsService, IUdfRenderingService udfRenderingService,
			ICheckInTimerService checkInTimerService, IWeatherAlertService weatherAlertService,
			ICallDispatchStatusService callDispatchStatusService, IModerationService moderationService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Dispatch.Call> dispatchLocalizer, IStringLocalizer<Resgrid.Localization.Common> commonLocalizer,
			IDispatchRecommendationService dispatchRecommendationService, IFeatureToggleService featureToggleService,
			IProtectedReadService protectedReadService, IRecordsCutoverService recordsCutoverService, IRecordsProtectionService recordsProtection,
			IDispatchScopeService dispatchScopeService, INearestUnitService nearestUnitService,
			ICallLocationHistoryService callLocationHistoryService, IStringLocalizer<Resgrid.Localization.Areas.User.Dispatch.LocationHistory> locationHistoryLocalizer,
			IPendingCallsService pendingCallsService, ICallClosureService callClosureService, IIndoorMapService indoorMapService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Department.Department> departmentLocalizer,
			IOutstandingRequirementsService outstandingRequirementsService, ICallResourceReleaseService callResourceReleaseService,
			ICallBroadcastOutboxService callBroadcastOutboxService, ICallRoutesService callRoutesService, IRouteService routeService,
			IPublicFormRateLimiter formLimits, ICompositeViewEngine viewEngine, IWebHostEnvironment hostEnvironment,
			ICallPrintDirectionsService callPrintDirections, IDepartmentAbuseLimiter abuseLimiter, ISubscriptionsService subscriptionsService,
			IProtocolUsageService protocolUsageService)
		{
			_protocolUsageService = protocolUsageService;
			_subscriptionsService = subscriptionsService;
			_abuseLimiter = abuseLimiter;
			_callPrintDirections = callPrintDirections;
			_viewEngine = viewEngine;
			_hostEnvironment = hostEnvironment;
			_callRoutesService = callRoutesService;
			_routeService = routeService;
			_formLimits = formLimits;
			_callResourceReleaseService = callResourceReleaseService;
			_callBroadcastOutboxService = callBroadcastOutboxService;
			_outstandingRequirementsService = outstandingRequirementsService;
			_callLocationHistoryService = callLocationHistoryService;
			_locationHistoryLocalizer = locationHistoryLocalizer;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_callsService = callsService;
			_departmentGroupsService = departmentGroupsService;
			_communicationService = communicationService;
			_queueService = queueService;
			_authorizationService = authorizationService;
			_workLogsService = workLogsService;
			_geoLocationProvider = geoLocationProvider;
			_personnelRolesService = personnelRolesService;
			_departmentSettingsService = departmentSettingsService;
			_userProfileService = userProfileService;
			_unitsService = unitsService;
			_actionLogsService = actionLogsService;
			_eventAggregator = eventAggregator;
			_customStateService = customStateService;
			_templatesService = templatesService;
			_pdfProvider = pdfProvider;
			_protocolsService = protocolsService;
			_shiftsService = shiftsService;
			_contactsService = contactsService;
			_mappingService = mappingService;
			_userDefinedFieldsService = userDefinedFieldsService;
			_udfRenderingService = udfRenderingService;
			_checkInTimerService = checkInTimerService;
			_weatherAlertService = weatherAlertService;
			_callDispatchStatusService = callDispatchStatusService;
			_pendingCallsService = pendingCallsService;
			_callClosureService = callClosureService;
			_moderationService = moderationService;
			_dispatchLocalizer = dispatchLocalizer;
			_commonLocalizer = commonLocalizer;
			_dispatchRecommendationService = dispatchRecommendationService;
			_dispatchScopeService = dispatchScopeService;
			_nearestUnitService = nearestUnitService;
			_featureToggleService = featureToggleService;
			_protectedReadService = protectedReadService;
			_recordsCutoverService = recordsCutoverService;
			_recordsProtection = recordsProtection;
			_indoorMapService = indoorMapService;
			_departmentLocalizer = departmentLocalizer;
		}
		#endregion Private Members and Constructors

		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> Index()
		{
			return await Dashboard();
		}

		[Authorize(Policy = ResgridResources.Call_View)]

		public async Task<IActionResult> Dashboard()
		{
			var model = new CallsDashboardModel();

			var address = await _departmentSettingsService.GetBigBoardCenterAddressDepartmentAsync(DepartmentId);
			var center = await _departmentSettingsService.GetBigBoardCenterGpsCoordinatesDepartmentAsync(DepartmentId);

			if (center != null)
			{
				var points = center.Split(char.Parse(","));

				if (points != null && points.Length == 2)
				{
					model.Latitude = points[0];
					model.Longitude = points[1];
				}
			}
			else if (address != null)
			{
				string coordinates =
					await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3} {4}", address.Address1,
						address.City, address.State, address.PostalCode, address.Country));

				if (!String.IsNullOrEmpty(coordinates))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coordinates.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						model.Latitude = newLat.ToString();
						model.Longitude = newLon.ToString();
					}
				}
			}

			model.NewCall = new Resgrid.Model.Call();

			// Named: Index() delegates here, and an unnamed View() would look for an Index view that does not exist.
			return View(nameof(Dashboard), model);
		}

		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> ArchivedCalls()
		{
			var model = new CallsDashboardModel();
			model.Years = new List<SelectListItem>();

			var years = await _callsService.GetCallYearsByDeptartmentAsync(DepartmentId);

			if (years != null && years.Any())
			{
				foreach (var year in years)
				{
					model.Years.Add(new SelectListItem(year, year));
				}
				model.Year = years[0];
			}

			return View(model);
		}

		[Authorize(Policy = ResgridResources.Call_View)]
		public IActionResult ScheduledCalls()
		{
			return View();
		}

		/// <summary>
		/// Calls saved but not yet dispatched (Pending): fed in from another system, or entered for later. A dispatcher
		/// opens one, chooses who to send it to and dispatches it.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public IActionResult PendingCalls()
		{
			return View();
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> NewCall()
		{
			if (!await _authorizationService.CanUserCreateCallAsync(UserId, DepartmentId))
				return Unauthorized();

			var model = new NewCallView();
			model.Call = new Resgrid.Model.Call();

			// Default the check-in timers checkbox from the department auto-enable setting,
			// mirroring API call creation when no explicit value is supplied
			model.Call.CheckInTimersEnabled = await _departmentSettingsService.GetCheckInTimersAutoEnableForNewCallsAsync(DepartmentId);

			model = await FillNewCallView(model);

			return View(model);
		}

		/// <summary>
		/// The linked calls and dispatch lists the call forms post as one form key per selected item. Read the same way
		/// they are unpacked when saving, so the policy sees what was actually submitted. Protocols are not here: a posted
		/// protocol id only counts once it is known to be this department's (HasOwnedPostedProtocolsAsync).
		/// </summary>
		private sealed class PostedCallSelections
		{
			public bool HasLinkedCall { get; init; }
			public bool HasDispatchList { get; init; }

			public static PostedCallSelections From(IFormCollection collection)
			{
				var keys = collection?.Keys?.ToList() ?? new List<string>();

				bool HasKeyStartingWith(string prefix) => keys.Any(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

				return new PostedCallSelections
				{
					// The same keys the save reads (PostedLinkedCall.FromForm): one it would skip does not satisfy the policy.
					HasLinkedCall = PostedLinkedCall.FromForm(collection).Count > 0,
					// Only the four prefixes the dispatch lists actually post. A bare "dispatch" prefix also
					// swallows anything else the form happens to name that way.
					HasDispatchList = HasKeyStartingWith("dispatchUser_") ||
									  HasKeyStartingWith("dispatchGroup_") ||
									  HasKeyStartingWith("dispatchUnit_") ||
									  HasKeyStartingWith("dispatchRole_")
				};
			}
		}

		/// <summary>
		/// The text of a rich-text note. An untouched editor posts markup such as "&lt;p&gt;&lt;br&gt;&lt;/p&gt;", which is not a
		/// note and must not satisfy a required one.
		/// </summary>
		private static string NoteText(string html) =>
			string.IsNullOrWhiteSpace(html)
				? html
				: System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", " ")).Trim();

		/// <summary>
		/// The protocols a call form asked to attach, with the answers it collected: every protocol the post names
		/// (selectedProtocol_{id}, and activeProtocol_{id} / pendingProtocol_{id} from pages opened before P0, whatever their
		/// value) and each chosen answer (protocolAnswer_{protocolId}_{questionId} = answer id). Nothing else in the post is
		/// used: the code, the pass/fail flag and the score are the server's to decide (D15).
		/// </summary>
		private static List<ProtocolAttachRequest> PostedProtocolRequests(IFormCollection collection)
		{
			var ids = new List<int>();
			var answers = new Dictionary<int, List<int>>();
			var cases = new Dictionary<int, ProtocolCaseInput>();

			foreach (var key in collection?.Keys ?? Enumerable.Empty<string>())
			{
				// P4: the case flow's answers and any determinant override (protocolCase_{protocolId} = JSON); the server walks the graph.
				if (key.StartsWith("protocolCase_", StringComparison.Ordinal) && int.TryParse(key.Substring("protocolCase_".Length), out var caseProtocolId) && caseProtocolId > 0)
				{
					var input = ProtocolCaseInput.Parse(collection[key].FirstOrDefault());
					if (input != null)
						cases[caseProtocolId] = input;
				}

				foreach (var prefix in new[] { "selectedProtocol_", "activeProtocol_", "pendingProtocol_" })
				{
					if (key.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(key.Substring(prefix.Length), out var id) && id > 0 && !ids.Contains(id))
						ids.Add(id);
				}

				if (key.StartsWith("protocolAnswer_", StringComparison.Ordinal))
				{
					var parts = key.Substring("protocolAnswer_".Length).Split('_');
					if (parts.Length == 2 && int.TryParse(parts[0], out var protocolId) && int.TryParse(collection[key].FirstOrDefault(), out var answerId))
					{
						if (!answers.TryGetValue(protocolId, out var list))
							answers[protocolId] = list = new List<int>();

						list.Add(answerId);
					}
				}
			}

			return ids.Select(id => new ProtocolAttachRequest
			{
				ProtocolId = id,
				AnswerIds = answers.TryGetValue(id, out var chosen) ? chosen : new List<int>(),
				// The web forms run the question flow, so a suggested protocol with questions needs them answered.
				AnswersRequired = true,
				Case = cases.TryGetValue(id, out var caseInput) ? caseInput : null
			}).ToList();
		}

		/// <summary>
		/// The CallProtocol rows for the protocols the form posted, decided by the server: only this department's enabled
		/// protocols, triggers re-evaluated for the call's type, priority and logged time, the score recomputed from the chosen
		/// answers, and the code taken from the protocol itself. A protocol already on the call is not added again.
		/// </summary>
		private async Task<ProtocolAttachResult> PreparePostedProtocolsAsync(Resgrid.Model.Call call, IFormCollection collection, IEnumerable<CallProtocol> alreadyOnCall, bool storeSnapshots)
		{
			var requests = PostedProtocolRequests(collection);
			// Never the call's bound Protocols on a new call: only rows already stored on an existing call count as on it.
			alreadyOnCall ??= new List<CallProtocol>();

			return requests.Count == 0
				? new ProtocolAttachResult()
				: await _protocolsService.PrepareCallProtocolsAsync(DepartmentId, call, requests, UserId, alreadyOnCall, storeSnapshots);
		}

		/// <summary>
		/// True when the post carries a protocol that will be attached to the call. This is what a required Protocols field
		/// is checked against: a posted id that is refused on save (another department's, a disabled or deleted one, or a
		/// suggested one whose questions were not answered) must not satisfy the requirement and leave the call saved without.
		/// </summary>
		private async Task<bool> HasAttachablePostedProtocolsAsync(Resgrid.Model.Call call, IFormCollection collection)
		{
			var stored = call != null && call.CallId > 0 ? call.Protocols : null;
			return (await PreparePostedProtocolsAsync(call, collection, stored, false)).Attached.Count > 0;
		}

		/// <summary>How often, and how many times, Update Call re-reads a call whose dispatch claim is still outstanding.</summary>
		private static readonly TimeSpan DispatchClaimPollInterval = TimeSpan.FromMilliseconds(100);
		private const int DispatchClaimPolls = 20;

		/// <summary>
		/// The stored call once no live dispatch claim is outstanding on it. The scheduled-calls worker claims a due call
		/// (HasBeenDispatched set, DispatchClaimedOn stamped) before it pages, then completes the claim, or gives it back with
		/// HasBeenDispatched false when the queue refuses the page. A claim lasts one queue write, so the read waits about two
		/// seconds for it to end. One still outstanding after that keeps the flag set: a give-back after the save still finds the
		/// row it expects and puts the call back to waiting, and a completion keeps it sent. An abandoned claim is not waited on.
		/// </summary>
		private async Task<Resgrid.Model.Call> ReadSettledDispatchStateAsync(int callId)
		{
			var current = await _callsService.GetCallByIdAsync(callId);
			for (var poll = 0; poll < DispatchClaimPolls && current != null && current.HasBeenDispatched == true &&
				current.DispatchClaimedOn.HasValue && !CallDispatchClaims.IsAbandoned(current, DateTime.UtcNow); poll++)
			{
				// Not tied to the request: the links this edit took off the call are already deleted, so the save must still run.
				await Task.Delay(DispatchClaimPollInterval, CancellationToken.None);
				current = await _callsService.GetCallByIdAsync(callId);
			}

			return current;
		}

		/// <summary>
		/// Adds a model error for every field the department's new-call policy requires that the call would be left
		/// without, named by the label the department sees on its settings screen.
		/// </summary>
		private void AddFieldPolicyErrors(NewCallFieldPolicy policy, NewCallFieldValues values)
		{
			foreach (var violation in NewCallFieldPolicyValidator.Validate(policy, values))
			{
				ModelState.AddModelError($"NewCallField_{violation.Key}",
					string.Format(_dispatchLocalizer["NewCallFieldRequired"].Value, _departmentLocalizer[$"NewCallField_{violation.Key}"].Value));
			}
		}

		/// <summary>
		/// The custom field values a call form posts. Keys named "udf_&lt;id&gt;" carry the submitted value; keys named
		/// "udf_&lt;id&gt;_exists" are hidden sentinels posted for every rendered field that may post nothing (an unticked
		/// checkbox). A sentinel without its value key still yields an empty entry, so a stored value is cleared and a
		/// required field left blank is caught.
		/// </summary>
		private static List<UdfFieldValue> ReadPostedUdfValues(IFormCollection collection)
		{
			if (collection == null)
				return new List<UdfFieldValue>();

			var udfValues = collection.Keys
				.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
				.Select(k => new UdfFieldValue
				{
					UdfFieldId = k.Substring(4),
					Value = collection[k]
				})
				.ToList();

			// For every sentinel whose "udf_<id>" key was NOT posted, add a clearing entry.
			var submittedIds = new HashSet<string>(udfValues.Select(v => v.UdfFieldId));
			var clearingValues = collection.Keys
				.Where(k => k.StartsWith("udf_") && k.EndsWith("_exists"))
				.Select(k => k.Substring(4, k.Length - 4 - "_exists".Length))
				.Where(id => !submittedIds.Contains(id))
				.Select(id => new UdfFieldValue
				{
					UdfFieldId = id,
					Value = string.Empty
				});
			udfValues.AddRange(clearingValues);

			return udfValues;
		}

		/// <summary>
		/// Adds a model error for every custom field the call form breaks the department's rules on (a required one left
		/// blank), checked before anything is saved by the check the save of the values applies, so a form this passes is
		/// not refused by the save after the call is stored. Only the fields the user can see are checked. Returns the custom
		/// fields drawn again with what was posted when the form is being refused (for this or any earlier reason), so nothing
		/// has to be entered twice; null when it is not.
		/// </summary>
		private async Task<string> ApplyCallCustomFieldRulesAsync(List<UdfFieldValue> udfValues)
		{
			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call);
			if (udfDefinition == null)
				return null;

			bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
			var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call, isDeptAdmin, isGroupAdmin)
				?? new List<UdfField>();

			// The save's own check, not ValidateFieldValues over the fields shown: that one passes values for fields the form
			// no longer has, which the save then refuses whole after the call is already stored.
			var errors = await _userDefinedFieldsService.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, udfValues, isDeptAdmin, isGroupAdmin)
				?? new Dictionary<string, List<string>>();
			var shownFieldIds = udfFields.Select(f => f.UdfFieldId).ToHashSet(StringComparer.Ordinal);
			var hasValuesForOtherFields = false;

			foreach (var fieldErrors in errors)
			{
				// A value for a field the form does not show: every publish of the definition gives its fields new ids, so a
				// form opened before an administrator published it again posts the old ones. One message asks for the fields
				// again (they are drawn below as now defined) rather than one "not visible" error per old id.
				if (!shownFieldIds.Contains(fieldErrors.Key))
				{
					hasValuesForOtherFields = true;
					continue;
				}

				foreach (var message in fieldErrors.Value)
					ModelState.AddModelError("udf_" + fieldErrors.Key, message);
			}

			if (hasValuesForOtherFields)
				ModelState.AddModelError(string.Empty, _dispatchLocalizer["CallCustomFieldsChanged"].Value);

			return ModelState.IsValid ? null : _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, udfValues);
		}

		/// <summary>The TempData key of the notice Update Call shows when a call was saved without its custom field values.</summary>
		public const string CallCustomFieldsNotSavedKey = "CallCustomFieldsNotSaved";

		/// <summary>
		/// Saves the custom field values of a call the form has just stored, and reports whether they were saved. They were
		/// checked before the call was stored, but an administrator can publish the definition again in between, and the
		/// save then refuses them whole. The call itself is stored by then and must not be stored again, so a refusal is not
		/// dropped without a word: the notice is left for the call's edit page (where the caller sends the dispatcher instead
		/// of the usual page) and the fields can be filled in there.
		/// </summary>
		private async Task<bool> SaveCallCustomFieldsAsync(int callId, List<UdfFieldValue> udfValues, CancellationToken cancellationToken)
		{
			if (udfValues == null || !udfValues.Any())
				return true;

			bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
			var errors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, callId.ToString(),
				udfValues, UserId, isDeptAdmin, isGroupAdmin, cancellationToken);

			if (errors == null || errors.Count == 0)
				return true;

			TempData[CallCustomFieldsNotSavedKey] = _dispatchLocalizer["CallCustomFieldsNotSaved"].Value;
			return false;
		}

		/// <summary>The call's edit page, where a call stored without its custom field values gets them (the notice says why).</summary>
		private IActionResult RedirectToEnterCallCustomFields(int callId) =>
			RedirectToAction("UpdateCall", "Dispatch", new { Area = "User", callId });

		/// <summary>
		/// Adds a model error for every field the department's new-call policy requires but the new (or archived) call
		/// form left blank. <paramref name="unsupportedKeys"/> are fields that form has no way to collect.
		/// </summary>
		private async Task ApplyNewCallFieldPolicyAsync(NewCallView model, IFormCollection collection, params string[] unsupportedKeys)
		{
			var policy = model.FieldPolicy;

			if (policy == null || policy.IsEmpty)
				return;

			var selections = PostedCallSelections.From(collection);
			// Only looked up when the answer decides something: the department requires a protocol on the call.
			var hasProtocols = policy.IsRequired(NewCallFieldKeys.Protocols) && await HasAttachablePostedProtocolsAsync(model.Call, collection);

			var values = new NewCallFieldValues
			{
				Note = NoteText(model.Call?.Notes),
				Address = model.Call?.Address,
				// A placed pin. An address alone does not count even though it is geocoded on save, matching the v4
				// SaveCall, which also checks the policy before geocoding.
				Geolocation = model.PostedGeoLocation(),
				What3Words = model.What3Word,
				ContactName = model.Call?.ContactName,
				ContactInfo = model.Call?.ContactNumber,
				ExternalId = model.Call?.ExternalIdentifier,
				IncidentId = model.Call?.IncidentNumber,
				ReferenceId = model.Call?.ReferenceNumber,
				MapPage = model.Call?.MapPage,
				PrimaryContactId = model.PrimaryContact,
				DestinationPoiId = model.Call?.DestinationPoiId,
				// The destination field covers a free destination too (M0322): an address or a point satisfies it, as on v4.
				DestinationAddress = model.ShowsDestination() ? model.Call?.DestinationAddress : null,
				DestinationGeolocation = model.ShowsDestination() ? model.PostedDestinationPoint() : null,
				DestinationW3W = model.ShowsDestination() ? model.Call?.DestinationW3W : null,
				IndoorMapZoneId = collection?["IndoorMapZoneId"].FirstOrDefault(),
				HasProtocols = hasProtocols,
				HasLinkedCall = selections.HasLinkedCall,
				DispatchOn = model.ScheduleDispatchDate,
				HasDispatchList = selections.HasDispatchList,
				IsPending = model.SaveAsPending
			}.Unsupported(unsupportedKeys);

			// No contacts to pick (none in the department, or no Security > View Contacts): the form has no picker.
			if (model.ContactsList == null)
				values.Unsupported(NewCallFieldKeys.PrimaryContact);

			AddFieldPolicyErrors(policy, values);
		}

		/// <summary>
		/// Everyone an "All Call" dispatches: the department's members who can be dispatched at all (not deleted, disabled
		/// or hidden -- the same people the personnel list offers).
		/// </summary>
		private async Task<List<string>> GetAllCallUserIdsAsync()
		{
			var members = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>();

			return members
				.Where(x => !x.IsDeleted && !x.IsDisabled.GetValueOrDefault() && !x.IsHidden.GetValueOrDefault())
				.Select(x => x.UserId)
				.Distinct()
				.ToList();
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> NewCall(NewCallView model, IFormCollection collection, CancellationToken cancellationToken, [Bind(Prefix = "Call")] NewCallFields fields = null)
		{
			if (!await _authorizationService.CanUserCreateCallAsync(UserId, DepartmentId))
				return Unauthorized();

			if (model.Call?.CallId > 0 || !string.IsNullOrWhiteSpace(model.Call?.Number)
				|| collection.ContainsKey("Call.CallId") || collection.ContainsKey("Call.IdValue") || collection.ContainsKey("Call.Number"))
				return BadRequest();

			model.Call = fields?.CreateCall() ?? model.Call ?? new Resgrid.Model.Call();

			model = await FillNewCallView(model);
			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call?.DestinationPoiId);

			if (model.Call?.DestinationPoiId.HasValue == true && model.Call.DestinationPoiId.Value > 0 && destinationPoi == null)
				ModelState.AddModelError("Call.DestinationPoiId", _dispatchLocalizer["InvalidDestinationPoi"].Value);

			// Location POI, route and free destination (M0322), refused as the v4 SaveCall refuses them.
			var callLocations = await ReadPostedCallLocationsAsync(model, model.Call);

			// The form posts the pin only as Latitude/Longitude. Call.GeoLocationData is model-bound, so drop anything
			// posted into it (as with CallFormData below) rather than let an unchecked value satisfy the policy or be saved.
			if (model.Call != null)
				model.Call.GeoLocationData = null;

			if (model.HasInvalidPin())
				ModelState.AddModelError(nameof(model.Latitude), _dispatchLocalizer["InvalidCallCoordinates"].Value);

			// Same policy the apps apply and the v4 API enforces: a call-taker cannot forward an
			// incident to the field until the information the crews need is on it. Departments with no
			// policy configured are unaffected.
			await ApplyNewCallFieldPolicyAsync(model, collection);

			// Custom fields the department requires are held to the same standard, before the call is saved rather than
			// after it (when a missing one only dropped every value). A refused form keeps what was posted in them.
			var udfValues = ReadPostedUdfValues(collection);
			var postedUdfFormHtml = await ApplyCallCustomFieldRulesAsync(udfValues);
			if (postedUdfFormHtml != null)
				model.UdfFormHtml = postedUdfFormHtml;

			// The linked calls, checked as Add Archived Call and the v4 SaveCall check them (each a call of this department
			// that is still there) and listed again on a refused form. The picker only offers this department's calls, so
			// any other id was edited into the post.
			model.PostedLinkedCalls = await ReadPostedLinkedCallsAsync(collection, model.Department);

			if (ModelState.IsValid)
			{
				model.Call.ReportingUserId = UserId;
				model.Call.LoggedOn = DateTime.UtcNow;
				model.Call.DepartmentId = DepartmentId;
				model.Call.Priority = (int)model.CallPriority;
				// Saved as pending, the call waits in Pending Calls and nobody is notified until a dispatcher sends it.
				model.Call.State = model.SaveAsPending ? (int)CallStates.Pending : (int)CallStates.Active;

				// Forms module is disabled. The hidden field is model-bound, so drop anything posted
				// into it rather than trusting the client not to send form data.
				model.Call.CallFormData = null;
				model.Call.NatureOfCall = System.Net.WebUtility.HtmlDecode(model.Call.NatureOfCall);
				model.Call.Notes = System.Net.WebUtility.HtmlDecode(model.Call.Notes);

				if (!String.IsNullOrWhiteSpace(model.What3Word))
					model.Call.W3W = model.What3Word;

				model.Call.DestinationPoiId = destinationPoi?.PoiId;
				ApplyPostedCallLocations(model.Call, callLocations, destinationPoi);

				if (model.Call.Type == _dispatchLocalizer["NoType"].Value)
					model.Call.Type = null;

				var pin = model.PostedGeoLocation();
				if (pin != null)
					model.Call.GeoLocationData = pin;
				// Address typed with no pin placed: locate it the same way the v4 SaveCall does, so the call
				// still gets a map in the web and mobile apps.
				else if (!string.IsNullOrWhiteSpace(model.Call.Address))
					model.Call.GeoLocationData = await _geoLocationProvider.GetLatLonFromAddress(model.Call.Address);

				// Check-in timers. A department that hides the checkbox gets its "auto-enable for new calls" setting, the
				// same default the v4 SaveCall applies when a client sends nothing.
				if (model.IsFieldVisible(NewCallFieldKeys.CheckInTimers))
				{
					var checkInTimersValue = collection["Call.CheckInTimersEnabled"].FirstOrDefault();
					model.Call.CheckInTimersEnabled = !string.IsNullOrEmpty(checkInTimersValue) && checkInTimersValue.Contains("true", StringComparison.OrdinalIgnoreCase);
				}
				else
				{
					model.Call.CheckInTimersEnabled = await _departmentSettingsService.GetCheckInTimersAutoEnableForNewCallsAsync(DepartmentId);
				}

				// 42 CFR Part 2 consent is a dispatcher-set flag; subject identifiers come only from integrations (v4 API),
				// never from a posted form.
				var part2ConsentValue = collection["Call.Part2ConsentOnFile"].FirstOrDefault();
				model.Call.Part2ConsentOnFile = !string.IsNullOrEmpty(part2ConsentValue) && part2ConsentValue.Contains("true", StringComparison.OrdinalIgnoreCase);
				model.Call.SubjectIdentifiers = null;

				// Indoor map zone
				var indoorMapZoneId = collection["IndoorMapZoneId"].FirstOrDefault();
				var indoorMapFloorId = collection["IndoorMapFloorId"].FirstOrDefault();
				if (!String.IsNullOrWhiteSpace(indoorMapZoneId))
				{
					model.Call.IndoorMapZoneId = indoorMapZoneId;
					model.Call.IndoorMapFloorId = indoorMapFloorId;
				}

				List<string> dispatchingUserIds = new List<string>();
				List<int> dispatchingGroupIds = new List<int>();
				List<int> dispatchingUnitIds = new List<int>();
				List<int> dispatchingRoleIds = new List<int>();

				var postedSelection = PostedDispatchSelection.FromForm(collection);
				dispatchingUserIds.AddRange(postedSelection.UserIds);
				// Only a unit the form offered: a current (non-deleted) unit of this department the editor can see.
				dispatchingUnitIds.AddRange(postedSelection.UnitIds.Where(id => model.Units != null && model.Units.Any(u => u.UnitId == id)));
				dispatchingGroupIds.AddRange(await KeepDepartmentGroupIdsAsync(postedSelection.GroupIds));
				dispatchingRoleIds.AddRange(await KeepDepartmentRoleIdsAsync(postedSelection.RoleIds));

				// All Call: offered only when the department hides every recipient list. Left off, the call pages nobody.
				var allCallUserIds = model.AllCall && model.OffersAllCall
					? new HashSet<string>(await GetAllCallUserIdsAsync())
					: new HashSet<string>();

				foreach (var userId in allCallUserIds.Where(x => !dispatchingUserIds.Contains(x)))
					dispatchingUserIds.Add(userId);

				model.Call.Dispatches = new Collection<CallDispatch>();

				// Add all users dispatch's
				if (dispatchingUserIds.Any())
				{
					foreach (var userId in dispatchingUserIds)
					{
						// An All Call recipient was just read from the active members; only a picked one needs checking.
						if (!allCallUserIds.Contains(userId))
						{
							var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId, false);
							if (member == null || member.IsDisabled.GetValueOrDefault() || member.IsDeleted)
								continue;
						}

						CallDispatch cd = new CallDispatch();
						cd.UserId = userId;

						model.Call.Dispatches.Add(cd);
					}
				}

				// Add all groups dispatch's
				if (dispatchingGroupIds.Any())
				{
					model.Call.GroupDispatches = new List<CallDispatchGroup>();

					foreach (var id in dispatchingGroupIds)
					{
						CallDispatchGroup dispatch = new CallDispatchGroup();
						dispatch.DepartmentGroupId = id;

						model.Call.GroupDispatches.Add(dispatch);
					}
				}

				// Add all unit dispatch's
				if (dispatchingUnitIds.Any())
				{
					model.Call.UnitDispatches = new List<CallDispatchUnit>();

					foreach (var id in dispatchingUnitIds)
					{
						CallDispatchUnit dispatch = new CallDispatchUnit();
						dispatch.UnitId = id;

						model.Call.UnitDispatches.Add(dispatch);
					}
				}

				// Add all role dispatch's
				if (dispatchingRoleIds.Any())
				{
					model.Call.RoleDispatches = new List<CallDispatchRole>();

					foreach (var id in dispatchingRoleIds)
					{
						CallDispatchRole dispatch = new CallDispatchRole();
						dispatch.RoleId = id;

						model.Call.RoleDispatches.Add(dispatch);
					}
				}

				// The server decides which protocols go on the call and records the answers, score and source (D4, D15, D22).
				model.Call.Protocols = (await PreparePostedProtocolsAsync(model.Call, collection, null, true)).Attached;

				// The linked calls checked above (each one this department's, once).
				model.Call.References = new List<CallReference>();
				foreach (var link in model.PostedLinkedCalls ?? new List<PostedLinkedCall>())
				{
					model.Call.References.Add(new CallReference
					{
						TargetCallId = link.CallId,
						AddedOn = DateTime.UtcNow,
						AddedByUserId = UserId,
						Note = link.Note
					});
				}

			// Handle scheduled dispatch (a pending call has no time: the dispatcher decides when it goes out)
			if (model.ScheduleDispatchDate.HasValue && !model.SaveAsPending)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
				var dispatchUtc = DateTimeHelpers.ConvertToUtc(
					DateTime.SpecifyKind(model.ScheduleDispatchDate.Value, DateTimeKind.Unspecified),
					department.TimeZone);

				// Validate dispatch is at least 15 minutes in the future
				if (dispatchUtc <= DateTime.UtcNow.AddMinutes(15))
				{
					ModelState.AddModelError("ScheduleDispatchDate", _dispatchLocalizer["ScheduleDispatchValidationError"].Value);
					return View("NewCall", model);
				}
				model.Call.DispatchOn = dispatchUtc;
				model.Call.HasBeenDispatched = false;
			}

				var shouldDispatchNow = !model.SaveAsPending && (!model.Call.DispatchOn.HasValue || model.Call.DispatchOn.Value <= DateTime.UtcNow);

				// Only contacts the form offered (this department's, and only with Security > View Contacts).
				var offeredContacts = model.Contacts ?? new List<Contact>();
				model.Call.Contacts = new List<CallContact>();
				if (!String.IsNullOrWhiteSpace(model.PrimaryContact) && offeredContacts.Any(x => x.ContactId == model.PrimaryContact))
				{
					CallContact contact = new CallContact();
					contact.DepartmentId = DepartmentId;
					contact.ContactId = model.PrimaryContact;
					contact.CallContactType = 0;

					model.Call.Contacts.Add(contact);
				}

				if (model.AdditionalContacts != null && model.AdditionalContacts.Any())
				{
					foreach (var additionalContact in model.AdditionalContacts)
					{
						if (!String.IsNullOrWhiteSpace(additionalContact) && offeredContacts.Any(x => x.ContactId == additionalContact))
						{
							CallContact contact = new CallContact();
							contact.DepartmentId = DepartmentId;
							contact.ContactId = additionalContact;
							contact.CallContactType = 1;

							model.Call.Contacts.Add(contact);
						}
					}
				}

				model.Call.CallSource = (int)CallSources.User;

				if (!string.IsNullOrWhiteSpace(model.Call.GeoLocationData) && model.Call.GeoLocationData.Length > 1 && string.IsNullOrWhiteSpace(model.Call.Address))
				{
					try
					{
						model.Call.Address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(model.Latitude), double.Parse(model.Longitude));
					}
					catch { /* If no addy, no addy */ }
				}

				// Run card auto-dispatch: additively merge recommended resources into the
				// call before save (only applies when the resolved auto-dispatch decision
				// is on; pre-populate mode rides the form selections instead).
				DispatchRecommendationResult recommendationResult = null;
				if (shouldDispatchNow && await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, DepartmentId))
				{
					// Conditional run cards: the outcome the dispatcher saw on the preview, so the call keeps what they reviewed.
					recommendationResult = await _dispatchRecommendationService.EnrichCallForDispatchAsync(model.Call, 1, true,
						collection["RunCardOutcomeNodeKey"].ToString(), cancellationToken);

					if (recommendationResult.AutoDispatch)
					{
						foreach (var recommendedUnit in recommendationResult.Units.Where(u => !dispatchingUnitIds.Contains(u.UnitId)))
							dispatchingUnitIds.Add(recommendedUnit.UnitId);

						foreach (var recommendedUser in recommendationResult.Personnel.Where(p => !dispatchingUserIds.Contains(p.UserId)))
							dispatchingUserIds.Add(recommendedUser.UserId);
					}
				}

				// Per-unit response codes the dispatcher kept, changed or cleared on the proposal (conditional run cards).
				var responseCodeSelections = ReadResponseCodeSelections(collection);
				if (responseCodeSelections.Any())
					ResponseCodeSelections.ApplyAll(model.Call.UnitDispatches, responseCodeSelections, await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId));

				var call = await _callsService.SaveCallAsync(model.Call, cancellationToken);

				if (recommendationResult != null && recommendationResult.MatchedRunCardId.HasValue && recommendationResult.AutoDispatch)
					await _dispatchRecommendationService.RecordActivationAsync(call, recommendationResult, UserId, cancellationToken);
				else if (recommendationResult?.Decision != null)
					await _dispatchRecommendationService.RecordDecisionAsync(call, recommendationResult, UserId, RunCardDecisionSources.SaveTime, cancellationToken);

				// Attach weather alerts as call notes if enabled
				await _weatherAlertService.AttachWeatherAlertsToCallAsync(call, cancellationToken);

				// Save UDF field values for the new call (read and checked above, before the call was saved). Refused, the call
				// still goes out as saved; the dispatcher is sent to its edit page for them below.
				var customFieldsSaved = await SaveCallCustomFieldsAsync(call.CallId, udfValues, cancellationToken);

				if (shouldDispatchNow && (dispatchingGroupIds.Any() || dispatchingUnitIds.Any()))
				{
					await _callDispatchStatusService.ApplyDispatchStatusesAsync(call, dispatchingGroupIds, dispatchingUnitIds, cancellationToken);
				}

				var cqi = new CallQueueItem();
				cqi.Call = call;

				// If we have any group, unit or role dispatches just bet the farm and add all profiles for now.
				if (dispatchingGroupIds.Any() || dispatchingUnitIds.Any() || dispatchingRoleIds.Any())
					cqi.Profiles = (await _userProfileService.GetAllProfilesForDepartmentAsync(DepartmentId)).Select(x => x.Value).ToList();
				else if (cqi.Call.Dispatches != null && cqi.Call.Dispatches.Any())
					cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(cqi.Call.Dispatches.Select(x => x.UserId).ToList());
				else
					cqi.Profiles = new List<UserProfile>();

				if (shouldDispatchNow && (dispatchingUserIds.Any() || dispatchingGroupIds.Any() || dispatchingUnitIds.Any() || dispatchingRoleIds.Any()))
					await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);

				// A pending call is not live yet: "added" (incident chat channel, Call Added workflows, the field apps'
				// lists) waits until it is dispatched. The update still refreshes dispatcher screens.
				if (model.SaveAsPending)
				{
					_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = call });
					return customFieldsSaved ? RedirectToAction("PendingCalls", "Dispatch", new { Area = "User" }) : RedirectToEnterCallCustomFields(call.CallId);
				}

				_eventAggregator.SendMessage<CallAddedEvent>(new CallAddedEvent() { DepartmentId = DepartmentId, Call = call });

				if (!customFieldsSaved)
					return RedirectToEnterCallCustomFields(call.CallId);

				return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });
			}

			return View("NewCall", model);
		}

		/// <summary>
		/// Run card recommendation preview for the New Call page (pre-populate mode).
		/// Called by JS whenever priority/type/location change; returns the full
		/// explainability result so the page can pre-check grids and render the panel.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> GetDispatchRecommendation(int priority, string type, double? latitude, double? longitude, int alarmLevel = 1)
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, DepartmentId))
				return Json(new { success = false });

			var result = await _dispatchRecommendationService.GetRecommendationAsync(new DispatchRecommendationRequest
			{
				DepartmentId = DepartmentId,
				Priority = priority,
				CallTypeName = type,
				Latitude = latitude,
				Longitude = longitude,
				TargetAlarmLevel = alarmLevel
			});

			// Conditional run cards: the code catalog for the per-unit pickers (empty when the department uses none).
			var codes = result.Decision != null
				? (await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId))?.ActiveCodes().ToList()
				: null;

			return Json(new { success = true, result, codes });
		}

		/// <summary>
		/// Run card recommendation for the Update Call page: what the call's run card still needs at its current alarm level,
		/// after the units and people already dispatched to it. The priority, type and location come from the edit form when
		/// sent (the dispatcher may have changed them without saving), otherwise from the call. Nothing is dispatched or
		/// selected here; the page only ticks the recommendation when the dispatcher asks it to.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> GetCallDispatchRecommendation(int callId, int? priority, string type, double? latitude, double? longitude, bool reevaluate = false)
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, DepartmentId))
				return Json(new { success = false });

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId || call.IsDeleted)
				return Json(new { success = false });

			// Same authority as editing the call: the recommendation is for adding resources to it.
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, true, false, false, false, true, false, false, false, false);

			var request = DispatchRecommendationRequest.ForCallInProgress(call);

			if (priority.HasValue)
				request.Priority = priority.Value;

			if (!String.IsNullOrWhiteSpace(type))
				request.CallTypeName = type;

			if (latitude.HasValue && longitude.HasValue && Math.Abs(latitude.Value) <= 90 && Math.Abs(longitude.Value) <= 180)
			{
				request.Latitude = latitude;
				request.Longitude = longitude;
			}

			// Conditional run cards: walk the decision graph fresh instead of the decision pinned when the call was saved.
			request.Reevaluate = reevaluate;

			var result = await _dispatchRecommendationService.GetRecommendationAsync(request);

			var codes = result.Decision != null
				? (await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId))?.ActiveCodes().ToList()
				: null;

			return Json(new { success = true, result, codes });
		}

		/// <summary>
		/// Calls awaiting resources (conditional run cards): every active call still holding a required resource that was
		/// not available when it was dispatched, with what went instead and the nearest units now available that match.
		/// Feeds the awaiting-resources badge, the toast and the list page.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> GetAwaitingResources(bool countOnly, CancellationToken cancellationToken)
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCardConditions, DepartmentId))
				return Json(new { success = true, enabled = false, calls = new List<AwaitingResourcesCall>() });

			// Group-scoped dispatch: the same calls as the dispatcher's other call lists, for the badge and the list alike.
			var visibleCallIds = await GetVisibleActiveCallIdsAsync();

			// The top-bar badge polls: it needs the count only, not the available units and their response times.
			if (countOnly)
				return Json(new { success = true, enabled = true, count = await _outstandingRequirementsService.GetAwaitingCallCountAsync(DepartmentId, visibleCallIds, cancellationToken) });

			var calls = await _outstandingRequirementsService.GetAwaitingCallsAsync(DepartmentId, visibleCallIds, cancellationToken);

			return Json(new { success = true, enabled = true, calls });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> AwaitingResources()
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCardConditions, DepartmentId))
				return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });

			return View();
		}

		/// <summary>The call's open outstanding requirements (reconciled with its dispatches first).</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallOutstandingRequirements(int callId, CancellationToken cancellationToken)
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCardConditions, DepartmentId))
				return Json(new { success = true, requirements = new List<CallOutstandingRequirement>() });

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Json(new { success = false });

			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var requirements = await _outstandingRequirementsService.GetForCallAsync(DepartmentId, callId, false, cancellationToken);

			return Json(new { success = true, requirements });
		}

		/// <summary>A person clears a requirement the call no longer needs (with an optional note); the same authority as editing the call.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> DismissOutstandingRequirement([FromForm] int callId, [FromForm] int requirementId, [FromForm] string note, CancellationToken cancellationToken)
		{
			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateCallNotFound"].Value });

			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			// The requirement must belong to the call named (never trust a posted key on its own).
			var requirement = (await _outstandingRequirementsService.GetForCallAsync(DepartmentId, callId, false, cancellationToken))
				.FirstOrDefault(r => r.CallOutstandingRequirementId == requirementId);

			if (requirement == null)
				return Json(new { success = false, message = ScreenTexts.Get("Msg.Dispatch.RequirementClosed") });

			var dismissed = await _outstandingRequirementsService.DismissAsync(DepartmentId, requirementId, UserId, note, cancellationToken);

			return Json(new { success = dismissed });
		}

		/// <summary>
		/// One-step dispatch from the awaiting-resources toast or list: adds the unit to the call (additive, notifying only
		/// that unit), which resolves the requirement it matches.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> DispatchToAwaitingCall([FromForm] int callId, [FromForm] int unitId, CancellationToken cancellationToken)
		{
			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateCallNotFound"].Value });

			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (unit == null || unit.DepartmentId != DepartmentId || unit.IsDeleted)
				return Json(new { success = false, message = TextWithTerms("Msg.Dispatch.UnitNotFound") });

			var result = await _outstandingRequirementsService.DispatchUnitToCallAsync(DepartmentId, callId, unitId, UserId, cancellationToken);

			return Json(new { success = result.Success, message = result.Message, resolved = result.ResolvedRequirements });
		}

		/// <summary>A <see cref="ScreenTexts"/> string in the member's language with the department's own words for renamed terms.</summary>
		private string TextWithTerms(string key)
		{
			var text = ScreenTexts.Get(key);
			var terms = DepartmentTerminology.CurrentSubstitution(HttpContext);
			return terms == null || terms.IsEmpty ? text : terms.Apply(text, match => DepartmentTermScopes.Applies(null, null, match));
		}

		/// <summary>
		/// The active calls this user dispatches under group-scoped dispatch, or null when they see the whole department (no
		/// call list is read then). Only active calls can be awaiting a resource.
		/// </summary>
		private async Task<HashSet<int>> GetVisibleActiveCallIdsAsync()
		{
			var scope = await _dispatchScopeService.GetScopeForUserAsync(DepartmentId, UserId);

			if (scope.IsDepartmentWide)
				return null;

			return new HashSet<int>((await _dispatchScopeService.FilterCallsAsync(scope, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId)))
				.Select(c => c.CallId));
		}

		/// <summary>The web form's per-unit response code fields (<c>unitResponseCode_{unitId}</c>; empty = cleared).</summary>
		private static Dictionary<int, int?> ReadResponseCodeSelections(IFormCollection collection)
		{
			var selections = new Dictionary<int, int?>();

			foreach (var key in collection.Keys.Where(k => k.StartsWith(ResponseCodeSelections.FormFieldPrefix, StringComparison.Ordinal)))
			{
				if (!int.TryParse(key.Substring(ResponseCodeSelections.FormFieldPrefix.Length), out var unitId))
					continue;

				selections[unitId] = int.TryParse(collection[key].ToString(), out var codeId) ? codeId : (int?)null;
			}

			return selections;
		}

		/// <summary>
		/// Nearest available unit board for the New Call page: every unit (a team, an apparatus or an
		/// individual set up as a unit) and responder in the dispatcher's scope with status, live position,
		/// ETA, crew shift coverage and role mix. Called by JS whenever the call location changes.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> GetNearestUnits(double latitude, double longitude, CancellationToken cancellationToken)
		{
			var board = await _nearestUnitService.GetBoardAsync(new NearestUnitRequest
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Latitude = latitude,
				Longitude = longitude
			}, cancellationToken);

			return Json(new { success = true, board });
		}

		/// <summary>
		/// Releases (stands down) one unit from an open call without closing it (View Call, unit list). The dispatch stays on
		/// the call's record, marked released; see <see cref="ICallResourceReleaseService"/>.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> ReleaseUnitFromCall([FromForm] int callId, [FromForm] int unitId, [FromForm] bool notify, CancellationToken cancellationToken)
		{
			// Taking a unit off a call is an edit of its dispatch list: the same per-call authority as UpdateCall.
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var release = await _callResourceReleaseService.ReleaseUnitAsync(DepartmentId, callId, unitId, UserId, notify, cancellationToken);

			if (release.Outcome == CallResourceReleaseOutcome.CallNotFound)
				return NotFound();

			return Json(new
			{
				success = release.Outcome == CallResourceReleaseOutcome.Released,
				outcome = (int)release.Outcome,
				statusApplied = release.StatusApplied
			});
		}

		/// <summary>
		/// Releases (stands down) one member from an open call without closing it (View Call, personnel list); see
		/// <see cref="ICallResourceReleaseService.ReleasePersonnelAsync"/>.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> ReleasePersonnelFromCall([FromForm] int callId, [FromForm] string userId, [FromForm] bool notify, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var release = await _callResourceReleaseService.ReleasePersonnelAsync(DepartmentId, callId, userId, UserId, notify, cancellationToken);

			if (release.Outcome == CallResourceReleaseOutcome.CallNotFound)
				return NotFound();

			return Json(new
			{
				success = release.Outcome == CallResourceReleaseOutcome.Released,
				outcome = (int)release.Outcome,
				statusApplied = release.StatusApplied
			});
		}

		/// <summary>
		/// "Strike Next Alarm": escalates the call to its next alarm level, additively
		/// dispatching that level's run card requirements and notifying only the newly
		/// added resources via selective broadcast.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> EscalateCall([FromForm] int callId, CancellationToken cancellationToken)
		{
			if (!await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, DepartmentId))
				return Json(new { success = false, message = _dispatchLocalizer["EscalateRunCardsDisabled"].Value });

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateCallNotFound"].Value });

			// The Call_Update claim and the department check above are not enough on their
			// own: escalating dispatches units and notifies personnel, so it takes the same
			// per-call authority as editing the call (department admin, or the call's
			// reporting user), matching UpdateCall and the v4 EscalateCall endpoint.
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			if (call.State != (int)CallStates.Active)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateCallNotActive"].Value });

			call = await _callsService.PopulateCallData(call, true, false, false, true, true, true, false, false, false);

			var previousAlarmLevel = Math.Max(1, call.AlarmLevel);
			var targetAlarmLevel = previousAlarmLevel + 1;

			var result = await _dispatchRecommendationService.EnrichCallForDispatchAsync(call, targetAlarmLevel, false, cancellationToken);

			if (!result.MatchedRunCardId.HasValue)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateNoRunCard"].Value });

			if (!result.HasRecommendations)
				return Json(new { success = false, message = _dispatchLocalizer["EscalateNoResources"].Value, result });

			var newUnitIds = result.Units.Select(u => u.UnitId).ToList();
			var newUserIds = result.Personnel.Select(p => p.UserId).ToList();

			var savedCall = await _callsService.SaveCallAsync(call, cancellationToken);

			await _dispatchRecommendationService.RecordActivationAsync(savedCall, result, UserId, cancellationToken);

			if (newUnitIds.Any())
				await _callDispatchStatusService.ApplyDispatchStatusesAsync(savedCall, null, newUnitIds, cancellationToken);

			var cqi = new CallQueueItem();
			cqi.Call = savedCall;

			if (newUserIds.Any())
				cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(newUserIds);
			else
				cqi.Profiles = new List<UserProfile>();

			cqi.SetBroadcastDispatches(newUserIds, new List<int>(), newUnitIds, new List<int>());

			await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);

			_eventAggregator.SendMessage<CallAlarmEscalatedEvent>(new CallAlarmEscalatedEvent
			{
				DepartmentId = DepartmentId,
				CallId = savedCall.CallId,
				PreviousAlarmLevel = previousAlarmLevel,
				NewAlarmLevel = savedCall.AlarmLevel,
				AddedUnitIds = newUnitIds,
				AddedUserIds = newUserIds
			});

			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = savedCall });

			return Json(new { success = true, newAlarmLevel = savedCall.AlarmLevel, addedUnits = newUnitIds.Count, addedPersonnel = newUserIds.Count, result });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> UpdateCall(int callId)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			UpdateCallView model = new UpdateCallView();
			model.Call = await _callsService.GetCallByIdAsync(callId);

			if (model.Call == null || model.Call.DepartmentId != DepartmentId)
				return Unauthorized();

			model.Call = await _callsService.PopulateCallData(model.Call, true, true, true, true, true, true, true, true, true);

			// ADP: the edit form renders protected values as the REDACTED sentinel; a field posted
			// back unchanged is restored to its stored envelope by the write safety net. Editing
			// blind is workable but poor, so the page also carries the reveal banner.
			var protectedEditRead = await _protectedReadService.ResolveForReadAsync(DepartmentId, model.Call, null, UserId);
			model.Call = protectedEditRead.Call;
			model.IsProtectedCall = protectedEditRead.IsProtected;
			model.CallPriority = model.Call.Priority;
			model = await FillUpdateCallView(model);

			if (model.Call.DispatchOn.HasValue)
			{
				model.ScheduleDispatchDate = model.Call.DispatchOn.Value.TimeConverter(model.Department);
			}

			model.IsWaitingForDispatch = _pendingCallsService.IsWaitingForDispatch(model.Call);

			if (!String.IsNullOrEmpty(model.Call.GeoLocationData) &&
				model.Call.GeoLocationData != ProtectedDataEnvelope.RedactionValue)
			{
				string[] loc = model.Call.GeoLocationData.Split(char.Parse(","));
				model.Latitude = loc[0];
				model.Longitude = loc[1];
			}

			// The form posts What3Word back into the call, so it has to open with the call's own words: left blank, every edit
			// with the field shown cleared them.
			model.What3Word = model.Call.W3W;

			// The free destination point (M0322) rides in its own invariant inputs, never in Call.DestinationGeoLocationData.
			(model.DestinationLatitude, model.DestinationLongitude) = CallLocationsForm.SplitPoint(model.Call.DestinationGeoLocationData);

			// What the location POI and route pickers open with, so the save can tell this editor's change from no change.
			model.OriginalLocationPoiId = model.LocationPois?.FirstOrDefault(x => x.Selected)?.PoiId.ToString(CultureInfo.InvariantCulture);
			model.OriginalRoutePlanId = model.RoutePlans?.FirstOrDefault(x => x.Selected)?.RoutePlanId;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> UpdateCall(UpdateCallView model, IFormCollection collection, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, model.Call.CallId))
				return Unauthorized();

			// The zone is posted outside the Call model; carried over so a re-rendered form keeps it.
			model.Call.IndoorMapZoneId = collection["IndoorMapZoneId"].FirstOrDefault();
			model.Call.IndoorMapFloorId = collection["IndoorMapFloorId"].FirstOrDefault();

			// The form does not post the department. A re-rendered form (a validation error) needs the stored call's, or the panels
			// keyed on it (the intake conversation, the destination advice) look in department 0 and vanish.
			var storedCall = await _callsService.GetCallByIdAsync(model.Call.CallId);
			if (storedCall == null || storedCall.DepartmentId != DepartmentId)
				return Unauthorized();

			model.Call.DepartmentId = storedCall.DepartmentId;

			// The custom fields' markup comes only from the renderer, and the page writes it out raw. UpdateCallView's property
			// is model-bound and the fill below leaves it alone when the department has no custom fields, so a value posted
			// into it would come back on a refused form.
			model.UdfFormHtml = null;

			model = await FillUpdateCallView(model);

			// Populate navigation properties (References, Contacts, etc.) so the view can
			// render safely if we return it on validation failure.
			model.Call = await _callsService.PopulateCallData(model.Call, true, true, true, true, true, true, true, true, true);

			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call?.DestinationPoiId);

			if (model.Call?.DestinationPoiId.HasValue == true && model.Call.DestinationPoiId.Value > 0 && destinationPoi == null)
				ModelState.AddModelError("Call.DestinationPoiId", _dispatchLocalizer["InvalidDestinationPoi"].Value);

			// Location POI and free destination (M0322). The route is checked below, against the call's stored one.
			var editLocations = await ReadPostedCallLocationsAsync(model, model.Call, checkRoute: false);

			if (ModelState.IsValid)
			{
				// Read again here, not the copy read for the department above: the form lookups since then awaited, and an unchanged picker
				// keeps the stored value, so it must be the value stored now (another editor's route saved meanwhile is kept).
				var call = await _callsService.GetCallByIdAsync(model.Call.CallId);
				call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

				// A field the department hides is not on the form, so the call keeps what it has for it rather than
				// taking the blank the form posts.
				var policy = model.FieldPolicy ?? new NewCallFieldPolicy();
				bool Shows(string key) => policy.IsVisible(key);

				// M0322 inputs the form rendered. The location POI sits with the address or the pin; the route select has no
				// policy field and is on the form whenever there was a route to pick or the call had one (it then always
				// posts, if only ""). Left off the form, the call keeps what it has. A picker posted with the value it opened with
				// is no change either: the call keeps its stored value, whatever another editor set meanwhile or the picker could
				// not show (CallLocationsEdit.IsChanged).
				var editsDestination = Shows(NewCallFieldKeys.DestinationPoi);
				var editsLocationPoi = (Shows(NewCallFieldKeys.Address) || Shows(NewCallFieldKeys.Geolocation)) &&
									   CallLocationsEdit.IsChanged(collection, "Call.LocationPoiId", "OriginalLocationPoiId",
										   call.LocationPoiId?.ToString(CultureInfo.InvariantCulture));
				var postedRoutePlanId = String.IsNullOrWhiteSpace(model.Call.RoutePlanId) ? null : model.Call.RoutePlanId.Trim();
				var routeChanged = CallLocationsEdit.IsChanged(collection, "Call.RoutePlanId", "OriginalRoutePlanId", call.RoutePlanId);

				// Only a changed route is checked (as the v4 EditCall does): a stored route that can no longer be followed is
				// kept by an edit that leaves it alone.
				if (routeChanged && postedRoutePlanId != null)
				{
					editLocations.RoutePlan = await _callRoutesService.GetEligibleRoutePlanAsync(DepartmentId, postedRoutePlanId);
					if (editLocations.RoutePlan == null)
						ModelState.AddModelError("Call.RoutePlanId", _dispatchLocalizer["InvalidCallRoute"].Value);
				}

				var indoorMapZoneId = collection["IndoorMapZoneId"].FirstOrDefault();
				var indoorMapFloorId = collection["IndoorMapFloorId"].FirstOrDefault();
				var postedPin = !String.IsNullOrEmpty(model.Latitude) && !String.IsNullOrEmpty(model.Longitude)
					? string.Format("{0},{1}", model.Latitude, model.Longitude)
					: null;

				// The call as this edit would leave it must still have every field the department requires, checked
				// before anything below touches stored data. The dispatch time only means something before a call goes
				// out, so it is never required of an edit.
				var selections = PostedCallSelections.From(collection);

				// The linked calls, only when the form showed them (a hidden list posts nothing and the call keeps its links).
				// A link the call already has stays as it is; a new one must be a call of this department that is still there,
				// as the v4 EditCall holds it to. The picker only offers those, so any other id was edited into the post. Read
				// before the policy check: the form lists every link the call keeps, so a required link is judged on these.
				if (call.References == null)
					call.References = new List<CallReference>();

				var postedLinkedCalls = Shows(NewCallFieldKeys.LinkedCall)
					? await ReadPostedLinkedCallsAsync(collection, model.Department, call.References.Select(x => x.TargetCallId).ToList())
					: null;

				// The contact pickers are on the form only with contacts to pick from (and Security > View Contacts).
				var editsContacts = model.ContactsList != null;
				var storedPrimaryContactId = call.Contacts?.FirstOrDefault(x => x.CallContactType == 0)?.ContactId;
				var fieldValues = new NewCallFieldValues
				{
					Note = Shows(NewCallFieldKeys.Note) ? NoteText(model.Call.Notes) : NoteText(call.Notes),
					MapPage = Shows(NewCallFieldKeys.MapPage) ? model.Call.MapPage : call.MapPage,
					PrimaryContactId = editsContacts && Shows(NewCallFieldKeys.PrimaryContact) ? model.PrimaryContact : storedPrimaryContactId,
					Address = Shows(NewCallFieldKeys.Address) ? model.Call.Address : call.Address,
					Geolocation = postedPin ?? call.GeoLocationData,
					What3Words = Shows(NewCallFieldKeys.What3Words) ? model.What3Word : call.W3W,
					ContactName = Shows(NewCallFieldKeys.ContactName) ? model.Call.ContactName : call.ContactName,
					ContactInfo = Shows(NewCallFieldKeys.ContactInfo) ? model.Call.ContactNumber : call.ContactNumber,
					ExternalId = Shows(NewCallFieldKeys.ExternalId) ? model.Call.ExternalIdentifier : call.ExternalIdentifier,
					IncidentId = Shows(NewCallFieldKeys.IncidentId) ? model.Call.IncidentNumber : call.IncidentNumber,
					ReferenceId = Shows(NewCallFieldKeys.ReferenceId) ? model.Call.ReferenceNumber : call.ReferenceNumber,
					DestinationPoiId = Shows(NewCallFieldKeys.DestinationPoi) ? destinationPoi?.PoiId : call.DestinationPoiId,
					// The free destination counts toward the destination field (M0322); a POI destination clears it.
					DestinationAddress = editsDestination
						? (destinationPoi == null ? editLocations.DestinationAddress : null)
						: (call.DestinationPoiId.HasValue ? null : call.DestinationAddress),
					DestinationGeolocation = editsDestination
						? (destinationPoi == null ? editLocations.DestinationPoint : null)
						: (call.DestinationPoiId.HasValue ? null : call.DestinationGeoLocationData),
					DestinationW3W = editsDestination
						? (destinationPoi == null ? editLocations.DestinationW3W : null)
						: (call.DestinationPoiId.HasValue ? null : call.DestinationW3W),
					IndoorMapZoneId = Shows(NewCallFieldKeys.IndoorLocation) ? indoorMapZoneId : call.IndoorMapZoneId,
					// Protocols are only ever added on this form (removed on View Call), and a list or link left off the post keeps
					// the call's own. A posted protocol counts only when it will be attached, judged on the type and priority posted.
					HasProtocols = (call.Protocols?.Any(x => !x.IsRemoved) ?? false) ||
								   (policy.IsRequired(NewCallFieldKeys.Protocols) && await HasAttachablePostedProtocolsAsync(new Resgrid.Model.Call
								   {
									   CallId = call.CallId,
									   Priority = (int)model.CallPriority,
									   Type = model.CallTypes != null && model.CallTypes.Count() > 1 ? model.Call.Type : call.Type,
									   LoggedOn = call.LoggedOn,
									   Protocols = call.Protocols
								   }, collection)),
					// Shown: the links the save keeps (the posted ones, the call itself excepted), not the stored ones it would remove.
					HasLinkedCall = postedLinkedCalls != null
						? postedLinkedCalls.Any(x => x.CallId != call.CallId)
						: call.References.Any(),
					HasDispatchList = selections.HasDispatchList || (call.Dispatches?.Any() ?? false) || (call.GroupDispatches?.Any() ?? false) ||
									  (call.UnitDispatches?.Any() ?? false) || (call.RoleDispatches?.Any() ?? false),
					IsPending = call.State == (int)CallStates.Pending && !model.DispatchNow && !model.ScheduleDispatchDate.HasValue
				}.Unsupported(NewCallFieldKeys.DispatchOn);

				// Nothing to pick: a stored contact still counts, but a missing one cannot be supplied here.
				if (!editsContacts && string.IsNullOrWhiteSpace(storedPrimaryContactId))
					fieldValues.Unsupported(NewCallFieldKeys.PrimaryContact);

				AddFieldPolicyErrors(policy, fieldValues);

				// The custom fields the edit leaves the call with must still have every value the department requires.
				// A refused form keeps what was posted in them rather than going back to the stored values.
				var udfValues = ReadPostedUdfValues(collection);
				var postedUdfFormHtml = await ApplyCallCustomFieldRulesAsync(udfValues);
				if (postedUdfFormHtml != null)
					model.UdfFormHtml = postedUdfFormHtml;

				// The dispatch time is checked here, with everything else, before anything below writes: the links taken off the call
				// are deleted on their own connection further down, so a refusal after them used to keep the deletes.
				DateTime? scheduledDispatchUtc = null;
				if (model.ScheduleDispatchDate.HasValue)
				{
					var scheduleDepartment = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
					scheduledDispatchUtc = DateTimeHelpers.ConvertToUtc(
						DateTime.SpecifyKind(model.ScheduleDispatchDate.Value, DateTimeKind.Unspecified),
						scheduleDepartment.TimeZone);

					// Only a changed dispatch time is checked; it must be at least 15 minutes in the future.
					if ((!call.DispatchOn.HasValue || scheduledDispatchUtc.Value != call.DispatchOn.Value) &&
						scheduledDispatchUtc.Value <= DateTime.UtcNow.AddMinutes(15))
						ModelState.AddModelError("ScheduleDispatchDate", _dispatchLocalizer["ScheduleDispatchValidationError"].Value);
				}

				if (!ModelState.IsValid)
					return View("UpdateCall", model);

				call.NatureOfCall = System.Net.WebUtility.HtmlDecode(model.Call.NatureOfCall);
				call.Name = model.Call.Name;
				call.Priority = (int)model.CallPriority;
				call.IsCritical = model.Call.IsCritical;
				call.CallSource = (int)CallSources.User;
				call.Public = model.Call.Public;

				// With no call types the form carries the stored type in a hidden input; it is only a choice with types.
				if (model.CallTypes != null && model.CallTypes.Count() > 1)
					call.Type = model.Call.Type;

				if (Shows(NewCallFieldKeys.MapPage))
					call.MapPage = model.Call.MapPage;

				if (Shows(NewCallFieldKeys.Note))
					call.Notes = System.Net.WebUtility.HtmlDecode(model.Call.Notes);

				if (Shows(NewCallFieldKeys.ContactName))
					call.ContactName = model.Call.ContactName;

				if (Shows(NewCallFieldKeys.ContactInfo))
					call.ContactNumber = model.Call.ContactNumber;

				if (Shows(NewCallFieldKeys.ExternalId))
					call.ExternalIdentifier = model.Call.ExternalIdentifier;

				if (Shows(NewCallFieldKeys.ReferenceId))
					call.ReferenceNumber = model.Call.ReferenceNumber;

				if (Shows(NewCallFieldKeys.IncidentId))
					call.IncidentNumber = model.Call.IncidentNumber;

				if (Shows(NewCallFieldKeys.Address))
					call.Address = model.Call.Address;

				if (Shows(NewCallFieldKeys.What3Words))
					call.W3W = model.What3Word;

				if (Shows(NewCallFieldKeys.DestinationPoi))
					call.DestinationPoiId = destinationPoi?.PoiId;

				// A hidden destination keeps the stored POI and free destination alike; a shown one takes the form's (a POI
				// clears the free fields).
				if (editsDestination)
				{
					call.DestinationAddress = destinationPoi == null ? editLocations.DestinationAddress : null;
					call.DestinationGeoLocationData = destinationPoi == null ? editLocations.DestinationPoint : null;
					call.DestinationW3W = destinationPoi == null ? editLocations.DestinationW3W : null;
				}

				if (editsLocationPoi)
					call.LocationPoiId = editLocations.LocationPoi?.PoiId;

				if (routeChanged)
					call.RoutePlanId = editLocations.RoutePlan?.Plan?.RoutePlanId;

				if (postedPin != null)
					call.GeoLocationData = postedPin;

				if (Shows(NewCallFieldKeys.CheckInTimers))
				{
					var checkInTimersValue = collection["Call.CheckInTimersEnabled"].FirstOrDefault();
					call.CheckInTimersEnabled = !string.IsNullOrEmpty(checkInTimersValue) && checkInTimersValue.Contains("true", StringComparison.OrdinalIgnoreCase);
				}

				if (Shows(NewCallFieldKeys.Part2Consent))
				{
					var part2ConsentValue = collection["Call.Part2ConsentOnFile"].FirstOrDefault();
					call.Part2ConsentOnFile = !string.IsNullOrEmpty(part2ConsentValue) && part2ConsentValue.Contains("true", StringComparison.OrdinalIgnoreCase);
				}

				// Indoor map zone (the form carries the stored zone, so a blank one was cleared on purpose)
				if (Shows(NewCallFieldKeys.IndoorLocation))
				{
					if (!String.IsNullOrWhiteSpace(indoorMapZoneId))
					{
						call.IndoorMapZoneId = indoorMapZoneId;
						call.IndoorMapFloorId = indoorMapFloorId;
					}
					else
					{
						call.IndoorMapZoneId = null;
						call.IndoorMapFloorId = null;
					}
				}

				// Protocols triggered by the call's type and priority are added; ones already on the call stay.
				if (Shows(NewCallFieldKeys.Protocols))
				{
					if (call.Protocols == null)
						call.Protocols = new List<CallProtocol>();

					// One that is already on the call (removed or not) is not added again.
					foreach (var added in (await PreparePostedProtocolsAsync(call, collection, call.Protocols, true)).Attached)
						call.Protocols.Add(added);
				}

				List<CallDispatch> existingDispatches = new List<CallDispatch>(call.Dispatches ?? Enumerable.Empty<CallDispatch>());
				// Members released (stood down) from the call: their rows stay on the record; ticking them again sends them back.
				var releasedUserIds = call.GetReleasedUserIds();
				List<CallDispatchGroup> existingGroupDispatches = new List<CallDispatchGroup>(call.GroupDispatches ?? Enumerable.Empty<CallDispatchGroup>());
				// Units by id, live ones only: re-dispatching a unit released from the call changes its row in place and counts as added.
				var existingUnitIds = CallDispatchUnitReleases.ActiveUnitIds(call.UnitDispatches);
				List<CallDispatchRole> existingRoleDispatches = new List<CallDispatchRole>(call.RoleDispatches ?? Enumerable.Empty<CallDispatchRole>());

				List<string> dispatchingUserIds = new List<string>();
				List<int> dispatchingGroupIds = new List<int>();
				List<int> dispatchingUnitIds = new List<int>();
				List<int> dispatchingRoleIds = new List<int>();

				var postedSelection = PostedDispatchSelection.FromForm(collection);
				dispatchingUserIds.AddRange(postedSelection.UserIds);
				// Only a unit the form offered: a current (non-deleted) unit of this department the editor can see.
				dispatchingUnitIds.AddRange(postedSelection.UnitIds.Where(id => model.Units != null && model.Units.Any(u => u.UnitId == id)));
				dispatchingGroupIds.AddRange(await KeepDepartmentGroupIdsAsync(postedSelection.GroupIds, existingGroupDispatches.Select(x => x.DepartmentGroupId)));
				dispatchingRoleIds.AddRange(await KeepDepartmentRoleIdsAsync(postedSelection.RoleIds, existingRoleDispatches.Select(x => x.RoleId)));

				//await _callsService.DeleteDispatchesAsync(call.Dispatches.ToList(), cancellationToken);
				//await _callsService.DeleteGroupDispatchesAsync(call.GroupDispatches.ToList(), cancellationToken);
				//await _callsService.DeleteRoleDispatchesAsync(call.RoleDispatches.ToList(), cancellationToken);
				//await _callsService.DeleteUnitDispatchesAsync(call.UnitDispatches.ToList(), cancellationToken);

				// All Call (offered only when every recipient list is hidden) adds everyone to who the call already went to;
				// nobody already on it is taken off. Left off, the recipients stay as they are.
				var allCallUserIds = model.AllCall && model.OffersAllCall
					? new HashSet<string>(await GetAllCallUserIdsAsync())
					: new HashSet<string>();

				var tickedUserIds = new HashSet<string>(dispatchingUserIds, StringComparer.OrdinalIgnoreCase);
				var redispatchedUserIds = releasedUserIds.Where(tickedUserIds.Contains).ToList();

				if (allCallUserIds.Any())
				{
					foreach (var userId in (call.Dispatches ?? Enumerable.Empty<CallDispatch>()).Select(x => x.UserId).Concat(allCallUserIds).Where(x => !releasedUserIds.Contains(x) || tickedUserIds.Contains(x)))
					{
						if (!dispatchingUserIds.Contains(userId))
							dispatchingUserIds.Add(userId);
					}
				}

				// Add all users dispatch's
				if (dispatchingUserIds.Any())
				{
					//model.Call.Dispatches = new Collection<CallDispatch>();
					//model.Call.Dispatches.RemoveAll()

					var dispatchesToRemove = call.Dispatches.Select(x => x.UserId).Where(y => !dispatchingUserIds.Contains(y) && !releasedUserIds.Contains(y)).ToList();

					foreach (var userId in dispatchesToRemove)
					{
						var item = call.Dispatches.First(x => x.UserId == userId);
						call.Dispatches.Remove(item);
					}

					foreach (var userId in dispatchingUserIds)
					{
						if (call.Dispatches.Any(x => x.UserId == userId))
							continue;

						// An All Call recipient was just read from the active members; only a picked one needs checking.
						if (!allCallUserIds.Contains(userId))
						{
							var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId, false);
							if (member == null || member.IsDisabled.GetValueOrDefault() || member.IsDeleted)
								continue;
						}

						if (!call.Dispatches.Any(x => x.UserId == userId))
						{
							CallDispatch cd = new CallDispatch();
							cd.CallId = call.CallId;
							cd.UserId = userId;

							call.Dispatches.Add(cd);
						}
					}
				}

				// Add all groups dispatch's
				if (dispatchingGroupIds.Any())
				{
					//model.Call.GroupDispatches = new List<CallDispatchGroup>();

					var dispatchesToRemove = call.GroupDispatches.Select(x => x.DepartmentGroupId).Where(y => !dispatchingGroupIds.Contains(y)).ToList();

					foreach (var id in dispatchesToRemove)
					{
						call.GroupDispatches.Remove(call.GroupDispatches.First(x => x.DepartmentGroupId == id));
					}

					foreach (var id in dispatchingGroupIds)
					{
						if (!call.GroupDispatches.Any(x => x.DepartmentGroupId == id))
						{
							CallDispatchGroup dispatch = new CallDispatchGroup();
							dispatch.CallId = call.CallId;
							dispatch.DepartmentGroupId = id;

							call.GroupDispatches.Add(dispatch);
						}
					}
				}

				// Add all unit dispatch's
				if (dispatchingUnitIds.Any())
				{
					//model.Call.UnitDispatches = new List<CallDispatchUnit>();

					// A unit hidden from this editor (Security > View Units) is not on the form, so it stays dispatched. A unit
					// released from the call stays on its record unless the form ticks it again, which sends it back.
					call.UnitDispatches ??= new List<CallDispatchUnit>();
					CallDispatchUnitReleases.ApplyUnitList(call.UnitDispatches, call.CallId, dispatchingUnitIds, DateTime.UtcNow,
						canRemove: id => model.Units.Any(u => u.UnitId == id));

					// Response codes chosen for units on the add-resources proposal (conditional run cards).
					var responseCodeSelections = ReadResponseCodeSelections(collection);
					if (responseCodeSelections.Any())
						ResponseCodeSelections.ApplyAll(call.UnitDispatches, responseCodeSelections, await _departmentSettingsService.GetDispatchResponseCodesAsync(DepartmentId));
				}

				// Add all role dispatch's
				if (dispatchingRoleIds.Any())
				{
					//model.Call.RoleDispatches = new List<CallDispatchRole>();

					var dispatchesToRemove = call.RoleDispatches.Select(x => x.RoleId).Where(y => !dispatchingRoleIds.Contains(y)).ToList();

					foreach (var id in dispatchesToRemove)
					{
						call.RoleDispatches.Remove(call.RoleDispatches.First(x => x.RoleId == id));
					}

					foreach (var id in dispatchingRoleIds)
					{
						if (!call.RoleDispatches.Any(x => x.RoleId == id))
						{
							CallDispatchRole dispatch = new CallDispatchRole();
							dispatch.CallId = call.CallId;
							dispatch.RoleId = id;

							call.RoleDispatches.Add(dispatch);
						}
					}
				}

				// The form lists every link the call keeps, so one taken off it is removed (the last one too: this used to run only
				// when at least one link was posted, so removing the only link did nothing).
				if (postedLinkedCalls != null)
				{
					var postedLinkIds = postedLinkedCalls.Select(x => x.CallId).ToList();

					foreach (var callRef in call.References.Where(x => !postedLinkIds.Contains(x.TargetCallId)).ToList())
					{
						call.References.Remove(callRef);

						await _callsService.DeleteCallReferenceAsync(callRef, cancellationToken);
					}

					foreach (var link in postedLinkedCalls)
					{
						if (link.CallId == call.CallId)
							continue; // Can't link to current call.

						if (!call.References.Any(x => x.TargetCallId == link.CallId))
						{
							call.References.Add(new CallReference
							{
								TargetCallId = link.CallId,
								AddedOn = DateTime.UtcNow,
								AddedByUserId = UserId,
								Note = link.Note
							});
						}
					}
				}


				// A contact picker the department hides is not on the form, so the call keeps its contact(s) of that kind.
				var primaryContactId = Shows(NewCallFieldKeys.PrimaryContact) ? model.PrimaryContact : storedPrimaryContactId;
				var additionalContactIds = Shows(NewCallFieldKeys.AdditionalContacts)
					? model.AdditionalContacts ?? new List<string>()
					: (call.Contacts ?? Enumerable.Empty<CallContact>()).Where(x => x.CallContactType == 1).Select(x => x.ContactId).ToList();

				// Only this department's contacts, or ones the call already has (a contact can be deleted later).
				var allowedContactIds = (model.Contacts ?? new List<Contact>()).Select(x => x.ContactId)
					.Concat((call.Contacts ?? Enumerable.Empty<CallContact>()).Select(x => x.ContactId)).ToHashSet();

				var contacts = new List<CallContact>();
				if (!String.IsNullOrWhiteSpace(primaryContactId) && allowedContactIds.Contains(primaryContactId))
				{
					CallContact contact = new CallContact();
					contact.DepartmentId = DepartmentId;
					contact.ContactId = primaryContactId;
					contact.CallContactType = 0;

					contacts.Add(contact);
				}

				foreach (var additionalContact in additionalContactIds)
				{
					if (!String.IsNullOrWhiteSpace(additionalContact) && allowedContactIds.Contains(additionalContact))
					{
						CallContact contact = new CallContact();
						contact.DepartmentId = DepartmentId;
						contact.ContactId = additionalContact;
						contact.CallContactType = 1;

						contacts.Add(contact);
					}
				}

				// Without Security > View Contacts, or with no contacts to pick, the form has no contact pickers, so the
				// call keeps the contacts it has.
				if (editsContacts)
				{
					await _callsService.DeleteCallContactsAsync(call.CallId);
					call.Contacts = contacts;
				}

				// Handle scheduled dispatch (checked above, before anything was written)
			var loadedDispatchOn = call.DispatchOn;
			var loadedHasBeenDispatched = call.HasBeenDispatched;
			if (scheduledDispatchUtc.HasValue)
			{
				var dispatchUtc = scheduledDispatchUtc.Value;

				// Only applied when the dispatch date actually changed
				if (!call.DispatchOn.HasValue || dispatchUtc != call.DispatchOn.Value)
				{
					call.DispatchOn = dispatchUtc;
					call.HasBeenDispatched = false;

					// A pending call given a dispatch time becomes a scheduled call: the scheduled-calls worker sends it then.
					if (call.State == (int)CallStates.Pending)
						call.State = (int)CallStates.Active;
				}
			}
			else if (call.DispatchOn.HasValue && Shows(NewCallFieldKeys.DispatchOn))
			{
				// User cleared a previously scheduled dispatch (a hidden field was never on the form to clear)
				call.DispatchOn = null;
				call.HasBeenDispatched = false;
			}

				// A schedule this edit left as it was (unchanged, or not on the form) can come due while this save runs: the
				// scheduled-calls worker claims the call by setting HasBeenDispatched on the stored row, and the save below writes every
				// column. Saving the undispatched copy read at the top would hand the call back to the worker, which would page it a
				// second time, so a dispatch the worker recorded since that read is kept. A claim the worker still holds is waited
				// out first: copied while outstanding, a claim the worker then gave back would leave the call marked sent and never
				// retried.
				if (call.DispatchOn.HasValue && call.HasBeenDispatched != true &&
					call.DispatchOn == loadedDispatchOn && call.HasBeenDispatched == loadedHasBeenDispatched)
				{
					var current = await ReadSettledDispatchStateAsync(call.CallId);
					if (current != null && current.HasBeenDispatched == true && current.DispatchOn == call.DispatchOn)
						call.HasBeenDispatched = true;
				}
				// Members by id, live ones only: a member still released is off the call, one ticked again counts as added.
				var stillReleasedUserIds = new HashSet<string>(releasedUserIds.Except(redispatchedUserIds, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
				var savedUserIds = new HashSet<string>((call.Dispatches ?? Enumerable.Empty<CallDispatch>()).Select(x => x.UserId).Where(x => !stillReleasedUserIds.Contains(x)));
				var savedGroupIds = new HashSet<int>((call.GroupDispatches ?? Enumerable.Empty<CallDispatchGroup>()).Select(x => x.DepartmentGroupId));
				var savedUnitIds = CallDispatchUnitReleases.ActiveUnitIds(call.UnitDispatches);
				var savedRoleIds = new HashSet<int>((call.RoleDispatches ?? Enumerable.Empty<CallDispatchRole>()).Select(x => x.RoleId));

				var cancelledUserIds = existingDispatches.Select(x => x.UserId).Where(x => !releasedUserIds.Contains(x))
					.Where(y => !savedUserIds.Contains(y)).ToList();
				var cancelledGroupIds = existingGroupDispatches.Select(x => x.DepartmentGroupId)
					.Where(y => !savedGroupIds.Contains(y)).ToList();
				var cancelledUnitIds = existingUnitIds.Where(y => !savedUnitIds.Contains(y)).ToList();
				var cancelledRoleIds = existingRoleDispatches.Select(x => x.RoleId)
					.Where(y => !savedRoleIds.Contains(y)).ToList();

				// Released ids keep the release's spelling and the form may tick another casing: compare as the rest of this save does.
				var redispatchedSet = new HashSet<string>(redispatchedUserIds, StringComparer.OrdinalIgnoreCase);
				var newUserIds = dispatchingUserIds.Where(id => !stillReleasedUserIds.Contains(id) && (redispatchedSet.Contains(id) || !existingDispatches.Any(d => d.UserId == id))).ToList();
				var newGroupIds = dispatchingGroupIds.Where(id => !existingGroupDispatches.Any(d => d.DepartmentGroupId == id)).ToList();
				var newUnitIds = dispatchingUnitIds.Where(id => !existingUnitIds.Contains(id)).Distinct().ToList();
				var newRoleIds = dispatchingRoleIds.Where(id => !existingRoleDispatches.Any(d => d.RoleId == id)).ToList();

				// Only a call that has gone out notifies anyone or moves statuses: a pending call, or a scheduled call
				// before its time, sends the edited list when it is dispatched.
				var shouldApplyDispatchStatuses = call.State == (int)CallStates.Active &&
					(call.HasBeenDispatched.GetValueOrDefault() || !call.DispatchOn.HasValue || call.DispatchOn.Value <= DateTime.UtcNow);

				// The page for what this save adds is recorded before the save: it is only owed by this save (the same save posted again
				// sees nothing new), so a failed save, release clearing, queue refusal or anything else below leaves it for worker 12
				// instead of losing it. Who it pages is decided when it is sent, from the call as stored then, so a save that never
				// happened pages nobody. A full rebroadcast records it too: it covers the page only once the queue accepts it.
				CallBroadcastOutboxEntry addedBroadcast = null;
				if (shouldApplyDispatchStatuses && (newUserIds.Any() || newGroupIds.Any() || newUnitIds.Any() || newRoleIds.Any()))
					addedBroadcast = await _callBroadcastOutboxService.RecordAsync(call, newUserIds, newGroupIds, newUnitIds, newRoleIds, UserId);

				await _callsService.SaveCallAsync(call, cancellationToken);

				// Members ticked again are back on the call: their releases go, so the broadcast pages them.
				if (redispatchedUserIds.Any())
				{
					await _callResourceReleaseService.ClearPersonnelReleasesAsync(call.CallId, redispatchedUserIds, cancellationToken);
					call.PersonnelReleases?.RemoveAll(x => redispatchedSet.Contains(x.UserId));

					// The save rolled the badge version before the releases went; roll it again so no count cached in between stays.
					await _callsService.InvalidateOpenCallCountsAsync(call.DepartmentId);
				}

				// Attach weather alerts as call notes if enabled (deduplication handled inside)
				await _weatherAlertService.AttachWeatherAlertsToCallAsync(call, cancellationToken);

				// Save UDF field values for the updated call (read and checked above, before the call was saved). Refused, the
				// rest of the edit still goes through as saved; the dispatcher is sent back to the edit page for them below.
				var customFieldsSaved = await SaveCallCustomFieldsAsync(call.CallId, udfValues, cancellationToken);

				if (shouldApplyDispatchStatuses && (cancelledGroupIds.Any() || cancelledUnitIds.Any()))
				{
					await _callDispatchStatusService.ApplyReleaseStatusesAsync(call, cancelledGroupIds, cancelledUnitIds, cancellationToken);
				}

				if (shouldApplyDispatchStatuses && (newGroupIds.Any() || newUnitIds.Any()))
				{
					await _callDispatchStatusService.ApplyDispatchStatusesAsync(call, newGroupIds, newUnitIds, cancellationToken);
				}

				_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = call });

				// Send cancel notifications to removed entities
				if (shouldApplyDispatchStatuses && model.NotifyCancelledEntities)
				{
					if (cancelledUserIds.Any() || cancelledGroupIds.Any() || cancelledUnitIds.Any() || cancelledRoleIds.Any())
					{
						var departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);

						// Build set of still-dispatched user IDs for dedup
						var stillDispatchedUserIds = new HashSet<string>((call.Dispatches ?? Enumerable.Empty<CallDispatch>()).Select(x => x.UserId));
						foreach (var gd in call.GroupDispatches ?? Enumerable.Empty<CallDispatchGroup>())
						{
							var members = await _departmentGroupsService.GetAllMembersForGroupAsync(gd.DepartmentGroupId);
							foreach (var m in members) stillDispatchedUserIds.Add(m.UserId);
						}
						foreach (var rd in call.RoleDispatches ?? Enumerable.Empty<CallDispatchRole>())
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

						// Cancel group members
						foreach (var groupId in cancelledGroupIds)
						{
							var members = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);
							foreach (var member in members)
							{
								// A member released from the call was stood down already (and told then, if asked).
								if (!stillDispatchedUserIds.Contains(member.UserId) && !stillReleasedUserIds.Contains(member.UserId) && notifiedUserIds.Add(member.UserId))
								{
									var cd = new CallDispatch { CallId = call.CallId, UserId = member.UserId };
									await _communicationService.SendCancelCallAsync(call, cd, departmentNumber, DepartmentId);
								}
							}
						}

						// Cancel role members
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

				// Auto-dispatch newly added entities when RebroadcastCall is not checked: the page recorded above, plus any an earlier
				// save of this call left unsent (the queue refused it, or that request failed after saving).
				if (!model.RebroadcastCall && shouldApplyDispatchStatuses)
					await _callBroadcastOutboxService.SendPendingForCallAsync(call, addedBroadcast);

				if (model.RebroadcastCall && shouldApplyDispatchStatuses)
				{
					var cqi = new CallQueueItem();
					cqi.Call = call;

					// If we have any group, unit or role dispatches just bet the farm and all all profiles for now.
					if (dispatchingGroupIds.Any() || dispatchingUnitIds.Any() || dispatchingRoleIds.Any())
						cqi.Profiles = (await _userProfileService.GetAllProfilesForDepartmentAsync(DepartmentId)).Select(x => x.Value).ToList();
					else if (cqi.Call.Dispatches != null && cqi.Call.Dispatches.Any())
						cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(cqi.Call.Dispatches.Select(x => x.UserId).ToList());
					else
						cqi.Profiles = new List<UserProfile>();


					var broadcastAccepted = (dispatchingUserIds.Any() || dispatchingGroupIds.Any() || dispatchingUnitIds.Any() || dispatchingRoleIds.Any()) &&
						await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);

					// The whole call went out: the pages it covered (this save's, and any an earlier save left unsent) are done.
					// Refused, the page this save owes the resources it added is still kept and sent on its own.
					if (broadcastAccepted)
						await _callBroadcastOutboxService.SupersedeCoveredAsync(call);
					else
						await _callBroadcastOutboxService.SendPendingForCallAsync(call, addedBroadcast);
				}

				//	scope.Complete();
				//}

				// "Save and Dispatch Now" on a pending or scheduled call: the edits above are saved, now send it.
				if (model.DispatchNow && _pendingCallsService.IsWaitingForDispatch(call))
				{
					var outcome = await _pendingCallsService.DispatchNowAsync(call, UserId, cancellationToken);

					if (outcome != DispatchNowOutcome.Dispatched)
					{
						TempData["DispatchNowError"] = DescribeDispatchNowOutcome(outcome);
						return RedirectToAction("UpdateCall", "Dispatch", new { Area = "User", callId = call.CallId });
					}

					// Sent, but the custom fields still need entering: the edit page says so (View Call would not).
					if (!customFieldsSaved)
						return RedirectToEnterCallCustomFields(call.CallId);

					TempData["DispatchNowMessage"] = _dispatchLocalizer["DispatchNowSucceeded"].Value;
					return RedirectToAction("ViewCall", "Dispatch", new { Area = "User", callId = call.CallId });
				}

				if (!customFieldsSaved)
					return RedirectToEnterCallCustomFields(call.CallId);

				if (call.State == (int)CallStates.Pending)
					return RedirectToAction("PendingCalls", "Dispatch", new { Area = "User" });

				return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });
			}

			return View(model);
		}

		/// <summary>
		/// Sends a waiting call (pending, or scheduled and not yet sent) right now to everyone on its dispatch list.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> DispatchCallNow([FromForm] int callId, [FromForm] string returnTo, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);
			var outcome = await _pendingCallsService.DispatchNowAsync(call, UserId, cancellationToken);
			var dispatched = outcome == DispatchNowOutcome.Dispatched;

			if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
				return Json(new
				{
					success = dispatched,
					message = dispatched ? _dispatchLocalizer["DispatchNowSucceeded"].Value : DescribeDispatchNowOutcome(outcome),
					// Only a call with nobody to send to needs the edit page; any other failure leaves the dispatcher on the list.
					noRecipients = outcome == DispatchNowOutcome.NoRecipients
				});

			if (dispatched)
				TempData["DispatchNowMessage"] = _dispatchLocalizer["DispatchNowSucceeded"].Value;
			else
				TempData["DispatchNowError"] = DescribeDispatchNowOutcome(outcome);

			// No recipients: the dispatcher has to choose them first, which happens on the edit page.
			if (outcome == DispatchNowOutcome.NoRecipients)
				return RedirectToAction("UpdateCall", "Dispatch", new { Area = "User", callId });

			if (returnTo == "pending")
				return RedirectToAction("PendingCalls", "Dispatch", new { Area = "User" });
			if (returnTo == "scheduled")
				return RedirectToAction("ScheduledCalls", "Dispatch", new { Area = "User" });

			return RedirectToAction("ViewCall", "Dispatch", new { Area = "User", callId });
		}

		private string DescribeDispatchNowOutcome(DispatchNowOutcome outcome)
		{
			switch (outcome)
			{
				case DispatchNowOutcome.NoRecipients:
					return _dispatchLocalizer["DispatchNowNoRecipients"].Value;
				case DispatchNowOutcome.QueueFailed:
					return _dispatchLocalizer["DispatchNowQueueFailed"].Value;
				case DispatchNowOutcome.NotWaiting:
					return _dispatchLocalizer["DispatchNowNotWaiting"].Value;
				default:
					return string.Empty;
			}
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Delete)]
		public async Task<IActionResult> DeleteCall(int callId)
		{
			if (!await _authorizationService.CanUserDeleteCallAsync(UserId, callId, DepartmentId))
				return Unauthorized();

			var model = new DeleteCallView();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Delete)]
		public async Task<IActionResult> DeleteCall(DeleteCallView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserDeleteCallAsync(UserId, model.CallId, DepartmentId))
				return Unauthorized();

			if (ModelState.IsValid)
			{
				var call = await _callsService.GetCallByIdAsync(model.CallId);
				call.DeletedOn = DateTime.UtcNow;
				call.DeletedByUserId = UserId;
				call.DeletedReason = model.DeleteCallNotes;
				call.IsDeleted = true;

				await _callsService.SaveCallAsync(call, cancellationToken);

				_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = call });
			}

			return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });
		}

		/// <summary>
		/// Takes a protocol off a call, with a reason (D22). The row stays on the call, marked removed with who, when and why, and
		/// the removal is written to the department's audit log.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> RemoveCallProtocol(int callId, int callProtocolId, string reason, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			if (string.IsNullOrWhiteSpace(reason))
			{
				TempData["CallProtocolMessage"] = "ReasonRequired";
				return RedirectToAction("ViewCall", new { callId });
			}

			var removed = await _protocolsService.RemoveProtocolFromCallAsync(DepartmentId, callId, callProtocolId, reason, UserId, cancellationToken);
			if (removed == null)
				return NotFound();

			_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Type = AuditLogTypes.CallProtocolRemoved,
				// The removal reason is free text about the call (ADP catalog 39): the audit says one was given, never what it was.
				After = Newtonsoft.Json.JsonConvert.SerializeObject(new { removed.CallId, removed.CallProtocolId, removed.DispatchProtocolId, Code = removed.Data, HasReason = !string.IsNullOrWhiteSpace(removed.RemovedReason), removed.RemovedOn }),
				Successful = true,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}"
			});

			TempData["CallProtocolMessage"] = "Removed";
			return RedirectToAction("ViewCall", new { callId });
		}

		/// <summary>
		/// ADP catalog 39 reveal: the call's protocols tab rendered again with the grant the reveal module presents in the request header (after
		/// step-up), so the case record, answers and the override and removal reasons show as written; without a valid grant they stay REDACTED.
		/// The page swaps the tab in place, so the call fields it already revealed stay revealed.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallProtocolsRevealed([FromForm] int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return NotFound();

			var model = new ViewCallView { Call = call, Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false) };
			await FillCallProtocolsAsync(model, callId, Request.Headers[HttpProtectedGrantContext.HeaderName].ToString());
			Response.Headers["Cache-Control"] = "no-store";
			return PartialView("_CallProtocols", model);
		}

		/// <summary>
		/// The protocols tab loads just the definitions the call cites, including deleted ones, and what was
		/// recorded on them (answers, score, source, hash, removal) resolved for this reader, the snapshots and the cited versions.
		/// </summary>
		private async Task FillCallProtocolsAsync(ViewCallView model, int callId, string grantToken)
		{
			if (model.Call != null)
			{
				model.Call.Protocols = await _callsService.GetCallProtocolsByCallIdAsync(callId) ?? new List<CallProtocol>();
				await Resgrid.Services.CallProtocolProtection.ResolveAsync(_protectedReadService, DepartmentId, model.Call.Protocols, string.IsNullOrWhiteSpace(grantToken) ? null : grantToken, UserId);
			}

			// "Text as dispatched": the snapshot each row's content hash points at (D5).
			model.ProtocolSnapshots = (await _protocolsService.GetSnapshotsAsync(DepartmentId, model.Call?.Protocols?.Select(x => x.ContentHash)))
				.GroupBy(x => x.DispatchProtocolId + ":" + x.ContentHash)
				.ToDictionary(x => x.Key, x => x.First());
			// P1: the version each row cites (calls cite versions, never live rows).
			model.ProtocolVersions = (await _protocolsService.GetCitedVersionsAsync(DepartmentId, model.Call?.Protocols?.Where(x => x.ProtocolVersionId.HasValue).Select(x => x.ProtocolVersionId.Value)) ?? new List<ProtocolVersion>())
				.ToDictionary(x => x.ProtocolVersionId);
			model.CanRemoveProtocols = model.Call != null && await _authorizationService.CanUserEditCallAsync(UserId, callId) &&
									   User.HasClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update);
			model.ProtocolContentWithheld = model.Call?.Protocols != null && model.Call.Protocols.Any(Resgrid.Services.CallProtocolProtection.IsWithheld);

			model.Protocols = await _protocolsService.GetDefinitionsForCallViewAsync(DepartmentId, model.Call?.Protocols?.Select(x => x.DispatchProtocolId));

			// P5: the member saw the call's protocols (this department's only; counted once a day per protocol; never fails the page).
			var owned = new HashSet<int>(model.Protocols.Where(x => x.DepartmentId == DepartmentId).Select(x => x.DispatchProtocolId));
			await _protocolUsageService.RecordCallViewsAsync(DepartmentId, UserId,
				(model.Call?.Protocols ?? new List<CallProtocol>()).Where(x => !x.IsRemoved && owned.Contains(x.DispatchProtocolId))
					.Select(x => (x.DispatchProtocolId, x.ProtocolVersionId)), ProtocolUsageSurfaces.Web);
		}

		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> ViewCall(int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var model = new ViewCallView();
			model.Call = await _callsService.GetCallByIdAsync(callId);
			if (model.Call == null || model.Call.DepartmentId != DepartmentId)
				return Unauthorized();

			// Who was released from the call (Released labels and buttons on the unit and personnel lists).
			model.Call = await _callsService.PopulateCallData(model.Call, true, false, false, true, true, true, false, false, false) ?? model.Call;
			model = await FillViewCallView(model);
			model.CallPriority = (CallPriority)model.Call.Priority;
			model.Stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			// ADP catalog 39: a page load carries no grant, so the case record, answers and reasons render REDACTED for a protected department;
			// the reveal flow re-renders the protocols tab through CallProtocolsRevealed.
			await FillCallProtocolsAsync(model, callId, null);
			model.CallProtocolMessage = TempData["CallProtocolMessage"] as string;


			model.ChildCalls = await _callsService.GetChildCallsForCallAsync(callId);

			// Show the note boxes and the Add File / Add Image buttons only when the POST behind them would be accepted.
			model.CanAddCallData = await _authorizationService.CanUserAddCallDataAsync(UserId, callId, DepartmentId);
			model.CanAttachCallFiles = model.CanAddCallData && await _authorizationService.CanUserEditCallAsync(UserId, callId);

			// Release (stand down) a unit or member is offered on an open call that has gone out, to members who may edit its dispatch list.
			model.CanReleaseResources = model.Call.State == (int)CallStates.Active &&
				(model.Call.HasBeenDispatched.GetValueOrDefault() || !model.Call.DispatchOn.HasValue || model.Call.DispatchOn.Value <= DateTime.UtcNow) &&
				await _authorizationService.CanUserEditCallAsync(UserId, callId);

			// Re-open is offered only when its POST would be accepted (the close rule, see ReOpenCall).
			ViewData["IsWaitingForDispatch"] = _pendingCallsService.IsWaitingForDispatch(model.Call);
			ViewData["CanReOpenCall"] = model.Call.State != (int)CallStates.Active && model.Call.State != (int)CallStates.Pending &&
				User.HasClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update) &&
				await _authorizationService.CanUserCloseCallAsync(UserId, callId, DepartmentId);

			// Contacts plan Phase A (A6): Site Info panel. Contact identity/notes render REDACTED in a
			// protected department (no grant server-side); pre-plan and hazard text is not cataloged.
			// Security > View Contacts: without it the tab shows no site information.
			model.SiteInfo = ClaimsAuthorizationHelper.CanViewContacts()
				? await _contactsService.GetCallSiteInfoAsync(callId, DepartmentId)
				: null;
			if (model.SiteInfo != null && model.SiteInfo.Contacts.Any())
			{
				await _protectedReadService.ResolveContactsForReadAsync(DepartmentId, model.SiteInfo.Contacts.Select(x => x.Contact).ToList(), null, UserId);
				var siteAlertNotes = model.SiteInfo.Contacts.SelectMany(x => x.AlertNotes).ToList();
				if (siteAlertNotes.Any())
					await _protectedReadService.ResolveContactNotesForReadAsync(DepartmentId, siteAlertNotes, null, UserId);

				// Catalog v12: pre-plan text, hazard text and attachment names render REDACTED; RevealCall fills them in.
				var sitePreplans = model.SiteInfo.Contacts.Where(x => x.Preplan != null).Select(x => x.Preplan).ToList();
				if (sitePreplans.Any())
					await _protectedReadService.ResolveContactPreplansForReadAsync(DepartmentId, sitePreplans, null, UserId);
				var siteHazards = model.SiteInfo.Contacts.SelectMany(x => x.Hazards).ToList();
				if (siteHazards.Any())
					await _protectedReadService.ResolveContactPreplanHazardsForReadAsync(DepartmentId, siteHazards, null, UserId);
				var siteAttachments = model.SiteInfo.Contacts.SelectMany(x => x.Attachments).ToList();
				if (siteAttachments.Any())
					await _protectedReadService.ResolveContactAttachmentsForReadAsync(DepartmentId, siteAttachments, null, UserId);
			}
			model.Call = await _callsService.PopulateCallData(model.Call, true, true, true, true, true, true, true, true, true, true);

			// ADP (plan 7.2): server-rendered pages always render protected values as REDACTED — a
			// grant lives only in the browser's memory, so the reveal is client-side (step-up modal
			// then RevealCall). Resolution with no grant redacts and strips child ciphertext.
			var protectedRead = await _protectedReadService.ResolveForReadAsync(DepartmentId, model.Call, null, UserId);
			model.Call = protectedRead.Call;
			model.IsProtectedCall = protectedRead.IsProtected;
			model.ProtectedReason = protectedRead.ProtectedReason;
			model.RedactedFields = protectedRead.RedactedFields?.ToList() ?? new List<string>();

			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call.DestinationPoiId);
			var destinationInfo = BuildDestinationInfo(destinationPoi);
			model.DestinationName = destinationInfo.Name;
			model.DestinationAddress = destinationInfo.Address;
			model.DestinationTypeName = destinationInfo.TypeName;
			model.Locations = await BuildCallLocationDetailsAsync(model.Call, model.Department, model.Units);

			if (model.Stations == null)
				model.Stations = new List<DepartmentGroup>();

			model.VideoFeeds = model.Call.VideoFeeds != null
				? model.Call.VideoFeeds.Where(f => !f.IsDeleted).ToList()
				: new List<CallVideoFeed>();

			// Redacted coordinates/address never reach the map or the geocoder (a REDACTED
			// placeholder is not splittable and must not leave the server as a lookup).
			if (!String.IsNullOrEmpty(model.Call.GeoLocationData) &&
				model.Call.GeoLocationData != ProtectedDataEnvelope.RedactionValue)
			{
				string[] loc = model.Call.GeoLocationData.Split(char.Parse(","));
				model.Latitude = loc[0];
				model.Longitude = loc[1];
			}
			else if (!String.IsNullOrEmpty(model.Call.Address) &&
				model.Call.Address != ProtectedDataEnvelope.RedactionValue)
			{
				string coordinates = await _geoLocationProvider.GetLatLonFromAddress(model.Call.Address);

				if (!String.IsNullOrEmpty(coordinates))
				{
					model.Latitude = coordinates.Split(char.Parse(","))[0];
					model.Longitude = coordinates.Split(char.Parse(","))[1];
				}
			}

			return View(model);
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2): returns the decrypted cataloged fields of one call for
		/// a caller holding a currently-valid Protected Data Grant (issued by
		/// DataProtection/VerifyStepUp, presented via the X-Resgrid-Protected-Grant header, held in
		/// JS memory only). Redaction outcomes return the machine-readable reason instead of values.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> RevealCall([FromForm] int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return NotFound();

			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];
			var resolved = await _protectedReadService.ResolveForReadAsync(DepartmentId, call, grantToken, UserId);

			if (resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			var fields = Resgrid.Services.ProtectedReadService.CallFieldAccessors
				.ToDictionary(a => a.Key, a => a.Value.Get(resolved.Call));

			// Catalog v12: the Site Info tab marks each linked contact's pre-plan and hazard values with the
			// row id as a suffix, so the same step-up reveals the premises knowledge with the call.
			// Security > View Contacts, as on the call page: no site information without it.
			var siteInfo = ClaimsAuthorizationHelper.CanViewContacts()
				? await _contactsService.GetCallSiteInfoAsync(callId, DepartmentId)
				: null;
			if (siteInfo != null && siteInfo.Contacts.Any())
			{
				var sitePreplans = siteInfo.Contacts.Where(x => x.Preplan != null).Select(x => x.Preplan).ToList();
				var siteHazards = siteInfo.Contacts.SelectMany(x => x.Hazards).ToList();
				var preplanRead = sitePreplans.Any()
					? await _protectedReadService.ResolveContactPreplansForReadAsync(DepartmentId, sitePreplans, grantToken, UserId)
					: null;
				var hazardRead = siteHazards.Any()
					? await _protectedReadService.ResolveContactPreplanHazardsForReadAsync(DepartmentId, siteHazards, grantToken, UserId)
					: null;

				if (preplanRead != null && preplanRead.IsProtected && preplanRead.ProtectedReason != null)
					return Json(new { success = false, error = preplanRead.ProtectedReason });
				if (hazardRead != null && hazardRead.IsProtected && hazardRead.ProtectedReason != null)
					return Json(new { success = false, error = hazardRead.ProtectedReason });

				foreach (var preplan in sitePreplans)
					ContactsController.AddPreplanFields(fields, preplan, suffixed: true);
			}

			// The call's user-defined fields are cataloged too, and both the view and the edit form
			// mark them for this module. Revealing the call while its custom fields keep showing the
			// placeholder is a half-reveal of one record.
			// The reveal must hide exactly what the hosting page hides: a grant is step-up proof,
			// never a field-visibility decision.
			bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);

			var resolvedUdf = await ProtectedUdfRevealHelper.AddUdfValuesAsync(fields, _userDefinedFieldsService,
				_protectedReadService, DepartmentId, UdfEntityType.Call, callId.ToString(), grantToken, UserId,
				isDeptAdmin, isGroupAdmin);

			// The UDF resolve is a SEPARATE grant validation, and it is the one that can fail on its
			// own: a record whose own cataloged columns are all empty produces no slots, so its
			// resolve returns without ever checking the grant. If the custom fields are enveloped,
			// this call is where an expired grant actually surfaces - and dropping the reason would
			// answer success with placeholders the client silently declines to write, so the member
			// clicks Reveal and nothing happens. Null when the record has no custom values at all.
			if (resolvedUdf != null && resolvedUdf.IsProtected && resolvedUdf.ProtectedReason != null)
				return Json(new { success = false, error = resolvedUdf.ProtectedReason });

			return Json(new { success = true, fields });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> AddArchivedCall()
		{
			var model = new NewCallView();
			model.Call = new Resgrid.Model.Call();
			model = await FillNewCallView(model);
			model.Call.LoggedOn = DateTime.UtcNow.TimeConverter(model.Department);
			model.Call.ReportingUserId = UserId;
			model.CallStates = model.CallState.ToSelectList();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<IActionResult> AddArchivedCall(NewCallView model, IFormCollection collection, CancellationToken cancellationToken, [Bind(Prefix = "Call")] NewCallFields fields = null)
		{
			if (!await _authorizationService.CanUserCreateCallAsync(UserId, DepartmentId))
				return Unauthorized();
			if (ModelState.IsValid && model.ReCalcuateCallNumbers)
				return StatusCode(403, ScreenTexts.Get("Msg.Dispatch.RenumberingInCallSettings"));

			if (model.Call?.CallId > 0 || !string.IsNullOrWhiteSpace(model.Call?.Number)
				|| collection.ContainsKey("Call.CallId") || collection.ContainsKey("Call.IdValue") || collection.ContainsKey("Call.Number"))
				return BadRequest();

			model.Call = fields?.CreateCall() ?? model.Call ?? new Resgrid.Model.Call();

			model = await FillNewCallView(model);
			model.CallStates = model.CallState.ToSelectList();
			model.Call.ReportingUserId = UserId;

			// A refused form reloads its grids unchecked; the page checks these again, so a resubmit keeps who was sent.
			model.PostedDispatchSelection = PostedDispatchSelection.FromForm(collection);

			// The linked calls, checked now (as the v4 API checks them) and listed again on a refused form, so a resubmit keeps
			// them. One that is no longer this department's call refuses the form with a message instead of vanishing.
			model.PostedLinkedCalls = await ReadPostedLinkedCallsAsync(collection, model.Department);

			// The timestamp is the point of an archived call: it is entered in the department's time. Only a form that
			// posted none falls back to now (this used to overwrite every entered time with now).
			var now = DateTime.UtcNow;
			var localLoggedOn = DateTime.SpecifyKind(model.Call.LoggedOn, DateTimeKind.Unspecified);
			if (localLoggedOn != default && (localLoggedOn.Year < 1753 || localLoggedOn.Year > now.Year + 1))
				return BadRequest(ScreenTexts.Get("Msg.Dispatch.HistoricalDateInvalid"));
			var timeZone = model.Department.TimeZone;
			var loggedOnUtc = localLoggedOn == default ? now : DateTimeHelpers.IsKnownTimeZone(timeZone)
				? DateTimeHelpers.ConvertToUtc(localLoggedOn, timeZone, lenient: true)
				: DateTime.SpecifyKind(localLoggedOn, DateTimeKind.Utc);
			if (loggedOnUtc.Year < 1754 || loggedOnUtc > now.AddDays(1))
				return BadRequest(ScreenTexts.Get("Msg.Dispatch.HistoricalDateInvalid"));

			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call?.DestinationPoiId);

			if (model.Call?.DestinationPoiId.HasValue == true && model.Call.DestinationPoiId.Value > 0 && destinationPoi == null)
				ModelState.AddModelError("Call.DestinationPoiId", _dispatchLocalizer["InvalidDestinationPoi"].Value);

			// Location POI, route (optional) and free destination (M0322), checked as on NewCall.
			var callLocations = await ReadPostedCallLocationsAsync(model, model.Call);

			// As on NewCall: the pin is posted only as Latitude/Longitude, so anything bound into GeoLocationData is dropped.
			model.Call.GeoLocationData = null;

			if (model.HasInvalidPin())
				ModelState.AddModelError(nameof(model.Latitude), _dispatchLocalizer["InvalidCallCoordinates"].Value);

			// The department's field policy covers archived calls too. One has already happened, so it has no dispatch
			// time to require.
			await ApplyNewCallFieldPolicyAsync(model, collection, NewCallFieldKeys.DispatchOn);

			// As on NewCall: the custom fields the department requires are checked before the call is saved, and a refused
			// form keeps what was posted in them.
			var udfValues = ReadPostedUdfValues(collection);
			var postedUdfFormHtml = await ApplyCallCustomFieldRulesAsync(udfValues);
			if (postedUdfFormHtml != null)
				model.UdfFormHtml = postedUdfFormHtml;

			if (ModelState.IsValid)
			{
				model.Call.ReportingUserId = UserId;
				model.Call.DepartmentId = DepartmentId;
				model.Call.Priority = (int)model.CallPriority;
				model.Call.State = 0;
				model.Call.LoggedOn = loggedOnUtc;
				model.Call.CallFormData = null;
				model.Call.NatureOfCall = System.Net.WebUtility.HtmlDecode(model.Call.NatureOfCall);
				model.Call.Notes = System.Net.WebUtility.HtmlDecode(model.Call.Notes);

				if (!String.IsNullOrWhiteSpace(model.What3Word))
					model.Call.W3W = model.What3Word;

				model.Call.DestinationPoiId = destinationPoi?.PoiId;
				ApplyPostedCallLocations(model.Call, callLocations, destinationPoi);

				if (model.Call.Type == _dispatchLocalizer["NoType"].Value)
					model.Call.Type = null;

				var pin = model.PostedGeoLocation();
				if (pin != null)
					model.Call.GeoLocationData = pin;
				// Address typed with no pin placed: locate it the same way the v4 SaveCall does, so the call
				// still gets a map in the web and mobile apps.
				else if (!string.IsNullOrWhiteSpace(model.Call.Address))
					model.Call.GeoLocationData = await _geoLocationProvider.GetLatLonFromAddress(model.Call.Address);

				// 42 CFR Part 2 consent is a dispatcher-set flag; subject identifiers come only from integrations.
				var part2ConsentValue = collection["Call.Part2ConsentOnFile"].FirstOrDefault();
				model.Call.Part2ConsentOnFile = !string.IsNullOrEmpty(part2ConsentValue) && part2ConsentValue.Contains("true", StringComparison.OrdinalIgnoreCase);
				model.Call.SubjectIdentifiers = null;

				var indoorMapZoneId = collection["IndoorMapZoneId"].FirstOrDefault();
				if (!String.IsNullOrWhiteSpace(indoorMapZoneId))
				{
					model.Call.IndoorMapZoneId = indoorMapZoneId;
					model.Call.IndoorMapFloorId = collection["IndoorMapFloorId"].FirstOrDefault();
				}

				// Matched against the archived call's own logged time (converted to UTC above).
				model.Call.Protocols = (await PreparePostedProtocolsAsync(model.Call, collection, null, true)).Attached;

				// Only contacts the form offered (this department's, and only with Security > View Contacts).
				var offeredContacts = model.Contacts ?? new List<Contact>();
				model.Call.Contacts = new List<CallContact>();

				if (!String.IsNullOrWhiteSpace(model.PrimaryContact) && offeredContacts.Any(x => x.ContactId == model.PrimaryContact))
					model.Call.Contacts.Add(new CallContact { DepartmentId = DepartmentId, ContactId = model.PrimaryContact, CallContactType = 0 });

				foreach (var additionalContact in (model.AdditionalContacts ?? new List<string>()).Where(x => offeredContacts.Any(c => c.ContactId == x)).Distinct())
					model.Call.Contacts.Add(new CallContact { DepartmentId = DepartmentId, ContactId = additionalContact, CallContactType = 1 });

				List<string> dispatchingUserIds = new List<string>();
				List<int> dispatchingGroupIds = new List<int>();
				List<int> dispatchingUnitIds = new List<int>();
				List<int> dispatchingRoleIds = new List<int>();

				var postedSelection = PostedDispatchSelection.FromForm(collection);
				dispatchingUserIds.AddRange(postedSelection.UserIds);
				// Only a unit the form offered: a current (non-deleted) unit of this department the editor can see.
				dispatchingUnitIds.AddRange(postedSelection.UnitIds.Where(id => model.Units != null && model.Units.Any(u => u.UnitId == id)));
				dispatchingGroupIds.AddRange(await KeepDepartmentGroupIdsAsync(postedSelection.GroupIds));
				dispatchingRoleIds.AddRange(await KeepDepartmentRoleIdsAsync(postedSelection.RoleIds));

				// Add all users dispatch's
				if (dispatchingUserIds.Any())
				{
					model.Call.Dispatches = new Collection<CallDispatch>();

					foreach (var userId in dispatchingUserIds)
					{
						var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId, false);
						if (member == null || member.IsDisabled.GetValueOrDefault() || member.IsDeleted)
							continue;

						CallDispatch cd = new CallDispatch();
						cd.UserId = userId;

						model.Call.Dispatches.Add(cd);
					}
				}

				// Add all groups dispatch's
				if (dispatchingGroupIds.Any())
				{
					model.Call.GroupDispatches = new List<CallDispatchGroup>();

					foreach (var id in dispatchingGroupIds)
					{
						CallDispatchGroup dispatch = new CallDispatchGroup();
						dispatch.DepartmentGroupId = id;

						model.Call.GroupDispatches.Add(dispatch);
					}
				}

				// Add all unit dispatch's
				if (dispatchingUnitIds.Any())
				{
					model.Call.UnitDispatches = new List<CallDispatchUnit>();

					foreach (var id in dispatchingUnitIds)
					{
						CallDispatchUnit dispatch = new CallDispatchUnit();
						dispatch.UnitId = id;

						model.Call.UnitDispatches.Add(dispatch);
					}
				}

				// Add all role dispatch's
				if (dispatchingRoleIds.Any())
				{
					model.Call.RoleDispatches = new List<CallDispatchRole>();

					foreach (var id in dispatchingRoleIds)
					{
						CallDispatchRole dispatch = new CallDispatchRole();
						dispatch.RoleId = id;

						model.Call.RoleDispatches.Add(dispatch);
					}
				}

				// The linked calls checked above (each one this department's, once).
				model.Call.References = new List<CallReference>();
				foreach (var link in model.PostedLinkedCalls ?? new List<PostedLinkedCall>())
				{
					model.Call.References.Add(new CallReference
					{
						TargetCallId = link.CallId,
						AddedOn = DateTime.UtcNow,
						AddedByUserId = UserId,
						Note = link.Note
					});
				}

				model.Call.CallSource = (int)CallSources.User;
				model.Call.ClosedByUserId = UserId;
				model.Call.ClosedOn = DateTime.UtcNow;
				model.Call.CompletedNotes = System.Net.WebUtility.HtmlDecode(model.ClosedCallNotes);
				model.Call.State = (int)model.CallState;

				if (!string.IsNullOrWhiteSpace(model.Call.GeoLocationData) && model.Call.GeoLocationData.Length > 1 && string.IsNullOrWhiteSpace(model.Call.Address))
				{
					try
					{
						model.Call.Address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(model.Latitude), double.Parse(model.Longitude));
					}
					catch { /* If No addy, no addy */ }
				}
				var call = await _callsService.SaveCallAsync(model.Call, cancellationToken);

				// Save UDF field values for the archived call (read and checked above, before the call was saved). Refused, the
				// archived call stays as saved; the dispatcher is sent to its edit page for them below.
				var customFieldsSaved = await SaveCallCustomFieldsAsync(call.CallId, udfValues, cancellationToken);

				_eventAggregator.SendMessage<CallAddedEvent>(new CallAddedEvent() { DepartmentId = DepartmentId, Call = call });

				if (!customFieldsSaved)
					return RedirectToEnterCallCustomFields(call.CallId);

				return RedirectToAction("ArchivedCalls", "Dispatch", new { Area = "User" });
			}

			return View("AddArchivedCall", model);
		}

		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallData(int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var model = new ViewCallView();
			model.Call = await _callsService.GetCallByIdAsync(callId);
			if (model.Call == null || model.Call.DepartmentId != DepartmentId)
				return Unauthorized();

			model.CallPriority = (CallPriority)model.Call.Priority;
			model = await FillViewCallView(model);
			model.Call = (await _protectedReadService.ResolveForReadAsync(DepartmentId, model.Call, null, UserId)).Call;
			model.CanAddCallData = await _authorizationService.CanUserAddCallDataAsync(UserId, callId, DepartmentId);
			model.CanAttachCallFiles = model.CanAddCallData && await _authorizationService.CanUserEditCallAsync(UserId, callId);

			if (!String.IsNullOrEmpty(model.Call.GeoLocationData) &&
				model.Call.GeoLocationData != ProtectedDataEnvelope.RedactionValue)
			{
				string[] loc = model.Call.GeoLocationData.Split(char.Parse(","));
				model.Latitude = loc[0];
				model.Longitude = loc[1];
			}
			else if (!String.IsNullOrEmpty(model.Call.Address) &&
				model.Call.Address != ProtectedDataEnvelope.RedactionValue)
			{
				string coordinates = await _geoLocationProvider.GetLatLonFromAddress(model.Call.Address);

				if (!String.IsNullOrEmpty(coordinates))
				{
					model.Latitude = coordinates.Split(char.Parse(","))[0];
					model.Longitude = coordinates.Split(char.Parse(","))[1];
				}
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> CloseCall(int callId)
		{
			if (!await _authorizationService.CanUserCloseCallAsync(UserId, callId, DepartmentId))
				return Unauthorized();

			CloseCallView model = new CloseCallView();
			model = await FillCloseCallView(model);
			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			model.CallId = call.CallId;

			// A call run under an active incident command is closed from the command first; say so up front.
			if (await _callClosureService.GetBlockingIncidentCommandAsync(DepartmentId, call.CallId) != null)
			{
				model.IsBlockedByIncidentCommand = true;
				ModelState.AddModelError(string.Empty, _dispatchLocalizer["CloseBlockedByIncidentCommand"].Value);
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> CloseCall(CloseCallView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserCloseCallAsync(UserId, model.CallId, DepartmentId))
				return Unauthorized();

			model = await FillCloseCallView(model);
			var call = await _callsService.GetCallByIdAsync(model.CallId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			if (await _callClosureService.GetBlockingIncidentCommandAsync(DepartmentId, call.CallId) != null)
			{
				model.IsBlockedByIncidentCommand = true;
				ModelState.AddModelError(string.Empty, _dispatchLocalizer["CloseBlockedByIncidentCommand"].Value);
			}

			if (ModelState.IsValid)
			{
				call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);

				// Captured before the state changes: a pending call, or a scheduled call that never went out, had no
				// dispatch statuses applied, so there are none to release (and nobody to tell it closed).
				var shouldApplyReleaseStatuses = call.State == (int)CallStates.Active &&
					(call.HasBeenDispatched.GetValueOrDefault() || !call.DispatchOn.HasValue || call.DispatchOn.Value <= DateTime.UtcNow);

				call.ClosedByUserId = UserId;
				call.ClosedOn = DateTime.UtcNow;
				call.CompletedNotes = System.Net.WebUtility.HtmlDecode(model.ClosedCallNotes);
				call.State = (int)model.CallState;

				await _callsService.SaveCallAsync(call, cancellationToken);
				_eventAggregator.SendMessage<CallClosedEvent>(new CallClosedEvent() { DepartmentId = DepartmentId, Call = call });

				if (shouldApplyReleaseStatuses && ((call.GroupDispatches != null && call.GroupDispatches.Any()) || (call.UnitDispatches != null && call.UnitDispatches.Any())))
				{
					await _callDispatchStatusService.ApplyReleaseStatusesAsync(call, cancellationToken: cancellationToken);
				}

				// "Send Notification": tell everyone on the call, and the incident command team, that it is closed.
				if (model.SendNotification && shouldApplyReleaseStatuses)
					await _callClosureService.NotifyCallClosedAsync(call, UserId, cancellationToken);

				return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> FlagCallNote(int callId, int callNoteId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, false, true, false, false, false, false, false, false);
			var department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId);

			if (call.CallNotes == null || !call.CallNotes.Any())
				return Unauthorized();

			var note = call.CallNotes.FirstOrDefault(x => x.CallNoteId == callNoteId);
			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false);

			if (note == null)
				return Unauthorized();

			FlagCallNoteView model = new FlagCallNoteView();
			model.CallId = call.CallId;
			model.CallNoteId = note.CallNoteId;
			model.CallNote = ProtectedDataEnvelope.SafeDisplay(note.Note);
			var moderationRequest = await _moderationService.GetReporterRequestAsync(DepartmentId, UserId,
				ModerationItemType.CallNote, note.CallNoteId.ToString(CultureInfo.InvariantCulture));
			var ownReport = moderationRequest?.Reports?.FirstOrDefault();
			model.IsFlagged = moderationRequest != null;
			model.FlagNote = ownReport?.Note;
			model.ModerationStatus = moderationRequest?.Status;
			model.ModerationAdminNote = moderationRequest?.AdminNote;
			model.AddedOn = note.Timestamp.TimeConverter(department).FormatForDepartment(department);
			model.AddedBy = names.FirstOrDefault(x => x.UserId == note.UserId)?.Name;

			if (ownReport != null)
			{
				model.FlaggedOn = ownReport.ReportedOn.TimeConverter(department).FormatForDepartment(department);
				model.FlaggedBy = names.FirstOrDefault(x => x.UserId == ownReport.ReportedByUserId)?.Name;
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> FlagCallNote(FlagCallNoteView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, model.CallId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(model.CallId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, false, true, false, false, false, false, false, false);
			var department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId);

			if (call.CallNotes == null || !call.CallNotes.Any())
				return Unauthorized();

			var note = call.CallNotes.FirstOrDefault(x => x.CallNoteId == model.CallNoteId);
			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false);

			if (note == null)
				return Unauthorized();

			if (ModelState.IsValid)
			{
				await _moderationService.FlagAsync(DepartmentId, UserId, ModerationItemType.CallNote,
					note.CallNoteId.ToString(CultureInfo.InvariantCulture), ModerationReason.Other, model.FlagNote,
					BuildModerationContext("Reporter"), cancellationToken);

				return RedirectToAction("ViewCall", "Dispatch", new { Area = "User", callId = model.CallId });
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> FlagCallImage(int callId, int callAttachmentId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, true, false, false, false, false, false, false, false);
			var department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId);

			if (call.Attachments == null || !call.Attachments.Any())
				return Unauthorized();

			var attachment = call.Attachments.FirstOrDefault(x => x.CallAttachmentId == callAttachmentId);

			if (attachment == null || attachment.IsDeleted || attachment.CallAttachmentType != (int)CallAttachmentTypes.Image)
				return Unauthorized();

			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false);

			var model = new FlagCallImageView();
			model.CallId = call.CallId;
			model.CallAttachmentId = attachment.CallAttachmentId;
			model.FileName = ProtectedDataEnvelope.SafeDisplay(attachment.FileName);
			var moderationRequest = await _moderationService.GetReporterRequestAsync(DepartmentId, UserId,
				ModerationItemType.CallImage, attachment.CallAttachmentId.ToString(CultureInfo.InvariantCulture));
			var ownReport = moderationRequest?.Reports?.FirstOrDefault();
			model.IsFlagged = moderationRequest != null;
			model.FlagNote = ownReport?.Note;
			model.ModerationStatus = moderationRequest?.Status;
			model.ModerationAdminNote = moderationRequest?.AdminNote;
			model.AddedOn = attachment.Timestamp.HasValue
				? attachment.Timestamp.Value.TimeConverter(department).FormatForDepartment(department)
				: string.Empty;
			model.AddedBy = names.FirstOrDefault(x => x.UserId == attachment.UserId)?.Name;

			if (ownReport != null)
			{
				model.FlaggedOn = ownReport.ReportedOn.TimeConverter(department).FormatForDepartment(department);
				model.FlaggedBy = names.FirstOrDefault(x => x.UserId == ownReport.ReportedByUserId)?.Name;
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> FlagCallImage(FlagCallImageView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, model.CallId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(model.CallId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, true, false, false, false, false, false, false, false);

			if (call.Attachments == null || !call.Attachments.Any())
				return Unauthorized();

			var attachment = call.Attachments.FirstOrDefault(x => x.CallAttachmentId == model.CallAttachmentId);

			if (attachment == null || attachment.IsDeleted || attachment.CallAttachmentType != (int)CallAttachmentTypes.Image)
				return Unauthorized();

			if (ModelState.IsValid)
			{
				await _moderationService.FlagAsync(DepartmentId, UserId, ModerationItemType.CallImage,
					attachment.CallAttachmentId.ToString(CultureInfo.InvariantCulture), ModerationReason.Other,
					model.FlagNote, BuildModerationContext("Reporter"), cancellationToken);

				return RedirectToAction("ViewCall", "Dispatch", new { Area = "User", callId = model.CallId });
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> FlagCallFile(int callId, int callAttachmentId)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, true, false, false, false, false, false, false, false);
			var department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId);

			if (call.Attachments == null || !call.Attachments.Any())
				return Unauthorized();

			var attachment = call.Attachments.FirstOrDefault(x => x.CallAttachmentId == callAttachmentId && (x.CallAttachmentType == 1 || x.CallAttachmentType == 3 || x.CallAttachmentType == 4));

			if (attachment == null)
				return Unauthorized();

			var names = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false);

			var model = new FlagCallFileView();
			model.CallId = call.CallId;
			model.CallAttachmentId = attachment.CallAttachmentId;
			model.FileName = ProtectedDataEnvelope.SafeDisplay(attachment.FileName);
			model.FileType = attachment.CallAttachmentType;
			model.IsFlagged = attachment.IsFlagged;
			model.FlagNote = attachment.FlaggedReason;
			model.AddedOn = attachment.Timestamp.HasValue
				? attachment.Timestamp.Value.TimeConverter(department).FormatForDepartment(department)
				: string.Empty;
			model.AddedBy = names.FirstOrDefault(x => x.UserId == attachment.UserId)?.Name;

			if (attachment.IsFlagged)
			{
				model.FlaggedOn = attachment.FlaggedOn.HasValue
					? attachment.FlaggedOn.Value.TimeConverter(department).FormatForDepartment(department)
					: string.Empty;
				model.FlaggedBy = names.FirstOrDefault(x => x.UserId == attachment.FlaggedByUserId)?.Name;
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> FlagCallFile(FlagCallFileView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, model.CallId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(model.CallId);

			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, true, false, false, false, false, false, false, false);

			if (call.Attachments == null || !call.Attachments.Any())
				return Unauthorized();

			var attachment = call.Attachments.FirstOrDefault(x => x.CallAttachmentId == model.CallAttachmentId && (x.CallAttachmentType == 1 || x.CallAttachmentType == 3 || x.CallAttachmentType == 4));

			if (attachment == null)
				return Unauthorized();

			if (ModelState.IsValid)
			{
				attachment.IsFlagged = model.IsFlagged;

				if (attachment.IsFlagged)
				{
					attachment.FlaggedReason = model.FlagNote;
					attachment.FlaggedOn = DateTime.UtcNow;
					attachment.FlaggedByUserId = UserId;
				}
				else
				{
					attachment.FlaggedReason = null;
					attachment.FlaggedOn = null;
					attachment.FlaggedByUserId = null;
				}

				await _callsService.SaveCallAttachmentAsync(attachment, cancellationToken);

				return RedirectToAction("ViewCall", "Dispatch", new { Area = "User", callId = model.CallId });
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> AddCallNote([FromBody] AddCallNoteInput model, CancellationToken cancellationToken)
		{
			// Leaving this here for a mental note. Adding a note to call isn't updating the call, so we don't need to check for edit permissions.
			// But some users might be expecting this behavior, so I'll leave this here commented out for now and if I get a lot of requests for it, I'll add it back in
			// as a full permission.
			//if (!await _authorizationService.CanUserEditCallAsync(UserId, model.CallId))
			//	Unauthorized();

			if (ModelState.IsValid && model.CallId > 0)
			{
				var call = await _callsService.GetCallByIdAsync(model.CallId);

				if (call == null)
					return new StatusCodeResult((int)HttpStatusCode.NotFound);

				if (!await _authorizationService.CanUserViewCallAsync(UserId, model.CallId))
					return Unauthorized();

				// Add Call Data (Security > Permissions): viewing a call does not by itself allow writing to it.
				if (!await _authorizationService.CanUserAddCallDataAsync(UserId, model.CallId, DepartmentId))
					return Unauthorized();

				var note = new CallNote();
				note.UserId = UserId;
				note.CallId = model.CallId;
				note.Note = model.Note;
				note.Timestamp = DateTime.UtcNow;
				note.Source = (int)CallNoteSources.Web;

				await _callsService.SaveCallNoteAsync(note, cancellationToken);

				return new StatusCodeResult((int)HttpStatusCode.OK);
			}

			return new StatusCodeResult((int)HttpStatusCode.BadRequest);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallNotes(int callId)
		{
			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null)
				return new StatusCodeResult((int)HttpStatusCode.NotFound);

			if (call.DepartmentId != DepartmentId || !await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			call.Department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId);
			call = await _callsService.PopulateCallData(call, false, false, true, false, false, false, false, false, false);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			var callNoteIds = call.CallNotes
				.Select(x => x.CallNoteId.ToString(CultureInfo.InvariantCulture))
				.ToList();
			var reporterCallNoteRequests = await _moderationService.GetReporterRequestsAsync(DepartmentId, UserId,
				ModerationItemType.CallNote, callNoteIds);
			var flaggedCallNoteIds = reporterCallNoteRequests.Select(x => x.ItemId).ToHashSet(StringComparer.Ordinal);
			List<CallNoteJson> callNotes = new List<CallNoteJson>();

			foreach (var callNote in call.CallNotes)
			{
				var name = personnelNames.FirstOrDefault(x => x.UserId == callNote.UserId);

				if (name != null)
				{
					CallNoteJson note = new CallNoteJson();
					note.CallNoteId = callNote.CallNoteId;
					note.IsFlagged = flaggedCallNoteIds.Contains(callNote.CallNoteId.ToString(CultureInfo.InvariantCulture));
					note.Name = name.Name;
					note.Timestamp = callNote.Timestamp.TimeConverter(call.Department).FormatForDepartment(call.Department);
					// Rendered as HTML by the call view; markup from any save path (v4 API, older clients) is sanitized here.
					note.Note = StringHelpers.SanitizeHtmlForDisplay(ProtectedDataEnvelope.SafeDisplay(callNote.Note));
					note.UserId = callNote.UserId;

					if (callNote.Latitude.HasValue && callNote.Longitude.HasValue)
					{
						note.Location = $"{callNote.Latitude.Value},{callNote.Longitude.Value}";
						note.Latitude = callNote.Latitude;
						note.Longitude = callNote.Longitude;
					}
					else
					{
						note.Location = _dispatchLocalizer["NoLocation"].Value;
					}

					callNotes.Add(note);
				}
			}

			return Json(callNotes);
		}

		/// <summary>Previous calls at this call's location or with its contacts (the call page's Location History tab).</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallLocationHistory(int callId)
		{
			var history = await _callLocationHistoryService.GetHistoryForCallAsync(DepartmentId, UserId, callId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			return Json(await CallLocationHistoryJson.FromAsync(history, department, _callsService, _departmentsService, _locationHistoryLocalizer));
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCheckInTimerStatuses(int callId)
		{
			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return NotFound();

			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var statuses = await _checkInTimerService.GetActiveTimerStatusesForCallAsync(call);

			// Resolve target names from dispatched entities
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			call = await _callsService.PopulateCallData(call, true, false, false, false, true, false, false, false, false);

			var result = statuses.Select(s =>
			{
				string targetTypeText = DispatchDisplayHelper.GetLocalizedCheckInTimerTargetType((CheckInTimerTargetType)s.TargetType, _dispatchLocalizer, _commonLocalizer);
				string targetName = targetTypeText;

				if (s.TargetType == (int)CheckInTimerTargetType.Personnel)
				{
					// List dispatched personnel names
					if (call.Dispatches != null && call.Dispatches.Any())
					{
						var names = call.Dispatches.Where(d => !call.IsUserReleased(d.UserId))
							.Select(d => personnelNames.FirstOrDefault(p => p.UserId == d.UserId))
							.Where(n => n != null)
							.Select(n => n.Name)
							.ToList();
						if (names.Any())
							targetName = string.Join(", ", names);
					}
				}
				else if (s.TargetType == (int)CheckInTimerTargetType.UnitType)
				{
					// List dispatched unit names matching the unit type
					if (call.UnitDispatches != null && call.UnitDispatches.Any() && units != null)
					{
						var unitNames = call.GetActiveUnitDispatches()
							.Select(d => units.FirstOrDefault(u => u.UnitId == d.UnitId))
							.Where(u => u != null)
							.Select(u => u.Name)
							.ToList();
						if (unitNames.Any())
							targetName = string.Join(", ", unitNames);
					}
				}

				return new
				{
					s.TargetType,
					TargetTypeName = targetTypeText,
					TargetName = targetName,
					s.UnitId,
					s.LastCheckIn,
					s.DurationMinutes,
					s.WarningThresholdMinutes,
					s.ElapsedMinutes,
					s.Status
				};
			}).ToList();

			return Json(result);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCheckInHistory(int callId)
		{
			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return NotFound();

			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);
			var records = await _checkInTimerService.GetCheckInsForCallAsync(callId);

			var result = records.Select(r =>
			{
				var personName = personnelNames.FirstOrDefault(p => p.UserId == r.UserId);
				string unitName = null;
				if (r.UnitId.HasValue && units != null)
				{
					var unit = units.FirstOrDefault(u => u.UnitId == r.UnitId.Value);
					unitName = unit?.Name;
				}

				return new
				{
					r.CheckInRecordId,
					r.CallId,
					r.CheckInType,
					CheckInTypeName = DispatchDisplayHelper.GetLocalizedCheckInTimerTargetType((CheckInTimerTargetType)r.CheckInType, _dispatchLocalizer, _commonLocalizer),
					PerformedBy = personName?.Name ?? r.UserId,
					UnitName = unitName,
					Timestamp = r.Timestamp.TimeConverterToString(department),
					r.Note
				};
			}).ToList();

			return Json(result);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> PerformCheckIn([FromBody] PerformCheckInInput input, CancellationToken cancellationToken)
		{
			if (input == null || input.CallId <= 0)
				return BadRequest();

			var call = await _callsService.GetCallByIdAsync(input.CallId);
			if (call == null || call.DepartmentId != DepartmentId)
				return NotFound();

			if (!await _authorizationService.CanUserViewCallAsync(UserId, input.CallId))
				return Unauthorized();

			if (!call.CheckInTimersEnabled || call.State != (int)CallStates.Active)
				return BadRequest();

			if (input.UnitId > 0 && (await _unitsService.GetUnitByIdAsync(input.UnitId.Value))?.DepartmentId != DepartmentId)
				return BadRequest();

			var record = new CheckInRecord
			{
				DepartmentId = DepartmentId,
				CallId = input.CallId,
				CheckInType = input.CheckInType,
				UserId = UserId,
				UnitId = input.UnitId,
				Latitude = input.Latitude,
				Longitude = input.Longitude,
				Note = input.Note
			};

			var saved = await _checkInTimerService.PerformCheckInAsync(record, cancellationToken);
			return Json(new { Id = saved.CheckInRecordId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallExport(int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var model = new CallExportView();
			model.Call = await _callsService.GetCallByIdAsync(callId);
			if (model.Call == null || model.Call.DepartmentId != DepartmentId)
				return Unauthorized();

			model.CallLogs = await _workLogsService.GetCallLogsForCallAsync(callId);

			// calllogs.narrative is cataloged; without this the export renders rgdp ciphertext for a
			// protected department.
			await _protectedReadService.ResolveCallLogsForReadAsync(DepartmentId, model.CallLogs,
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);
			model.Department = await _departmentsService.GetDepartmentByIdAsync(model.Call.DepartmentId, false);
			model.UnitStates = (await _unitsService.GetUnitStatesForCallAsync(model.Call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UnitId).ToList();
			model.ActionLogs = (await _actionLogsService.GetActionLogsForCallAsync(model.Call.DepartmentId, callId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UserId).ToList();
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			// Point-in-time export: the call's units as dispatched, deleted ones included.
			model.Units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);
			model.Call = await _callsService.PopulateCallData(model.Call, true, true, true, true, true, true, true, true, true);
			model.Call = (await _protectedReadService.ResolveForReadAsync(DepartmentId, model.Call, null, UserId)).Call;
			var callDestination = await GetValidatedDestinationPoiAsync(model.Call.DestinationPoiId);
			var callDestinationInfo = BuildDestinationInfo(callDestination);
			model.DestinationName = callDestinationInfo.Name;
			model.DestinationAddress = callDestinationInfo.Address;
			model.DestinationTypeName = callDestinationInfo.TypeName;
			model.Names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			model.ChildCalls = await _callsService.GetChildCallsForCallAsync(callId);
			// Contacts View (Security > Permissions) governs the contact block, as on the call page.
			if (ClaimsAuthorizationHelper.CanViewContacts())
				model.Contacts = await _contactsService.GetAllContactsForDepartmentAsync(DepartmentId);
			else
			{
				model.Contacts = new List<Contact>();
				model.Call.Contacts = null;
			}
			model.CheckInRecords = await _checkInTimerService.GetCheckInsForCallAsync(callId);
			model.TimerConfigs = await _checkInTimerService.ResolveAllTimersForCallAsync(model.Call);
			model.Locations = await BuildCallLocationDetailsAsync(model.Call, model.Department, model.Units);

			return View(model);
		}

		[HttpGet]
		[AllowAnonymous]
		public async Task<IActionResult> CallExportEx(string query)
		{
			if (String.IsNullOrWhiteSpace(query))
				return NotFound();

			// The page is for a member who may view the call, so a signed-out visitor is sent to sign in before the query is even
			// read; once signed in, every failure (unreadable query, no such call, a call they may not view) gets the same answer,
			// so the response never says whether a made-up query decrypted.
			if (User?.Identity == null || !User.Identity.IsAuthenticated)
				return Challenge();

			if (!TryReadCallExportQuery(query, out var callId, out var stationId))
				return NotFound();

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || !await _authorizationService.CanUserViewCallAsync(UserId, call.CallId))
				return NotFound();

			var station = await GetCallStationAsync(call, stationId);
			var model = await BuildCallExportExModelAsync(call, station, UserId, Request.Headers["X-Resgrid-Protected-Grant"].ToString(), forPrint: false);

			return View(model);
		}

		/// <summary>
		/// Reads a CallExportEx query: base64 of the call id, or of "callId|type|stationId", encrypted with the external link
		/// passphrase. Links made before the station part was fixed carry "$" before the type and station, which is ignored.
		/// </summary>
		private static bool TryReadCallExportQuery(string query, out int callId, out int stationId)
		{
			callId = 0;
			stationId = 0;

			if (query.Length > 2048)
				return false;

			try
			{
				var decodedQuery = Encoding.UTF8.GetString(Convert.FromBase64String(query)).Trim();
				var decryptedQuery = SymmetricEncryption.Decrypt(decodedQuery, Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase);
				if (String.IsNullOrWhiteSpace(decryptedQuery))
					return false;

				var items = decryptedQuery.Split('|');
				if (!int.TryParse(items[0], NumberStyles.None, CultureInfo.InvariantCulture, out callId) || callId <= 0)
					return false;

				if (items.Length > 2 && int.TryParse(items[2].TrimStart('$'), NumberStyles.None, CultureInfo.InvariantCulture, out var station))
					stationId = station;

				return true;
			}
			catch (Exception)
			{
				callId = 0;
				stationId = 0;
				return false;
			}
		}

		/// <summary>The station (group) a link names, only when it belongs to the call's department.</summary>
		private async Task<DepartmentGroup> GetCallStationAsync(Resgrid.Model.Call call, int stationId)
		{
			if (stationId <= 0)
				return null;

			var station = await _departmentGroupsService.GetGroupByIdAsync(stationId);
			return station != null && station.DepartmentId == call.DepartmentId ? station : null;
		}

		/// <summary>The call export page's model, for a member viewing it (with their protected-data grant) or for a printout (no user).</summary>
		private async Task<CallExportView> BuildCallExportExModelAsync(Resgrid.Model.Call call, DepartmentGroup station, string userId, string protectedGrant, bool forPrint)
		{
			var model = new CallExportView { ForPrint = forPrint };
			model.Call = await _callsService.PopulateCallData(call, true, true, true, true, true, true, true, true, true);
			model.Call = (await _protectedReadService.ResolveForReadAsync(call.DepartmentId, model.Call, null, userId)).Call;
			// The call's department, not the caller's: a printout (CallExportPdf) is rendered with no user, so no department claim.
			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call.DestinationPoiId, call.DepartmentId);
			var destinationInfo = BuildDestinationInfo(destinationPoi);
			model.DestinationName = destinationInfo.Name;
			model.DestinationAddress = destinationInfo.Address;
			model.DestinationTypeName = destinationInfo.TypeName;
			model.CallLogs = await _workLogsService.GetCallLogsForCallAsync(call.CallId);
			await _protectedReadService.ResolveCallLogsForReadAsync(call.DepartmentId, model.CallLogs, protectedGrant, userId);
			model.Department = await _departmentsService.GetDepartmentByIdAsync(call.DepartmentId, false);
			model.UnitStates = (await _unitsService.GetUnitStatesForCallAsync(call.DepartmentId, call.CallId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UnitId).ToList();
			model.ActionLogs = (await _actionLogsService.GetActionLogsForCallAsync(call.DepartmentId, call.CallId)).OrderBy(y => y.Timestamp).ThenBy(x => x.UserId).ToList();
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(call.DepartmentId);
			model.Units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(call.DepartmentId);
			model.Names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(call.DepartmentId);
			model.ChildCalls = await _callsService.GetChildCallsForCallAsync(call.CallId);

			// Contacts View (Security > Permissions) governs the contact block for a member, as on CallExport and the call page; a
			// printout has no user and keeps it.
			// The claim speaks for the member's active department only, so another of their departments' calls shows no contacts.
			if (!forPrint && (!ClaimsAuthorizationHelper.CanViewContacts() || call.DepartmentId != DepartmentId))
			{
				model.Contacts = new List<Contact>();
				model.Call.Contacts = null;
			}
			else
			{
				// The page names only the call's own contacts, so only those are loaded: never the department's whole directory.
				var contactIds = new HashSet<string>((model.Call.Contacts ?? new List<CallContact>()).Select(c => c?.ContactId).Where(id => !String.IsNullOrWhiteSpace(id)),
					StringComparer.OrdinalIgnoreCase);
				model.Contacts = contactIds.Count == 0
					? new List<Contact>()
					: (await _contactsService.GetAllContactsForDepartmentAsync(call.DepartmentId)).Where(c => contactIds.Contains(c.ContactId)).ToList();
			}

			model.CheckInRecords = await _checkInTimerService.GetCheckInsForCallAsync(call.CallId);
			model.TimerConfigs = await _checkInTimerService.ResolveAllTimersForCallAsync(model.Call);
			model.Locations = await BuildCallLocationDetailsAsync(model.Call, model.Department, model.Units);

			if (station != null)
			{
				model.Station = station;

				// The map and directions are drawn by script in the browser; a printout runs none, so its directions are worked out
				// here instead (and print without them when they cannot be).
				if (forPrint)
					model.PrintDirections = await _callPrintDirections.GetStationDirectionsAsync(call, station, model.Department, HttpContext.RequestAborted);
				else
				{
					string startLat = "";
					string startLon = "";

					if (!String.IsNullOrWhiteSpace(station.Latitude) && !String.IsNullOrWhiteSpace(station.Longitude))
					{
						startLat = station.Latitude;
						startLon = station.Longitude;
					}
					else if (station.Address != null)
					{
						var location = await _geoLocationProvider.GetLatLonFromAddress(station.Address.FormatAddress());

						if (!String.IsNullOrWhiteSpace(location))
						{
							var locationParts = location.Split(char.Parse(","));
							startLat = locationParts[0];
							startLon = locationParts[1];
						}
					}

					string endLat = "";
					string endLon = "";

					if (!String.IsNullOrWhiteSpace(call.GeoLocationData) &&
						!ProtectedDataEnvelope.HasEnvelopePrefix(call.GeoLocationData))
					{
						var callCocationParts = call.GeoLocationData.Split(char.Parse(","));
						if (callCocationParts.Length == 2)
						{
							endLat = callCocationParts[0];
							endLon = callCocationParts[1];
						}
					}

					model.StartLat = startLat;
					model.StartLon = startLon;
					model.EndLat = endLat;
					model.EndLon = endLon;
				}
			}

			if (forPrint)
			{
				var (styles, logo) = PrintAssets();
				model.PrintStyles = styles;
				model.PrintLogoDataUri = logo;
				model.PrintImages = BuildPrintImages(model.Call.Attachments);
			}

			return model;
		}

		/// <summary>
		/// The PDF of a call that a station prints when it is dispatched (CallBroadcast hands this link to the print service, which
		/// downloads it without signing in). Only a link Resgrid signed for the call, and not yet expired, is accepted
		/// (<see cref="Resgrid.Services.CallPrintLinks"/>); renders are capped per call (<see cref="PublicFormLimit.CallExportPdf"/>) and a few run at
		/// once per server. The page is rendered in-process with no user, so protected fields stay redacted, and the renderer runs no
		/// scripts and fetches nothing (NRecoProvider), so the page carries its styles and images inline.
		/// </summary>
		[HttpGet]
		[AllowAnonymous]
		public async Task<IActionResult> CallExportPdf(string t, CancellationToken cancellationToken)
		{
			if (!Resgrid.Services.CallPrintLinks.TryRead(t, out var callId, out var stationId))
				return NotFound();

			if (!await _formLimits.TryAcquireAsync(PublicFormLimit.CallExportPdf, "call:" + callId.ToString(CultureInfo.InvariantCulture), cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.IsDeleted)
				return NotFound();

			if (!await CallExportPdfRenders.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken))
				return StatusCode(StatusCodes.Status503ServiceUnavailable);

			try
			{
				var station = await GetCallStationAsync(call, stationId);
				var model = await BuildCallExportExModelAsync(call, station, null, null, forPrint: true);
				var html = await RenderViewToStringAsync("CallExportEx", model);

				return File(_pdfProvider.ConvertHtmlToPdf(html), "application/pdf");
			}
			finally
			{
				CallExportPdfRenders.Release();
			}
		}

		/// <summary>Renders a layout-less view in-process, so the printout never round-trips through HTTP.</summary>
		private async Task<string> RenderViewToStringAsync(string viewName, object model)
		{
			var viewResult = _viewEngine.FindView(ControllerContext, viewName, isMainPage: true);
			if (!viewResult.Success)
				throw new InvalidOperationException($"Dispatch view '{viewName}' was not found.");

			var viewData = new ViewDataDictionary(ViewData) { Model = model };
			using var writer = new StringWriter();
			var viewContext = new ViewContext(ControllerContext, viewResult.View, viewData, TempData, writer, new HtmlHelperOptions());
			await viewResult.View.RenderAsync(viewContext);
			return writer.ToString();
		}

		/// <summary>Largest attached image a printout carries, and the most all of them may add up to.</summary>
		public const int PrintImageMaxBytes = 4 * 1024 * 1024;
		public const int PrintImagesMaxTotalBytes = 12 * 1024 * 1024;

		/// <summary>
		/// The call's attached images as data URIs for a printout, by attachment id: only JPEG, PNG and GIF bytes (by their own
		/// signature, whatever the file name says), never a deleted, restricted or still-encrypted attachment, and within the size caps.
		/// </summary>
		public static Dictionary<int, string> BuildPrintImages(IEnumerable<CallAttachment> attachments)
		{
			var images = new Dictionary<int, string>();
			long total = 0;

			foreach (var attachment in attachments ?? Enumerable.Empty<CallAttachment>())
			{
				if (attachment == null || attachment.CallAttachmentType != 2 || attachment.IsDeleted || attachment.IsRestrictedVoiceFile ||
				    attachment.Data == null || attachment.Data.Length == 0 || attachment.Data.Length > PrintImageMaxBytes ||
				    Resgrid.Services.ProtectedReadService.IsBinaryEnveloped(attachment.Data))
					continue;

				var mime = PrintImageType(attachment.Data);
				if (mime == null || total + attachment.Data.Length > PrintImagesMaxTotalBytes)
					continue;

				total += attachment.Data.Length;
				images[attachment.CallAttachmentId] = $"data:{mime};base64,{Convert.ToBase64String(attachment.Data)}";
			}

			return images;
		}

		private static string PrintImageType(byte[] data)
		{
			if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
				return "image/jpeg";
			if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
				return "image/png";
			if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8')
				return "image/gif";

			return null;
		}

		private static string _printStyles;
		private static string _printLogoDataUri;
		private static volatile bool _printAssetsLoaded;

		/// <summary>Font faces in the inline stylesheet: their url() would be a fetch, which the renderer refuses (and may fail the render over).</summary>
		private static readonly Regex PrintFontFaces = new Regex(@"@font-face\s*\{[^}]*\}", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

		/// <summary>The stylesheet and logo a printout carries inline, read once from the site's own files.</summary>
		private (string Styles, string Logo) PrintAssets()
		{
			if (_printAssetsLoaded)
				return (_printStyles, _printLogoDataUri);

			try
			{
				var css = _hostEnvironment.WebRootFileProvider.GetFileInfo("lib/bootstrap/dist/css/bootstrap.min.css");
				if (css.Exists)
				{
					using var reader = new StreamReader(css.CreateReadStream());
					_printStyles = PrintStylesheet(reader.ReadToEnd());
				}

				var logo = _hostEnvironment.WebRootFileProvider.GetFileInfo("images/Resgrid_JustText_small.png");
				if (logo.Exists)
				{
					using var stream = logo.CreateReadStream();
					using var memory = new MemoryStream();
					stream.CopyTo(memory);
					_printLogoDataUri = "data:image/png;base64," + Convert.ToBase64String(memory.ToArray());
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The call printout's stylesheet or logo could not be read; this printout goes out unstyled.");
				// Not latched: the next printout reads them again, so a passing I/O error does not leave every printout unstyled.
				return (_printStyles, _printLogoDataUri);
			}

			_printAssetsLoaded = true;
			return (_printStyles, _printLogoDataUri);
		}

		/// <summary>A stylesheet made safe to carry inline in a printout: no font faces, no other url() fetches, no way out of the style element.</summary>
		public static string PrintStylesheet(string css)
		{
			if (String.IsNullOrEmpty(css))
				return null;

			var safe = PrintFontFaces.Replace(css, String.Empty);
			safe = Regex.Replace(safe, @"url\([^)]*\)", "none", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
			safe = Regex.Replace(safe, @"@import[^;]*;", String.Empty, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
			return safe.Replace("</", "<\\/");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> ReOpenCall([FromForm] int callId, CancellationToken cancellationToken)
		{
			// Re-opening undoes a close (it clears who closed the call, when and why), so it needs what closing needs.
			if (!await _authorizationService.CanUserCloseCallAsync(UserId, callId, DepartmentId))
				return Unauthorized();

			var call = await _callsService.ReOpenCallByIdAsync(callId, cancellationToken);
			_eventAggregator.SendMessage<CallUpdatedEvent>(new CallUpdatedEvent() { DepartmentId = DepartmentId, Call = call });

			return RedirectToAction("Dashboard", "Dispatch", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallDispatchAudio(int callId)
		{
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, false, true, false, false, false, false, false, false, false);
			var dispatchAudio = call.Attachments?.FirstOrDefault(x => x.CallAttachmentType == (int)CallAttachmentTypes.DispatchAudio && !x.IsDeleted);

			if (dispatchAudio != null)
			{
				var audio = dispatchAudio.Data;

				// An enveloped payload (protected department) is ciphertext, not audio.
				if (audio != null && !Resgrid.Services.ProtectedReadService.IsBinaryEnveloped(audio))
					return File(audio, "audio/mpeg");
			}

			return RedirectToAction("Dashboard");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetActiveCallsForGrid()
		{
			var calls = new List<CallJson>();

			var activeCalls = (await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId)))
				.Where(x => !x.DispatchOn.HasValue || x.DispatchOn.Value <= DateTime.UtcNow || x.HasBeenDispatched == true)
				.OrderBy(x => x.LoggedOn);

			var genericCall = new CallJson()
			{
				DispatchTime = DateTime.UtcNow,
				Priority = _dispatchLocalizer["CallPriorityLow"].Value,
				Name = _dispatchLocalizer["GenericCall"].Value
			};
			calls.Add(genericCall);

			var userCallIds = await _callsService.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId) ?? new HashSet<int>();

			foreach (var call in activeCalls)
			{
				var jsonCall = new CallJson();
				jsonCall.CallId = call.CallId;
				jsonCall.DispatchTime = call.LoggedOn;
				jsonCall.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				jsonCall.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				jsonCall.IsCurrentUserOnCall = userCallIds.Contains(call.CallId);

				calls.Add(jsonCall);
			}

			return Json(calls);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetAllCallsForGrid()
		{
			var calls = new List<CallJson>();

			var activeCalls = (await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetAllCallsByDepartmentAsync(DepartmentId)))
				.OrderBy(x => x.LoggedOn);

			foreach (var call in activeCalls)
			{
				var jsonCall = new CallJson();
				jsonCall.CallId = call.CallId;
				jsonCall.DispatchTime = call.LoggedOn;
				jsonCall.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				jsonCall.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				jsonCall.State = DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer);

				calls.Add(jsonCall);
			}

			return Json(calls);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public PartialViewResult SmallActiveCallGrid()
		{
			return PartialView("_SmallActiveCallsGridPartial");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public PartialViewResult SmallCallGrid()
		{
			return PartialView("_SmallCallsGridPartial");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallById(int callId)
		{
			// A call of this department the member may view, as on the call page.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var call = new CallJson();
			var savedCall = await _callsService.GetCallByIdAsync(callId);
			if (savedCall == null || savedCall.DepartmentId != DepartmentId)
				return Unauthorized();

			savedCall.Department = await _departmentsService.GetDepartmentByIdAsync(savedCall.DepartmentId);

			call.CallId = savedCall.CallId;
			call.DispatchTime = savedCall.LoggedOn.TimeConverter(savedCall.Department);
			call.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(savedCall.DepartmentId, savedCall.Priority, _dispatchLocalizer);
			call.PriorityEnum = (CallPriority)savedCall.Priority;
			call.Name = ProtectedDataEnvelope.SafeDisplay(savedCall.Name);
			call.State = DispatchDisplayHelper.GetLocalizedCallState(savedCall.State, _dispatchLocalizer, _commonLocalizer);
			// The new-log page puts the nature into its editor as HTML.
			call.Nature = StringHelpers.SanitizeHtmlForDisplay(ProtectedDataEnvelope.SafeDisplay(savedCall.NatureOfCall));
			call.Address = ProtectedDataEnvelope.SafeDisplay(savedCall.Address);

			return Json(call);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetPersonnelForCall(int callId)
		{
			// A call of this department the member may view, as on the call page.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			List<CallPersonnelForJson> personnelJson = new List<CallPersonnelForJson>();
			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			var users = await _departmentsService.GetAllUsersForDepartmentUnlimitedMinusDisabledAsync(DepartmentId);
			call = await _callsService.PopulateCallData(call, true, false, false, true, false, true, false, false, false) ?? call;

			// Security > View Personnel: only the people the member may see, as on the personnel list.
			var viewableUserIds = await _authorizationService.GetViewablePersonIdsAsync(UserId, users.Select(x => x.UserId), DepartmentId);

			var groupsByUser = await _departmentGroupsService.GetAllDepartmentGroupsForDepartmentAsync(DepartmentId);
			var rolesByUser = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId);

			foreach (var user in users)
			{
				if (!viewableUserIds.Contains(user.UserId))
					continue;

				CallPersonnelForJson person = new CallPersonnelForJson();
				person.UserId = user.UserId;

				if (groupsByUser != null && groupsByUser.TryGetValue(user.UserId, out var group) && group != null)
					person.Group = group.Name;

				person.Roles = rolesByUser != null && rolesByUser.TryGetValue(user.UserId, out var roles)
					? roles.Where(x => x != null).Select(x => x.Name).ToList()
					: new List<string>();

				// A member released from the call is not ticked: saving the form ticked would send them back.
				person.Dispatched = call.HasUserBeenDispatched(user.UserId) && !call.IsUserReleased(user.UserId);

				if (person.Dispatched)
					person.CheckValue = "checked";

				personnelJson.Add(person);
			}

			return Json(personnelJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetAllDispatchesForCall(int callId)
		{
			// A call of this department the member may view, as on the call page.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			List<CallDispatchJson> dispatchJson = new List<CallDispatchJson>();
			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			call = await _callsService.PopulateCallData(call, true, false, false, true, true, true, false, false, false);

			// A member released from the call is not ticked on the edit form: saving it ticked would send them back.
			foreach (var userDispatch in call.Dispatches.Where(x => !call.IsUserReleased(x.UserId)))
			{
				CallDispatchJson dispatch = new CallDispatchJson();
				dispatch.DisptachCode = $"#dispatchUser_{userDispatch.UserId}";

				dispatchJson.Add(dispatch);
			}

			foreach (var groupDispatch in call.GroupDispatches)
			{
				CallDispatchJson dispatch = new CallDispatchJson();
				dispatch.DisptachCode = $"#dispatchGroup_{groupDispatch.DepartmentGroupId}";

				dispatchJson.Add(dispatch);
			}

			foreach (var roleDispatch in call.RoleDispatches)
			{
				CallDispatchJson dispatch = new CallDispatchJson();
				dispatch.DisptachCode = $"#dispatchRole_{roleDispatch.RoleId}";

				dispatchJson.Add(dispatch);
			}

			// A unit released from the call is not ticked on the edit form: saving it ticked would send it back to the call.
			foreach (var unitDispatch in call.GetActiveUnitDispatches())
			{
				CallDispatchJson dispatch = new CallDispatchJson();
				dispatch.DisptachCode = $"#dispatchUnit_{unitDispatch.UnitId}";

				dispatchJson.Add(dispatch);
			}

			return Json(dispatchJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetMapDataForCall(int callId)
		{
			// A call of this department the member may view, as on the call page.
			if (!await _authorizationService.CanUserViewCallAsync(UserId, callId))
				return Unauthorized();

			var serializerSettings = new JsonSerializerSettings
			{
				ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
				NullValueHandling = NullValueHandling.Include,
				Formatting = Formatting.Indented,
				Converters = new JsonConverter[]
				{
					new Newtonsoft.Json.Converters.IsoDateTimeConverter(),
					new Newtonsoft.Json.Converters.StringEnumConverter()
				},
			};

			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != DepartmentId)
				return Unauthorized();

			var coordiantes = await _departmentSettingsService.GetMapCenterCoordinatesAsync(await _departmentsService.GetDepartmentByIdAsync(DepartmentId));
			var model = new BigBoardMapModel();
			model.CenterLat = coordiantes.Latitude.Value;
			model.CenterLon = coordiantes.Longitude.Value;

			if (!String.IsNullOrWhiteSpace(call.GeoLocationData) &&
				!ProtectedDataEnvelope.HasEnvelopePrefix(call.GeoLocationData))
			{
				string[] coordinates = call.GeoLocationData.Split(char.Parse(","));

				if (coordinates.Count() == 2)
				{
					double newLat;
					double newLon;
					if (double.TryParse(coordinates[0], out newLat) && double.TryParse(coordinates[1], out newLon))
					{
						model.CenterLat = newLat;
						model.CenterLon = newLon;
					}
				}

				var markerInfo = new MapMakerInfo();
				markerInfo.Latitude = model.CenterLat;
				markerInfo.Longitude = model.CenterLon;
				markerInfo.Title = ProtectedDataEnvelope.SafeDisplay(call.Name);
				model.MapMakerInfos.Add(markerInfo);
			}

			var result = JsonConvert.SerializeObject(model, Formatting.Indented, serializerSettings);
			return Content(result, "application/json");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallsYTD()
		{
			List<CallWeekJson> callWeeks = new List<CallWeekJson>();

			CultureInfo culture = new CultureInfo("en-us");
			Calendar calendar = culture.Calendar;

			var calls = await _callsService.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 1), new DateTime(DateTime.UtcNow.Year, 12, 31, 23, 59, 59));

			// Week
			//    Call Type
			//        Call Count

			for (int i = 1; i <= 52; i++)
			{
				var weekCalls =
					calls.Where(x => calendar.GetWeekOfYear(x.LoggedOn, CalendarWeekRule.FirstFullWeek, DayOfWeek.Sunday) == i).GroupBy(x => x.Type);

				foreach (var weekCall in weekCalls)
				{
					var callWeek = new CallWeekJson();
					callWeek.WeekNumber = i;

					string type = _commonLocalizer["Call"].Value;
					if (!String.IsNullOrWhiteSpace(weekCall.Key))
						type = weekCall.Key;

					callWeek.Type = type;
					callWeek.Count = weekCall.ToList().Count;

					callWeeks.Add(callWeek);
				}
			}

			return Json(callWeeks);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallsTypesInRange(string startDate, string endDate)
		{
			List<CallTypesJson> callTypes = new List<CallTypesJson>();

			if (!String.IsNullOrWhiteSpace(startDate) && !String.IsNullOrWhiteSpace(endDate))
			{
				var calls = await _callsService.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, DateTime.Parse(System.Net.WebUtility.UrlDecode((startDate.Replace("&#x202F;", " ")))), DateTime.Parse(System.Net.WebUtility.UrlDecode(endDate.Replace("&#x202F;", " "))));

				var groupedCalls = calls.GroupBy(x => x.Type);
				foreach (var grouppedCall in groupedCalls)
				{
					string key = _dispatchLocalizer["NoType"].Value;
					if (!String.IsNullOrWhiteSpace(grouppedCall.Key))
						key = ProtectedDataEnvelope.SafeDisplay(grouppedCall.Key);

					callTypes.Add(new CallTypesJson() { Count = grouppedCall.ToList().Count, Type = key });
				}
			}

			return Json(callTypes);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallsStatesInRange(string startDate, string endDate)
		{
			List<CallTypesJson> callTypes = new List<CallTypesJson>();

			if (String.IsNullOrWhiteSpace(startDate) || String.IsNullOrWhiteSpace(endDate))
				return Json(callTypes);

			if (!String.IsNullOrWhiteSpace(startDate) && !String.IsNullOrWhiteSpace(endDate))
			{
				// Temp fix, trying to locate where &#x202F; is coming from and why it's not properly urlencoded instead. -SJ
				var startDateTime = DateTime.Parse(System.Net.WebUtility.UrlDecode(startDate.Replace("&#x202F;", " ")));
				var endDateTime = DateTime.Parse(System.Net.WebUtility.UrlDecode(endDate.Replace("&#x202F;", " ")));

				var calls = await _callsService.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, startDateTime, endDateTime);

				var groupedCallStates = calls.GroupBy(x => x.State);
				foreach (var grouppedCall in groupedCallStates)
				{
					callTypes.Add(new CallTypesJson() { Count = grouppedCall.ToList().Count, Type = DispatchDisplayHelper.GetLocalizedCallState(grouppedCall.Key, _dispatchLocalizer, _commonLocalizer) });
				}
			}

			return Json(callTypes);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]

		public async Task<IActionResult> GetActiveCallsList()
		{
			List<CallListJson> callsJson = new List<CallListJson>();

			var calls = (await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId)))
				.Where(x => !x.DispatchOn.HasValue || x.DispatchOn.Value <= DateTime.UtcNow || x.HasBeenDispatched == true)
				.OrderByDescending(x => x.LoggedOn).ToList();
			var rights = await _authorizationService.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, calls);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);
			var numberSort = await CallNumberSortKeysAsync(DepartmentId);
			var userCallIds = await _callsService.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, UserId) ?? new HashSet<int>();

			foreach (var call in calls)
			{
				var callJson = new CallListJson();
				callJson.TypeIconUrl = TypeIconHtml.Url(CallTypeLink.Find(call, callTypes));
				callJson.CallId = call.CallId;
				callJson.IsCurrentUserOnCall = userCallIds.Contains(call.CallId);
				callJson.Number = call.Number;
				callJson.NumberSort = numberSort(call.Number);
				callJson.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				callJson.State = DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer);
				callJson.StateColor = _callsService.CallStateToColor((CallStates)call.State);
				callJson.Timestamp = call.LoggedOn.TimeConverterToString(department);
				callJson.LoggedOn = new DateTimeOffset(DateTime.SpecifyKind(call.LoggedOn, DateTimeKind.Utc)).ToUnixTimeSeconds();
				callJson.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				callJson.Color = await _callsService.CallPriorityToColorAsync(call.Priority, DepartmentId);
				var callRights = rights.GetValueOrDefault(call.CallId);
				callJson.CanDeleteCall = callRights.CanDelete;
				callJson.CanCloseCall = callRights.CanClose;

				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || call.ReportingUserId == UserId)
					callJson.CanUpdateCall = true;
				else
					callJson.CanUpdateCall = false;

				callsJson.Add(callJson);
			}

			return Json(callsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetArchivedCallsList(string year)
		{
			List<CallListJson> callsJson = new List<CallListJson>();

			List<Resgrid.Model.Call> calls;
			var normalizedYear = string.IsNullOrWhiteSpace(year) || year.Trim().Equals("null", StringComparison.OrdinalIgnoreCase) ? null : year.Trim();
			if (normalizedYear == null)
				calls = await _callsService.GetClosedCallsByDepartmentAsync(DepartmentId);
			else
				calls = await _callsService.GetClosedCallsByDepartmentYearAsync(DepartmentId, normalizedYear);

			calls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, calls);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);
			var numberSort = await CallNumberSortKeysAsync(DepartmentId);

			foreach (var call in calls)
			{
				var callJson = new CallListJson();
				callJson.TypeIconUrl = TypeIconHtml.Url(CallTypeLink.Find(call, callTypes));
				callJson.CallId = call.CallId;
				callJson.Number = call.Number;
				callJson.NumberSort = numberSort(call.Number);
				callJson.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				callJson.State = DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer);
				callJson.StateColor = _callsService.CallStateToColor((CallStates)call.State);
				callJson.Timestamp = call.LoggedOn.TimeConverterToString(department);
				callJson.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				callJson.Color = await _callsService.CallPriorityToColorAsync(call.Priority, DepartmentId);

				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || call.ReportingUserId == UserId)
					callJson.CanDeleteCall = true;
				else
					callJson.CanDeleteCall = false;

				callsJson.Add(callJson);
			}

			return Json(callsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetScheduledCallsList()
		{
			List<CallListJson> callsJson = new List<CallListJson>();

			// Scheduled calls are active calls, so group-scoped dispatch trims them as it does the active list.
			var calls = (await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId,
				await _callsService.GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(DepartmentId)))
				.OrderBy(x => x.DispatchOn).ToList();
			var rights = await _authorizationService.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, calls);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var numberSort = await CallNumberSortKeysAsync(DepartmentId);

			foreach (var call in calls)
			{
				var callJson = new CallListJson();
				callJson.CallId = call.CallId;
				callJson.Number = call.Number;
				callJson.NumberSort = numberSort(call.Number);
				callJson.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				callJson.State = DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer);
				callJson.StateColor = _callsService.CallStateToColor((CallStates)call.State);
				callJson.Timestamp = call.LoggedOn.TimeConverterToString(department);
				callJson.LoggedOn = new DateTimeOffset(DateTime.SpecifyKind(call.LoggedOn, DateTimeKind.Utc)).ToUnixTimeSeconds();
				callJson.DispatchOn = call.DispatchOn.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(call.DispatchOn.Value, DateTimeKind.Utc)).ToUnixTimeSeconds() : 0;
				callJson.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				callJson.Color = await _callsService.CallPriorityToColorAsync(call.Priority, DepartmentId);
				var callRights = rights.GetValueOrDefault(call.CallId);
				callJson.CanDeleteCall = callRights.CanDelete;
				callJson.CanCloseCall = callRights.CanClose;

				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || call.ReportingUserId == UserId)
					callJson.CanUpdateCall = true;
				else
					callJson.CanUpdateCall = false;

				callsJson.Add(callJson);
			}

			return Json(callsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetPendingCallsList()
		{
			List<CallListJson> callsJson = new List<CallListJson>();

			var calls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId,
				await _callsService.GetPendingCallsByDepartmentIdAsync(DepartmentId));
			var rights = await _authorizationService.GetCallDeleteAndCloseRightsAsync(UserId, DepartmentId, calls);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var numberSort = await CallNumberSortKeysAsync(DepartmentId);

			foreach (var call in calls.OrderBy(x => x.LoggedOn))
			{
				var callJson = new CallListJson();
				callJson.CallId = call.CallId;
				callJson.Number = call.Number;
				callJson.NumberSort = numberSort(call.Number);
				callJson.Name = ProtectedDataEnvelope.SafeDisplay(call.Name);
				callJson.Address = ProtectedDataEnvelope.SafeDisplay(call.Address);
				callJson.State = DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer);
				callJson.StateColor = _callsService.CallStateToColor((CallStates)call.State);
				callJson.Timestamp = call.LoggedOn.TimeConverterToString(department);
				callJson.LoggedOn = new DateTimeOffset(DateTime.SpecifyKind(call.LoggedOn, DateTimeKind.Utc)).ToUnixTimeSeconds();
				callJson.Priority = await DispatchDisplayHelper.GetLocalizedCallPriorityAsync(DepartmentId, call.Priority, _dispatchLocalizer);
				callJson.Color = await _callsService.CallPriorityToColorAsync(call.Priority, DepartmentId);
				var callRights = rights.GetValueOrDefault(call.CallId);
				callJson.CanDeleteCall = callRights.CanDelete;
				callJson.CanCloseCall = callRights.CanClose;
				callJson.CanUpdateCall = await _authorizationService.CanUserEditCallAsync(UserId, call.CallId);

				callsJson.Add(callJson);
			}

			return Json(callsJson);
		}

		/// <summary>
		/// How many calls are waiting to be dispatched, for the badges on the Calls dashboard.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetWaitingCallCounts()
		{
			var pending = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId,
				await _callsService.GetPendingCallsByDepartmentIdAsync(DepartmentId));
			var scheduled = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId,
				await _callsService.GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(DepartmentId));

			return Json(new { pending = pending.Count(), scheduled = scheduled.Count() });
		}

		/// <summary>Sort keys for the department's call numbers, so the call grids order them as issued under any numbering pattern.</summary>
		private async Task<Func<string, string>> CallNumberSortKeysAsync(int departmentId)
		{
			return CallNumberFormat.SortKeys(CallNumberFormat.EffectivePattern(await _departmentSettingsService.GetCallNumberingConfigAsync(departmentId)));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> AttachCallFile(FileAttachInput model, IFormFile fileToUpload, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallAsync(UserId, model.CallId))
				return Unauthorized();

			if (!await _authorizationService.CanUserAddCallDataAsync(UserId, model.CallId, DepartmentId))
				return Unauthorized();

			if (fileToUpload == null || fileToUpload.Length <= 0)
				ModelState.AddModelError("fileToUpload", _dispatchLocalizer["AttachFileRequired"].Value);
			else
			{
				var extenion = FileHelper.GetFileExtensionWithoutDot(fileToUpload.FileName);

				if (extenion != "jpg" && extenion != "jpeg" && extenion != "png" && extenion != "gif" && extenion != "gif" && extenion != "pdf" && extenion != "doc"
					&& extenion != "docx" && extenion != "ppt" && extenion != "pptx" && extenion != "pps" && extenion != "ppsx" && extenion != "odt"
					&& extenion != "xls" && extenion != "xlsx" && extenion != "mp3" && extenion != "m4a" && extenion != "ogg" && extenion != "wav"
					&& extenion != "mp4" && extenion != "m4v" && extenion != "mov" && extenion != "wmv" && extenion != "avi" && extenion != "mpg" && extenion != "txt")
					ModelState.AddModelError("fileToUpload", _dispatchLocalizer["DocumentTypeNotImportable", extenion].Value);

				if (fileToUpload.Length > 10000000)
					ModelState.AddModelError("fileToUpload", _dispatchLocalizer["FileTooLarge10Mb"].Value);
			}

			if (ModelState.IsValid)
			{
				var attachment = new CallAttachment();
				attachment.CallId = model.CallId;
				attachment.UserId = UserId;
				attachment.Name = model.FriendlyName;
				attachment.FileName = fileToUpload.FileName;
				attachment.CallAttachmentType = (int)CallAttachmentTypes.File;
				attachment.Timestamp = DateTime.UtcNow;

				byte[] uploadedFile = new byte[fileToUpload.OpenReadStream().Length];
				fileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				attachment.Data = uploadedFile;
				attachment.Size = (int)fileToUpload.Length;

				await _callsService.SaveCallAttachmentAsync(attachment, cancellationToken);
			}

			return RedirectToAction("CallData", new { callId = model.CallId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallFile(int callAttachmentId)
		{
			var attachment = await _callsService.GetCallAttachmentAsync(callAttachmentId);
			if (attachment?.Call == null || attachment.IsRestrictedVoiceFile || attachment.IsDeleted || attachment.Data == null)
				return NotFound();

			if (attachment.Call.DepartmentId != DepartmentId || !await _authorizationService.CanUserViewCallAsync(UserId, attachment.CallId))
				return Unauthorized();

			// ADP: an enveloped payload/name is ciphertext — the MVC surface has no per-download
			// grant flow yet, so a protected file is simply not served here.
			if ((attachment.Data != null && Resgrid.Services.ProtectedReadService.IsBinaryEnveloped(attachment.Data)) ||
				ProtectedDataEnvelope.HasEnvelopePrefix(attachment.FileName))
				return NotFound();

			return new FileContentResult(attachment.Data, FileHelper.GetContentTypeByExtension(Path.GetExtension(attachment.FileName)))
			{
				FileDownloadName = attachment.FileName
			};
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCoordinatesFromW3W(string words)
		{
			// Each new lookup is paid. Without words, or past the department's day, the answer is the one an unknown address gives.
			if (string.IsNullOrWhiteSpace(words) || words.Length > 200 || !await MayLookUpAsync())
				return Json(new Coordinates());

			var result = await _geoLocationProvider.GetCoordinatesFromW3W(words) ?? new Coordinates();

			return Json(result);
		}

		/// <summary>Counts one paid lookup against the department's day, with the plan's own budget as on v4 Geocoding.</summary>
		private async Task<bool> MayLookUpAsync()
		{
			// A self-hosted installation runs on the free plan and pays its own providers.
			var isFreePlan = false;
			if (Config.InfoConfig.IsResgridOperated())
			{
				try
				{
					isFreePlan = (await _subscriptionsService.GetCurrentPlanForDepartmentAsync(DepartmentId, byPassCache: false))?.IsFree ?? false;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Department {DepartmentId}'s plan could not be read; the paid lookup budget applies.");
				}
			}

			return await _abuseLimiter.TryAcquireInteractiveLookupAsync(DepartmentId, isFreePlan);
		}

		/// <summary>
		/// What the call forms draw for a picked route (M0322): the plan's route line (GeoJSON), its numbered stops and where it
		/// starts and ends. Only a route a call of this department can follow.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallRoutePreview(string routePlanId)
		{
			var eligible = await _callRoutesService.GetEligibleRoutePlanAsync(DepartmentId, routePlanId);
			if (eligible?.Plan == null)
				return Json(new { success = false });

			var plan = eligible.Plan;
			var stops = (await _routeService.GetRouteStopsForPlanAsync(plan.RoutePlanId) ?? new List<RouteStop>())
				.Where(x => x != null && !x.IsDeleted && x.RoutePlanId == plan.RoutePlanId)
				.OrderBy(x => x.StopOrder)
				.ToList();

			object Endpoint(RoutePlanEndpoint endpoint) => endpoint == null || !CallLocations.IsValidPoint(endpoint.Latitude, endpoint.Longitude)
				? null
				: new { name = endpoint.Name, lat = endpoint.Latitude, lng = endpoint.Longitude };

			return Json(new
			{
				success = true,
				routePlanId = plan.RoutePlanId,
				name = plan.Name,
				color = plan.RouteColor,
				geometry = String.IsNullOrWhiteSpace(plan.MapboxRouteGeometry) ? null : plan.MapboxRouteGeometry,
				stale = plan.RouteIsStale,
				stops = stops.Select((x, index) => new { order = index + 1, name = x.Name, lat = (double)x.Latitude, lng = (double)x.Longitude }).ToList(),
				start = Endpoint(eligible.Endpoints?.Start),
				end = Endpoint(eligible.Endpoints?.End),
				startIsStop = eligible.Endpoints?.StartIsStop ?? false,
				endIsStop = eligible.Endpoints?.EndIsStop ?? false
			});
		}

		public async Task<IActionResult> GetTopActiveCalls()
		{
			var model = new TopActiveCallsView();
			model.Calls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId));
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			return PartialView("_ActiveTopCallsPartial", model);
		}

		[HttpGet]
		public async Task<IActionResult> GetCallImage(int callId, int attachmentId, string token)
		{
			var callAttachment = await _callsService.GetCallAttachmentAsync(attachmentId);

			if (callAttachment == null || callAttachment.CallId != callId || callAttachment.Call == null ||
				callAttachment.IsRestrictedVoiceFile || callAttachment.IsDeleted || callAttachment.Data == null)
				return NotFound();

			// Authorized when the caller is a signed-in member who may view the call,
			// or when presenting a valid per-image capability token (used by anonymous CallExportEx pages).
			var isAuthorized = false;

			if (User?.Identity != null && User.Identity.IsAuthenticated && callAttachment.Call.DepartmentId == DepartmentId &&
				await _authorizationService.CanUserViewCallAsync(UserId, callId))
				isAuthorized = true;
			else if (IsValidCallImageToken(callId, attachmentId, token))
				isAuthorized = true;

			if (!isAuthorized)
				return Unauthorized();

			// ADP: never serve an enveloped (ciphertext) image payload.
			if (Resgrid.Services.ProtectedReadService.IsBinaryEnveloped(callAttachment.Data))
				return NotFound();

			return File(callAttachment.Data, "image/jpeg");
		}

		private ChatModerationContext BuildModerationContext(string actorRole)
		{
			return new ChatModerationContext
			{
				IpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString(),
				UserAgent = Request?.Headers["User-Agent"].ToString(),
				TraceId = HttpContext?.TraceIdentifier,
				ActorRole = actorRole
			};
		}

		private static bool IsValidCallImageToken(int callId, int attachmentId, string token)
		{
			return SignedLinkTokens.TryReadIds(SignedLinkTokens.CallImage, token, out var tokenCallId, out var tokenAttachmentId)
				&& tokenCallId == callId && tokenAttachmentId == attachmentId;
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallTypes()
		{
			List<CallTypeJson> callTypesJson = new List<CallTypeJson>();

			var types = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			if (types != null && types.Any())
			{
				foreach (var type in types)
				{
					CallTypeJson json = new CallTypeJson();
					json.Id = type.CallTypeId;
					json.Name = type.Type;

					callTypesJson.Add(json);
				}
			}

			return Json(callTypesJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetAlertNotesForContact(string contactId)
		{
			List<ContactNoteJson> contactNotesJson = new List<ContactNoteJson>();

			// Security > View Contacts: without it the call forms show no contact alerts (the pickers are empty too).
			if (!ClaimsAuthorizationHelper.CanViewContacts())
				return Json(contactNotesJson);

			var contact = await _contactsService.GetContactByIdAsync(contactId);

			if (contact != null && contact.DepartmentId == DepartmentId)
			{
				var notes = await _contactsService.GetContactNotesByContactIdAsync(contactId, DepartmentId, false);
				var types = await _contactsService.GetContactNoteTypesByDepartmentIdAsync(DepartmentId);
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

				if (notes != null && notes.Any())
				{
					foreach (var note in notes)
					{
						if (note.ShouldAlert)
						{
							ContactNoteJson json = new ContactNoteJson();
							json.Id = note.ContactNoteTypeId;
							json.ContactId = contactId;
							json.Note = StringHelpers.SanitizeHtmlForDisplay(ProtectedDataEnvelope.SafeDisplay(note.Note));
							json.ShouldAlert = note.ShouldAlert;
							json.AddedOn = note.AddedOn.TimeConverter(department).FormatForDepartment(department, true);
							json.AddedBy = await UserHelper.GetFullNameForUser(note.AddedByUserId);

							if (!string.IsNullOrWhiteSpace(note.ContactNoteTypeId))
							{
								var type = types.FirstOrDefault(x => x.ContactNoteTypeId == note.ContactNoteTypeId);
								if (type != null)
								{
									json.TypeName = type.Name;
									json.TypeColor = type.Color;
								}
							}

							contactNotesJson.Add(json);
						}
					}
				}

				// Contacts plan Phase A: ShouldAlert premise hazards ride the same alert modal as alert notes.
				// ADP catalog v12: no grant server-side, so enveloped text reads as REDACTED.
				var hazards = await _contactsService.GetHazardsByContactIdAsync(contactId, DepartmentId);
				await _protectedReadService.ResolveContactPreplanHazardsForReadAsync(DepartmentId, hazards, null, UserId);
				foreach (var hazard in hazards.Where(x => x.ShouldAlert))
				{
					ContactNoteJson json = new ContactNoteJson();
					json.Id = hazard.ContactPreplanHazardId;
					json.ContactId = contactId;
					json.Note = string.IsNullOrWhiteSpace(hazard.Description) ? hazard.Title : $"{hazard.Title}: {hazard.Description}";
					if (!string.IsNullOrWhiteSpace(hazard.LocationDescription))
						json.Note += $" ({hazard.LocationDescription})";
					json.ShouldAlert = true;
					json.AddedOn = hazard.AddedOn.TimeConverter(department).FormatForDepartment(department, true);
					json.AddedBy = string.IsNullOrWhiteSpace(hazard.AddedByUserId) ? "" : await UserHelper.GetFullNameForUser(hazard.AddedByUserId);
					json.TypeName = $"{_dispatchLocalizer["PremiseHazard"].Value} - {HazardSeverityText(hazard.Severity)}";
					json.TypeColor = ContactsController.HazardSeverityColor(hazard.Severity);
					contactNotesJson.Add(json);
				}
			}

			return Json(contactNotesJson);
		}

		private static string HazardSeverityText(int severity) => (ContactPreplanHazardSeverities)severity switch
		{
			ContactPreplanHazardSeverities.Info => ScreenTexts.Get("Msg.Dispatch.HazardInfo"),
			ContactPreplanHazardSeverities.Caution => ScreenTexts.Get("Msg.Dispatch.HazardCaution"),
			ContactPreplanHazardSeverities.Danger => ScreenTexts.Get("Msg.Dispatch.HazardDanger"),
			_ => severity.ToString(CultureInfo.InvariantCulture)
		};

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallPriorities()
		{
			List<CallPriorityJson> callPrioritiesJson = new List<CallPriorityJson>();

			var priorities = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId);

			if (priorities != null && priorities.Any())
			{
				foreach (var priority in priorities)
				{
					CallPriorityJson json = new CallPriorityJson();
					json.Id = priority.DepartmentCallPriorityId;
					json.Name = priority.DisplayText();

					callPrioritiesJson.Add(json);
				}
			}

			return Json(callPrioritiesJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetCallsForSelectList(string term)
		{
			CallSelectListJson callSelectJson = new CallSelectListJson();
			callSelectJson.results = new List<CallSelectListJsonResult>();

			var calls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId,
				await _callsService.GetAllCallsByDepartmentDateRangeAsync(DepartmentId, DateTime.UtcNow.AddDays(-14), DateTime.UtcNow));
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			calls = calls.OrderByDescending(x => x.LoggedOn).ToList();

			if (calls != null && calls.Any())
			{
				foreach (var call in calls)
				{
					CallSelectListJsonResult json = new CallSelectListJsonResult();
					json.id = call.CallId;
					json.text = LinkedCallText(call, department);

					if (String.IsNullOrWhiteSpace(term) || json.text.Contains(term))
						callSelectJson.results.Add(json);
				}
			}

			return Json(callSelectJson);
		}

		#region Private Helpers
		/// <summary>How a call is named in the linked-call picker, and in the linked-calls table a refused form lists again.</summary>
		private string LinkedCallText(Resgrid.Model.Call call, Department department) =>
			$"{call.Number} - {DispatchDisplayHelper.GetLocalizedCallState(call.State, _dispatchLocalizer, _commonLocalizer)} - {call.LoggedOn.TimeConverterToString(department)} - {call.Name}";

		/// <summary>
		/// The linked calls a form posted (linkedCall_{id}, with the note typed for each), kept only when the id names a call of
		/// this department that is still there, as the v4 API holds a linked call to. One that does not (deleted since it was
		/// picked, or another department's) adds a model error rather than being dropped without a word; the ones kept are
		/// named from the stored call, so a refused form lists them again. An id in <paramref name="alreadyLinked"/> (a link the
		/// edited call has now) is kept without the check: it was checked when it was added, and a linked call deleted since
		/// must not stop the rest of the edit.
		/// </summary>
		private async Task<List<PostedLinkedCall>> ReadPostedLinkedCallsAsync(IFormCollection collection, Department department,
			ICollection<int> alreadyLinked = null)
		{
			var linked = new List<PostedLinkedCall>();
			var refused = false;

			foreach (var posted in PostedLinkedCall.FromForm(collection))
			{
				if (alreadyLinked != null && alreadyLinked.Contains(posted.CallId))
				{
					linked.Add(posted);
					continue;
				}

				var target = await _callsService.GetCallByIdAsync(posted.CallId);
				if (target == null || target.DepartmentId != DepartmentId || target.IsDeleted)
				{
					refused = true;
					continue;
				}

				posted.Text = LinkedCallText(target, department);
				linked.Add(posted);
			}

			if (refused)
				ModelState.AddModelError(string.Empty, _dispatchLocalizer["LinkedCallUnavailable"].Value);

			return linked;
		}

		/// <summary>
		/// The posted groups that are this department's: a dispatched group's station printer prints the call, so another
		/// department's must never get on. Ones the call already has are kept.
		/// </summary>
		private async Task<List<int>> KeepDepartmentGroupIdsAsync(List<int> groupIds, IEnumerable<int> alreadyOnCall = null)
		{
			var kept = new List<int>();
			var onCall = alreadyOnCall?.ToHashSet() ?? new HashSet<int>();

			foreach (var groupId in groupIds)
			{
				if (onCall.Contains(groupId) || (await _departmentGroupsService.GetGroupByIdAsync(groupId))?.DepartmentId == DepartmentId)
					kept.Add(groupId);
				else
					Logging.LogError($"Group {groupId} was left off a call posted in department {DepartmentId}: it is not one of the department's groups.");
			}

			return kept;
		}

		/// <summary>The posted roles that are this department's, plus the ones the call already has.</summary>
		private async Task<List<int>> KeepDepartmentRoleIdsAsync(List<int> roleIds, IEnumerable<int> alreadyOnCall = null)
		{
			var kept = new List<int>();
			var onCall = alreadyOnCall?.ToHashSet() ?? new HashSet<int>();

			foreach (var roleId in roleIds)
			{
				if (onCall.Contains(roleId) || (await _personnelRolesService.GetRoleByIdAsync(roleId))?.DepartmentId == DepartmentId)
					kept.Add(roleId);
				else
					Logging.LogError($"Role {roleId} was left off a call posted in department {DepartmentId}: it is not one of the department's roles.");
			}

			return kept;
		}

		/// <summary>Security &gt; View Units: the units the member may see, the same filter the units list and v4 dispatch data apply.</summary>
		private async Task<List<Unit>> GetViewableUnitsAsync(List<Unit> units)
		{
			var viewable = new List<Unit>();

			foreach (var unit in units ?? new List<Unit>())
			{
				if (await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					viewable.Add(unit);
			}

			return viewable;
		}

		private static List<UnitState> FilterToUnits(List<UnitState> states, List<Unit> units)
		{
			if (states == null)
				return null;

			var unitIds = new HashSet<int>(units.Select(x => x.UnitId));
			return states.Where(x => unitIds.Contains(x.UnitId)).ToList();
		}

		private async Task<NewCallView> FillNewCallView(NewCallView model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.User = _usersService.GetUserById(UserId);
			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(model.Department.DepartmentId);
			model.Units = await GetViewableUnitsAsync(await _unitsService.GetUnitsForDepartmentAsync(model.Department.DepartmentId));
			model.UnitStatuses = await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(model.Department.DepartmentId);

			var priorites = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(model.Department.DepartmentId);
			//model.CallPriorities = model.CallPriority.ToSelectList();
			model.CallPriorities = new SelectList(priorites.Select(x => new { x.DepartmentCallPriorityId, Name = x.DisplayText() }), "DepartmentCallPriorityId", "Name", priorites.FirstOrDefault(x => x.IsDefault));
			model.UnGroupedUsers = new List<IdentityUser>();

			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = _dispatchLocalizer["NoType"].Value });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			model.CallTypes = new SelectList(types, "Type", "Type");

			var templates = await _templatesService.GetAllCallQuickTemplatesForDepartmentAsync(DepartmentId);
			if (templates != null)
				model.CallTemplates = new SelectList(templates, "CallQuickTemplateId", "Name");

			var allUsers = await _departmentsService.GetAllUsersForDepartmentAsync(model.Department.DepartmentId);

			List<string> groupedUserIds = new List<string>();

			foreach (var dg in model.Groups)
			{
				foreach (var u in dg.Members)
				{
					groupedUserIds.Add(u.UserId);
				}
			}

			var ungroupedUsers = from u in allUsers
								 where !(groupedUserIds.Contains(u.UserId))
								 select u;

			foreach (var u in ungroupedUsers)
			{
				model.UnGroupedUsers.Add(allUsers.Where(x => x.UserId == u.UserId).FirstOrDefault());
			}

			model.Call.ReportingUserId = UserId;

			// Forms module is disabled: leaving NewCallFormData empty drops the call form button,
			// its modal and the formRender call from the new/archived call views. Form data already
			// on existing calls is untouched and still renders read-only on the call detail view.

			// Security > View Contacts: without it the contact pickers are left empty.
			model.Contacts = ClaimsAuthorizationHelper.CanViewContacts()
				? await _contactsService.GetAllContactsForDepartmentAsync(DepartmentId)
				: new List<Contact>();
			if (model.Contacts != null && model.Contacts.Any())
			{
				SelectListItem selListItem = new SelectListItem() { Value = "", Text = _dispatchLocalizer["SelectContact"].Value };
				List<SelectListItem> newList = new List<SelectListItem>();
				newList.Add(selListItem);
				newList.AddRange(new SelectList(model.Contacts, "ContactId", "Name"));

				//Return the list of selectlistitems as a selectlist
				model.ContactsList = new SelectList(newList, "Value", "Text", null);

				//model.ContactsList = new SelectList(model.Contacts, "ContactId", "Name");
			}

			model.DestinationPois = await GetDestinationPoiSelectListAsync(model.Call?.DestinationPoiId, model.DestinationPoiPoints);

			// Location POI and route pickers (M0322). A new call is only offered the routes it can follow.
			model.LocationPois = await GetLocationPoiOptionsAsync(model.Call?.LocationPoiId);
			model.RoutePlans = await GetRoutePlanOptionsAsync(model.Call?.RoutePlanId, false);
			model.CanViewRoutes = User.HasClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View);

			// The same policy ApplyNewCallFieldPolicyAsync enforces on post: hidden fields are not rendered, required
			// ones are marked.
			model.FieldPolicy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(DepartmentId) ?? new NewCallFieldPolicy();

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call, isDeptAdmin, isGroupAdmin);
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, new List<UdfFieldValue>());
			}

			return model;
		}

		private async Task<UpdateCallView> FillUpdateCallView(UpdateCallView model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.User = _usersService.GetUserById(UserId);
			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(model.Department.DepartmentId);
			model.Units = await GetViewableUnitsAsync(await _unitsService.GetUnitsForDepartmentAsync(model.Department.DepartmentId));
			model.UnitStates = FilterToUnits(await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(model.Department.DepartmentId), model.Units);

			var priorites = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(model.Department.DepartmentId);
			model.CallPriorities = new SelectList(priorites.Select(x => new { x.DepartmentCallPriorityId, Name = x.DisplayText() }), "DepartmentCallPriorityId", "Name", priorites.FirstOrDefault(x => x.IsDefault));
			model.UnGroupedUsers = new List<IdentityUser>();

			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = _dispatchLocalizer["NoType"].Value });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			model.CallTypes = new SelectList(types, "Type", "Type");

			var templates = await _templatesService.GetAllCallQuickTemplatesForDepartmentAsync(DepartmentId);
			if (templates != null)
				model.CallTemplates = new SelectList(templates, "CallQuickTemplateId", "Name");

			// Forms module is disabled, see FillNewCallView. UpdateCall never copies CallFormData
			// from the posted model onto the stored call, so existing form data survives an edit.

			var allUsers = await _departmentsService.GetAllUsersForDepartmentAsync(model.Department.DepartmentId);

			List<string> groupedUserIds = new List<string>();

			foreach (var dg in model.Groups)
			{
				foreach (var u in dg.Members)
				{
					groupedUserIds.Add(u.UserId);
				}
			}

			var ungroupedUsers = from u in allUsers
								 where !(groupedUserIds.Contains(u.UserId))
								 select u;

			foreach (var u in ungroupedUsers)
			{
				model.UnGroupedUsers.Add(allUsers.Where(x => x.UserId == u.UserId).FirstOrDefault());
			}

			// Security > View Contacts: without it the contact pickers are left empty (and UpdateCall keeps the call's contacts).
			model.Contacts = ClaimsAuthorizationHelper.CanViewContacts()
				? await _contactsService.GetAllContactsForDepartmentAsync(DepartmentId)
				: new List<Contact>();
			if (model.Contacts != null && model.Contacts.Any())
			{
				SelectListItem selListItem = new SelectListItem() { Value = "", Text = _dispatchLocalizer["SelectContact"].Value };
				List<SelectListItem> newList = new List<SelectListItem>();
				newList.Add(selListItem);
				newList.AddRange(new SelectList(model.Contacts, "ContactId", "Name"));

				model.ContactsList = new SelectList(newList, "Value", "Text", null);
				model.AdditionalContacts = new List<string>();

				if (model.Call.Contacts != null && model.Call.Contacts.Any())
				{
					var primaryContact = model.Call.Contacts.FirstOrDefault(x => x.CallContactType == 0);

					if (primaryContact != null)
					{
						model.PrimaryContact = primaryContact.ContactId;
					}

					var additionalContacts = model.Call.Contacts.Where(x => x.CallContactType == 1);

					if (additionalContacts != null && additionalContacts.Any())
					{
						foreach (var contact in additionalContacts)
						{
							model.AdditionalContacts.Add(contact.ContactId);
						}
					}
				}
			}

			model.DestinationPois = await GetDestinationPoiSelectListAsync(model.Call?.DestinationPoiId, model.DestinationPoiPoints);
			model.FieldPolicy = await _departmentSettingsService.GetNewCallFieldPolicyAsync(DepartmentId) ?? new NewCallFieldPolicy();

			// Location POI and route pickers (M0322). The call's own route stays offered even when it can no longer be followed,
			// so an edit that leaves it alone keeps it.
			model.LocationPois = await GetLocationPoiOptionsAsync(model.Call?.LocationPoiId);
			model.RoutePlans = await GetRoutePlanOptionsAsync(model.Call?.RoutePlanId, true);
			model.CanViewRoutes = User.HasClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View);

			// The edit form used to open with an empty indoor location and post that back, clearing the zone on every save.
			if (!string.IsNullOrWhiteSpace(model.Call?.IndoorMapZoneId))
				model.IndoorMapZoneName = (await _indoorMapService.GetZoneByIdAsync(model.Call.IndoorMapZoneId))?.Name;

			if (model.Call != null && model.Call.CallId > 0)
			{
				var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call);
				if (udfDefinition != null)
				{
					bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
					bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
					var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call, isDeptAdmin, isGroupAdmin);
					var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, model.Call.CallId.ToString());
					var visibleFieldIds = udfFields.Select(f => f.UdfFieldId).ToHashSet();
					var filteredValues = (udfValues ?? new List<UdfFieldValue>()).Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();
					model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, filteredValues);
				}
			}

			model.RunCardsEnabled = await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, model.Department.DepartmentId);

			return model;
		}

		private async Task<ViewCallView> FillViewCallView(ViewCallView model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.User = _usersService.GetUserById(UserId);

			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(model.Department.DepartmentId);
			model.CallPriorities = model.CallPriority.ToSelectList();

			// The Incident Report control posts to IncidentReports/Start, which 404s when Records is not usable for
			// the department; the button has to know that as well as whether the member may create a record.
			model.RecordsUsable = (await _recordsCutoverService.GetModuleStateAsync(model.Department.DepartmentId)).RecordsUsable;
			model.ProtectionEnforced = model.RecordsUsable && await _recordsProtection.IsEnforcedAsync(model.Department.DepartmentId);
			model.UnGroupedUsers = new List<IdentityUser>();

			model.UnitStates = (await _unitsService.GetUnitStatesForCallAsync(model.Call.DepartmentId, model.Call.CallId)).OrderBy(y => y.Timestamp).ToList();
			model.ActionLogs = (await _actionLogsService.GetActionLogsForCallAsync(model.Call.DepartmentId, model.Call.CallId)).OrderBy(y => y.Timestamp).ToList();

			// The call-scoped state query joins the unit but not its station, which the Units tab's Group column reads.
			foreach (var unitState in model.UnitStates.Where(x => x.Unit != null && x.Unit.StationGroup == null && x.Unit.StationGroupId.HasValue))
				unitState.Unit.StationGroup = model.Groups?.FirstOrDefault(g => g.DepartmentGroupId == unitState.Unit.StationGroupId.Value);

			model.UserGroupRoles = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(model.Call.DepartmentId, true, true, true);

			var allUsers = await _departmentsService.GetAllUsersForDepartmentAsync(model.Department.DepartmentId);

			List<string> groupedUserIds = new List<string>();

			foreach (var dg in model.Groups)
			{
				foreach (var u in dg.Members)
				{
					groupedUserIds.Add(u.UserId);
				}
			}

			var ungroupedUsers = from u in allUsers
								 where !(groupedUserIds.Contains(u.UserId))
								 select u;

			foreach (var u in ungroupedUsers)
			{
				model.UnGroupedUsers.Add(allUsers.Where(x => x.UserId == u.UserId).FirstOrDefault());
			}


			// The call's units as dispatched, deleted ones included (the view lists only dispatched units).
			var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(model.Call.DepartmentId);

			if (units != null)
				model.Units = units;
			else
				model.Units = new List<Unit>();

			model.UnitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(model.Call.DepartmentId) ?? new List<UnitType>();

			// Security > View Contacts: without it the call's Contacts tab lists none.
			var contacts = ClaimsAuthorizationHelper.CanViewContacts()
				? await _contactsService.GetAllContactsForDepartmentAsync(model.Call.DepartmentId)
				: null;

			if (contacts != null)
				model.Contacts = contacts;
			else
				model.Contacts = new List<Contact>();

			var destinationPoi = await GetValidatedDestinationPoiAsync(model.Call?.DestinationPoiId);
			var destinationInfo = BuildDestinationInfo(destinationPoi);
			model.DestinationName = destinationInfo.Name;
			model.DestinationAddress = destinationInfo.Address;
			model.DestinationTypeName = destinationInfo.TypeName;

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call, isDeptAdmin, isGroupAdmin);
				var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, model.Call.CallId.ToString());
				var visibleFieldIds = udfFields.Select(f => f.UdfFieldId).ToHashSet();
				var filteredValues = (udfValues ?? new List<UdfFieldValue>()).Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();
				model.UdfReadOnlyHtml = _udfRenderingService.GenerateReadOnlyHtml(udfDefinition, udfFields, filteredValues);
			}

			return model;
		}

		private async Task<List<SelectListItem>> GetDestinationPoiSelectListAsync(int? selectedPoiId, Dictionary<string, double[]> points = null)
		{
			var selectListItems = new List<SelectListItem>
			{
				new SelectListItem
				{
					Value = "",
					Text = _dispatchLocalizer["NoDestination"].Value
				}
			};

			var destinationPois = await _mappingService.GetDestinationPOIsForDepartmentAsync(DepartmentId);

			if (destinationPois == null || !destinationPois.Any())
				return selectListItems;

			var groups = new Dictionary<string, SelectListGroup>(StringComparer.OrdinalIgnoreCase);

			// What each destination offers and whether it is limited, on diversion or closed right now, so the dispatcher sees it
			// while picking (and can search for "Cath Lab").
			await _mappingService.PopulatePoiDetailsAsync(DepartmentId, destinationPois);

			foreach (var poi in destinationPois.OrderBy(x => x.Type?.Name).ThenBy(x => x.Name).ThenBy(x => x.Address).ThenBy(x => x.Note))
			{
				var groupName = !String.IsNullOrWhiteSpace(poi.Type?.Name) ? poi.Type.Name : _dispatchLocalizer["Pois"].Value;

				if (!groups.ContainsKey(groupName))
					groups[groupName] = new SelectListGroup { Name = groupName };

				var title = GetDestinationOptionText(poi, PoiDisplayHelper.GetSelectionLabel(poi, groupName));

				selectListItems.Add(new SelectListItem
				{
					Value = poi.PoiId.ToString(),
					Text = title,
					Selected = selectedPoiId.HasValue && selectedPoiId.Value == poi.PoiId,
					Group = groups[groupName]
				});

				// Where the destination marker goes on the call map when this POI is picked (M0322).
				if (points != null && CallLocations.IsValidPoint(poi.Latitude, poi.Longitude))
					points[poi.PoiId.ToString(CultureInfo.InvariantCulture)] = new[] { poi.Latitude, poi.Longitude };
			}

			return selectListItems;
		}

		/// <summary>
		/// A destination option's text: its label, then the capabilities it offers and a status other than open, e.g.
		/// "UZ Gent — Cath Lab, Trauma Center (Diversion)". The option value stays the POI id.
		/// </summary>
		private string GetDestinationOptionText(Poi poi, string label)
		{
			var text = label ?? string.Empty;

			var capabilities = (poi?.Capabilities ?? new List<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).ToList();
			if (capabilities.Count > 0)
				text += " — " + string.Join(", ", capabilities);

			var status = PoiAvailabilityRules.StatusOf(poi?.Availability, DateTime.UtcNow);
			if (status != PoiAvailabilityStatuses.Open)
				text += " (" + _dispatchLocalizer["DestinationAvailability" + status].Value + ")";

			return text;
		}

		/// <summary>The destination POI, only when it belongs to <paramref name="departmentId"/> (the signed-in member's department when not given).</summary>
		private async Task<Poi> GetValidatedDestinationPoiAsync(int? destinationPoiId, int? departmentId = null)
		{
			if (!destinationPoiId.HasValue || destinationPoiId.Value <= 0)
				return null;

			return await _mappingService.GetDestinationPOIByIdAsync(departmentId ?? DepartmentId, destinationPoiId.Value);
		}

		private static (string Name, string Address, string TypeName) BuildDestinationInfo(Poi destinationPoi)
		{
			if (destinationPoi == null)
				return (null, null, null);

			return (PoiDisplayHelper.GetDisplayName(destinationPoi, destinationPoi.Type?.Name), destinationPoi.Address, PoiDisplayHelper.GetTypeName(destinationPoi));
		}

		/// <summary>The location POI, route and free destination a call form posted (M0322), once checked.</summary>
		private sealed class PostedCallLocations
		{
			/// <summary>The department's POI the location was picked from; null when none (or not the department's).</summary>
			public Poi LocationPoi { get; set; }

			/// <summary>The route the call follows; null when none (or one it cannot follow).</summary>
			public CallRoutePlan RoutePlan { get; set; }

			public string DestinationAddress { get; set; }

			/// <summary>The free destination point, "lat,lon" invariant.</summary>
			public string DestinationPoint { get; set; }

			public string DestinationW3W { get; set; }
		}

		/// <summary>
		/// Reads and checks a call form's M0322 inputs as the v4 SaveCall/EditCall check them: a location POI that is not the
		/// department's, a route the call cannot follow and a destination point that is not a coordinate are model errors.
		/// Call.DestinationGeoLocationData is model-bound, so whatever was posted into it is dropped: the form posts the point
		/// as DestinationLatitude/DestinationLongitude. A destination the department hides yields no free destination.
		/// </summary>
		private async Task<PostedCallLocations> ReadPostedCallLocationsAsync(ICallLocationsForm form, Resgrid.Model.Call call, bool checkRoute = true)
		{
			var posted = new PostedCallLocations();
			if (call == null)
				return posted;

			call.DestinationGeoLocationData = null;

			if (call.LocationPoiId.HasValue && call.LocationPoiId.Value > 0)
			{
				posted.LocationPoi = await _callRoutesService.GetLocationPoiAsync(DepartmentId, call.LocationPoiId.Value);
				if (posted.LocationPoi == null)
					ModelState.AddModelError("Call.LocationPoiId", _dispatchLocalizer["InvalidLocationPoi"].Value);
			}

			if (checkRoute && !String.IsNullOrWhiteSpace(call.RoutePlanId))
			{
				posted.RoutePlan = await _callRoutesService.GetEligibleRoutePlanAsync(DepartmentId, call.RoutePlanId.Trim());
				if (posted.RoutePlan == null)
					ModelState.AddModelError("Call.RoutePlanId", _dispatchLocalizer["InvalidCallRoute"].Value);
			}

			if (!form.ShowsDestination())
				return posted;

			if (form.HasInvalidDestinationPoint())
				ModelState.AddModelError(nameof(NewCallView.DestinationLatitude), _dispatchLocalizer["InvalidDestinationCoordinates"].Value);

			posted.DestinationPoint = form.PostedDestinationPoint();
			posted.DestinationAddress = String.IsNullOrWhiteSpace(call.DestinationAddress) ? null : call.DestinationAddress.Trim();
			posted.DestinationW3W = String.IsNullOrWhiteSpace(call.DestinationW3W) ? null : call.DestinationW3W.Trim();

			return posted;
		}

		/// <summary>
		/// Writes a new call's M0322 inputs: the checked location POI and route, and the free destination unless the destination
		/// is a POI (one destination only). Blank location/destination are filled from the POI and route when the call is saved
		/// (<see cref="ICallRoutesService.ApplyDefaultsAsync"/>).
		/// </summary>
		private static void ApplyPostedCallLocations(Resgrid.Model.Call call, PostedCallLocations posted, Poi destinationPoi)
		{
			call.LocationPoiId = posted.LocationPoi?.PoiId;
			call.RoutePlanId = posted.RoutePlan?.Plan?.RoutePlanId;
			call.DestinationAddress = destinationPoi == null ? posted.DestinationAddress : null;
			call.DestinationGeoLocationData = destinationPoi == null ? posted.DestinationPoint : null;
			call.DestinationW3W = destinationPoi == null ? posted.DestinationW3W : null;
		}

		/// <summary>The department's POIs of every type, grouped by type, as the call location picker's options (M0322).</summary>
		private async Task<List<CallLocationPoiOption>> GetLocationPoiOptionsAsync(int? selectedPoiId)
		{
			var options = new List<CallLocationPoiOption>();

			try
			{
				var pois = await _mappingService.GetPOIsForDepartmentAsync(DepartmentId) ?? new List<Poi>();

				foreach (var poi in pois.Where(x => x != null).OrderBy(x => x.Type?.Name).ThenBy(x => x.Name).ThenBy(x => x.Address).ThenBy(x => x.Note))
				{
					var groupName = !String.IsNullOrWhiteSpace(poi.Type?.Name) ? poi.Type.Name : _dispatchLocalizer["Pois"].Value;

					options.Add(new CallLocationPoiOption
					{
						PoiId = poi.PoiId,
						Text = PoiDisplayHelper.GetSelectionLabel(poi, groupName),
						Group = groupName,
						Latitude = poi.Latitude,
						Longitude = poi.Longitude,
						Address = !String.IsNullOrWhiteSpace(poi.Address) ? poi.Address.Trim() : PoiDisplayHelper.GetDisplayName(poi, groupName),
						Selected = selectedPoiId.HasValue && selectedPoiId.Value == poi.PoiId
					});
				}
			}
			catch (Exception ex)
			{
				// The picker is a convenience: the call form still has to open.
				Logging.LogException(ex, $"Listing the call location POIs for department {DepartmentId}");
			}

			return options;
		}

		/// <summary>
		/// The route plans a call can follow, with their start and end (M0322). With <paramref name="keepSelected"/>, a call's
		/// stored route that can no longer be followed is offered too (marked), so an edit that leaves it alone keeps it.
		/// </summary>
		private async Task<List<CallRoutePlanOption>> GetRoutePlanOptionsAsync(string selectedRoutePlanId, bool keepSelected)
		{
			var options = new List<CallRoutePlanOption>();
			var selected = String.IsNullOrWhiteSpace(selectedRoutePlanId) ? null : selectedRoutePlanId.Trim();

			try
			{
				foreach (var callRoute in await _callRoutesService.GetCallRoutePlansAsync(DepartmentId) ?? new List<CallRoutePlan>())
				{
					if (callRoute?.Plan == null)
						continue;

					var start = callRoute.Endpoints?.Start;
					var end = callRoute.Endpoints?.End;

					options.Add(new CallRoutePlanOption
					{
						RoutePlanId = callRoute.Plan.RoutePlanId,
						Name = callRoute.Plan.Name,
						StopsCount = callRoute.Endpoints?.StopsCount ?? 0,
						StartName = start?.Name,
						StartLatitude = start?.Latitude,
						StartLongitude = start?.Longitude,
						EndName = end?.Name,
						EndLatitude = end?.Latitude,
						EndLongitude = end?.Longitude,
						Selected = selected != null && String.Equals(callRoute.Plan.RoutePlanId, selected, StringComparison.OrdinalIgnoreCase)
					});
				}

			}
			catch (Exception ex)
			{
				// Routes are optional on a call: the form still has to open without them.
				Logging.LogException(ex, $"Listing the call route plans for department {DepartmentId}");
			}

			if (keepSelected && selected != null && !options.Any(x => x.Selected))
			{
				// Offered whatever its name lookup does: without it the picker would open on "No route" and an unrelated save
				// would clear the route.
				string name = null;
				try
				{
					var plan = await _routeService.GetRoutePlanByIdAsync(selected);
					name = plan != null && plan.DepartmentId == DepartmentId && !String.IsNullOrWhiteSpace(plan.Name)
						? plan.Name
						: _dispatchLocalizer["CallRouteDeleted"].Value;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Reading the name of route plan {selected} for department {DepartmentId}");
				}

				options.Add(new CallRoutePlanOption
				{
					RoutePlanId = selected,
					Name = String.Format(_dispatchLocalizer["CallRouteUnavailable"].Value, name ?? _dispatchLocalizer["CallRouteLabel"].Value),
					Selected = true,
					IsAvailable = false
				});
			}

			return options;
		}

		/// <summary>
		/// The call's location POI, free destination, route and route runs for the call page and the exports (M0322). Never
		/// stops the page: a lookup that fails leaves the part it was for blank.
		/// </summary>
		private async Task<CallLocationDetails> BuildCallLocationDetailsAsync(Resgrid.Model.Call call, Department department, List<Unit> units)
		{
			var details = new CallLocationDetails
			{
				CanViewRoutes = User?.HasClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View) == true
			};

			if (call == null)
				return details;

			if (!call.DestinationPoiId.HasValue)
			{
				details.DestinationAddress = String.IsNullOrWhiteSpace(call.DestinationAddress) ? null : call.DestinationAddress;
				details.DestinationW3W = String.IsNullOrWhiteSpace(call.DestinationW3W) ? null : call.DestinationW3W;

				var point = CallLocations.GetFreeDestinationPoint(call);
				if (point.HasValue)
					details.DestinationCoordinates = CallLocationsForm.Invariant(point.Value.Latitude) + ", " + CallLocationsForm.Invariant(point.Value.Longitude);
			}

			// Each part on its own: a POI lookup that fails only leaves the POI name out, never the route and its runs.
			try
			{
				if (call.LocationPoiId.HasValue && call.LocationPoiId.Value > 0)
				{
					var poi = await _callRoutesService.GetLocationPoiAsync(call.DepartmentId, call.LocationPoiId.Value);
					if (poi != null)
						details.LocationPoiName = PoiDisplayHelper.GetDisplayName(poi, poi.Type?.Name);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading the location POI of call {call.CallId}");
			}

			try
			{
				var planNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				async Task<string> PlanNameAsync(string routePlanId)
				{
					if (String.IsNullOrWhiteSpace(routePlanId))
						return null;

					if (!planNames.TryGetValue(routePlanId, out var planName))
					{
						var plan = await _routeService.GetRoutePlanByIdAsync(routePlanId);
						planName = plan != null && plan.DepartmentId == call.DepartmentId ? plan.Name : null;
						planNames[routePlanId] = planName;
					}

					return planName;
				}

				if (!String.IsNullOrWhiteSpace(call.RoutePlanId))
				{
					details.RoutePlanId = call.RoutePlanId;
					details.RoutePlanName = await PlanNameAsync(call.RoutePlanId);
				}

				// As the v4 call extra data: runs are linked to the call itself, so they are listed even after its route was
				// changed or cleared.
				foreach (var instance in await _routeService.GetInstancesForCallAsync(call.DepartmentId, call.CallId) ?? new List<RouteInstance>())
				{
					if (instance == null || instance.DepartmentId != call.DepartmentId)
						continue;

					details.RouteRuns.Add(new CallRouteRunRow
					{
						RouteInstanceId = instance.RouteInstanceId,
						RoutePlanName = await PlanNameAsync(instance.RoutePlanId),
						UnitName = units?.FirstOrDefault(x => x.UnitId == instance.UnitId)?.Name ?? instance.UnitId.ToString(CultureInfo.InvariantCulture),
						Status = instance.Status,
						StopsCompleted = instance.StopsCompleted,
						StopsTotal = instance.StopsTotal,
						StartedOn = instance.ActualStartOn.HasValue && department != null ? instance.ActualStartOn.Value.TimeConverterToString(department) : null,
						EndedOn = instance.ActualEndOn.HasValue && department != null ? instance.ActualEndOn.Value.TimeConverterToString(department) : null
					});
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading the route of call {call.CallId}");
			}

			return details;
		}

		private async Task<CloseCallView> FillCloseCallView(CloseCallView model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.User = _usersService.GetUserById(UserId);

			model.CallStates = model.CallState.ToSelectList();

			return model;
		}
		#endregion Private Helpers
	}
}
