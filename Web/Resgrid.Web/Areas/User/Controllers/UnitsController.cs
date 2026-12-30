using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Reports.Units;
using Resgrid.Web.Areas.User.Models.Units;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Providers;
using Resgrid.WebCore.Areas.User.Models.Units;
using Resgrid.WebCore.Areas.User.Models;
using Resgrid.WebCore.Areas.User.Models.Personnel;
using System.Web;
using Resgrid.Localization.Areas.User.ScreenText;
using static Microsoft.ApplicationInsights.MetricDimensionNames.TelemetryContext;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class UnitsController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly IUnitsService _unitsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly ILimitsService _limitsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICallsService _callsService;
		private readonly IEventAggregator _eventAggregator;
		private readonly ICustomStateService _customStateService;
		private readonly IGeoService _geoService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly INovuProvider _novuProvider;
		private readonly IMappingService _mappingService;
		private readonly IUserDefinedFieldsService _userDefinedFieldsService;
		private readonly IUdfRenderingService _udfRenderingService;
		private readonly IStringLocalizer<Resgrid.Localization.Common> _localizer;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IRecordsCutoverService _recordsCutoverService;
		private readonly IDispatchScopeService _dispatchScopeService;
		// The Set Status destination list ranked by the destination rules (setting 127); null leaves the list unranked.
		private readonly INearestDestinationService _nearestDestinationService;
		private readonly ICallStatusAttributionService _callStatusAttributionService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.DestinationRules> _destinationRulesLocalizer;

		public UnitsController(IDepartmentsService departmentsService, IUsersService usersService, IUnitsService unitsService, Model.Services.IAuthorizationService authorizationService,
			ILimitsService limitsService, IDepartmentGroupsService departmentGroupsService, ICallsService callsService, IEventAggregator eventAggregator, ICustomStateService customStateService,
			IGeoService geoService, IDepartmentSettingsService departmentSettingsService, IGeoLocationProvider geoLocationProvider, INovuProvider novuProvider, IMappingService mappingService,
			IUserDefinedFieldsService userDefinedFieldsService, IUdfRenderingService udfRenderingService, IStringLocalizer<Resgrid.Localization.Common> localizer,
			IPersonnelRolesService personnelRolesService, IProtectedReadService protectedReadService,
			IRecordsCutoverService recordsCutoverService, IDispatchScopeService dispatchScopeService,
			INearestDestinationService nearestDestinationService = null, ICallStatusAttributionService callStatusAttributionService = null,
			IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.DestinationRules> destinationRulesLocalizer = null)
		{
			_nearestDestinationService = nearestDestinationService;
			_callStatusAttributionService = callStatusAttributionService;
			_destinationRulesLocalizer = destinationRulesLocalizer;
			_dispatchScopeService = dispatchScopeService;
			_recordsCutoverService = recordsCutoverService;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_unitsService = unitsService;
			_authorizationService = authorizationService;
			_limitsService = limitsService;
			_departmentGroupsService = departmentGroupsService;
			_callsService = callsService;
			_eventAggregator = eventAggregator;
			_customStateService = customStateService;
			_geoService = geoService;
			_departmentSettingsService = departmentSettingsService;
			_geoLocationProvider = geoLocationProvider;
			_novuProvider = novuProvider;
			_mappingService = mappingService;
			_userDefinedFieldsService = userDefinedFieldsService;
			_udfRenderingService = udfRenderingService;
			_localizer = localizer;
			_personnelRolesService = personnelRolesService;
			_protectedReadService = protectedReadService;
		}
		#endregion Private Members and Constructors

		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> Index()
		{
			var model = new UnitsIndexView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.CanUserAddUnit = await _limitsService.CanDepartmentAddNewUnit(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			model.Units = new List<Unit>();
			var units = await _unitsService.GetUnitsForDepartmentUnlimitedAsync(DepartmentId);
			model.States = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId);
			model.UnitStatuses = await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId);
			model.UnitCustomStates = new Dictionary<int, CustomState>();
			model.UnitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId) ?? new List<UnitType>();

			foreach (var unit in units)
			{
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				// One department-wide type read above instead of one query per unit; names match case-insensitively, like the
				// by-name query did.
				var type = string.IsNullOrWhiteSpace(unit.Type) ? null : model.UnitTypes.FirstOrDefault(x => string.Equals(x.Type, unit.Type, StringComparison.OrdinalIgnoreCase));
				if (type != null && type.CustomStatesId.HasValue)
				{
					var customStates = await _customStateService.GetCustomSateByIdAsync(type.CustomStatesId.Value);

					if (customStates != null)
					{
						model.UnitCustomStates.Add(unit.UnitId, customStates);
					}
				}

				model.Units.Add(unit);
			}

			if (model.Department.IsUserAnAdmin(UserId))
				model.IsUserAdminOrGroupAdmin = true;
			else
			{
				var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

				foreach (var group in groups)
				{
					if (group.IsUserGroupAdmin(UserId))
					{
						model.IsUserAdminOrGroupAdmin = true;
						break;
					}
				}
			}

			List<BSTreeModel> trees = new List<BSTreeModel>();
			// The tree renders labels as HTML; the department's words are encoded like the group names.
			var tree0 = new BSTreeModel();
			tree0.id = "TreeGroup_-1";
			tree0.text = System.Net.WebUtility.HtmlEncode(TextWithTerms("Msg.Units.AllUnits"));
			tree0.icon = "";
			trees.Add(tree0);

			var tree1 = new BSTreeModel();
			tree1.id = "TreeGroup_0";
			tree1.text = System.Net.WebUtility.HtmlEncode(TextWithTerms("Msg.Units.UngroupedUnits"));
			tree1.icon = "";
			trees.Add(tree1);

			trees.AddRange(BSTreeModel.ForDepartmentGroups(model.Groups));
			model.TreeData = Newtonsoft.Json.JsonConvert.SerializeObject(trees, HtmlHelpers.ScriptJsonSettings);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> UnitStaffing()
		{
			var model = new UnitStaffingView();
			model.Units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			model.Users = await _usersService.GetUserGroupAndRolesByDepartmentIdInLimitAsync(DepartmentId, false, false, false);
			model.ActiveRoles = await _unitsService.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId);
			model.PersonnelRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);
			model.UnitStaffing = await _unitsService.GetUnitStaffingForDepartmentAsync(DepartmentId);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> UnitStaffing(UnitStaffingView model, IFormCollection form, CancellationToken cancellationToken)
		{
			model.Units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			model.Users = await _usersService.GetUserGroupAndRolesByDepartmentIdInLimitAsync(DepartmentId, false, false, false);
			model.ActiveRoles = await _unitsService.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId);
			model.PersonnelRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);
			model.UnitStaffing = await _unitsService.GetUnitStaffingForDepartmentAsync(DepartmentId);


			if (ModelState.IsValid)
			{
				List<int> unitRoles = (from object key in form.Keys
									   where key.ToString().StartsWith("Role_")
									   select int.Parse(key.ToString().Replace("Role_", ""))).ToList();

				// Batch-load all unit roles for the department and every user's personnel roles up front so the
				// qualification checks below run in-memory instead of issuing DB round-trips per submitted role
				// (the previous per-iteration GetRoleByIdAsync / IsUserQualifiedForUnitRoleAsync / GetRoleByIdAsync
				// calls were an N+1 across all Role_* form entries). Personnel role names come from the already
				// loaded model.PersonnelRoles.
				var roleMap = (await _unitsService.GetAllRolesForDepartmentAsync(DepartmentId)).ToDictionary(r => r.UnitRoleId);
				var userRoleMap = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId);

				// Validate required qualifications BEFORE mutating anything -- the save path deletes existing
				// assignments first, so blocking part-way through would lose data. A seat whose personnel role
				// is "Required" blocks an unqualified member; a "Preferred" seat is allowed (the unit is then
				// reported as degraded rather than blocked).
				foreach (var unitRoleId in unitRoles)
				{
					var candidateUserId = form[$"Role_{unitRoleId}"];

					if (String.IsNullOrWhiteSpace(candidateUserId))
						continue;

					if (!roleMap.TryGetValue(unitRoleId, out var roleToCheck) || roleToCheck == null
						|| !roleToCheck.PersonnelRoleId.HasValue || !roleToCheck.PersonnelRoleRequired)
						continue;

					var candidateHoldsRole = userRoleMap != null
						&& userRoleMap.TryGetValue(candidateUserId, out var candidateRoles)
						&& candidateRoles != null
						&& candidateRoles.Any(r => r != null && r.PersonnelRoleId == roleToCheck.PersonnelRoleId.Value);

					if (!candidateHoldsRole)
					{
						var member = model.Users?.FirstOrDefault(u => u.UserId == candidateUserId);
						var requiredRole = model.PersonnelRoles?.FirstOrDefault(p => p.PersonnelRoleId == roleToCheck.PersonnelRoleId.Value);
						var unitName = model.Units?.FirstOrDefault(x => x.UnitId == roleToCheck.UnitId)?.Name;

						ModelState.AddModelError("", ScreenTexts.Get(requiredRole != null ? "Msg.Units.RoleNotQualified" : "Msg.Units.RoleNotQualifiedUnnamed",
							member != null ? member.Name : ScreenTexts.Get("Msg.Units.SelectedMember"), roleToCheck.Name, unitName, requiredRole?.Name));
					}
				}

				if (!ModelState.IsValid)
					return View(model);

				foreach (var unit in model.Units)
				{
					await _unitsService.DeleteActiveRolesForUnitAsync(unit.UnitId, cancellationToken);
				}

				foreach (var unitRole in unitRoles)
				{
					var unitRoleStaffingUserId = form[$"Role_{unitRole}"];

					if (!String.IsNullOrWhiteSpace(unitRoleStaffingUserId))
					{
						// Reuse the department-scoped roleMap loaded above instead of a per-role DB lookup. The map
						// only contains this department's unit roles, and the Role_ form keys are caller-supplied,
						// so a role absent from the map (or belonging to a unit outside this department) is rejected;
						// otherwise a caller could inject an active-role assignment onto another department's unit.
						// The member is caller-supplied too: only someone this page offers (a member of this department) is seated.
						if (roleMap.TryGetValue(unitRole, out var role) && role != null
							&& model.Units != null && model.Units.Any(u => u.UnitId == role.UnitId)
							&& model.Users != null && model.Users.Any(u => u.UserId == unitRoleStaffingUserId.ToString()))
						{
							UnitActiveRole activeRole = new UnitActiveRole();
							activeRole.UnitId = role.UnitId;
							activeRole.Role = role.Name;
							activeRole.UserId = unitRoleStaffingUserId;
							activeRole.DepartmentId = DepartmentId;
							activeRole.UpdatedBy = UserId;
							activeRole.UpdatedOn = DateTime.UtcNow;

							await _unitsService.SaveActiveRoleAsync(activeRole, cancellationToken);
						}
					}
				}

				// Every unit's seats were replaced, so one "several units" push rather than one per unit.
				await _unitsService.NotifyActiveRolesUpdatedAsync(DepartmentId, 0);

				return RedirectToAction("Index");
			}

			return View(model);
		}

		/// <summary>
		/// Builds the list of unit roles from the New/Edit unit form, including each role's optional required
		/// personnel qualification (unitRolePersonnelRole_N) and whether it is a hard requirement
		/// (unitRoleRequired_N). Roles are keyed by the "unitRole_N" suffix so each role stays paired with
		/// its qualification fields.
		/// </summary>
		private List<UnitRole> ParseUnitRolesFromForm(IFormCollection form, int unitId)
		{
			var roles = new List<UnitRole>();

			foreach (var key in form.Keys.Where(k => k.StartsWith("unitRole_")))
			{
				var roleName = form[key].ToString();

				if (String.IsNullOrWhiteSpace(roleName))
					continue;

				var suffix = key.Substring("unitRole_".Length);

				var role = new UnitRole();
				role.Name = roleName;
				role.UnitId = unitId;

				var personnelRoleValue = form[$"unitRolePersonnelRole_{suffix}"].ToString();
				if (!String.IsNullOrWhiteSpace(personnelRoleValue) && int.TryParse(personnelRoleValue, out var personnelRoleId) && personnelRoleId > 0)
				{
					role.PersonnelRoleId = personnelRoleId;

					var requiredValue = form[$"unitRoleRequired_{suffix}"].ToString();
					role.PersonnelRoleRequired = requiredValue == "on" || requiredValue == "true";
				}

				roles.Add(role);
			}

			return roles;
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_Create)]
		public async Task<IActionResult> NewUnit()
		{
			var model = new NewUnitView();
			model.UnitLimitReached = !await _limitsService.CanDepartmentAddNewUnit(DepartmentId);
			model.Unit = new Unit();
			model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);
			model.VehicleSize = VehicleSizeInput.From(model.Unit, VehicleSizeInput.DefaultMetric());
			model.VehicleSize.TypeDefaults = VehicleSizeInput.DefaultsFor(model.Types);
			model.TravelMode = TravelModeInput.From(model.Unit, TravelModeInput.DefaultMetric());
			model.TravelMode.TypeDefaults = TravelModeInput.DefaultsFor(model.Types);

			var states = new List<CustomState>();
			states.Add(new CustomState
			{
				Name = ScreenTexts.Get("Msg.Units.StandardActions")
			});
			states.AddRange(await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId));
			model.States = states;

			model.PersonnelRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);

			var groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup
			{
				Name = ScreenTexts.Get("Msg.Units.NoStation")
			});
			groups.AddRange(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId));
			model.Stations = groups;

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdmin, isGroupAdmin);
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, new List<UdfFieldValue>());
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_Create)]
		public async Task<IActionResult> NewUnit(NewUnitView model, IFormCollection form, CancellationToken cancellationToken)
		{
			model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);
			model.Stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);

			model.VehicleSize ??= new VehicleSizeInput();
			model.VehicleSize.TypeDefaults = VehicleSizeInput.DefaultsFor(model.Types);
			model.VehicleSize.AddErrorsTo(ModelState);
			model.TravelMode ??= new TravelModeInput { Metric = true };
			model.TravelMode.TypeDefaults = TravelModeInput.DefaultsFor(model.Types);
			model.TravelMode.AddErrorsTo(ModelState);

			if ((await _unitsService.GetUnitByNameDepartmentIdAsync(DepartmentId, model.Unit.Name)) != null)
				ModelState.AddModelError("Name", TextWithTerms("Msg.Units.NameExists"));

			var unitRoleNames = (from object key in form.Keys where key.ToString().StartsWith("unitRole_") select form[key.ToString()]).ToList();

			var query = unitRoleNames.GroupBy(x => x)
			  .Where(g => g.Count() > 1)
			  .Select(y => new { Element = y.Key, Counter = y.Count() })
			  .ToList();

			if (query.Any(x => x.Counter > 1))
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Units.RoleNamesUnique"));

			//if (!model.Unit.StationGroupId.HasValue || model.Unit.StationGroupId.Value == 0)
			//	ModelState.AddModelError("", "You must select a Station Group to assign this unit to.");

			model.UnitLimitReached = !await _limitsService.CanDepartmentAddNewUnit(DepartmentId);

			if (ModelState.IsValid && !model.UnitLimitReached)
			{
				// Always a new unit: a posted id would make the save update that row, whichever department owns it.
				model.Unit.UnitId = 0;
				model.Unit.DepartmentId = DepartmentId;

				if (model.Unit.StationGroupId.HasValue && model.Unit.StationGroupId.Value == 0)
					model.Unit.StationGroupId = null;

				if (!await IsDepartmentGroupAsync(model.Unit.StationGroupId))
					return Unauthorized();

				// Vehicle limits and travel come only from their converted fields, never from posted Unit.Vehicle* / Unit.Travel* values.
				model.VehicleSize.ApplyTo(model.Unit);
				model.TravelMode.ApplyTo(model.Unit);

				model.Unit = await _unitsService.SaveUnitAsync(model.Unit, cancellationToken);

				var roles = ParseUnitRolesFromForm(form, model.Unit.UnitId);

				if (roles.Count > 0)
					await _unitsService.SetRolesForUnitAsync(model.Unit.UnitId, roles, cancellationToken);

				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
				await _novuProvider.CreateUnitSubscriber(model.Unit.UnitId, department.Code, DepartmentId, model.Unit.Name, null);

				// Detect whether the UDF section was included in this POST via the hidden "_exists" sentinel
				// keys emitted by UdfRenderingService. Using the sentinel rather than value-keys alone ensures
				// we still call SaveFieldValuesForEntityAsync even when every visible field was cleared to an
				// empty string (so the service can delete existing/stale values).
				bool udfSectionWasPosted = form.Keys.Any(k => k.StartsWith("udf_") && k.EndsWith("_exists"));

				if (udfSectionWasPosted)
				{
					var udfValues = form.Keys
						.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
						.Select(k => new UdfFieldValue
						{
							UdfFieldId = k.Substring(4),
							Value = form[k]
						}).ToList();

					bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
					bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
					var udfValidationErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Unit, model.Unit.UnitId.ToString(), udfValues, UserId, isDeptAdmin, isGroupAdmin, cancellationToken);

					if (udfValidationErrors != null && udfValidationErrors.Count > 0)
					{
						foreach (var kvp in udfValidationErrors)
						{
							foreach (var errorMessage in kvp.Value)
								ModelState.AddModelError(kvp.Key, errorMessage);
						}
					}
				}

				if (!ModelState.IsValid)
				{
					// UDF validation failed — re-display the form with errors.
					var udfDefinitionOnError = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
					if (udfDefinitionOnError != null)
					{
						bool isDeptAdminOnError = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
						bool isGroupAdminOnError = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
						var udfFieldsOnError = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdminOnError, isGroupAdminOnError);
						var submittedUdfValues = form.Keys
							.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
							.Select(k => new UdfFieldValue
							{
								UdfFieldId = k.Substring(4),
								Value = form[k]
							}).ToList();
						model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinitionOnError, udfFieldsOnError, submittedUdfValues);
					}

					return View(model);
				}

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.UnitAdded;
				auditEvent.After = model.Unit.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				_eventAggregator.SendMessage<UnitAddedEvent>(new UnitAddedEvent() { DepartmentId = DepartmentId, Unit = model.Unit });

				return RedirectToAction("Index");
			}

			model.PersonnelRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdmin, isGroupAdmin);
				var submittedUdfValues = form.Keys
					.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
					.Select(k => new UdfFieldValue
					{
						UdfFieldId = k.Substring(4),
						Value = form[k]
					}).ToList();
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, submittedUdfValues);
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_Update)]
		public async Task<IActionResult> EditUnit(int unitId)
		{
			var model = new NewUnitView();
			model.Unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (!await _authorizationService.CanUserModifyUnitAsync(UserId, unitId))
				return Unauthorized();

			model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

			var groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup
			{
				Name = ScreenTexts.Get("Msg.Units.NoStation")
			});
			groups.AddRange(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId));
			model.Stations = groups;

			model.UnitRoles = await _unitsService.GetRolesForUnitAsync(unitId);
			model.PersonnelRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);
			model.VehicleSize = VehicleSizeInput.From(model.Unit, VehicleSizeInput.DefaultMetric());
			model.VehicleSize.TypeDefaults = VehicleSizeInput.DefaultsFor(model.Types);
			model.TravelMode = TravelModeInput.From(model.Unit, TravelModeInput.DefaultMetric());
			model.TravelMode.TypeDefaults = TravelModeInput.DefaultsFor(model.Types);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			await _novuProvider.CreateUnitSubscriber(model.Unit.UnitId, department.Code, DepartmentId, model.Unit.Name, null);

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdmin, isGroupAdmin);
				var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Unit, unitId.ToString());
				var visibleFieldIds = udfFields.Select(f => f.UdfFieldId).ToHashSet();
				var filteredValues = (udfValues ?? new List<UdfFieldValue>()).Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();

				// ADP: the renderer turns an envelope into the REDACTED placeholder, so an enveloped
				// value here is exactly "this page has something a grant could reveal". The values
				// are already loaded, so the check costs nothing.
				model.IsProtectedRecord = filteredValues.Any(v => ProtectedDataEnvelope.HasEnvelopePrefix(v.Value));

				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, filteredValues);
			}

			return View(model);
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2) for a unit's log narratives. Keyed per row
		/// ("unitlogs.narrative:{id}") because the page shows a list, not one record - the same
		/// shape the user-defined field reveal uses.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.UnitLog_View)]
		public async Task<IActionResult> RevealUnitLogs([FromForm] int unitId)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			if (unit == null || unit.DepartmentId != DepartmentId)
				return NotFound();

			var logs = await _unitsService.GetLogsForUnitAsync(unitId);
			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];

			var resolved = await _protectedReadService.ResolveUnitLogsForReadAsync(DepartmentId, logs,
				grantToken, UserId);

			if (resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			var fields = new Dictionary<string, string>();
			foreach (var log in logs ?? new List<UnitLog>())
				fields[$"unitlogs.narrative:{log.UnitLogId}"] = log.Narrative;

			return Json(new { success = true, fields });
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2). A grant proves the CALLER stepped up; it is never an
		/// authorization decision about the target, so the unit is authorized exactly as the edit
		/// page that hosts the reveal authorizes it.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_Update)]
		public async Task<IActionResult> RevealUnit([FromForm] int unitId)
		{
			if (!await _authorizationService.CanUserModifyUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			if (unit == null || unit.DepartmentId != DepartmentId)
				return NotFound();

			var fields = new Dictionary<string, string>();

			// The reveal must hide exactly what the hosting page hides: a grant is step-up proof,
			// never a field-visibility decision.
			bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);

			var resolved = await ProtectedUdfRevealHelper.AddUdfValuesAsync(fields, _userDefinedFieldsService,
				_protectedReadService, DepartmentId, UdfEntityType.Unit, unitId.ToString(),
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId, isDeptAdmin, isGroupAdmin);

			if (resolved != null && resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			return Json(new { success = true, fields });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_Update)]
		public async Task<IActionResult> EditUnit(NewUnitView model, IFormCollection form, CancellationToken cancellationToken)
		{
			model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);
			model.Stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);

			if (!await _authorizationService.CanUserModifyUnitAsync(UserId, model.Unit.UnitId))
				return Unauthorized();

			model.VehicleSize ??= new VehicleSizeInput();
			model.VehicleSize.TypeDefaults = VehicleSizeInput.DefaultsFor(model.Types);
			model.VehicleSize.AddErrorsTo(ModelState);
			model.TravelMode ??= new TravelModeInput { Metric = true };
			model.TravelMode.TypeDefaults = TravelModeInput.DefaultsFor(model.Types);
			model.TravelMode.AddErrorsTo(ModelState);

			var unitCheck = await _unitsService.GetUnitByNameDepartmentIdAsync(DepartmentId, model.Unit.Name);
			if (unitCheck != null && unitCheck.UnitId != model.Unit.UnitId)
				ModelState.AddModelError("Name", TextWithTerms("Msg.Units.NameExists"));

			var unitRoleNames = (from object key in form.Keys where key.ToString().StartsWith("unitRole_") select form[key.ToString()]).ToList();

			var query = unitRoleNames.GroupBy(x => x)
									  .Where(g => g.Count() > 1)
									  .Select(y => new { Element = y.Key, Counter = y.Count() })
									  .ToList();

			if (query.Any(x => x.Counter > 1))
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Units.RoleNamesUnique"));

			//if (!model.Unit.StationGroupId.HasValue || model.Unit.StationGroupId.Value == 0)
			//	ModelState.AddModelError("", "You must select a Station Group to assign this unit to.");

			// The stored row, not the posted one: it must belong to this department before any posted value is applied.
			var unit = await _unitsService.GetUnitByIdAsync(model.Unit.UnitId);

			if (unit == null || unit.DepartmentId != DepartmentId)
				return Unauthorized();

			if (model.Unit.StationGroupId.HasValue && model.Unit.StationGroupId.Value != 0 && !await IsDepartmentGroupAsync(model.Unit.StationGroupId))
				return Unauthorized();

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Type = AuditLogTypes.UnitChanged;
			auditEvent.Before = unit.CloneJsonToString();
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";

			unit.Name = model.Unit.Name;
			unit.Type = model.Unit.Type;

			if (model.Unit.StationGroupId.HasValue && model.Unit.StationGroupId.Value != 0)
				unit.StationGroupId = model.Unit.StationGroupId;
			else
				unit.StationGroupId = null;

			// Legacy forms and scripted posts without the size section leave the stored limits alone.
			if (Request.HasFormContentType && Request.Form.ContainsKey("VehicleSize.Metric"))
				model.VehicleSize.ApplyTo(unit);

			// Likewise the travel mode section (M0314).
			if (Request.HasFormContentType && Request.Form.ContainsKey("TravelMode.Mode"))
				model.TravelMode.ApplyTo(unit);

			if (ModelState.IsValid)
			{
				await _unitsService.SaveUnitAsync(unit, cancellationToken);

				var roles = ParseUnitRolesFromForm(form, unit.UnitId);

				if (roles.Count > 0)
					await _unitsService.SetRolesForUnitAsync(unit.UnitId, roles, cancellationToken);
				else
					await _unitsService.ClearRolesForUnitAsync(unit.UnitId, cancellationToken);

				// Detect whether the UDF section was included in this POST via the hidden "_exists" sentinel
				// keys emitted by UdfRenderingService. Using the sentinel rather than value-keys alone ensures
				// we still call SaveFieldValuesForEntityAsync even when every visible field was cleared to an
				// empty string (so the service can delete existing/stale values).
				bool udfSectionWasPosted = form.Keys.Any(k => k.StartsWith("udf_") && k.EndsWith("_exists"));

				if (udfSectionWasPosted)
				{
					var udfValues = form.Keys
						.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
						.Select(k => new UdfFieldValue
						{
							UdfFieldId = k.Substring(4),
							Value = form[k]
						}).ToList();

					bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
					bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
					var udfValidationErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Unit, unit.UnitId.ToString(), udfValues, UserId, isDeptAdmin, isGroupAdmin, cancellationToken);

					if (udfValidationErrors != null && udfValidationErrors.Count > 0)
					{
						foreach (var kvp in udfValidationErrors)
						{
							foreach (var errorMessage in kvp.Value)
								ModelState.AddModelError(kvp.Key, errorMessage);
						}
					}
				}

				if (!ModelState.IsValid)
				{
					// UDF validation failed — re-display the form with errors.
					model.Unit = await _unitsService.GetUnitByIdAsync(model.Unit.UnitId);
					model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

					var groupsOnUdfError = new List<DepartmentGroup>();
					groupsOnUdfError.Add(new DepartmentGroup { Name = ScreenTexts.Get("Msg.Units.NoStation") });
					groupsOnUdfError.AddRange(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId));
					model.Stations = groupsOnUdfError;

					model.UnitRoles = await _unitsService.GetRolesForUnitAsync(model.Unit.UnitId);

					var udfDefinitionOnError = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
					if (udfDefinitionOnError != null)
					{
						bool isDeptAdminOnError = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
						bool isGroupAdminOnError = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
						var udfFieldsOnError = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdminOnError, isGroupAdminOnError);
						var submittedUdfValues = form.Keys
							.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
							.Select(k => new UdfFieldValue
							{
								UdfFieldId = k.Substring(4),
								Value = form[k]
							}).ToList();
						model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinitionOnError, udfFieldsOnError, submittedUdfValues);
					}

					return View(model);
				}

				auditEvent.After = unit.CloneJsonToString();
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				return RedirectToAction("Index");
			}

			model.Unit = await _unitsService.GetUnitByIdAsync(model.Unit.UnitId);

			model.Types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

			var groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup
			{
				Name = ScreenTexts.Get("Msg.Units.NoStation")
			});
			groups.AddRange(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId));
			model.Stations = groups;

			model.UnitRoles = await _unitsService.GetRolesForUnitAsync(model.Unit.UnitId);

			var udfDefinitionEdit = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit);
			if (udfDefinitionEdit != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFieldsEdit = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Unit, isDeptAdmin, isGroupAdmin);
				var udfValuesEdit = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Unit, model.Unit.UnitId.ToString());
				var visibleFieldIds = udfFieldsEdit.Select(f => f.UdfFieldId).ToHashSet();
				var filteredValues = (udfValuesEdit ?? new List<UdfFieldValue>()).Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinitionEdit, udfFieldsEdit, filteredValues);
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> SetUnitState(int unitId, int stateType, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (unit != null)
			{
				await _unitsService.SetUnitStateAsync(unit.UnitId, stateType, DepartmentId, cancellationToken);
			}

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> SetUnitStateWithDest(int unitId, int stateType, int type, int destination, string note, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (unit != null)
			{
				var state = new UnitState();
				state.UnitId = unit.UnitId;
				state.LocalTimestamp = DateTimeHelpers.GetLocalDateTime(DateTime.UtcNow, department.TimeZone);
				state.State = stateType;
				state.Timestamp = DateTime.UtcNow;

				if (destination > 0)
				{
					if (!await IsValidDestinationAsync(destination, type))
						return BadRequest();

					state.DestinationId = destination;
					state.DestinationType = type;
				}

				if (!String.IsNullOrWhiteSpace(note))
					state.Note = HttpUtility.UrlDecode(note);

				try
				{
					var savedState = await _unitsService.SetUnitStateAsync(state, DepartmentId, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> SetUnitStateForMultiple(string unitIds, int stateType, int type, int destination, string note, CancellationToken cancellationToken)
		{
			if (!String.IsNullOrWhiteSpace(unitIds) && unitIds.Split(char.Parse("|")).Any())
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

				foreach (var unitId in unitIds.Split(char.Parse("|")))
				{
					var unit = await _unitsService.GetUnitByIdAsync(int.Parse(unitId));

					if (!await _authorizationService.CanUserViewUnitAsync(UserId, unit.UnitId))
						return Unauthorized();


					var state = new UnitState();
					state.UnitId = int.Parse(unitId);
					state.LocalTimestamp = DateTimeHelpers.GetLocalDateTime(DateTime.UtcNow, department.TimeZone);
					state.State = stateType;
					state.Timestamp = DateTime.UtcNow;

					if (destination > 0)
					{
						if (!await IsValidDestinationAsync(destination, type))
							return BadRequest();

						state.DestinationId = destination;
						state.DestinationType = type;
					}

					if (!String.IsNullOrWhiteSpace(note))
						state.Note = HttpUtility.UrlDecode(note);

					try
					{
						var savedState = await _unitsService.SetUnitStateAsync(state, DepartmentId, cancellationToken);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> SetUnitStateWithDestForMultiple(string unitIds, int stateType, int type, int destination, CancellationToken cancellationToken)
		{
			if (!String.IsNullOrWhiteSpace(unitIds) && unitIds.Split(char.Parse("|")).Any())
			{
				foreach (var unitId in unitIds.Split(char.Parse("|")))
				{
					var unit = await _unitsService.GetUnitByIdAsync(int.Parse(unitId));

					if (!await _authorizationService.CanUserViewUnitAsync(UserId, unit.UnitId))
						return Unauthorized();

					var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

					var state = new UnitState();
					state.UnitId = unit.UnitId;
					state.LocalTimestamp = DateTimeHelpers.GetLocalDateTime(DateTime.UtcNow, department.TimeZone);
					state.State = stateType;
					state.Timestamp = DateTime.UtcNow;
					state.DestinationId = destination;
					state.DestinationType = type;

					if (!await IsValidDestinationAsync(destination, type))
						return BadRequest();

					try
					{
						var savedState = await _unitsService.SetUnitStateAsync(state, DepartmentId, cancellationToken);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_Delete)]
		public async Task<IActionResult> DeleteUnit(int unitId, CancellationToken cancellationToken)
		{
			// Also false for an already-deleted unit.
			if (!await _authorizationService.CanUserModifyUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Type = AuditLogTypes.UnitRemoved;
			auditEvent.Before = unit.CloneJsonToString();
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";

			// Soft delete: the unit leaves every current list but its calls, states and logs keep resolving it.
			await _unitsService.DeleteUnitAsync(unitId, UserId, cancellationToken);
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.UnitLog_Create)]
		public async Task<IActionResult> AddLog(int unitId)
		{
			// After Records activation no legacy UnitLog is created (RMS plan section 4.1); the service boundary denies too.
			if (await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
				return RedirectToAction("ViewLogs", new { unitId });

			var model = new AddLogView();
			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (unit == null)
				return Unauthorized();

			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			model.Log = new UnitLog();
			model.Log.Timestamp = DateTime.UtcNow;
			model.Log.UnitId = unit.UnitId;
			model.UnitName = unit.Name;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.UnitLog_Create)]
		public async Task<IActionResult> AddLog(AddLogView model, CancellationToken cancellationToken)
		{
			if (await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
				return RedirectToAction("ViewLogs", new { unitId = model.Log.UnitId });

			if (!await _authorizationService.CanUserViewUnitAsync(UserId, model.Log.UnitId))
				return Unauthorized();

			if (ModelState.IsValid)
			{
				// Always a new log: a posted id would make the save update that row, whichever unit owns it.
				model.Log.UnitLogId = 0;
				model.Log.Narrative = System.Net.WebUtility.HtmlDecode(model.Log.Narrative);
				await _unitsService.SaveUnitLogAsync(model.Log, cancellationToken);

				return RedirectToAction("Index");
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.UnitLog_View)]
		public async Task<IActionResult> ViewLogs(int unitId)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var model = new ViewLogsView();
			model.Unit = await _unitsService.GetUnitByIdAsync(unitId);
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			if (model.Unit == null)
				return Unauthorized();

			model.Logs = await _unitsService.GetLogsForUnitAsync(model.Unit.UnitId);
			model.LegacyReadOnly = await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId);

			// ADP (catalog v9): server-rendered pages render narratives as REDACTED; the reveal is
			// client-side (step-up modal then RevealUnitLogs).
			var protectedRead = await _protectedReadService.ResolveUnitLogsForReadAsync(DepartmentId,
				model.Logs, null, UserId);
			model.IsProtectedLogs = protectedRead.IsProtected;

			return View(model);
		}

		/// <summary>
		/// The unit's position and the positions of the members seated in its active roles, live. The page only hosts
		/// rg-unit-map; the positions come from v4 Mapping/GetUnitMapData, which applies the location visibility matrix.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> ViewMap(int unitId)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);

			if (unit == null || unit.IsDeleted)
				return RedirectToAction("Index");

			return View(new UnitMapView { Unit = unit });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> ViewEvents(int unitId)
		{
			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var model = new ViewLogsView();
			model.Unit = await _unitsService.GetUnitByIdAsync(unitId);
			model.OSMKey = Config.MappingConfig.OSMKey;
			var address = await _departmentSettingsService.GetBigBoardCenterAddressDepartmentAsync(DepartmentId);
			var gpsCoordinates = await _departmentSettingsService.GetBigBoardCenterGpsCoordinatesDepartmentAsync(DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			double? centerLat = null;
			double? centerLon = null;

			if (!String.IsNullOrWhiteSpace(gpsCoordinates))
			{
				string[] coordinates = gpsCoordinates.Split(char.Parse(","));

				if (coordinates.Count() == 2)
				{
					double newLat;
					double newLon;
					if (double.TryParse(coordinates[0], out newLat) && double.TryParse(coordinates[1], out newLon))
					{
						centerLat = newLat;
						centerLon = newLon;
					}
				}
			}

			if (!centerLat.HasValue && !centerLon.HasValue && address != null)
			{
				string coordinates = await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3}", address.Address1,
					address.City, address.State, address.PostalCode));

				if (!String.IsNullOrEmpty(coordinates))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coordinates.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						centerLat = newLat;
						centerLon = newLon;
					}
				}
			}

			if (!centerLat.HasValue && !centerLon.HasValue && department.Address != null)
			{
				string coordinates = await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3}", department.Address.Address1,
					department.Address.City,
					department.Address.State,
					department.Address.PostalCode));

				if (!String.IsNullOrEmpty(coordinates))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coordinates.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						centerLat = newLat;
						centerLon = newLon;
					}
				}
			}

			if (!centerLat.HasValue || !centerLon.HasValue)
			{
				centerLat = 39.14086268299356;
				centerLon = -119.7583809782715;
			}

			model.CenterLat = centerLat.Value;
			model.CenterLon = centerLon.Value;

			return View(model);
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Unit_Update)]
		public async Task<IActionResult> GenerateReport(IFormCollection form)
		{
			var eventIds = new List<int>();
			foreach (var key in form.Keys)
			{
				if (key.ToString().StartsWith("selectEvent_"))
				{
					var suffix = key.ToString().Replace("selectEvent_", "");
					if (int.TryParse(suffix, out var eventId))
						eventIds.Add(eventId);
				}
			}

			var model = new UnitEventsReportView();
			model.Rows = new List<UnitEventJson>();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			var activeCalls = await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId);
			var pois = await _mappingService.GetPOIsForDepartmentAsync(DepartmentId);
			model.RunOn = DateTime.UtcNow.TimeConverter(model.Department);

			// Only this department's unit states, and only for units the member may view.
			var eventRecords = new List<UnitState>();
			foreach (var eventId in eventIds)
			{
				var eventRecord = await _unitsService.GetUnitStateByIdAsync(eventId);

				if (eventRecord?.Unit == null || eventRecord.Unit.DepartmentId != DepartmentId)
					continue;

				if (!await _authorizationService.CanUserViewUnitAsync(UserId, eventRecord.UnitId))
					continue;

				eventRecords.Add(eventRecord);
			}

			var calls = await ReferencedCallsHelper.AddReferencedCallsAsync(_callsService, DepartmentId, activeCalls, eventRecords
				.Where(x => x.DestinationId.HasValue && (!x.DestinationType.HasValue || x.DestinationType == (int)DestinationEntityTypes.Call))
				.Select(x => x.DestinationId.Value));

			// Security > See Unit Locations, the rule the map applies: coordinates only for units the member may locate.
			var locatableUnitIds = await GetLocatableUnitIdsAsync(eventRecords.Select(x => x.UnitId));

			foreach (var eventRecord in eventRecords)
			{
				var eventJson = new UnitEventJson();

				eventJson.UnitName = eventRecord.Unit.Name;
				var customState = await _customStateService.GetCustomUnitStateAsync(eventRecord);
				// Custom statuses store their detail id, which has no UnitStateTypes description.
				eventJson.State = customState?.DisplayText() ?? BuiltInNames.Translate(StringHelpers.GetDescription((UnitStateTypes)eventRecord.State));
				eventJson.Timestamp = eventRecord.Timestamp.TimeConverterToString(model.Department).ToString();
				eventJson.Note = eventRecord.Note;
				var destination = DestinationResolutionHelper.Resolve(eventRecord.DestinationId, eventRecord.DestinationType, customState?.DetailType, calls, stations, pois, _localizer);
				eventJson.DestinationName = destination.Name;

				if (eventRecord.LocalTimestamp.HasValue)
					eventJson.LocalTimestamp = eventRecord.LocalTimestamp.Value.ToString();

				if (locatableUnitIds.Contains(eventRecord.UnitId))
				{
					if (eventRecord.Latitude.HasValue)
						eventJson.Latitude = eventRecord.Latitude.Value.ToString();

					if (eventRecord.Longitude.HasValue)
						eventJson.Longitude = eventRecord.Longitude.Value.ToString();
				}

				model.Rows.Add(eventJson);
			}

			return View("~/Areas/User/Views/Reports/UnitEventsReport.cshtml", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Unit_Update)]
		public async Task<IActionResult> ClearAllUnitEvents(ViewLogsView model, CancellationToken cancellationToken)
		{
			// The same rule as editing the unit: a unit of this department, and a department admin.
			if (model?.Unit == null || !await _authorizationService.CanUserModifyUnitAsync(UserId, model.Unit.UnitId))
				return Unauthorized();

			if (model.ConfirmClearAll)
				await _unitsService.DeleteStatesForUnitAsync(model.Unit.UnitId, cancellationToken);

			return RedirectToAction("ViewEvents", new { unitId = model.Unit.UnitId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitEvents(int unitId)
		{
			var unitEvents = new List<UnitEventJson>();

			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var events = await _unitsService.GetAllStatesForUnitAsync(unitId);
			var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			var activeCalls = await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId);
			var pois = await _mappingService.GetPOIsForDepartmentAsync(DepartmentId);

			// Security > See Unit Locations, the rule the map applies: the position fields only for a unit the member may locate.
			var canSeeLocation = await _authorizationService.CanUserViewUnitLocationViaMatrixAsync(unitId, UserId, DepartmentId);

			foreach (var e in events)
			{
				var unitEvent = new UnitEventJson();
				unitEvent.EventId = e.UnitStateId;
				unitEvent.UnitId = e.UnitId;
				unitEvent.UnitName = e.Unit.Name;

				var customState = await _customStateService.GetCustomUnitStateAsync(e);

				unitEvent.State = customState?.DisplayText();
				unitEvent.Timestamp = e.Timestamp.TimeConverterToString(department);
				unitEvent.Note = e.Note;

				var destination = DestinationResolutionHelper.Resolve(e.DestinationId, e.DestinationType, customState?.DetailType, activeCalls, stations, pois, _localizer);
				unitEvent.DestinationName = destination.Name;


				if (e.LocalTimestamp.HasValue)
					unitEvent.LocalTimestamp = e.LocalTimestamp.Value.ToString();

				if (canSeeLocation)
				{
					if (e.Latitude.HasValue)
						unitEvent.Latitude = e.Latitude.Value.ToString();

					if (e.Longitude.HasValue)
						unitEvent.Longitude = e.Longitude.Value.ToString();

					if (e.Accuracy.HasValue)
						unitEvent.Accuracy = e.Accuracy.Value.ToString();

					if (e.Altitude.HasValue)
						unitEvent.Altitude = e.Altitude.Value.ToString();

					if (e.AltitudeAccuracy.HasValue)
						unitEvent.AltitudeAccuracy = e.AltitudeAccuracy.Value.ToString();

					if (e.Speed.HasValue)
						unitEvent.Speed = e.Speed.Value.ToString();

					if (e.Heading.HasValue)
						unitEvent.Heading = e.Heading.Value.ToString();
				}

				unitEvents.Add(unitEvent);
			}

			return Json(unitEvents);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public PartialViewResult SmallUnitsGrid()
		{
			return PartialView("_SmallUnitsGridPartial");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetUnits()
		{
			var units = new List<UnitJson>();
			var savedUnits = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);

			foreach (var unit in savedUnits)
			{
				// Security > View Units, the same filter the units list applies.
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				var unitJson = new UnitJson();
				unitJson.UnitId = unit.UnitId;
				unitJson.Name = unit.Name;
				unitJson.Type = unit.Type;

				if (unit.StationGroup != null)
					unitJson.Station = unit.StationGroup.Name;

				units.Add(unitJson);
			}

			return Json(units);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetUnitsForGroup(int groupId)
		{
			var units = new List<UnitJson>();
			var group = await _departmentGroupsService.GetGroupByIdAsync(groupId);

			if (group == null || group.DepartmentId != DepartmentId)
				return Unauthorized();

			var savedUnits = await _unitsService.GetAllUnitsForGroupAsync(groupId);

			foreach (var unit in savedUnits)
			{
				// Security > View Units, the same filter the units list applies.
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				var unitJson = new UnitJson();
				unitJson.UnitId = unit.UnitId;
				unitJson.Name = unit.Name;
				unitJson.Type = unit.Type;

				if (unit.StationGroup != null)
					unitJson.Station = unit.StationGroup.Name;

				units.Add(unitJson);
			}

			return Json(units);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetUnitsAndRolesForGroup(int groupId)
		{
			var units = new List<UnitJson>();
			var group = await _departmentGroupsService.GetGroupByIdAsync(groupId);

			if (group == null || group.DepartmentId != DepartmentId)
				return Unauthorized();

			var savedUnits = await _unitsService.GetAllUnitsForGroupAsync(groupId);

			foreach (var unit in savedUnits)
			{
				// Security > View Units, the same filter the units list applies.
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				var unitJson = new UnitJson();
				unitJson.UnitId = unit.UnitId;
				unitJson.Name = unit.Name;
				unitJson.Type = unit.Type;
				unitJson.GroupId = unit.StationGroupId.GetValueOrDefault();

				if (unit.StationGroup != null)
					unitJson.Station = unit.StationGroup.Name;

				var unitRoles = await _unitsService.GetRolesForUnitAsync(unit.UnitId);

				if (unitRoles != null && unitRoles.Any())
				{
					unitJson.Roles = new List<WebCore.Areas.User.Models.Units.UnitRoleJson>();

					foreach (var unitRole in unitRoles)
					{
						var role = new WebCore.Areas.User.Models.Units.UnitRoleJson();
						role.UnitId = unitRole.UnitId;
						role.UnitRoleId = unitRole.UnitRoleId;
						role.Name = unitRole.Name;

						unitJson.Roles.Add(role);
					}
				}

				units.Add(unitJson);
			}

			return Json(units);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitTypes()
		{
			var unitTypes = new List<UnitTypeJson>();
			var types = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

			foreach (var type in types)
			{
				var unitType = new UnitTypeJson();
				unitType.Id = type.UnitTypeId;
				unitType.Name = type.Type;

				unitTypes.Add(unitType);
			}

			return Json(unitTypes);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetUnitsList()
		{
			List<UnitForListJson> unitsJson = new List<UnitForListJson>();

			var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			var states = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			foreach (var unit in units)
			{
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				var unitJson = new UnitForListJson();
				unitJson.Name = unit.Name;
				unitJson.Type = unit.Type;
				unitJson.UnitId = unit.UnitId;
				unitJson.TypeIconUrl = TypeIconHtml.UrlForTypeName(unitTypes, unit.Type);

				if (unit.StationGroupId.HasValue)
				{
					var group = groups.FirstOrDefault(x => x.DepartmentGroupId == unit.StationGroupId.Value);

					if (group != null)
						unitJson.Station = group.Name;
				}

				var state = states.FirstOrDefault(x => x.UnitId == unit.UnitId);

				if (state != null)
				{
					var customState = await CustomStatesHelper.GetCustomUnitState(state);

					if (customState != null)
					{
						unitJson.StateId = state.State;
						unitJson.State = customState.DisplayText();
						unitJson.StateColor = customState.ButtonColor;
						unitJson.TextColor = customState.TextColor;
						unitJson.Timestamp = state.Timestamp.TimeConverterToString(department);
					}
					else
					{
						unitJson.StateId = state.State;
						unitJson.State = _localizer["Unknown"];
						unitJson.StateColor = "#d1dade";
						unitJson.TextColor = "#5E5E5E";
						unitJson.Timestamp = state.Timestamp.TimeConverterToString(department);
					}
				}

				unitsJson.Add(unitJson);
			}

			return Json(unitsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetUnitsForCallGrid(string callLat, string callLong)
		{
			List<UnitForListJson> unitsJson = new List<UnitForListJson>();

			var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
			var states = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

			foreach (var unit in units)
			{
				// Security > View Units, the same filter the units list applies.
				if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					continue;

				var unitJson = new UnitForListJson();
				unitJson.Name = unit.Name;
				unitJson.Type = unit.Type;
				unitJson.UnitId = unit.UnitId;
				unitJson.TypeIconUrl = TypeIconHtml.UrlForTypeName(unitTypes, unit.Type);
				// New Call and Update Call split the units into a tab per station; a unit whose station group no longer
				// exists counts as ungrouped.
				if (unit.StationGroup != null)
				{
					unitJson.Station = unit.StationGroup.Name;
					unitJson.StationGroupId = unit.StationGroup.DepartmentGroupId;
				}

				var state = states.FirstOrDefault(x => x.UnitId == unit.UnitId);

				if (state != null)
				{
					var customState = await CustomStatesHelper.GetCustomUnitState(state);

					unitJson.StateId = state.State;
					unitJson.State = customState?.DisplayText() ?? _localizer["Unknown"];
					unitJson.StateColor = customState?.ButtonColor ?? "#d1dade";
					unitJson.TextColor = customState?.TextColor ?? "#5E5E5E";
					unitJson.Timestamp = state.Timestamp.TimeConverterToString(department);


					// An ETA is a distance from the unit's position, so it needs See Unit Locations like the position itself.
					if (String.IsNullOrWhiteSpace(callLat) || String.IsNullOrWhiteSpace(callLong) ||
						!await _authorizationService.CanUserViewUnitLocationViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
						unitJson.Eta = ScreenTexts.Get("Msg.NotAvailable");
					else
					{
						var location = await _unitsService.GetLatestUnitLocationForDepartmentAsync(DepartmentId, state.UnitId);

						if (location != null)
						{
							var eta = await _geoService.GetEtaInSecondsAsync($"{location.Latitude},{location.Longitude}", String.Format("{0},{1}", callLat, callLong));

							if (eta > 0)
								unitJson.Eta = $"{Math.Round(eta / 60, MidpointRounding.AwayFromZero)}m";
							else
								unitJson.Eta = ScreenTexts.Get("Msg.NotAvailable");
						}
						else if (!String.IsNullOrWhiteSpace(state.GeoLocationData))
						{
							var eta = await _geoService.GetEtaInSecondsAsync(state.GeoLocationData, String.Format("{0},{1}", callLat, callLong));

							if (eta > 0)
								unitJson.Eta = $"{Math.Round(eta / 60, MidpointRounding.AwayFromZero)}m";
							else
								unitJson.Eta = ScreenTexts.Get("Msg.NotAvailable");
						}
						else
							unitJson.Eta = ScreenTexts.Get("Msg.NotAvailable");
					}
				}

				unitsJson.Add(unitJson);
			}

			return Json(unitsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitStatusHtmlForDropdown(int unitId)
		{
			string buttonHtml = string.Empty;

			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			var type = await _unitsService.GetUnitTypeByNameAsync(DepartmentId, unit.Type);
			CustomState customStates = null;
			List<CustomStateDetail> activeDetails = null;

			if (type != null && type.CustomStatesId.HasValue)
			{
				customStates = await _customStateService.GetCustomSateByIdAsync(type.CustomStatesId.Value);

				if (customStates != null)
				{
					activeDetails = customStates.GetActiveDetails();
				}
			}

			if (activeDetails == null)
				activeDetails = _customStateService.GetDefaultUnitStatuses();

			StringBuilder sb = new StringBuilder();

			foreach (var state in activeDetails.OrderBy(x => x.Order))
			{
				sb.Append($"<option value='{state.CustomStateDetailId}'>{HttpUtility.HtmlEncode(state.DisplayText())}</option>");
			}

			buttonHtml = sb.ToString();


			return Content(buttonHtml);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitStatusHtmlForDropdownByStateId(int customStateId)
		{
			string buttonHtml = string.Empty;

			var activeDetails = await GetActiveUnitStatusDetailsAsync(customStateId);

			StringBuilder sb = new StringBuilder();

			foreach (var state in activeDetails.OrderBy(x => x.Order))
			{
				sb.Append($"<option value='{state.CustomStateDetailId}'>{HttpUtility.HtmlEncode(state.DisplayText())}</option>");
			}

			buttonHtml = sb.ToString();


			return Content(buttonHtml);
		}

		/// <summary>
		/// The Set Status modal's destination options for a status. With <paramref name="unitId"/> (one unit) and the department's
		/// destination suggestions on (setting 127), the destinations come first ranked for that unit by the destination rules (its
		/// type, its travel, and its working call's type and priority), the suggested one and what each lacks named; for a transport
		/// status the unit's current transport destination, else its working call's destination, else (Suggest and fill) the
		/// suggestion is pre-selected. Without a unit, or with suggestions off, the list is grouped by type alphabetically.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitStatusDestinationHtmlForDropdown(int customStateId, int customStatusDetailId, int? unitId = null,
			CancellationToken cancellationToken = default)
		{
			var activeDetails = await GetActiveUnitStatusDetailsAsync(customStateId);
			var state = activeDetails.FirstOrDefault(x => x.CustomStateDetailId == customStatusDetailId);
			var activeCalls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId));
			var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			var destinationPois = await _mappingService.GetDestinationPOIsForDepartmentAsync(DepartmentId);
			var sb = new StringBuilder();

			sb.Append($"<option value=''>{HttpUtility.HtmlEncode(_localizer["None"].Value)}</option>");

			if (state != null)
			{
				var ranking = state.DetailType.SupportsPois()
					? await RankDestinationsForUnitAsync(unitId, state, activeDetails, activeCalls, destinationPois, cancellationToken)
					: null;

				AppendDestinationOptions(sb, state, activeCalls, stations, destinationPois, _localizer["Calls"].Value, _localizer["Call"].Value, ranking);
			}

			return Content(sb.ToString());
		}

		/// <summary>The modal's destinations for one unit: those ranked by the destination rules, and the one to pre-select.</summary>
		private sealed class UnitDestinationRanking
		{
			public string GroupLabel { get; set; }

			/// <summary>Ranked best first: the POI and its option text.</summary>
			public List<KeyValuePair<Poi, string>> Options { get; } = new List<KeyValuePair<Poi, string>>();

			public int? SelectedPoiId { get; set; }

			public bool IsRanked(int poiId) => Options.Any(x => x.Key.PoiId == poiId);
		}

		/// <summary>How old a unit's position may be to be the origin of its destination ranking; older, the working call's location is used.</summary>
		private static readonly TimeSpan UnitPositionFreshFor = TimeSpan.FromMinutes(30);

		/// <summary>The suggestion lookup's budget, so a slow routing provider never holds the modal; past it the list is unranked.</summary>
		private static readonly TimeSpan DestinationRankingBudget = TimeSpan.FromSeconds(8);

		private string DestinationRulesText(string key, string fallback)
		{
			var value = _destinationRulesLocalizer?[key];
			return value == null || value.ResourceNotFound || String.IsNullOrWhiteSpace(value.Value) ? fallback : value.Value;
		}

		/// <summary>
		/// Null (today's list) for no unit, a unit the member cannot see or of another department, suggestions off, or a failed or
		/// slow lookup. The working call is the unit's (its current status's call while open, else the open call it is dispatched to),
		/// and only when it is one the member can see; its type and priority choose the rules.
		/// </summary>
		private async Task<UnitDestinationRanking> RankDestinationsForUnitAsync(int? unitId, CustomStateDetail state, List<CustomStateDetail> activeDetails,
			List<Call> activeCalls, List<Poi> destinationPois, CancellationToken cancellationToken)
		{
			if (!unitId.HasValue || unitId.Value <= 0 || _nearestDestinationService == null || destinationPois == null || destinationPois.Count == 0)
				return null;

			try
			{
				var config = await _departmentSettingsService.GetDestinationSuggestionConfigAsync(DepartmentId) ?? new DestinationSuggestionConfig();
				var mode = config.GetMode();
				if (mode == DestinationSuggestionModes.Off)
					return null;

				var unit = await _unitsService.GetUnitByIdAsync(unitId.Value);
				if (unit == null || unit.DepartmentId != DepartmentId || unit.IsDeleted ||
				    !await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
					return null;

				var lastState = await _unitsService.GetLastUnitStateByUnitIdAsync(unit.UnitId);
				if (lastState != null && lastState.UnitId != unit.UnitId)
					lastState = null;

				Call workingCall = null;
				if (_callStatusAttributionService != null)
				{
					var workingCallId = await _callStatusAttributionService.GetWorkingCallIdForUnitAsync(DepartmentId, unit.UnitId, lastState);
					if (workingCallId.HasValue)
						workingCall = (activeCalls ?? new List<Call>()).FirstOrDefault(x => x != null && x.CallId == workingCallId.Value && x.DepartmentId == DepartmentId);
				}

				var ranking = new UnitDestinationRanking { GroupLabel = DestinationRulesText("BestForUnit", "Best for this unit") };
				var poisById = destinationPois.Where(x => x != null).GroupBy(x => x.PoiId).ToDictionary(x => x.Key, x => x.First());

				DestinationSuggestions suggestions = null;
				var origin = await DestinationOriginForUnitAsync(unit, lastState, workingCall);
				if (origin.HasValue)
				{
					using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
					{
						budget.CancelAfter(DestinationRankingBudget);
						suggestions = await _nearestDestinationService.SuggestDestinationsAsync(new DestinationSuggestionRequest
						{
							DepartmentId = DepartmentId,
							Latitude = origin.Value.Latitude,
							Longitude = origin.Value.Longitude,
							CallTypeId = workingCall?.CallTypeId,
							CallType = workingCall?.Type,
							CallPriority = workingCall?.Priority,
							UnitId = unit.UnitId,
							MaxResults = INearestDestinationService.MaximumResults
						}, budget.Token);
					}
				}

				if (suggestions != null && suggestions.Mode != DestinationSuggestionModes.Off)
				{
					var capabilityNames = (await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId) ?? new List<PoiCapability>())
						.Where(x => x != null && !String.IsNullOrWhiteSpace(x.PoiCapabilityId))
						.GroupBy(x => x.PoiCapabilityId, StringComparer.OrdinalIgnoreCase)
						.ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase);

					foreach (var destination in suggestions.Destinations ?? new List<NearestDestination>())
					{
						if (destination?.Poi == null || !poisById.TryGetValue(destination.Poi.PoiId, out var poi) || ranking.IsRanked(poi.PoiId))
							continue;

						var isSuggested = suggestions.SuggestedPoiId == poi.PoiId;
						ranking.Options.Add(new KeyValuePair<Poi, string>(poi, RankedOptionText(poi, destination, isSuggested, capabilityNames)));
					}
				}

				ranking.SelectedPoiId = PreselectedPoiId(state, activeDetails, lastState, workingCall, mode, suggestions?.SuggestedPoiId, poisById);

				return ranking.Options.Count > 0 || ranking.SelectedPoiId.HasValue ? ranking : null;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Ranking the status destinations of unit {unitId} failed; the list is shown unranked.");
				return null;
			}
		}

		/// <summary>
		/// What a transport status (Transporting, At Hospital) pre-selects, as the apps do (<see cref="TransportDestinationRules"/>): the
		/// POI the unit's current transport status already points at, else the working call's destination, else, only in Suggest and
		/// fill, the suggested destination. Other statuses pre-select nothing. Only a POI in the list is pre-selected.
		/// </summary>
		private static int? PreselectedPoiId(CustomStateDetail state, List<CustomStateDetail> activeDetails, UnitState lastState, Call workingCall,
			DestinationSuggestionModes mode, int? suggestedPoiId, Dictionary<int, Poi> poisById)
		{
			if (state == null || !TransportDestinationRules.IsTransportBaseType(state.BaseType))
				return null;

			var lastDetail = lastState == null ? null : (activeDetails ?? new List<CustomStateDetail>()).FirstOrDefault(x => x.CustomStateDetailId == lastState.State);
			if (lastDetail != null && TransportDestinationRules.IsTransportBaseType(lastDetail.BaseType) &&
			    lastState.DestinationType == (int)DestinationEntityTypes.Poi && lastState.DestinationId.HasValue && poisById.ContainsKey(lastState.DestinationId.Value))
				return lastState.DestinationId.Value;

			var assigned = TransportDestinationRules.AssignedDestinationPoiId(workingCall);
			if (assigned.HasValue && poisById.ContainsKey(assigned.Value))
				return assigned.Value;

			if (mode == DestinationSuggestionModes.SuggestAndFill && suggestedPoiId.HasValue && poisById.ContainsKey(suggestedPoiId.Value))
				return suggestedPoiId.Value;

			return null;
		}

		/// <summary>
		/// Where the ranking starts: the unit's position when the member may see it and it is recent, else the working call's location.
		/// </summary>
		private async Task<(double Latitude, double Longitude)?> DestinationOriginForUnitAsync(Unit unit, UnitState lastState, Call workingCall)
		{
			var freshSince = DateTime.UtcNow - UnitPositionFreshFor;

			if (await _authorizationService.CanUserViewUnitLocationViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
			{
				var location = await _unitsService.GetLatestUnitLocationForDepartmentAsync(DepartmentId, unit.UnitId);
				if (location != null && location.Timestamp >= freshSince && CallLocations.IsValidPoint((double)location.Latitude, (double)location.Longitude))
					return ((double)location.Latitude, (double)location.Longitude);

				if (lastState != null && lastState.Timestamp >= freshSince && lastState.Latitude.HasValue && lastState.Longitude.HasValue &&
				    CallLocations.IsValidPoint((double)lastState.Latitude.Value, (double)lastState.Longitude.Value))
					return ((double)lastState.Latitude.Value, (double)lastState.Longitude.Value);
			}

			if (workingCall != null && Resgrid.Services.DestinationAutoFillService.TryReadPoint(workingCall.GeoLocationData, out var latitude, out var longitude))
				return (latitude, longitude);

			return null;
		}

		/// <summary>"Name (Suggested · 12 min)", "Name (Missing: Helipad · Diversion)": why a destination ranks where it does.</summary>
		private string RankedOptionText(Poi poi, NearestDestination destination, bool isSuggested, Dictionary<string, string> capabilityNames)
		{
			var parts = new List<string>();

			if (isSuggested)
				parts.Add(DestinationRulesText("SuggestedBadge", "Suggested"));

			if (destination.MissingCapabilityIds != null && destination.MissingCapabilityIds.Count > 0)
			{
				var missing = destination.MissingCapabilityIds.Select(id => id != null && capabilityNames.TryGetValue(id, out var name) ? name : id);
				parts.Add(String.Format(DestinationRulesText("MissingCapabilities", "Missing: {0}"), String.Join(", ", missing)));
			}

			if (destination.Status != PoiAvailabilityStatuses.Open)
				parts.Add(DestinationRulesText("Status" + destination.Status, destination.Status.ToString()));

			if (destination.TravelSeconds >= 0)
				parts.Add(String.Format(DestinationRulesText("MinutesShort", "{0} min"), Math.Max(1, (int)Math.Round(destination.TravelSeconds / 60))));

			var text = GetPoiDisplayText(poi);
			return parts.Count == 0 ? text : $"{text} ({String.Join(" · ", parts)})";
		}


		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitOptionsDropdown(int unitId)
		{
			string buttonHtml = string.Empty;

			if (!await _authorizationService.CanUserViewUnitAsync(UserId, unitId))
				return Unauthorized();

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			var type = await _unitsService.GetUnitTypeByNameAsync(DepartmentId, unit.Type);

			if (type != null && type.CustomStatesId.HasValue)
			{
				var customStates = await _customStateService.GetCustomSateByIdAsync(type.CustomStatesId.Value);
				var activeCalls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId));
				var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
				var destinationPois = await _mappingService.GetDestinationPOIsForDepartmentAsync(DepartmentId);
				var activeDetails = customStates.GetActiveDetails();

				buttonHtml = BuildUnitStateMenuHtml(unitId.ToString(CultureInfo.InvariantCulture), unitId, null, "SetUnitState", "SetUnitStateWithDest", activeDetails, activeCalls, stations, destinationPois);
			}

			if (String.IsNullOrWhiteSpace(buttonHtml))
			{
				buttonHtml = BuildStandardUnitStateMenuHtml(unitId, "SetUnitState", unitId, null);
			}

			return Content(buttonHtml);
		}

		/// <summary>The built-in unit statuses, for a unit (or unit type) without its own status set.</summary>
		private string BuildStandardUnitStateMenuHtml(int cssKey, string actionName, int? unitId, IReadOnlyCollection<int> unitIds)
		{
			var statuses = new (UnitStateTypes State, string Text)[]
			{
				(UnitStateTypes.Available, _localizer["Available"]),
				(UnitStateTypes.Committed, _localizer["Committed"]),
				(UnitStateTypes.Delayed, _localizer["Delayed"]),
				(UnitStateTypes.OutOfService, ScreenTexts.Get("Msg.Status.OutOfService")),
				(UnitStateTypes.Unavailable, _localizer["Unavailable"])
			};

			var sb = new StringBuilder();
			sb.Append($"<ul class='dropdown-menu unitStateList_{cssKey}'>");
			foreach (var status in statuses)
				sb.Append($"<li><a href='#' data-post-url='{BuildUnitStateHref(actionName, unitId, unitIds, (int)status.State)}'>{HttpUtility.HtmlEncode(status.Text)}</a></li>");
			sb.Append("</ul>");

			return sb.ToString();
		}

		/// <summary>A <see cref="ScreenTexts"/> string in the member's language with the department's own words for renamed terms.</summary>
		private string TextWithTerms(string key)
		{
			var text = ScreenTexts.Get(key);
			var terms = DepartmentTerminology.CurrentSubstitution(HttpContext);
			return terms == null || terms.IsEmpty ? text : terms.Apply(text, match => DepartmentTermScopes.Applies(null, null, match));
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]
		public async Task<IActionResult> GetUnitOptionsDropdownForStates(int stateId, string units)
		{
			string buttonHtml = string.Empty;
			var targetUnitIds = ParseUnitIds(units);

			// The id comes from the page: only this department's own unit set is read; anything else gets the standard menu.
			var customStates = await _customStateService.GetActiveCustomStateForDepartmentAsync(DepartmentId, stateId, CustomStateTypes.Unit);
			if (customStates != null)
			{
				var activeDetails = customStates.GetActiveDetails();

				if (activeDetails.Any())
				{
					var activeCalls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId));
					var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
					var destinationPois = await _mappingService.GetDestinationPOIsForDepartmentAsync(DepartmentId);

					buttonHtml = BuildUnitStateMenuHtml(stateId.ToString(CultureInfo.InvariantCulture), null, targetUnitIds, "SetUnitStateForMultiple", "SetUnitStateWithDestForMultiple", activeDetails, activeCalls, stations, destinationPois);
				}
			}

			if (String.IsNullOrWhiteSpace(buttonHtml))
			{
				buttonHtml = BuildStandardUnitStateMenuHtml(stateId, "SetUnitStateForMultiple", null, targetUnitIds);
			}

			return Content(buttonHtml);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetPersonnelForUnitStaffingJson(string search)
		{
			List<PersonGroupRolesJson> personsJson = new List<PersonGroupRolesJson>();

			var users = await _usersService.GetUserGroupAndRolesByDepartmentIdInLimitAsync(DepartmentId, false, false, false);
			var activeRoles = await _unitsService.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId);

			foreach (var user in users)
			{
				var personJson = new PersonGroupRolesJson();
				personJson.UserId = user.UserId;
				personJson.Name = user.Name;
				personJson.GroupName = user.DepartmentGroupName;
				personJson.Roles = user.RoleNames;

				if (String.IsNullOrWhiteSpace(search) || user.Name.ToLower().Contains(search.ToLower()))
				{
					personsJson.Add(personJson);
				}
			}

			return Json(personsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Unit_View)]

		public async Task<IActionResult> GetActivePersonnelForUnitStaffingRoleJson(string unitId, string activeRole)
		{
			List<PersonGroupRolesJson> personsJson = new List<PersonGroupRolesJson>();

			var users = await _usersService.GetUserGroupAndRolesByDepartmentIdInLimitAsync(DepartmentId, false, false, false);
			var activeRoles = await _unitsService.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId);

			var role = activeRoles.FirstOrDefault(x => x.UnitId == int.Parse(unitId) && x.Role == activeRole);

			if (role != null)
			{
				var user = users.FirstOrDefault(x => x.UserId == role.UserId);

				if (user != null)
				{
					var personJson = new PersonGroupRolesJson();
					personJson.UserId = user.UserId;
					personJson.Name = user.Name;
					personJson.GroupName = user.DepartmentGroupName;
					personJson.Roles = user.RoleNames;

					personsJson.Add(personJson);
				}
			}

			return Json(personsJson);
		}

		/// <summary>
		/// The options of this department's unit status set with that id, or the standard unit statuses when the id is 0,
		/// not this department's active unit set, or a set with no options left. The id comes from the page, so another
		/// department's set is never read, and the Set Status picker is never empty.
		/// </summary>
		private async Task<List<CustomStateDetail>> GetActiveUnitStatusDetailsAsync(int customStateId)
		{
			var customStates = await _customStateService.GetActiveCustomStateForDepartmentAsync(DepartmentId, customStateId, CustomStateTypes.Unit);
			var activeDetails = customStates?.GetActiveDetails();

			if (activeDetails != null && activeDetails.Any())
				return activeDetails;

			return _customStateService.GetDefaultUnitStatuses();
		}

		private void AppendDestinationOptions(StringBuilder sb, CustomStateDetail state, List<Call> activeCalls, List<DepartmentGroup> stations, List<Poi> destinationPois,
			string callsLabel, string callPrefix, UnitDestinationRanking ranking = null)
		{
			if (state.DetailType.SupportsCalls())
			{
				sb.Append($"<optgroup label='{HttpUtility.HtmlEncode(callsLabel)}'>");
				foreach (var call in activeCalls)
				{
					sb.Append($"<option value='{(int)DestinationEntityTypes.Call}:{call.CallId}'>{HttpUtility.HtmlEncode(callPrefix)} {call.GetIdentifier()}:{HttpUtility.HtmlEncode(ProtectedDataEnvelope.SafeDisplay(call.Name))}</option>");
				}
				sb.Append("</optgroup>");
			}

			if (state.DetailType.SupportsStations())
			{
				sb.Append($"<optgroup label='{HttpUtility.HtmlEncode(_localizer["Stations"].Value)}'>");
				foreach (var station in stations)
				{
					sb.Append($"<option value='{(int)DestinationEntityTypes.Station}:{station.DepartmentGroupId}'>{HttpUtility.HtmlEncode($"{_localizer["Station"].Value}: {station.Name}")}</option>");
				}
				sb.Append("</optgroup>");
			}

			if (state.DetailType.SupportsPois())
			{
				string selected(int poiId) => ranking?.SelectedPoiId == poiId ? " selected='selected'" : string.Empty;

				// One unit with destination suggestions on: the ranked destinations first, best first; the rest stay grouped below.
				if (ranking != null && ranking.Options.Count > 0)
				{
					sb.Append($"<optgroup label=\"{HttpUtility.HtmlEncode(ranking.GroupLabel)}\">");
					foreach (var option in ranking.Options)
					{
						sb.Append($"<option value='{(int)DestinationEntityTypes.Poi}:{option.Key.PoiId}'{selected(option.Key.PoiId)}>{HttpUtility.HtmlEncode(option.Value)}</option>");
					}
					sb.Append("</optgroup>");
				}

				var others = ranking == null ? destinationPois : destinationPois.Where(x => !ranking.IsRanked(x.PoiId)).ToList();
				foreach (var poiGroup in others.GroupBy(x => !String.IsNullOrWhiteSpace(x.Type?.Name) ? x.Type.Name : _localizer["Pois"].Value))
				{
					sb.Append($"<optgroup label=\"{HttpUtility.HtmlEncode(poiGroup.Key)}\">");
					foreach (var poi in poiGroup.OrderBy(x => x.Name).ThenBy(x => x.Address).ThenBy(x => x.Note))
					{
						sb.Append($"<option value='{(int)DestinationEntityTypes.Poi}:{poi.PoiId}'{selected(poi.PoiId)}>{HttpUtility.HtmlEncode(GetPoiDisplayText(poi))}</option>");
					}
					sb.Append("</optgroup>");
				}
			}
		}

		private string BuildUnitStateMenuHtml(string cssKey, int? unitId, IReadOnlyCollection<int> unitIds, string actionWithoutDestination, string actionWithDestination, IEnumerable<CustomStateDetail> activeDetails, List<Call> activeCalls, List<DepartmentGroup> stations, List<Poi> destinationPois)
		{
			var sb = new StringBuilder();
			sb.Append($"<ul class='dropdown-menu multi-level unitStateList_{cssKey}'>");

			foreach (var state in activeDetails.OrderBy(x => x.Order))
			{
				var withoutDestinationHref = BuildUnitStateHref(actionWithoutDestination, unitId, unitIds, state.CustomStateDetailId);
				var buttonColor = HttpUtility.HtmlAttributeEncode(state.ButtonColor ?? string.Empty);
				var buttonText = HttpUtility.HtmlEncode(state.DisplayText());

				if (state.DetailType == (int)CustomStateDetailTypes.None)
				{
					sb.Append($"<li><a style='color:{buttonColor};' href='#' data-post-url='{withoutDestinationHref}'>{buttonText}</a></li>");
					continue;
				}

				sb.Append($"<li class='dropdown-submenu'><a style='color:{buttonColor};' tabindex='-1' href='#'>{buttonText}</a>");
				sb.Append($"<ul class='dropdown-menu unitStateList_{cssKey}'>");
				sb.Append($"<li><a href='#' data-post-url='{withoutDestinationHref}'>{buttonText}</a></li>");
				sb.Append("<li class='divider'></li>");
				AppendDestinationMenuEntries(sb, unitId, unitIds, actionWithDestination, activeCalls, stations, destinationPois, state, _localizer["Calls"].Value);
				sb.Append("</ul>");
				sb.Append("</li>");
			}

			sb.Append("</ul>");
			return sb.ToString();
		}

		private static IReadOnlyCollection<int> ParseUnitIds(string units)
		{
			var parsedUnitIds = new List<int>();

			if (String.IsNullOrWhiteSpace(units))
				return parsedUnitIds;

			foreach (var unitIdValue in units.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
			{
				if (int.TryParse(unitIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedUnitId) &&
					parsedUnitId > 0 &&
					!parsedUnitIds.Contains(parsedUnitId))
				{
					parsedUnitIds.Add(parsedUnitId);
				}
			}

			return parsedUnitIds;
		}

		// The status actions are POST + antiforgery: menu links carry the target in data-post-url and the Units page posts it.
		private static string BuildUnitStateHref(string actionName, int? unitId, IReadOnlyCollection<int> unitIds, int stateType, int? destinationType = null, int? destinationId = null)
		{
			var query = HttpUtility.ParseQueryString(string.Empty);

			if (unitId.HasValue && unitId.Value > 0)
				query["unitId"] = unitId.Value.ToString(CultureInfo.InvariantCulture);

			if (unitIds != null && unitIds.Count > 0)
				query["unitIds"] = string.Join("|", unitIds.Where(x => x > 0).Distinct().Select(x => x.ToString(CultureInfo.InvariantCulture)));

			query["stateType"] = stateType.ToString(CultureInfo.InvariantCulture);

			if (destinationType.HasValue)
				query["type"] = destinationType.Value.ToString(CultureInfo.InvariantCulture);

			if (destinationId.HasValue)
				query["destination"] = destinationId.Value.ToString(CultureInfo.InvariantCulture);

			var queryString = query.ToString();
			var href = $"/User/Units/{actionName}";

			if (!String.IsNullOrWhiteSpace(queryString))
				href = $"{href}?{queryString}";

			return HttpUtility.HtmlAttributeEncode(href);
		}

		private void AppendDestinationMenuEntries(StringBuilder sb, int? unitId, IReadOnlyCollection<int> unitIds, string actionWithDestination, IEnumerable<Call> activeCalls, IEnumerable<DepartmentGroup> stations, IEnumerable<Poi> destinationPois, CustomStateDetail state,
			string callsLabel)
		{
			if (state.DetailType.SupportsCalls())
			{
				sb.Append($"<li class='dropdown-header'>{HttpUtility.HtmlEncode(callsLabel)}</li>");
				foreach (var call in activeCalls)
				{
					var callHref = BuildUnitStateHref(actionWithDestination, unitId, unitIds, state.CustomStateDetailId, (int)DestinationEntityTypes.Call, call.CallId);
					var callText = HttpUtility.HtmlEncode($"{call.GetIdentifier()}:{ProtectedDataEnvelope.SafeDisplay(call.Name)}");
					sb.Append($"<li><a href='#' data-post-url='{callHref}'>{callText}</a></li>");
				}
			}

			if (state.DetailType.SupportsStations())
			{
				sb.Append($"<li class='dropdown-header'>{HttpUtility.HtmlEncode(_localizer["Stations"].Value)}</li>");
				foreach (var station in stations)
				{
					var stationHref = BuildUnitStateHref(actionWithDestination, unitId, unitIds, state.CustomStateDetailId, (int)DestinationEntityTypes.Station, station.DepartmentGroupId);
					var stationText = HttpUtility.HtmlEncode(station.Name);
					sb.Append($"<li><a href='#' data-post-url='{stationHref}'>{stationText}</a></li>");
				}
			}

			if (state.DetailType.SupportsPois())
			{
				foreach (var poiGroup in destinationPois.GroupBy(x => !String.IsNullOrWhiteSpace(x.Type?.Name) ? x.Type.Name : _localizer["Pois"].Value))
				{
					var poiGroupLabel = HttpUtility.HtmlEncode(poiGroup.Key);
					sb.Append($"<li class='dropdown-header'>{poiGroupLabel}</li>");
					foreach (var poi in poiGroup.OrderBy(x => x.Name).ThenBy(x => x.Address).ThenBy(x => x.Note))
					{
						var poiHref = BuildUnitStateHref(actionWithDestination, unitId, unitIds, state.CustomStateDetailId, (int)DestinationEntityTypes.Poi, poi.PoiId);
						var poiText = HttpUtility.HtmlEncode(GetPoiDisplayText(poi));
						sb.Append($"<li><a href='#' data-post-url='{poiHref}'>{poiText}</a></li>");
					}
				}
			}
		}

		private static string GetPoiDisplayText(Poi poi)
		{
			return PoiDisplayHelper.GetSelectionLabel(poi);
		}

		/// <summary>No group, or a group of this department. A posted station id is never trusted.</summary>
		private async Task<bool> IsDepartmentGroupAsync(int? groupId)
		{
			if (!groupId.HasValue || groupId.Value == 0)
				return true;

			var group = await _departmentGroupsService.GetGroupByIdAsync(groupId.Value, false);
			return group != null && group.DepartmentId == DepartmentId;
		}

		/// <summary>The units, of those given, whose position the member may see (Security &gt; See Unit Locations).</summary>
		private async Task<HashSet<int>> GetLocatableUnitIdsAsync(IEnumerable<int> unitIds)
		{
			var locatable = new HashSet<int>();

			foreach (var unitId in unitIds.Distinct())
			{
				if (await _authorizationService.CanUserViewUnitLocationViaMatrixAsync(unitId, UserId, DepartmentId))
					locatable.Add(unitId);
			}

			return locatable;
		}

		private async Task<bool> IsValidDestinationAsync(int destinationId, int destinationType)
		{
			var entityType = (DestinationEntityTypes)destinationType;

			switch (entityType)
			{
				case DestinationEntityTypes.Station:
					var station = await _departmentGroupsService.GetGroupByIdAsync(destinationId, false);
					return station != null && station.DepartmentId == DepartmentId;
				case DestinationEntityTypes.Call:
					var call = await _callsService.GetCallByIdAsync(destinationId, false);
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
