using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.CustomStates;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.CustomStatuses;
using Resgrid.Web.Helpers;
using Resgrid.Localization.Areas.User.ScreenText;
using SharpKml.Dom;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class CustomStatusesController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly ICustomStateService _customStateService;
		private readonly IUnitsService _unitsService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.CustomStatuses.CustomStatuses> _localizer;
		private readonly IBaseTypeAiSuggestionService _baseTypeAiSuggestions;

		public CustomStatusesController(ICustomStateService customStateService, IUnitsService unitsService, IAuthorizationService authorizationService, IEventAggregator eventAggregator,
			IStringLocalizer<Resgrid.Localization.Areas.User.CustomStatuses.CustomStatuses> localizer, IBaseTypeAiSuggestionService baseTypeAiSuggestions)
		{
			_customStateService = customStateService;
			_unitsService = unitsService;
			_authorizationService = authorizationService;
			_eventAggregator = eventAggregator;
			_localizer = localizer;
			_baseTypeAiSuggestions = baseTypeAiSuggestions;
		}
		#endregion Private Members and Constructors

		[Authorize(Policy = ResgridResources.CustomStates_View)]
		public async Task<IActionResult> Index()
		{
			var model = new CustomStatusesIndexView();
			model.UnitStates = new List<CustomState>();

			var allStatuses = await _customStateService.GetAllActiveCustomStatesForDepartmentAsync(DepartmentId);

			if (allStatuses != null && allStatuses.Count > 0)
			{
				model.UnitStates.AddRange(allStatuses.Where(x => x.Type == (int)CustomStateTypes.Unit));
				model.PersonnelStatuses = allStatuses.FirstOrDefault(x => x.Type == (int)CustomStateTypes.Personnel);
				model.PersonellStaffing = allStatuses.FirstOrDefault(x => x.Type == (int)CustomStateTypes.Staffing);
			}

			return View(model);
		}

		[Authorize(Policy = ResgridResources.CustomStates_Create)]
		public IActionResult Templates(int type)
		{
			var model = new CustomStateTemplatesView();
			model.Type = (CustomStateTypes)type;
			model.Templates = CustomStateTemplateCatalog.GetByType(model.Type)
				.Select(t => CustomStateTemplateCatalog.Localized(t, System.Globalization.CultureInfo.CurrentUICulture.Name)).ToList();

			return View(model);
		}

		[Authorize(Policy = ResgridResources.CustomStates_Create)]
		public async Task<IActionResult> New(int type, string templateId = null)
		{
			var model = new NewCustomStateView();
			model.Type = (CustomStateTypes)type;
			model.State = new CustomState();
			model.State.Details = new Collection<CustomStateDetail>();

			// If the user chose a predefined template, seed the (still unsaved) state with its options so
			// they can rename/recolor/delete them before saving. A blank/fresh slate is used otherwise.
			if (!String.IsNullOrWhiteSpace(templateId))
			{
				var template = CustomStateTemplateCatalog.Localized(CustomStateTemplateCatalog.GetById(templateId), System.Globalization.CultureInfo.CurrentUICulture.Name);

				if (template != null && template.Type == model.Type)
				{
					model.State.Name = template.Name;
					model.State.Description = template.Description;

					foreach (var templateDetail in template.Details.OrderBy(d => d.Order))
						model.State.Details.Add(templateDetail.ToCustomStateDetail());
				}
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.CustomStates_Create)]
		public async Task<IActionResult> New(NewCustomStateView model, IFormCollection form, CancellationToken cancellationToken)
		{
			// A new status set is always a new row: a posted id would make the save update another row by key.
			if (model.State != null)
				model.State.CustomStateId = 0;

			List<int> options = (from object key in form.Keys
													 where key.ToString().StartsWith("buttonText_")
													 select int.Parse(key.ToString().Replace("buttonText_", ""))).ToList();

			if (options == null || !options.Any())
				ModelState.AddModelError("Detail", ScreenTexts.Get("Msg.CustomStatuses.OptionsRequired"));

			if (ModelState.IsValid)
			{
				if (options.Count > 0)
					model.State.Details = new Collection<CustomStateDetail>();

				model.State.DepartmentId = DepartmentId;
				model.State.Type = (int)model.Type;
				// Shown with Html.Raw on the status pages: keep only safe markup.
				model.State.Description = StringHelpers.SanitizeHtmlInString(model.State.Description);

				foreach (var i in options)
				{
					if (form.ContainsKey("buttonText_" + i))
					{
						var text = form["buttonText_" + i];
						var color = form["buttonColor_" + i];
						var textColor = form["textColor_" + i];
						var order = form["order_" + i];
						var baseType = form["baseType_" + i];

						bool gps = false;
						var gpsValue = form["requireGps_" + i];

						if (gpsValue == "on")
							gps = true;

						int.TryParse(form["noteType_" + i], out var noteType);
						int.TryParse(form["detailType_" + i], out var detailType);

						var detail = new CustomStateDetail();
						detail.ButtonText = text;
						detail.ButtonColor = color;
						detail.GpsRequired = gps;
						detail.NoteType = noteType;
						detail.DetailType = detailType;
						detail.TextColor = textColor;

						detail.Order = int.TryParse(order, out var parsedNewOrder) ? parsedNewOrder : 0;
						detail.BaseType = int.TryParse(baseType, out var parsedNewBaseType) ? parsedNewBaseType : -1;

						model.State.Details.Add(detail);
					}
				}

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CustomStatusAdded;
				auditEvent.After = model.State.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _customStateService.SaveAsync(model.State, cancellationToken);

				return RedirectToAction("Index");
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.CustomStates_Delete)]
		public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyCustomStatusAsync(UserId, id))
				return Unauthorized();

			var state = await _customStateService.GetCustomSateByIdAsync(id);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Type = AuditLogTypes.CustomStatusRemoved;
			auditEvent.Before = state.CloneJsonToString();
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _customStateService.DeleteAsync(state, cancellationToken);

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_Update)]
		public async Task<IActionResult> Edit(int id)
		{
			if (!await _authorizationService.CanUserModifyCustomStatusAsync(UserId, id))
				return Unauthorized();

			var model = new EditStatusView();
			model.State = await _customStateService.GetCustomSateByIdAsync(id);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_Update)]
		public async Task<IActionResult> EditDetail(int stateDetailId)
		{
			if (!await _authorizationService.CanUserModifyCustomStateDetailAsync(UserId, stateDetailId))
				return Unauthorized();

			var model = new EditDetailView();
			model.Detail = await _customStateService.GetCustomDetailByIdAsync(stateDetailId);

			if (model.Detail == null)
				return RedirectToAction("Index");

			model.Detail.CustomState = await _customStateService.GetCustomSateByIdAsync(model.Detail.CustomStateId);

			if (model.Detail.CustomState == null)
				return RedirectToAction("Index");

			model.DetailTypes = DetailTypeOptions(model.DetailType);
			model.NoteTypes = NoteTypeOptions(model.NoteType);
			model.BaseTypes = BaseTypeOptions(model.BaseType);
			model.Siblings = GetNextStatusCandidates(model.Detail.CustomState, model.Detail.CustomStateDetailId);
			model.NextStateDetailIds = model.Detail.GetNextStateDetailIds();

			model.DetailType = (CustomStateDetailTypes)model.Detail.DetailType;
			model.NoteType = (CustomStateNoteTypes)model.Detail.NoteType;
			model.BaseType = (ActionBaseTypes)model.Detail.BaseType;
			model.StaffingBaseType = model.Detail.BaseType;

			if (String.IsNullOrWhiteSpace(model.Detail.TextColor))
				model.Detail.TextColor = "#000000";

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.CustomStates_Update)]
		public async Task<IActionResult> EditDetail(EditDetailView model, CancellationToken cancellationToken)
		{
			if (model.Detail == null)
				return RedirectToAction("Index");

			if (!await _authorizationService.CanUserModifyCustomStateDetailAsync(UserId, model.Detail.CustomStateDetailId))
				return Unauthorized();

			// The form posts only the detail id. Reading the owning set from the posted CustomStateId (always 0) found
			// nothing and redirected without saving, so no option edit was ever stored.
			var storedDetail = await _customStateService.GetCustomDetailByIdAsync(model.Detail.CustomStateDetailId);
			if (storedDetail == null)
				return RedirectToAction("Index");

			model.Detail.CustomStateId = storedDetail.CustomStateId;
			model.Detail.CustomState = await _customStateService.GetCustomSateByIdAsync(storedDetail.CustomStateId);
			if (model.Detail.CustomState == null)
				return RedirectToAction("Index");

			model.DetailTypes = DetailTypeOptions(model.DetailType);
			model.NoteTypes = NoteTypeOptions(model.NoteType);
			model.BaseTypes = BaseTypeOptions(model.BaseType);
			model.Siblings = GetNextStatusCandidates(model.Detail.CustomState, storedDetail.CustomStateDetailId);
			model.NextStateDetailIds ??= new List<int>();

			if (ModelState.IsValid)
			{
				var auditEvent = new AuditEvent();
				var detail = storedDetail;
				auditEvent.Before = detail.CloneJsonToString();

				detail.ButtonColor = model.Detail.ButtonColor;
				detail.ButtonText = model.Detail.ButtonText;
				detail.TextColor = model.Detail.TextColor;
				detail.NoteType = (int)model.NoteType;
				detail.Order = model.Detail.Order;
				detail.GpsRequired = model.Detail.GpsRequired;
				detail.DetailType = (int)model.DetailType;

				// The status base type is only on the form for personnel and unit statuses. A staffing option never
				// posts it, and binding the missing field wrote 0 (Available) over the stored value. Staffing posts
				// its own meaning (StaffingBaseTypes) instead.
				if (model.Detail.CustomState.Type == (int)CustomStateTypes.Personnel || model.Detail.CustomState.Type == (int)CustomStateTypes.Unit)
					detail.BaseType = (int)model.BaseType;
				else if (model.Detail.CustomState.Type == (int)CustomStateTypes.Staffing)
					detail.BaseType = Enum.IsDefined(typeof(StaffingBaseTypes), model.StaffingBaseType) ? model.StaffingBaseType : (int)StaffingBaseTypes.None;

				// Only a unit's status is ranked on, so only a unit option takes a turnout. Blank uses the department's.
				if (model.Detail.CustomState.Type == (int)CustomStateTypes.Unit)
					detail.TurnoutSeconds = model.Detail.TurnoutSeconds is int turnout ? Math.Clamp(turnout, 0, DispatchRecommendationConfig.MaximumTurnoutSeconds) : null;

				// Staffing levels have no sequence (the editor hides the list); anything else keeps only ids of active
				// options in this same set, never a posted id from another set or department.
				if (model.Detail.CustomState.Type != (int)CustomStateTypes.Staffing)
				{
					var candidateIds = model.Siblings.Select(x => x.CustomStateDetailId).ToHashSet();
					detail.SetNextStateDetailIds(model.NextStateDetailIds.Where(candidateIds.Contains));
				}

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CustomStatusDetailUpdated;
				auditEvent.After = detail.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _customStateService.SaveDetailAsync(detail, DepartmentId, cancellationToken);

				return RedirectToAction("Edit", new { id = detail.CustomStateId });
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.CustomStates_Update)]
		public async Task<IActionResult> Edit(EditStatusView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyCustomStatusAsync(UserId, model.State.CustomStateId))
				return Unauthorized();

			if (ModelState.IsValid)
			{
				List<int> options = (from object key in form.Keys
														 where key.ToString().StartsWith("buttonText_")
														 select int.Parse(key.ToString().Replace("buttonText_", ""))).ToList();

				var auditEvent = new AuditEvent();
				var details = new List<CustomStateDetail>();
				var state = await _customStateService.GetCustomSateByIdAsync(model.State.CustomStateId);

				auditEvent.Before = state.CloneJsonToString();

				state.Name = model.State.Name;
				// Shown with Html.Raw on the status pages: keep only safe markup.
				state.Description = StringHelpers.SanitizeHtmlInString(model.State.Description);

				foreach (var i in options)
				{
					if (form.ContainsKey("buttonText_" + i))
					{
						var text = form["buttonText_" + i];
						var color = form["buttonColor_" + i];
						var textColor = form["textColor_" + i];
						var order = form["order_" + i];
						var baseType = form["baseType_" + i];
						var customStateDetailId = form["customStateDetailId_" + i];

						bool gps = false;
						var gpsValue = form["requireGps_" + i];

						if (gpsValue == "on")
							gps = true;

						int.TryParse(form["noteType_" + i], out var noteType);
						int.TryParse(form["detailType_" + i], out var detailType);

						var detail = new CustomStateDetail();
						detail.ButtonText = text;
						detail.ButtonColor = color;
						detail.GpsRequired = gps;
						detail.NoteType = noteType;
						detail.DetailType = detailType;
						detail.TextColor = textColor;
						detail.Order = int.TryParse(order, out var parsedOrder) ? parsedOrder : 0;
						detail.BaseType = int.TryParse(baseType, out var parsedBaseType) ? parsedBaseType : -1;

						if (!string.IsNullOrWhiteSpace(customStateDetailId))
							detail.CustomStateDetailId = int.Parse(customStateDetailId);
						else
							detail.CustomStateDetailId = 0;

						details.Add(detail);
					}
				}

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CustomStatusUpdated;
				auditEvent.After = state.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _customStateService.UpdateAsync(state, details, cancellationToken);

				return RedirectToAction("Index");
			}

			return View(model);
		}

		private static List<CustomStateDetail> GetNextStatusCandidates(CustomState state, int detailId)
		{
			if (state == null || state.Type == (int)CustomStateTypes.Staffing)
				return new List<CustomStateDetail>();

			return state.GetActiveDetails().Where(x => !x.IsDeleted && x.CustomStateDetailId != detailId).ToList();
		}

		#region Async Methods
		/// <summary>
		/// Enhanced AI meanings for the set's options that have none and no keyword suggestion, fetched by the edit page after it
		/// renders so it never waits on the decision model. Only shown: a meaning is set when the administrator applies it and saves.
		/// Empty when the department is not entitled to Enhanced AI or the model is unavailable or unsure.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_Update)]
		public async Task<IActionResult> GetAiMeaningSuggestions(int id, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyCustomStatusAsync(UserId, id))
				return Unauthorized();

			var state = await _customStateService.GetCustomSateByIdAsync(id);
			if (state == null || state.DepartmentId != DepartmentId)
				return Unauthorized();

			var suggestions = await _baseTypeAiSuggestions.SuggestStatusesAsync(DepartmentId, state, cancellationToken);
			var staffing = state.Type == (int)CustomStateTypes.Staffing;
			return Json(suggestions.Select(x => new
			{
				detailId = x.Key,
				baseType = x.Value,
				name = staffing ? _localizer["Staffing" + ((StaffingBaseTypes)x.Value).ToString()].Value : _localizer[((ActionBaseTypes)x.Value).ToString()].Value
			}).ToList());
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_View)]
		public async Task<IActionResult> GetPersonnelStatusesForDepartment(bool includeAny, bool includeMeanings = false)
		{
			List<PersonnelStatusJson> personnelStauses = new List<PersonnelStatusJson>();
			var customStauses = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);

			if (includeAny)
				personnelStauses.Add(new PersonnelStatusJson() { Id = "-1", Name = Text("StatusRuleAny", "Any") });

			if (customStauses != null)
			{
				foreach (var detail in customStauses.GetActiveDetails())
				{
					var status = new PersonnelStatusJson();
					status.Id = detail.CustomStateDetailId.ToString();
					status.Name = detail.ButtonText;

					personnelStauses.Add(status);
				}
			}
			else
			{
				personnelStauses.Add(new PersonnelStatusJson() { Id = "0", Name = ScreenTexts.Get("Msg.Status.StandingBy") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "1", Name = Text("NotResponding", "Not Responding") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "2", Name = Text("Responding", "Responding") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "3", Name = Text("OnScene", "On Scene") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "4", Name = ScreenTexts.Get("Msg.Status.AvailableStation") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "5", Name = ScreenTexts.Get("Msg.Status.RespondingStation") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "6", Name = ScreenTexts.Get("Msg.Status.RespondingScene") });
			}

			if (includeMeanings)
				AddStatusMeanings(personnelStauses, Enum.GetValues(typeof(ActionBaseTypes)).Cast<ActionBaseTypes>().Where(x => x != ActionBaseTypes.None).Select(x => ((int)x, MeaningName(x))));

			return Json(personnelStauses);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_View)]
		public async Task<IActionResult> GetPersonnelStaffingLevelsForDepartment(bool includeAny, bool includeMeanings = false)
		{
			List<PersonnelStatusJson> personnelStauses = new List<PersonnelStatusJson>();
			var customStaffingLevels = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);

			if (includeAny)
				personnelStauses.Add(new PersonnelStatusJson() { Id = "-1", Name = Text("StatusRuleAny", "Any") });

			if (customStaffingLevels != null)
			{
				foreach (var detail in customStaffingLevels.GetActiveDetails())
				{
					var status = new PersonnelStatusJson();
					status.Id = detail.CustomStateDetailId.ToString();
					status.Name = detail.ButtonText;

					personnelStauses.Add(status);
				}
			}
			else
			{
				personnelStauses.Add(new PersonnelStatusJson() { Id = "0", Name = Text("StaffingAvailable", "Available") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "1", Name = Text("StaffingDelayed", "Delayed") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "2", Name = Text("StaffingUnavailable", "Unavailable") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "3", Name = Text("StaffingCommitted", "Committed") });
				personnelStauses.Add(new PersonnelStatusJson() { Id = "4", Name = Text("StaffingOnShift", "On Shift") });
			}

			if (includeMeanings)
				AddStatusMeanings(personnelStauses, Enum.GetValues(typeof(StaffingBaseTypes)).Cast<StaffingBaseTypes>().Where(x => x != StaffingBaseTypes.None).Select(x => ((int)x, Text("Staffing" + x, x.GetDisplayString()))));

			return Json(personnelStauses);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_View)]
		public async Task<IActionResult> GetUnitStatusesLevelsForDepartment(bool includeAny, int unitTypeId, bool includeMeanings = false)
		{
			List<PersonnelStatusJson> personnelStauses = new List<PersonnelStatusJson>();
			CustomState customState = null;

			var unitType = await _unitsService.GetUnitTypeByIdAsync(unitTypeId);

			if (unitType.CustomStatesId.HasValue && unitType.CustomStatesId.Value > 0)
				customState = await _customStateService.GetCustomSateByIdAsync(unitType.CustomStatesId.Value);

			if (includeAny)
				personnelStauses.Add(new PersonnelStatusJson() { Id = "-1", Name = Text("StatusRuleAny", "Any") });

			if (customState != null)
			{
				foreach (var detail in customState.GetActiveDetails())
				{
					var status = new PersonnelStatusJson();
					status.Id = detail.CustomStateDetailId.ToString();
					status.Name = detail.ButtonText;

					personnelStauses.Add(status);
				}
			}
			else
			{
				foreach (UnitStateTypes builtIn in Enum.GetValues(typeof(UnitStateTypes)))
					personnelStauses.Add(new PersonnelStatusJson() { Id = ((int)builtIn).ToString(), Name = BuiltInUnitStatusName(builtIn) });
		}

			if (includeMeanings)
				AddStatusMeanings(personnelStauses, UnitStatusMeanings());

			return Json(personnelStauses);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.CustomStates_View)]
		public async Task<IActionResult> GetUnitStatusesLevelsForDepartmentCombined(bool includeAny, bool includeMeanings = false)
		{
			List<PersonnelStatusJson> personnelStauses = new List<PersonnelStatusJson>();
			var customStates = await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId);

			if (includeAny)
				personnelStauses.Add(new PersonnelStatusJson() { Id = "-1", Name = Text("StatusRuleAny", "Any") });

			if (customStates != null && customStates.Any())
			{
				foreach (var customState in customStates)
				{
					foreach (var detail in customState.GetActiveDetails())
					{
						var status = new PersonnelStatusJson();
						status.Id = detail.CustomStateDetailId.ToString();
						status.Name = $"{customState.Name}:{detail.ButtonText}";

						personnelStauses.Add(status);
					}
				}
			}
			else
			{
				foreach (UnitStateTypes builtIn in Enum.GetValues(typeof(UnitStateTypes)))
					personnelStauses.Add(new PersonnelStatusJson() { Id = ((int)builtIn).ToString(), Name = BuiltInUnitStatusName(builtIn) });
			}

			// A department mixing unit types on custom sets with unit types on the built-in statuses can target both.
			if (customStates != null && customStates.Any())
			{
				var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId) ?? new List<UnitType>();
				if (unitTypes.Any(x => !x.CustomStatesId.HasValue || x.CustomStatesId.Value <= 0))
				{
					foreach (UnitStateTypes builtIn in Enum.GetValues(typeof(UnitStateTypes)))
						personnelStauses.Add(new PersonnelStatusJson() { Id = ((int)builtIn).ToString(), Name = string.Format(Text("BuiltInStatusOption", "Built-in: {0}"), BuiltInUnitStatusName(builtIn)) });
				}
			}

			if (includeMeanings)
				AddStatusMeanings(personnelStauses, UnitStatusMeanings());

			return Json(personnelStauses);
		}

		/// <summary>
		/// Adds a "b{n}" option per status meaning (StatusMatch): a rule set to one matches every status with that base type,
		/// built-in or the department's own, in any status set.
		/// </summary>
		private void AddStatusMeanings(List<PersonnelStatusJson> options, IEnumerable<(int Value, string Name)> meanings)
		{
			var format = Text("AnyStatusWithMeaning", "Any \"{0}\" status");
			foreach (var meaning in meanings)
				options.Add(new PersonnelStatusJson() { Id = StatusMatch.BaseTypeToken(meaning.Value), Name = string.Format(format, meaning.Name) });
		}

		private IEnumerable<(int Value, string Name)> UnitStatusMeanings()
		{
			return Enum.GetValues(typeof(ActionBaseTypes)).Cast<ActionBaseTypes>()
				.Where(x => x != ActionBaseTypes.None && x != ActionBaseTypes.NotResponding)
				.Select(x => ((int)x, MeaningName(x)));
		}

		/// <summary>The localized name of a built-in unit status.</summary>
		private string BuiltInUnitStatusName(UnitStateTypes state) => state switch
		{
			UnitStateTypes.Available => Text("Available", "Available"),
			UnitStateTypes.Delayed => ScreenTexts.Get("Msg.Status.Delayed"),
			UnitStateTypes.Unavailable => Text("Unavailable", "Unavailable"),
			UnitStateTypes.Committed => ScreenTexts.Get("Msg.Status.Committed"),
			UnitStateTypes.OutOfService => ScreenTexts.Get("Msg.Status.OutOfService"),
			UnitStateTypes.Responding => Text("Responding", "Responding"),
			UnitStateTypes.OnScene => Text("OnScene", "On Scene"),
			UnitStateTypes.Staging => Text("Staging", "Staging"),
			UnitStateTypes.Returning => Text("Returning", "Returning"),
			UnitStateTypes.Cancelled => ScreenTexts.Get("Msg.Status.Cancelled"),
			UnitStateTypes.Released => ScreenTexts.Get("Msg.Status.Released"),
			UnitStateTypes.Manual => ScreenTexts.Get("Msg.Status.Manual"),
			UnitStateTypes.Enroute => ScreenTexts.Get("Msg.Status.Enroute"),
			_ => state.GetDisplayString()
		};

		/// <summary>The localized name of a status meaning, as the status set pages show it.</summary>
		private string MeaningName(ActionBaseTypes baseType) => Text(baseType.ToString(), baseType.GetDisplayString());

		/// <summary>A localized string, or the fallback when the key is missing.</summary>
		private string Text(string key, string fallback)
		{
			var text = _localizer?[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		/// <summary>Resource keys for <see cref="CustomStateDetailTypes"/> values 0-7, the same strings the add-option dialog shows.</summary>
		private static readonly string[] DetailTypeKeys = { "NoDetail", "Stations", "Calls", "CallsAndStations", "Pois", "CallsAndPois", "StationsAndPois", "CallsStationsAndPois" };

		/// <summary>Resource keys for <see cref="CustomStateNoteTypes"/> values 0-2.</summary>
		private static readonly string[] NoteTypeKeys = { "NoNote", "NoteOptional", "NoteRequired" };

		private SelectList DetailTypeOptions(CustomStateDetailTypes selected) =>
			new SelectList(Enum.GetValues(typeof(CustomStateDetailTypes)).Cast<CustomStateDetailTypes>()
				.Select(x => new { Id = x, Name = (int)x < DetailTypeKeys.Length ? Text(DetailTypeKeys[(int)x], x.ToString()) : x.ToString() }), "Id", "Name", selected);

		private SelectList NoteTypeOptions(CustomStateNoteTypes selected) =>
			new SelectList(Enum.GetValues(typeof(CustomStateNoteTypes)).Cast<CustomStateNoteTypes>()
				.Select(x => new { Id = x, Name = (int)x < NoteTypeKeys.Length ? Text(NoteTypeKeys[(int)x], x.ToString()) : x.ToString() }), "Id", "Name", selected);

		/// <summary>The option meanings for the option editor: None first, then each meaning by its localized name.</summary>
		private SelectList BaseTypeOptions(ActionBaseTypes selected)
		{
			var values = new[] { ActionBaseTypes.None }
				.Concat(Enum.GetValues(typeof(ActionBaseTypes)).Cast<ActionBaseTypes>().Where(x => x != ActionBaseTypes.None))
				.Select(x => new { Id = x, Name = x == ActionBaseTypes.None ? Text("None", "None") : MeaningName(x) });

			return new SelectList(values, "Id", "Name", selected);
		}
		#endregion Async Methods
	}
}
