using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Types;
using Resgrid.Web.Areas.User.Models.Units;
using Microsoft.AspNetCore.Http;
using Resgrid.Model.Providers;
using System.IO;
using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.WebCore.Areas.User.Models.Types;
using Resgrid.Model.Events;
using Resgrid.Framework;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using CallType = Resgrid.Model.CallType;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class TypesController : SecureBaseController
	{
		private readonly IUnitsService _unitsService;
		private readonly ICustomStateService _customStateService;
		private readonly ICallsService _callsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IEventAggregator _eventAggregator;
		private readonly ICertificationService _certificationService;
		private readonly IDocumentsService _documentsService;
		private readonly INotesService _notesService;
		private readonly IContactsService _contactsService;
		private readonly IBusinessOperationsAccessService _businessOperationsAccess;
		private readonly IProtocolsService _protocolsService;
		private readonly ITemplatesService _templatesService;
		private readonly IBaseTypeAiSuggestionService _baseTypeAiSuggestions;
		private readonly ITypeIconsService _typeIconsService;
		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> _iconLocalizer;

		public TypesController(IUnitsService unitsService, ICustomStateService customStateService, ICallsService callsService, IDepartmentSettingsService departmentSettingsService,
			IAuthorizationService authorizationService, IEventAggregator eventAggregator, ICertificationService certificationService, IDocumentsService documentsService,
			INotesService notesService,
			IContactsService contactsService, IBusinessOperationsAccessService businessOperationsAccess,
			IProtocolsService protocolsService, ITemplatesService templatesService, IBaseTypeAiSuggestionService baseTypeAiSuggestions,
			ITypeIconsService typeIconsService, Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> iconLocalizer,
			Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Protocols.Protocols> protocolsLocalizer = null)
		{
			_iconLocalizer = iconLocalizer;
			_protocolsLocalizer = protocolsLocalizer;
			_unitsService = unitsService;
			_customStateService = customStateService;
			_callsService = callsService;
			_departmentSettingsService = departmentSettingsService;
			_authorizationService = authorizationService;
			_eventAggregator = eventAggregator;
			_certificationService = certificationService;
			_documentsService = documentsService;
			_notesService = notesService;
			_contactsService = contactsService;
			_businessOperationsAccess = businessOperationsAccess;
			_protocolsService = protocolsService;
			_templatesService = templatesService;
			_baseTypeAiSuggestions = baseTypeAiSuggestions;
			_typeIconsService = typeIconsService;
		}

		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Protocols.Protocols> _protocolsLocalizer;

		/// <summary>
		/// Tells the person changing a call type or priority which protocol triggers the change touches (D17), on the Types page:
		/// a rename keeps them matching (by id) under the new name; a deleted type or removed priority means they stop matching.
		/// </summary>
		private void ReportProtocolTriggers(List<ProtocolTriggerImpact> affected, string messageKey)
		{
			if (affected == null || affected.Count == 0)
				return;

			var protocols = string.Join(", ", affected.GroupBy(x => x.ProtocolId).Select(x => $"{x.First().ProtocolCode} {x.First().ProtocolName}".Trim()));
			var template = _protocolsLocalizer?[messageKey]?.Value ?? messageKey + ": {0} ({1})";

			if (TempData != null)
				TempData["ProtocolTriggersAffected"] = string.Format(template, affected.Count, protocols);
		}

		/// <summary>A posted class (base type) kept only when it is a value of its enum; anything else is -1 (none).</summary>
		private static int ValidClass<TEnum>(int value) where TEnum : struct, Enum
		{
			return Enum.IsDefined(typeof(TEnum), value) ? value : -1;
		}

		#region Edit Unit Type

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewUnitType()
		{
			if (!await _authorizationService.CanUserAddUnitTypeAsync(UserId))
				return Unauthorized();

			var model = new EditUnitTypeView();
			model.UnitType = new UnitType();
			model.UnitType.MapIconType = -1;
			model.VehicleSize = VehicleSizeInput.From((UnitType)null, VehicleSizeInput.DefaultMetric());
			model.TravelMode = TravelModeInput.From((UnitType)null, TravelModeInput.DefaultMetric());

			var states = new List<CustomState>();
			states.Add(new CustomState
			{
				Name = "Standard Actions"
			});
			states.AddRange(await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId));
			model.States = states;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteUnitType(int unitTypeId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditUnitTypeAsync(UserId, unitTypeId))
				return Unauthorized();

			var unitType = await _unitsService.GetUnitTypeByIdAsync(unitTypeId);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = unitType.CloneJsonToString();
			auditEvent.Type = AuditLogTypes.UnitTypeRemoved;
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _unitsService.DeleteUnitTypeAsync(unitTypeId, cancellationToken);

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewUnitType(EditUnitTypeView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserAddUnitTypeAsync(UserId))
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(model.UnitType.Type))
				ModelState.AddModelError("NewUnitType", "You Must specify the new unit type.");

			model.VehicleSize ??= new VehicleSizeInput();
			model.VehicleSize.AddErrorsTo(ModelState);
			model.TravelMode ??= new TravelModeInput { Metric = true, Mode = "0" };
			model.TravelMode.AddErrorsTo(ModelState);

			var iconData = await ReadIconUploadAsync(model.IconFile, cancellationToken);

			if (ModelState.IsValid)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = model.UnitType.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.UnitTypeAdded;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				// The page posts the status set and the icon as UnitCustomStatesId and UnitTypeIcon, the fields EditUnitType
				// reads; UnitType.CustomStatesId / UnitType.MapIconType still count when those are not posted (scripted posts).
				var customStatesId = model.UnitCustomStatesId != 0 ? model.UnitCustomStatesId : model.UnitType.CustomStatesId.GetValueOrDefault();
				int? mapIconType = model.UnitTypeIcon != 0 ? model.UnitTypeIcon : model.UnitType.MapIconType;

				// Only one of this department's unit status sets can be linked; any other posted id means standard statuses.
				if (customStatesId != 0)
				{
					var departmentStates = await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId);
					if (departmentStates == null || !departmentStates.Any(x => x.CustomStateId == customStatesId))
						customStatesId = 0;
				}

				var added = await _unitsService.AddUnitTypeAsync(DepartmentId, model.UnitType.Type, customStatesId, mapIconType, cancellationToken);

				var unitClass = ValidClass<UnitTypeClasses>(model.UnitType.BaseType);
				if (added != null)
				{
					if (unitClass != (int)UnitTypeClasses.None)
						added.BaseType = unitClass;

					model.VehicleSize.ApplyTo(added);
					model.TravelMode.ApplyTo(added);

					if (unitClass != (int)UnitTypeClasses.None || VehicleProfile.Resolve(null, added) != null ||
						added.TravelMode != (int)UnitTravelModes.Driving || added.TravelSpeedKmh.HasValue)
						await _unitsService.SaveUnitTypeAsync(added, cancellationToken);
				}

				if (added != null && iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.UnitType, added.UnitTypeId, UserId, iconData, cancellationToken);
			}
			else if (ModelState[IconFileField]?.Errors.Count > 0 || ModelState.Keys.Any(k => (k.StartsWith("VehicleSize.", StringComparison.Ordinal) || k.StartsWith("TravelMode.", StringComparison.Ordinal)) && ModelState[k].Errors.Count > 0))
			{
				// A rejected icon comes back to the form with its reason; the name check keeps its old redirect.
				model.States = await GetUnitTypeStatesAsync();
				return View(model);
			}

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		/// <summary>
		/// The posted custom icon's bytes, or null when none was posted. A file that cannot be an icon adds a model error
		/// on IconFile and returns null, so nothing is saved.
		/// </summary>
		private Task<byte[]> ReadIconUploadAsync(IFormFile iconFile, CancellationToken cancellationToken) =>
			TypeIconUploads.ReadAsync(iconFile, _typeIconsService, ModelState, _iconLocalizer, cancellationToken);

		/// <summary>The form field the unit and call type pages post the custom icon in.</summary>
		private const string IconFileField = TypeIconUploads.FileField;

		private async Task<List<CustomState>> GetUnitTypeStatesAsync()
		{
			var states = new List<CustomState>();
			states.Add(new CustomState
			{
				Name = "Standard Actions"
			});
			states.AddRange(await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId));

			return states;
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditUnitType(int unitTypeId)
		{
			if (!await _authorizationService.CanUserEditUnitTypeAsync(UserId, unitTypeId))
				return Unauthorized();

			var model = new EditUnitTypeView();
			model.UnitType = await _unitsService.GetUnitTypeByIdAsync(unitTypeId);

			var states = new List<CustomState>();
			states.Add(new CustomState
			{
				Name = "Standard Actions"
			});
			states.AddRange(await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId));
			model.States = states;
			model.UnitCustomStatesId = model.UnitType.CustomStatesId.GetValueOrDefault();

			// -1 = the Default option, so a type without an icon re-posts "no icon" rather than a value no option has.
			model.UnitTypeIcon = model.UnitType.MapIconType ?? -1;
			model.VehicleSize = VehicleSizeInput.From(model.UnitType, VehicleSizeInput.DefaultMetric());
			model.TravelMode = TravelModeInput.From(model.UnitType, TravelModeInput.DefaultMetric());

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditUnitType(EditUnitTypeView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditUnitTypeAsync(UserId, model.UnitType.UnitTypeId))
				return Unauthorized();

			var states = new List<CustomState>();
			states.Add(new CustomState
			{
				Name = "Standard Actions"
			});
			states.AddRange(await _customStateService.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId));
			model.States = states;

			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);
			if (unitTypes.Any(x => x.Type == model.UnitType.Type && x.UnitTypeId != model.UnitType.UnitTypeId))
				ModelState.AddModelError("Type", string.Format("A Unit Type of ({0}) already exists.", model.UnitType.Type));

			model.VehicleSize ??= new VehicleSizeInput();
			model.VehicleSize.AddErrorsTo(ModelState);
			model.TravelMode ??= new TravelModeInput { Metric = true };
			model.TravelMode.AddErrorsTo(ModelState);

			var iconData = await ReadIconUploadAsync(model.IconFile, cancellationToken);

			if (ModelState.IsValid)
			{
				var unitType = await _unitsService.GetUnitTypeByIdAsync(model.UnitType.UnitTypeId);

				var auditEvent = new AuditEvent();
				auditEvent.Before = unitType.CloneJsonToString();

				unitType.Type = model.UnitType.Type;
				unitType.BaseType = ValidClass<UnitTypeClasses>(model.UnitType.BaseType);

				// States holds the "Standard Actions" entry (id 0) plus this department's unit status sets; a posted id
				// outside it is another department's set, so the stored link is kept.
				if (model.UnitCustomStatesId == 0)
					unitType.CustomStatesId = null;
				else if (states.Any(x => x.CustomStateId == model.UnitCustomStatesId))
					unitType.CustomStatesId = model.UnitCustomStatesId;

				if (model.UnitTypeIcon >= 0)
					unitType.MapIconType = model.UnitTypeIcon;
				else
					unitType.MapIconType = null;

				model.VehicleSize.ApplyTo(unitType);

				// Legacy forms and scripted posts without the travel section leave the stored mode and speed alone.
				if (Request.HasFormContentType && Request.Form.ContainsKey("TravelMode.Mode"))
					model.TravelMode.ApplyTo(unitType);

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = unitType.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.UnitTypeEdited;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _unitsService.SaveUnitTypeAsync(unitType, cancellationToken);

				// After the field save, which writes the IconKey it loaded: the icon calls then set the new key themselves.
				if (iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.UnitType, unitType.UnitTypeId, UserId, iconData, cancellationToken);
				else if (model.RemoveCustomIcon)
					await _typeIconsService.RemoveIconAsync(DepartmentId, TypeIconKinds.UnitType, unitType.UnitTypeId, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			// The posted type carries no IconKey; show the stored icon again beside the error.
			model.UnitType.IconKey = unitTypes.FirstOrDefault(x => x.UnitTypeId == model.UnitType.UnitTypeId)?.IconKey;

			return View(model);
		}

		#endregion Edit Unit Type

		#region Edit Call Type

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallType()
		{
			if (!await _authorizationService.CanUserAddCallTypeAsync(UserId))
				return Unauthorized();

			var model = new EditCallTypeView();
			model.CallType = new CallType();
			model.CallType.MapIconType = -1;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallType(EditCallTypeView model, CancellationToken cancellationToken)
		{
			if (String.IsNullOrEmpty(model.CallType.Type))
				ModelState.AddModelError("NewCallType", "You Must specify the new call type.");

			if (!await _authorizationService.CanUserAddCallTypeAsync(UserId))
				return Unauthorized();

			var iconData = await ReadIconUploadAsync(model.IconFile, cancellationToken);

			if (ModelState.IsValid)
			{
				CallType newCallType = new CallType();
				newCallType.DepartmentId = DepartmentId;
				newCallType.Type = model.CallType.Type;
				newCallType.BaseType = ValidClass<CallTypeClasses>(model.CallType.BaseType);

				if (model.CallTypeIcon >= 0)
					newCallType.MapIconType = model.CallTypeIcon;

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CallTypeAdded;
				auditEvent.After = newCallType.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				var saved = await _callsService.SaveCallTypeAsync(newCallType, cancellationToken);

				if (saved != null && iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.CallType, saved.CallTypeId, UserId, iconData, cancellationToken);
			}
			else if (ModelState[IconFileField]?.Errors.Count > 0)
			{
				// A rejected icon comes back to the form with its reason; the name check keeps its old redirect.
				return View(model);
			}

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallType(int callTypeId)
		{
			if (!await _authorizationService.CanUserModifyCallTypeAsync(UserId, callTypeId))
				return Unauthorized();

			var model = new EditCallTypeView();
			model.CallType = await _callsService.GetCallTypeByIdAsync(callTypeId);

			if (model.CallType.MapIconType.HasValue)
				model.CallTypeIcon = model.CallType.MapIconType.Value;
			else
				model.CallTypeIcon = -1;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallType(EditCallTypeView model, CancellationToken cancellationToken)
		{
			var iconData = await ReadIconUploadAsync(model.IconFile, cancellationToken);

			if (ModelState.IsValid)
			{
				var auditEvent = new AuditEvent();
				var callType = await _callsService.GetCallTypeByIdAsync(model.CallType.CallTypeId);

				if (!await _authorizationService.CanUserModifyCallTypeAsync(UserId, model.CallType.CallTypeId))
					return Unauthorized();

				auditEvent.Before = callType.CloneJsonToString();
				var previousName = callType.Type;
				callType.Type = model.CallType.Type;
				callType.BaseType = ValidClass<CallTypeClasses>(model.CallType.BaseType);

				if (model.CallTypeIcon >= 0)
					callType.MapIconType = model.CallTypeIcon;
				else
					callType.MapIconType = null;


				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CallTypeEdited;
				auditEvent.After = callType.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);


				await _callsService.SaveCallTypeAsync(callType, cancellationToken);

				// Protocol triggers match the type by id and show its name; quick templates store the name: follow the rename.
				await _protocolsService.RenameCallTypeInTriggersAsync(DepartmentId, callType.CallTypeId, previousName, callType.Type, cancellationToken);
				if (!CallTypeLink.SameName(previousName, callType.Type))
					ReportProtocolTriggers(await _protocolsService.GetTriggersForCallTypeAsync(DepartmentId, callType.CallTypeId, callType.Type), "TriggersRenamedType");
				await _templatesService.RenameCallTypeInTemplatesAsync(DepartmentId, previousName, callType.Type, cancellationToken);

				// After the field save, which writes the IconKey it loaded: the icon calls then set the new key themselves.
				if (iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.CallType, callType.CallTypeId, UserId, iconData, cancellationToken);
				else if (model.RemoveCustomIcon)
					await _typeIconsService.RemoveIconAsync(DepartmentId, TypeIconKinds.CallType, callType.CallTypeId, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			// The posted type carries no IconKey; show the stored icon again beside the error.
			var stored = model.CallType == null ? null : await _callsService.GetCallTypeByIdAsync(model.CallType.CallTypeId);
			if (model.CallType != null && stored != null && stored.DepartmentId == DepartmentId)
				model.CallType.IconKey = stored.IconKey;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteCallType(int callTypeId, CancellationToken cancellationToken)
		{
			var callType = await _callsService.GetCallTypeByIdAsync(callTypeId);
			if (!await _authorizationService.CanUserModifyCallTypeAsync(UserId, callTypeId))
				return Unauthorized();

			// Command definitions keyed to the type hold a foreign key to it (no cascade): name them on the Types page instead
			// of failing the delete with an error page, so they can be moved to another call type or removed first.
			var commands = await _callsService.GetCommandDefinitionsForCallTypeAsync(DepartmentId, callTypeId);
			if (commands != null && commands.Count > 0)
			{
				if (TempData != null)
				{
					TempData["CallTypeInUseType"] = callType?.Type ?? string.Empty;
					TempData["CallTypeInUseCommands"] = string.Join(", ", commands.Select(x => x.Name).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase));
				}

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Type = AuditLogTypes.CallTypeRemoved;
			auditEvent.Before = callType.CloneJsonToString();
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			// Read before the delete: the protocol triggers on this type stop matching once it is gone.
			var affectedTriggers = await _protocolsService.GetTriggersForCallTypeAsync(DepartmentId, callTypeId, callType?.Type);

			await _callsService.DeleteCallTypeAsync(callTypeId, cancellationToken);
			ReportProtocolTriggers(affectedTriggers, "TriggersDeletedType");

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		#endregion Edit Call Type

		#region Call Priority

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallPriority()
		{
			if (!await _authorizationService.CanUserAddCallPriorityAsync(UserId))
				return Unauthorized();

			var model = new NewCallPriorityView();
			model.CallPriority = new DepartmentCallPriority();
			model.AlertSounds = model.AudioType.ToSelectListInt();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallPriority(NewCallPriorityView model, IFormFile pushfileToUpload, IFormFile iOSPushfileToUpload, IFormFile alertfileToUpload,
			CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserAddCallPriorityAsync(UserId))
				return Unauthorized();

			// A new priority is always a new row: a posted id would make the save update another row by key.
			model.CallPriority.DepartmentCallPriorityId = 0;

			var priotiries = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId, true);

			if (model.CallPriority.IsDefault && priotiries.Any(x => x.IsDefault && x.DepartmentId == DepartmentId && x.IsDeleted == false))
			{
				model.Message = "ERROR: Can only have 1 default call priorty and there already is a call priority marked as default for your department.";
				return View(model);
			}

			if (priotiries.Any(x => x.Name == model.CallPriority.Name && x.IsDeleted == false))
			{
				model.Message = "ERROR: Cannot have duplicate Call Priority names.";
				return View(model);
			}

			//if (pushfileToUpload != null && pushfileToUpload.Length > 0)
			//{
			//	var extenion = Path.GetExtension(pushfileToUpload.FileName);

			//	if (!String.IsNullOrWhiteSpace(extenion))
			//		extenion = extenion.ToLower();

			//	if (extenion != ".mp3")
			//		ModelState.AddModelError("pushfileToUpload", string.Format("Audio file type ({0}) is not supported for Push Notifications.", extenion));

			//	if (pushfileToUpload.Length > 1000000)
			//		ModelState.AddModelError("pushfileToUpload", "Android Push Audio file is too large, must be smaller then 1MB.");
			//}

			//if (iOSPushfileToUpload != null && iOSPushfileToUpload.Length > 0)
			//{
			//	var extenion = Path.GetExtension(iOSPushfileToUpload.FileName);

			//	if (!String.IsNullOrWhiteSpace(extenion))
			//		extenion = extenion.ToLower();

			//	if (extenion != ".caf")
			//		ModelState.AddModelError("iOSPushfileToUpload", string.Format("Audio file type ({0}) is not supported for iOS Push Notifications.", extenion));

			//	if (iOSPushfileToUpload.Length > 1000000)
			//		ModelState.AddModelError("iOSPushfileToUpload", "iOS Push Audio file is too large, must be smaller then 1MB.");

			//	//var fileAudioLength = await _audioValidatorProvider.GetWavFileDuration(pushfileToUpload.OpenReadStream());
			//	//if (fileAudioLength == null)
			//	//	ModelState.AddModelError("iOSPushfileToUpload", string.Format("Audio file type ({0}) is not supported for Push Notifications. CAF Files are required.", extenion));
			//	//else if (fileAudioLength != null && fileAudioLength.Value > new TimeSpan(0, 0, 25))
			//	//	ModelState.AddModelError("iOSPushfileToUpload", string.Format("iOS Push audio file length is longer then 25 seconds. iOS Push notification sounds must be 25 seconds or shorter.", extenion));
			//}

			if (alertfileToUpload != null && alertfileToUpload.Length > 0)
			{
				var extenion = Path.GetExtension(alertfileToUpload.FileName);

				if (!String.IsNullOrWhiteSpace(extenion))
					extenion = extenion.ToLower();

				if (extenion != ".wav")
					ModelState.AddModelError("alertfileToUpload", string.Format("Audio file type ({0}) is not supported for Alert Notifications.", extenion));

				if (alertfileToUpload.Length > 1000000)
					ModelState.AddModelError("alertfileToUpload", "Push Audio file is too large, must be smaller then 1MB.");
			}

			if (String.IsNullOrWhiteSpace(model.CallPriority.Name))
			{
				ModelState.AddModelError("CallPriority_Name", "You must specify a call priority name");
			}

			if (ModelState.IsValid)
			{
				//if (alertfileToUpload != null && alertfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[alertfileToUpload.OpenReadStream().Length];
				//	alertfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	model.CallPriority.ShortNotificationSound = uploadedFile;
				//}

				//if (pushfileToUpload != null && pushfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[pushfileToUpload.OpenReadStream().Length];
				//	pushfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	model.CallPriority.PushNotificationSound = uploadedFile;
				//}

				//if (iOSPushfileToUpload != null && iOSPushfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[iOSPushfileToUpload.OpenReadStream().Length];
				//	iOSPushfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	model.CallPriority.IOSPushNotificationSound = uploadedFile;
				//}

				model.CallPriority.DepartmentId = DepartmentId;
				model.CallPriority.BaseType = ValidClass<CallPriority>(model.CallPriority.BaseType);
				// No dispatch code reads these flags, so the form no longer shows them; a new priority stores the values the
				// built-in priorities and the onboarding import use (email calls page units through DepartmentSettingTypes 154).
				model.CallPriority.DispatchPersonnel = true;
				model.CallPriority.DispatchUnits = true;
				model.CallPriority.ForceNotifyAllPersonnel = false;

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CallPriorityAdded;
				auditEvent.After = model.CallPriority.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _callsService.SaveCallPriorityAsync(model.CallPriority, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}


			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteCallPriority(int priorityId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserDeleteCallPriorityAsync(UserId, priorityId))
				return Unauthorized();

			var priority = await _callsService.GetCallPrioritiesByIdAsync(DepartmentId, priorityId, true);

			if (priority != null)
			{
				var auditEvent = new AuditEvent();
				auditEvent.Before = priority.CloneJsonToString();

				priority.IsDeleted = true;

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CallPriorityRemoved;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _callsService.SaveCallPriorityAsync(priority, cancellationToken);
				ReportProtocolTriggers(await _protocolsService.GetTriggersForPriorityAsync(DepartmentId, priorityId), "TriggersRemovedPriority");
			}

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallPriority(int priorityId)
		{
			if (!await _authorizationService.CanUserEditCallPriorityAsync(UserId, priorityId))
				return Unauthorized();

			var model = new EditCallPriorityView();
			model.CallPriority = await _callsService.GetCallPrioritiesByIdAsync(DepartmentId, priorityId, true);

			if (model.CallPriority == null || model.CallPriority.DepartmentId != DepartmentId)
				return Unauthorized();

			model.AlertSounds = model.AudioType.ToSelectListInt();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallPriority(EditCallPriorityView model, IFormFile pushfileToUpload, IFormFile iOSPushfileToUpload, IFormFile alertfileToUpload,
			CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallPriorityAsync(UserId, model.CallPriority.DepartmentCallPriorityId))
				return Unauthorized();

			var priotiries = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId, true);
			if (model.CallPriority.IsDefault && priotiries.Any(x => x.IsDefault && x.DepartmentCallPriorityId != model.CallPriority.DepartmentCallPriorityId))
			{
				model.Message = "ERROR: Can only have 1 default call priorty and there already is a call priority marked as default for your department.";
				return View(model);
			}

			//if (pushfileToUpload != null && pushfileToUpload.Length > 0)
			//{
			//	var extenion = Path.GetExtension(pushfileToUpload.FileName);

			//	if (!String.IsNullOrWhiteSpace(extenion))
			//		extenion = extenion.ToLower();

			//	if (extenion != "wav")
			//		ModelState.AddModelError("pushfileToUpload", string.Format("Audio file type ({0}) is not supported for Push Notifications.", extenion));

			//	if (pushfileToUpload.Length > 1000000)
			//		ModelState.AddModelError("pushfileToUpload", "Push Audio file is too large, must be smaller then 1MB.");
			//}

			//if (iOSPushfileToUpload != null && iOSPushfileToUpload.Length > 0)
			//{
			//	var extenion = Path.GetExtension(iOSPushfileToUpload.FileName);

			//	if (!String.IsNullOrWhiteSpace(extenion))
			//		extenion = extenion.ToLower();

			//	if (extenion != ".caf")
			//		ModelState.AddModelError("iOSPushfileToUpload", string.Format("Audio file type ({0}) is not supported for iOS Push Notifications.", extenion));

			//	if (iOSPushfileToUpload.Length > 1000000)
			//		ModelState.AddModelError("iOSPushfileToUpload", "iOS Push Audio file is too large, must be smaller then 1MB.");

			//	//var fileAudioLength = await _audioValidatorProvider.GetWavFileDuration(pushfileToUpload.OpenReadStream());
			//	//if (fileAudioLength == null)
			//	//	ModelState.AddModelError("iOSPushfileToUpload", string.Format("Audio file type ({0}) is not supported for Push Notifications. CAF Files are required.", extenion));
			//	//else if (fileAudioLength != null && fileAudioLength.Value > new TimeSpan(0, 0, 25))
			//	//	ModelState.AddModelError("iOSPushfileToUpload", string.Format("iOS Push audio file length is longer then 25 seconds. iOS Push notification sounds must be 25 seconds or shorter.", extenion));
			//}

			//if (alertfileToUpload != null && alertfileToUpload.Length > 0)
			//{
			//	var extenion = Path.GetExtension(alertfileToUpload.FileName);

			//	if (!String.IsNullOrWhiteSpace(extenion))
			//		extenion = extenion.ToLower();

			//	if (extenion != "wav")
			//		ModelState.AddModelError("alertfileToUpload", string.Format("Audio file type ({0}) is not supported for Alert Notifications.", extenion));

			//	if (alertfileToUpload.Length > 1000000)
			//		ModelState.AddModelError("alertfileToUpload", "Push Audio file is too large, must be smaller then 1MB.");
			//}

			if (ModelState.IsValid)
			{
				var priority = await _callsService.GetCallPrioritiesByIdAsync(DepartmentId, model.CallPriority.DepartmentCallPriorityId, true);

				var auditEvent = new AuditEvent();
				auditEvent.Before = priority.CloneJsonToString();

				priority.Name = model.CallPriority.Name;
				priority.Color = model.CallPriority.Color;
				priority.IsDefault = model.CallPriority.IsDefault;
				// DispatchPersonnel, DispatchUnits and ForceNotifyAllPersonnel are not on the form (no dispatch code reads them):
				// the stored values are kept, as the APIs still return them.
				priority.Tone = model.CallPriority.Tone;
				priority.BaseType = ValidClass<CallPriority>(model.CallPriority.BaseType);

				//if (alertfileToUpload != null && alertfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[alertfileToUpload.OpenReadStream().Length];
				//	alertfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	priority.ShortNotificationSound = uploadedFile;
				//}

				//if (pushfileToUpload != null && pushfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[pushfileToUpload.OpenReadStream().Length];
				//	pushfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	priority.PushNotificationSound = uploadedFile;
				//}


				//if (iOSPushfileToUpload != null && iOSPushfileToUpload.Length > 0)
				//{
				//	byte[] uploadedFile = new byte[iOSPushfileToUpload.OpenReadStream().Length];
				//	iOSPushfileToUpload.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

				//	model.CallPriority.IOSPushNotificationSound = uploadedFile;
				//}

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.CallPriorityEdited;
				auditEvent.After = priority.CloneJsonToString();
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _callsService.SaveCallPriorityAsync(priority, cancellationToken);
				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		#endregion Call Priority

		#region Certification Types

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteCertificationType(int certificationTypeId, CancellationToken cancellationToken)
		{
			if (await _businessOperationsAccess.IsEnabledAsync(DepartmentId))
				return NotFound();

			if (certificationTypeId <= 0)
				return RedirectToAction("Types", "Department", new { Area = "User" });

			if (!await _authorizationService.CanUserDeleteCertificationTypeAsync(UserId, certificationTypeId))
				return Unauthorized();

			try
			{
				// The service audits the delete (as this user), only once it has actually happened.
				await _certificationService.DeleteCertificationTypeByIdAsync(certificationTypeId, UserId, cancellationToken);
			}
			catch (InvalidOperationException ex) when (ex.Message.StartsWith("certifications_", StringComparison.Ordinal))
			{
				// A type a role requirement or live record still references is refused (certifications_type_in_use):
				// the Types page shows the reason instead of a 500.
				TempData["CertificationTypeRefused"] = ex.Message;
			}

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCertificationType()
		{
			if (await _businessOperationsAccess.IsEnabledAsync(DepartmentId))
				return RedirectToAction("Types", "Certifications", new { area = "User" });

			if (!await _authorizationService.CanUserAddCertificationTypeAsync(UserId))
				return Unauthorized();

			var model = new NewCertificationTypeView();
			model.Type = new DepartmentCertificationType();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCertificationType(NewCertificationTypeView model, CancellationToken cancellationToken)
		{
			if (await _businessOperationsAccess.IsEnabledAsync(DepartmentId))
				return NotFound();

			if (!await _authorizationService.CanUserAddCertificationTypeAsync(UserId))
				return Unauthorized();

			if (String.IsNullOrEmpty(model.Type.Type))
				ModelState.AddModelError("NewCertificationType", "You Must specify the new certification type.");

			if (await _certificationService.DoesCertificationTypeAlreadyExistAsync(DepartmentId, model.Type.Type))
				ModelState.AddModelError("Name", "Supplied new Certification Type already exists, please change the name of the Certification Type and try again.");

			if (ModelState.IsValid)
			{
				// The service audits the add as this user.
				await _certificationService.SaveNewCertificationTypeAsync(model.Type.Type.Trim(), DepartmentId, UserId, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		#endregion Certification Types

		#region Document Types

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewDocumentType()
		{
			if (!await _authorizationService.CanUserAddDocumentTypeAsync(UserId))
				return Unauthorized();

			var model = new NewDocumentCategoryView();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewDocumentType(NewDocumentCategoryView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserAddDocumentTypeAsync(UserId))
				return Unauthorized();

			if (String.IsNullOrEmpty(model.Name))
				ModelState.AddModelError("Name", "You Must specify the new document category name.");

			if (await _documentsService.DoesDocumentCategoryAlreadyExistAsync(DepartmentId, model.Name))
				ModelState.AddModelError("Name", "Supplied new Document Category already exists, please change the category name and try again.");

			if (ModelState.IsValid)
			{
				var category = new DocumentCategory();
				category.DepartmentId = DepartmentId;
				category.AddedById = UserId;
				category.AddedOn = DateTime.UtcNow;
				category.Name = model.Name.Trim();

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = category.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.DocumentCategoryAdded;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _documentsService.SaveDocumentCategoryAsync(category, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteDocumentType(string documentTypeId, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(documentTypeId))
				return RedirectToAction("Types", "Department", new { Area = "User" });

			if (!await _authorizationService.CanUserDeleteDocumentTypeAsync(UserId, documentTypeId))
				return Unauthorized();

			var type = await _documentsService.GetDocumentCategoryByIdAsync(documentTypeId);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = type.CloneJsonToString();
			auditEvent.Type = AuditLogTypes.DocumentCategoryRemoved;
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _documentsService.DeleteDocumentCategoryAsync(type, cancellationToken);

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		#endregion Document Types

		#region Note Types

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewNoteType()
		{
			if (!await _authorizationService.CanUserAddNoteTypeAsync(UserId))
				return Unauthorized();

			var model = new NewNoteCategoryView();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewNoteType(NewNoteCategoryView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserAddNoteTypeAsync(UserId))
				return Unauthorized();

			if (String.IsNullOrEmpty(model.Name))
				ModelState.AddModelError("Name", "You Must specify the new note category name.");

			if (await _notesService.DoesNoteTypeAlreadyExistAsync(DepartmentId, model.Name))
				ModelState.AddModelError("Name", "Supplied new Note Type already exists, please change the type name and try again.");

			if (ModelState.IsValid)
			{
				var category = new NoteCategory();
				category.DepartmentId = DepartmentId;
				category.AddedById = UserId;
				category.AddedOn = DateTime.UtcNow;
				category.Name = model.Name.Trim();

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = category.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.NoteCategoryAdded;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _notesService.SaveNoteCategoryAsync(category, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteNoteType(string noteTypeId, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(noteTypeId))
				return RedirectToAction("Types", "Department", new { Area = "User" });

			if (!await _authorizationService.CanUserDeleteNoteTypeAsync(UserId, noteTypeId))
				return Unauthorized();

			var type = await _notesService.GetNoteCategoryByIdAsync(noteTypeId);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = type.CloneJsonToString();
			auditEvent.Type = AuditLogTypes.NoteCategoryRemoved;
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _notesService.DeleteNoteCategoryAsync(type, cancellationToken);

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		#endregion Note Types

		#region List Ordering

		// Personnel list ordering is a department setting like the types above: department admins only.
		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> ListOrdering()
		{
			var model = new ListOrderingView();
			model.AllPersonnelStatuses = await _customStateService.GetCustomPersonnelStatusesOrDefaultsAsync(DepartmentId);
			model.PersonnelStatusOrders = await _departmentSettingsService.GetDepartmentPersonnelListStatusSortOrderAsync(DepartmentId);

			if (model.PersonnelStatusOrders == null)
				model.PersonnelStatusOrders = new List<PersonnelListStatusOrder>();

			if (model.AllPersonnelStatuses != null)
			{
				var availableStatuses = from status in model.AllPersonnelStatuses
					where !model.PersonnelStatusOrders.Select(x => x.StatusId).Contains(status.CustomStateDetailId)
					select status;

				model.AvailablePersonnelStatuses = availableStatuses.ToList();
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> SavePersonnelStatusListOrdering(IFormCollection form, CancellationToken cancellationToken)
		{
			List<int> options = (from object key in form.Keys
				where key.ToString().StartsWith("personnelStatus_")
				select int.Parse(key.ToString().Replace("personnelStatus_", ""))).ToList();

			if (options != null || options.Any())
			{
				var personnelStatusOrdering = new List<PersonnelListStatusOrder>();

				foreach (var i in options)
				{
					if (form.ContainsKey("personnelStatus_" + i))
					{
						var weight = form["personnelStatus_" + i];
						var statusId = form["personnelStatusValue_" + i];

						var statusOrder = new PersonnelListStatusOrder();
						statusOrder.Weight = int.Parse(weight);
						statusOrder.StatusId = int.Parse(statusId);

						personnelStatusOrdering.Add(statusOrder);
					}
				}

				if (personnelStatusOrdering.Any())
					personnelStatusOrdering = personnelStatusOrdering.OrderBy(x => x.Weight).ToList();

				await _departmentSettingsService.SetDepartmentPersonnelListStatusSortOrderAsync(DepartmentId, personnelStatusOrdering, cancellationToken);
			}

			return RedirectToAction("ListOrdering");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeletePersonnelListStatus(int statusId, CancellationToken cancellationToken)
		{
			var personnelStatusOrders = await _departmentSettingsService.GetDepartmentPersonnelListStatusSortOrderAsync(DepartmentId);

			personnelStatusOrders.RemoveAll(x => x.StatusId == statusId);

			if (personnelStatusOrders.Any())
				personnelStatusOrders = personnelStatusOrders.OrderBy(x => x.Weight).ToList();

			await _departmentSettingsService.SetDepartmentPersonnelListStatusSortOrderAsync(DepartmentId, personnelStatusOrders, cancellationToken);

			return RedirectToAction("ListOrdering");
		}

		#endregion List Ordering

		#region Contact Note Types

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewContactNoteType()
		{
			if (!await _authorizationService.CanUserAddNoteTypeAsync(UserId))
				return Unauthorized();

			var model = new NewContactNoteCategoryView();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewContactNoteType(NewContactNoteCategoryView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserAddNoteTypeAsync(UserId))
				return Unauthorized();

			if (String.IsNullOrEmpty(model.Name))
				ModelState.AddModelError("Name", "You Must specify the new contact note type name.");

			if (!String.IsNullOrEmpty(model.Name) && await _contactsService.DoesContactNoteTypeAlreadyExistAsync(DepartmentId, model.Name))
				ModelState.AddModelError("Name", "Supplied new Contact Note Type already exists, please change the type name and try again.");

			if (ModelState.IsValid)
			{
				var type = new ContactNoteType();
				type.DepartmentId = DepartmentId;
				type.AddedByUserId = UserId;
				type.AddedOn = DateTime.UtcNow;
				type.Name = model.Name.Trim();
				type.Color = model.Color?.Trim();

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = type.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.ContactNoteTypeAdded;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _contactsService.SaveContactNoteTypeAsync(type, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteContactNoteType(string contactNoteTypeId, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(contactNoteTypeId))
				return RedirectToAction("Types", "Department", new { Area = "User" });

			if (!await _authorizationService.CanUserDeleteContactNoteTypeAsync(UserId, contactNoteTypeId))
				return Unauthorized();

			var type = await _contactsService.GetContactNoteTypeByIdAsync(contactNoteTypeId);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = type.CloneJsonToString();
			auditEvent.Type = AuditLogTypes.ContactNoteTypeRemoved;
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _contactsService.DeleteContactNoteTypeAsync(type, cancellationToken);

			return RedirectToAction("Types", "Department", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditContactNoteType(string typeId)
		{
			if (!await _authorizationService.CanUserAddNoteTypeAsync(UserId))
				return Unauthorized();

			var type = await _contactsService.GetContactNoteTypeByIdAsync(typeId);

			if (!await _authorizationService.CanUserEditContactNoteTypeAsync(UserId, typeId))
				return Unauthorized();

			var model = new NewContactNoteCategoryView();
			model.TypeId = type.ContactNoteTypeId;
			model.Name = type.Name;
			model.Color = type.Color;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditContactNoteType(NewContactNoteCategoryView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditContactNoteTypeAsync(UserId, model.TypeId))
				return Unauthorized();

			if (String.IsNullOrEmpty(model.Name))
				ModelState.AddModelError("Name", "You Must specify the new contact note type name.");

			// The edited type is left out of the check, so its colour can change while its name stays.
			var noteTypes = await _contactsService.GetContactNoteTypesByDepartmentIdAsync(DepartmentId);
			if (!String.IsNullOrEmpty(model.Name) && noteTypes != null && noteTypes.Any(x => x.ContactNoteTypeId != model.TypeId && x.Name == model.Name.Trim()))
				ModelState.AddModelError("Name", "Supplied new Contact Note Type already exists, please change the type name and try again.");

			if (ModelState.IsValid)
			{
				var type = await _contactsService.GetContactNoteTypeByIdAsync(model.TypeId);
				type.DepartmentId = DepartmentId;
				type.EditedByUserId = UserId;
				type.EditedOn = DateTime.UtcNow;
				type.Name = model.Name.Trim();
				type.Color = model.Color?.Trim();

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = type.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.ContactNoteTypeEdited;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _contactsService.SaveContactNoteTypeAsync(type, cancellationToken);

				return RedirectToAction("Types", "Department", new { Area = "User" });
			}

			return View(model);
		}

		#endregion Contact Note Types

		#region Enhanced AI Base Type Suggestions

		// Fetched by the edit pages after they render, so a page never waits on the decision model. A suggestion is only shown:
		// the class is set when the administrator picks it and saves. No suggestion (null) when the department is not entitled to
		// Enhanced AI, the keyword suggester already has one, or the model is unavailable or unsure.

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> GetCallTypeAiSuggestion(int callTypeId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserModifyCallTypeAsync(UserId, callTypeId))
				return Unauthorized();

			var callType = await _callsService.GetCallTypeByIdAsync(callTypeId);
			if (callType == null || callType.DepartmentId != DepartmentId)
				return Unauthorized();

			var suggestions = await _baseTypeAiSuggestions.SuggestCallTypeClassesAsync(DepartmentId, new[] { callType }, cancellationToken);
			return Json(new { baseType = suggestions.TryGetValue(callTypeId, out var baseType) ? baseType : (int?)null });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> GetUnitTypeAiSuggestion(int unitTypeId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditUnitTypeAsync(UserId, unitTypeId))
				return Unauthorized();

			var unitType = await _unitsService.GetUnitTypeByIdAsync(unitTypeId);
			if (unitType == null || unitType.DepartmentId != DepartmentId)
				return Unauthorized();

			var suggestions = await _baseTypeAiSuggestions.SuggestUnitTypeClassesAsync(DepartmentId, new[] { unitType }, cancellationToken);
			return Json(new { baseType = suggestions.TryGetValue(unitTypeId, out var baseType) ? baseType : (int?)null });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> GetCallPriorityAiSuggestion(int priorityId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditCallPriorityAsync(UserId, priorityId))
				return Unauthorized();

			var priority = await _callsService.GetCallPrioritiesByIdAsync(DepartmentId, priorityId, true);
			if (priority == null || priority.DepartmentId != DepartmentId)
				return Unauthorized();

			var suggestions = await _baseTypeAiSuggestions.SuggestCallPrioritiesAsync(DepartmentId, new[] { priority }, cancellationToken);
			return Json(new { baseType = suggestions.TryGetValue(priorityId, out var baseType) ? baseType : (int?)null });
		}

		#endregion Enhanced AI Base Type Suggestions
	}
}
