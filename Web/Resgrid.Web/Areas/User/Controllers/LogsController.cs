using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Logs;
using Resgrid.Web.Areas.User.Models.Personnel;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using Resgrid.Model.Providers;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class LogsController : SecureBaseController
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
		private readonly IEventAggregator _eventAggregator;
		private readonly IUnitsService _unitsService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IRecordsCutoverService _recordsCutoverService;
		private readonly IDepartmentTerminology _terms;

		public LogsController(IDepartmentsService departmentsService, IUsersService usersService, ICallsService callsService,
			IDepartmentGroupsService departmentGroupsService, ICommunicationService communicationService, IQueueService queueService,
			Model.Services.IAuthorizationService authorizationService, IWorkLogsService workLogsService, IEventAggregator eventAggregator,
			IUnitsService unitsService, IProtectedReadService protectedReadService, IRecordsCutoverService recordsCutoverService,
			IDepartmentTerminology terms)
		{
			_terms = terms;
			_recordsCutoverService = recordsCutoverService;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_callsService = callsService;
			_departmentGroupsService = departmentGroupsService;
			_communicationService = communicationService;
			_queueService = queueService;
			_authorizationService = authorizationService;
			_workLogsService = workLogsService;
			_eventAggregator = eventAggregator;
			_unitsService = unitsService;
			_protectedReadService = protectedReadService;
		}
		#endregion Private Members and Constructors

		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> Index()
		{
			LogsIndexView model = new LogsIndexView();
			model.CallLogs = await _workLogsService.GetAllCallLogsForUserAsync(UserId);

			// The index lists narratives across every call the member logged; cataloged, so resolved
			// rather than rendered as ciphertext.
			await _protectedReadService.ResolveCallLogsForReadAsync(DepartmentId, model.CallLogs,
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);
			model.WorkLogs = await _workLogsService.GetAllLogsForUserAsync(UserId);
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.LegacyReadOnly = await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId);

			model.Years = new List<SelectListItem>();

			var years = await _workLogsService.GetLogYearsByDeptartmentAsync(DepartmentId);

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

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_Create)]
		public async Task<IActionResult> NewLog()
		{
			// After Records activation legacy Logs are read-only (RMS plan section 4.1); the service boundary denies too.
			if (await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
				return RedirectToAction("Index");

			var model = new NewLogView();
			await PopulateLogViewModel(model);
			model.Log = new Log();

			if (model.Call == null)
				model.Call = new Call();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Log_Create)]
		public async Task<IActionResult> NewLog(NewLogView model, IFormCollection form, ICollection<IFormFile> files, CancellationToken cancellationToken)
		{
			if (await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
				return RedirectToAction("Index");

			await PopulateLogViewModel(model);

			if (model.LogType == LogTypes.Work && String.IsNullOrWhiteSpace(form["nonUnitPersonnel"]))
			{
				model.ErrorMessage = ScreenTexts.Get("Logs.WorkLogPersonRequired");
				return View(model);
			}

			try
			{
				try
				{
					if (files != null && files.Any())
					{
						foreach (var file in files)
						{
							if (file != null && !String.IsNullOrWhiteSpace(file.FileName))
							{
								string extension = Path.GetExtension(file.FileName);

								if (!String.IsNullOrWhiteSpace(extension))
									extension = extension.ToLower();

								if (extension != ".jpg" && extension != ".jpeg" && extension != ".png" && extension != ".gif" && extension != ".pdf" &&
										extension != ".doc" && extension != ".docx" && extension != ".ppt" && extension != ".pptx" && extension != ".pps" &&
										extension != ".ppsx" && extension != ".odt" && extension != ".xls" && extension != ".xlsx" && extension != ".txt" && extension != ".rtf")
									model.ErrorMessage = ScreenTexts.Get("Msg.Profile.FileTypeInvalid", extension);

								if (file.Length > 10000000)
									model.ErrorMessage = ScreenTexts.Get("Msg.Profile.FileTooLarge");
							}
						}
					}
				}
				catch { }

				if (!String.IsNullOrWhiteSpace(model.ErrorMessage))
					return View(model);

				// Get all unit blocks in the report
				List<int> unitsInReport = (from object key in form.Keys where key.ToString().StartsWith("unit_personnel_") select int.Parse(key.ToString().Replace("unit_personnel_", ""))).ToList();

				// Always a new log: a posted id would make the save update that row, whichever department owns it.
				model.Log.LogId = 0;
				model.Log.LoggedByUserId = UserId;
				model.Log.DepartmentId = model.Department.DepartmentId;
				model.Log.Narrative = System.Net.WebUtility.HtmlDecode(model.Log.Narrative);
				model.Log.Cause = System.Net.WebUtility.HtmlDecode(model.Log.Cause);
				model.Log.InitialReport = System.Net.WebUtility.HtmlDecode(model.Log.InitialReport);
				model.Log.LogType = (int)model.LogType;
				// Set below for the types that link a call, after the call was checked.
				model.Log.CallId = null;

				if (model.Log.StationGroupId == 0)
					model.Log.StationGroupId = null;

				// Ids come off the form: another department's station, units and people are left out of the log.
				if (model.Log.StationGroupId.HasValue && (await _departmentGroupsService.GetGroupByIdAsync(model.Log.StationGroupId.Value))?.DepartmentId != DepartmentId)
					model.Log.StationGroupId = null;

				var ownUnitIds = new HashSet<int>((await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId) ?? new List<Unit>()).Select(u => u.UnitId));
				var ownUserIds = new HashSet<string>((await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>()).Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);
				ownUserIds.UnionWith(model.Users.Keys);
				ownUserIds.Remove(String.Empty);
				unitsInReport.RemoveAll(unitId => !ownUnitIds.Contains(unitId));

				if (!String.IsNullOrWhiteSpace(model.Log.OfficerUserId) && !ownUserIds.Contains(model.Log.OfficerUserId))
					model.Log.OfficerUserId = null;

				if (!String.IsNullOrWhiteSpace(model.Log.InvestigatedByUserId) && !ownUserIds.Contains(model.Log.InvestigatedByUserId))
					model.Log.InvestigatedByUserId = null;

				model.Log.Units = new Collection<LogUnit>();
				model.Log.Users = new Collection<LogUser>();

				if (String.IsNullOrWhiteSpace(model.Log.InvestigatedByUserId))
					model.Log.InvestigatedByUserId = null;

				if (model.Log.StationGroupId.HasValue && model.Log.StationGroupId.Value == 0)
					model.Log.StationGroupId = null;

				if (model.LogType == LogTypes.Run)
				{
					// Times come off the form in the department's local time, everything is stored in UTC.
					model.Call.LoggedOn = ConvertLogTimeToUtc(model.Call.LoggedOn, model.Department);

					if (model.CallId == 0)
					{
						// A Run log without a call creates one, so it needs what Dispatch/NewCall needs.
						if (!User.HasClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create) ||
							!await _authorizationService.CanUserCreateCallAsync(UserId, DepartmentId))
							return Unauthorized();

						model.Call.CallId = 0;
						model.Call.DepartmentId = DepartmentId;
						model.Call.ReportingUserId = UserId;
						model.Call.Priority = (int)model.CallPriority;

						if (model.Call.Type == "No Type")
							model.Call.Type = null;

						model.Call = await _callsService.SaveCallAsync(model.Call, cancellationToken);
						model.Log.CallId = model.Call.CallId;
						model.Log.StartedOn = model.Call.LoggedOn;
					}
					else
					{
						// The Run log overwrites the linked call's details, so it needs what Dispatch/UpdateCall needs.
						var call = await _callsService.GetCallByIdAsync(model.CallId);

						if (call == null || call.DepartmentId != DepartmentId ||
							!User.HasClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update) ||
							!await _authorizationService.CanUserEditCallAsync(UserId, model.CallId))
							return Unauthorized();

						call.Priority = (int)model.CallPriority;
						call.NatureOfCall = model.Call.NatureOfCall;
						call.Address = model.Call.Address;
						call.LoggedOn = model.Call.LoggedOn;
						call.Name = model.Call.Name;

						if (model.Call.Type == "No Type")
							call.Type = null;
						else
							call.Type = model.Call.Type;

						model.Call = await _callsService.SaveCallAsync(call, cancellationToken);
						model.Log.CallId = model.Call.CallId;
					}
				}

				if (model.LogType == LogTypes.Work)
				{
					var startedOn = form["Log.StartedOn"];
					var endedOn = form["Log.EndedOn"];

					if (!String.IsNullOrWhiteSpace(startedOn))
						model.Log.StartedOn = ParseLogTimeToUtc(startedOn, model.Department);

					if (!String.IsNullOrWhiteSpace(endedOn))
						model.Log.EndedOn = ParseLogTimeToUtc(endedOn, model.Department);
				}

				if (model.LogType == LogTypes.Meeting)
				{
					var startedOn = form["Log.StartedOn"];
					var endedOn = form["Log.EndedOn"];

					if (!String.IsNullOrWhiteSpace(startedOn))
						model.Log.StartedOn = ParseLogTimeToUtc(startedOn, model.Department);

					if (!String.IsNullOrWhiteSpace(endedOn))
						model.Log.EndedOn = ParseLogTimeToUtc(endedOn, model.Department);
				}

				if (model.LogType == LogTypes.Coroner)
				{
					var startedOn = form["coronerDate"];
					var caseNumber = form["caseNumber"];
					var coronerInstructors = form["coronerInstructors"];
					var coronerDestination = form["coronerDestination"];
					var coronerOthers = form["coronerOthers"];

					if (!String.IsNullOrWhiteSpace(startedOn))
						model.Log.StartedOn = ParseLogTimeToUtc(startedOn, model.Department);

					if (!String.IsNullOrWhiteSpace(caseNumber))
						model.Log.ExternalId = caseNumber;

					if (!String.IsNullOrWhiteSpace(coronerInstructors))
						model.Log.Instructors = coronerInstructors;

					if (!String.IsNullOrWhiteSpace(coronerDestination))
						model.Log.Location = coronerDestination;

					if (!String.IsNullOrWhiteSpace(coronerOthers))
						model.Log.OtherPersonnel = coronerOthers;
				}

				if (model.LogType == LogTypes.Callback)
				{
					// Only a call in this department can be linked.
					if (model.CallId != 0)
					{
						var callbackCall = await _callsService.GetCallByIdAsync(model.CallId);

						if (callbackCall == null || callbackCall.DepartmentId != DepartmentId)
							return Unauthorized();

						model.Log.CallId = model.CallId;
					}
				}

				foreach (var i in unitsInReport)
				{
					var unit = new LogUnit();
					unit.UnitId = i;

					if (!string.IsNullOrWhiteSpace(form["unit_dispatchtime_" + i]))
						unit.Dispatched = ParseLogTimeToUtc(form["unit_dispatchtime_" + i], model.Department);

					if (!string.IsNullOrWhiteSpace(form["unit_enroutetime_" + i]))
						unit.Enroute = ParseLogTimeToUtc(form["unit_enroutetime_" + i], model.Department);

					if (!string.IsNullOrWhiteSpace(form["unit_onscenetime_" + i]))
						unit.OnScene = ParseLogTimeToUtc(form["unit_onscenetime_" + i], model.Department);

					if (!string.IsNullOrWhiteSpace(form["unit_releasedtime_" + i]))
						unit.Released = ParseLogTimeToUtc(form["unit_releasedtime_" + i], model.Department);

					if (!string.IsNullOrWhiteSpace(form["unit_inquarterstime_" + i]))
						unit.InQuarters = ParseLogTimeToUtc(form["unit_inquarterstime_" + i], model.Department);

					model.Log.Units.Add(unit);

					if (!string.IsNullOrWhiteSpace(form["unit_personnel_" + i]))
					{
						var personnelIds = form["unit_personnel_" + i].ToString().Split(char.Parse(","));

						foreach (var personnelId in personnelIds.Where(ownUserIds.Contains))
						{
							var logUser = new LogUser();
							logUser.UserId = personnelId;
							logUser.UnitId = i;

							model.Log.Users.Add(logUser);
						}
					}
				}

				if (!string.IsNullOrWhiteSpace(form["nonUnitPersonnel"]))
				{
					var personnelIds = form["nonUnitPersonnel"].ToString().Split(char.Parse(","));

					foreach (var personnelId in personnelIds.Where(ownUserIds.Contains))
					{
						var logUser = new LogUser();
						logUser.UserId = personnelId;

						model.Log.Users.Add(logUser);
					}
				}

				var savedLog = await _workLogsService.SaveLogAsync(model.Log, cancellationToken);

				try
				{
					if (files != null)
					{
						foreach (var file in files)
						{
							if (file != null && file.Length > 0)
							{
								LogAttachment attachment = new LogAttachment();
								attachment.LogId = savedLog.LogId;
								attachment.Type = file.ContentType;
								attachment.FileName = file.FileName;

								byte[] uploadedFile = new byte[file.OpenReadStream().Length];
								file.OpenReadStream().Read(uploadedFile, 0, uploadedFile.Length);

								attachment.Data = uploadedFile;
								attachment.UserId = UserId;
								attachment.Timestamp = DateTime.UtcNow;

								await _workLogsService.SaveLogAttachmentAsync(attachment, cancellationToken);
							}
						}
					}
				}
				catch { }

				_eventAggregator.SendMessage<LogAddedEvent>(new LogAddedEvent() { DepartmentId = DepartmentId, Log = model.Log });

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = savedLog.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.LogCreated;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				model.ErrorMessage = ScreenTexts.Get("Logs.SaveError");
				return View(model);
			}

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> GetLogsList(string year)
		{
			List<LogForListJson> logsJson = new List<LogForListJson>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			// Labels for logged units: deleted ones included.
			var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);
			var unitLookup = units.ToDictionary(u => u.UnitId, u => u.Name);
			// After Records activation the list offers View only; DeleteWorkLog refuses anyway (RMS plan section 4.1).
			var legacyReadOnly = await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId);

			List<Log> logs;
			if (String.IsNullOrWhiteSpace(year))
				logs = await _workLogsService.GetAllLogsForDepartmentAsync(DepartmentId);
			else
				logs = await _workLogsService.GetAllLogsForDepartmentAndYearAsync(DepartmentId, year);

			// Cache calls to avoid duplicate lookups
			var callCache = new Dictionary<int, Call>();

			foreach (var log in logs)
			{
				await _workLogsService.PopulateLogData(log, true, true);

				var logJson = new LogForListJson();
				logJson.LogId = log.LogId;
				logJson.Type = await _terms.RecordTypeAsync(log.LogType ?? 0);

				if (log.StationGroup != null)
					logJson.Group = log.StationGroup.Name;
				else
					logJson.Group = department.Name;

				logJson.LoggedBy = await UserHelper.GetFullNameForUser(personnelNames, null, log.LoggedByUserId);
				logJson.LoggedOn = log.LoggedOn.TimeConverterToString(department);
				logJson.Narrative = ProtectedDataEnvelope.SafeDisplay(log.Narrative) ?? "";

				// Build search terms from related data
				var terms = new List<string>();

				// Personnel names from log users
				if (log.Users != null)
				{
					foreach (var logUser in log.Users)
					{
						var pn = personnelNames.FirstOrDefault(x => x.UserId == logUser.UserId);
						if (pn != null)
							terms.Add(pn.Name);
					}
				}

				// Unit names from log units
				if (log.Units != null)
				{
					foreach (var logUnit in log.Units)
					{
						if (unitLookup.TryGetValue(logUnit.UnitId, out var unitName))
							terms.Add(unitName);
					}
				}

				// Call info
				if (log.CallId.HasValue)
				{
					if (!callCache.TryGetValue(log.CallId.Value, out var call))
					{
						call = await _callsService.GetCallByIdAsync(log.CallId.Value);
						callCache[log.CallId.Value] = call;
					}

					if (call != null)
					{
						// ADP: a protected value must never become a searchable term — an envelope
						// here would both leak ciphertext to the client filter and let a caller
						// match rows by the "rgdp:" prefix. The system-generated number and id stay.
						if (!String.IsNullOrWhiteSpace(call.Name) && !ProtectedDataEnvelope.HasEnvelopePrefix(call.Name))
							terms.Add(call.Name);
						if (!String.IsNullOrWhiteSpace(call.Number))
							terms.Add(call.Number);
						terms.Add(call.CallId.ToString());
						if (!String.IsNullOrWhiteSpace(call.IncidentNumber) && !ProtectedDataEnvelope.HasEnvelopePrefix(call.IncidentNumber))
							terms.Add(call.IncidentNumber);
					}
				}

				// Other searchable fields from the log itself
				if (!String.IsNullOrWhiteSpace(log.Location))
					terms.Add(log.Location);
				if (!String.IsNullOrWhiteSpace(log.ContactName))
					terms.Add(log.ContactName);
				if (!String.IsNullOrWhiteSpace(log.Instructors))
					terms.Add(log.Instructors);
				if (!String.IsNullOrWhiteSpace(log.Course))
					terms.Add(log.Course);
				if (!String.IsNullOrWhiteSpace(log.CourseCode))
					terms.Add(log.CourseCode);
				if (!String.IsNullOrWhiteSpace(log.Cause))
					terms.Add(log.Cause);
				if (!String.IsNullOrWhiteSpace(log.ExternalId))
					terms.Add(log.ExternalId);
				if (!String.IsNullOrWhiteSpace(log.OtherPersonnel))
					terms.Add(log.OtherPersonnel);
				if (!String.IsNullOrWhiteSpace(log.OtherAgencies))
					terms.Add(log.OtherAgencies);
				if (!String.IsNullOrWhiteSpace(log.OtherUnits))
					terms.Add(log.OtherUnits);
				if (!String.IsNullOrWhiteSpace(log.InitialReport))
					terms.Add(log.InitialReport);

				logJson.SearchTerms = String.Join(" ", terms);

				if (!legacyReadOnly && ClaimsAuthorizationHelper.CanDeleteLog() &&
				    (ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || log.LoggedByUserId == UserId ||
				     (log.StationGroupId.HasValue && ClaimsAuthorizationHelper.IsUserGroupAdmin(log.StationGroupId.Value))))
					logJson.CanDelete = true;
				else
					logJson.CanDelete = false;

				logsJson.Add(logJson);
			}

			return Json(logsJson);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Log_Delete)]
		public async Task<IActionResult> DeleteWorkLog(int logId, CancellationToken cancellationToken)
		{
			if (await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
				return RedirectToAction("Index");

			if (!await _authorizationService.CanUserDeleteWorkLogAsync(UserId, logId))
				return Unauthorized();

			var log = await _workLogsService.GetWorkLogByIdAsync(logId);

			if (log == null)
				return NotFound();

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = log.CloneJsonToString();
			auditEvent.Type = AuditLogTypes.LogDeleted;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";

			await _workLogsService.DeleteLogAsync(logId, cancellationToken);

			auditEvent.Successful = true;
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> View(int logId)
		{
			var model = new ViewLogsView();
			model.WorkLog = await _workLogsService.GetWorkLogByIdAsync(logId);

			if (model.WorkLog == null || model.WorkLog.DepartmentId != DepartmentId)
				return RedirectToAction("Index");

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.Attachments = await _workLogsService.GetAttachmentsForLogAsync(logId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			// Labels for logged units: deleted ones included.
			model.Units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);

			// The log narrative, initial report, cause, contact details and location are cataloged
			// (plan 5.2, catalog v3) and this view writes them out with Html.Raw. Without this the
			// page would render rgdp ciphertext straight into the document for a protected
			// department; resolved here so it is either the real value or the REDACTED placeholder.
			await _protectedReadService.ResolveLogsForReadAsync(DepartmentId, new List<Log> { model.WorkLog },
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			if (model.WorkLog.Users != null)
			{
				foreach (var logUser in model.WorkLog.Users)
				{
					if (!model.PersonnelNames.ContainsKey(logUser.UserId))
						model.PersonnelNames[logUser.UserId] = await UserHelper.GetFullNameForUser(logUser.UserId);
				}
			}

			if (!String.IsNullOrWhiteSpace(model.WorkLog.LoggedByUserId) && !model.PersonnelNames.ContainsKey(model.WorkLog.LoggedByUserId))
				model.PersonnelNames[model.WorkLog.LoggedByUserId] = await UserHelper.GetFullNameForUser(model.WorkLog.LoggedByUserId);

			if (!String.IsNullOrWhiteSpace(model.WorkLog.InvestigatedByUserId) && !model.PersonnelNames.ContainsKey(model.WorkLog.InvestigatedByUserId))
				model.PersonnelNames[model.WorkLog.InvestigatedByUserId] = await UserHelper.GetFullNameForUser(model.WorkLog.InvestigatedByUserId);

			// After Records activation the delete path is denied at the controller and the service (RMS plan section
			// 4.1); the page must not offer it either, whoever the viewer is.
			if (ClaimsAuthorizationHelper.CanDeleteLog() && !await _recordsCutoverService.AreLegacyWritesBlockedAsync(DepartmentId))
			{
				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || model.WorkLog.LoggedByUserId == UserId ||
				    (model.WorkLog.StationGroupId.HasValue && ClaimsAuthorizationHelper.IsUserGroupAdmin(model.WorkLog.StationGroupId.Value)))
					model.CanDelete = true;
			}

			return View("ViewLog", model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> LogExport(int logId)
		{
			var model = new LogExportView();
			model.WorkLog = await _workLogsService.GetWorkLogByIdAsync(logId);

			if (model.WorkLog == null || model.WorkLog.DepartmentId != DepartmentId)
				return RedirectToAction("Index");

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.Attachments = await _workLogsService.GetAttachmentsForLogAsync(logId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			// Labels for logged units: deleted ones included.
			model.Units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);

			// Same as the view above: this export renders the cataloged log fields with Html.Raw, so
			// it must never receive ciphertext (plan 5.2, catalog v3).
			await _protectedReadService.ResolveLogsForReadAsync(DepartmentId, new List<Log> { model.WorkLog },
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			if (model.WorkLog.Users != null)
			{
				foreach (var logUser in model.WorkLog.Users)
				{
					if (!model.PersonnelNames.ContainsKey(logUser.UserId))
						model.PersonnelNames[logUser.UserId] = await UserHelper.GetFullNameForUser(logUser.UserId);
				}
			}

			if (!String.IsNullOrWhiteSpace(model.WorkLog.LoggedByUserId) && !model.PersonnelNames.ContainsKey(model.WorkLog.LoggedByUserId))
				model.PersonnelNames[model.WorkLog.LoggedByUserId] = await UserHelper.GetFullNameForUser(model.WorkLog.LoggedByUserId);

			if (!String.IsNullOrWhiteSpace(model.WorkLog.InvestigatedByUserId) && !model.PersonnelNames.ContainsKey(model.WorkLog.InvestigatedByUserId))
				model.PersonnelNames[model.WorkLog.InvestigatedByUserId] = await UserHelper.GetFullNameForUser(model.WorkLog.InvestigatedByUserId);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> TrainingPerMonth()
		{
			List<TrainingMonthJson> logMonths = new List<TrainingMonthJson>();

			CultureInfo culture = new CultureInfo("en-us");
			Calendar calendar = culture.Calendar;
			var logs =
			await _workLogsService.GetAllLogsByDepartmentDateRangeAsync(DepartmentId, LogTypes.Training,
				new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 1), new DateTime(DateTime.UtcNow.Year, 12, 31, 23, 59, 59));

			// Week
			//    Call Type
			//        Call Count

			for (int i = 1; i <= 12; i++)
			{
				var monthLogs =
					logs.Where(x => calendar.GetMonth(x.LoggedOn) == i).GroupBy(x => x.Course);

				foreach (var monthLog in monthLogs)
				{
					var logMonth = new TrainingMonthJson();
					logMonth.MonthNumber = i;
					logMonth.Month = CultureInfo.CurrentUICulture.DateTimeFormat.GetMonthName(i);

					string type = ScreenTexts.Get("Logs.NoCourse");
					if (!String.IsNullOrWhiteSpace(monthLog.Key))
						type = monthLog.Key;

					logMonth.Type = type;
					logMonth.Count = monthLog.ToList().Count;

					logMonths.Add(logMonth);
				}
			}

			return Json(logMonths);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> GetNonUnitPersonnelForLog(int logId)
		{
			var personnelJson = new List<PersonnelForJson>();

			return Json(personnelJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Log_View)]
		public async Task<IActionResult> GetAttachment(int logId, int attachmentId)
		{
			var attachment = await _workLogsService.GetAttachmentByIdAsync(attachmentId);

			if (attachment == null || attachment.LogId != logId)
				return Unauthorized();

			var log = await _workLogsService.GetWorkLogByIdAsync(logId);

			if (log == null || log.DepartmentId != DepartmentId)
				return Unauthorized();

			return new FileContentResult(attachment.Data, attachment.Type)
			{
				FileDownloadName = attachment.FileName
			};
		}

		public PartialViewResult CreateUnitHtmlBlock(int unitId, string unitName)
		{
			var model = new UnitBlockPartialView
			{
				UnitId = unitId,
				UnitName = unitName
			};

			return PartialView("_UnitLogBlockPartial", model);
		}

		/// <summary>
		/// Log timestamps are typed into the form in the department's local time, but every date on
		/// the Log (and the Call) is persisted as UTC and rendered back through TimeConverter. Without
		/// this the entered time was stored verbatim and then shifted again on display.
		/// </summary>
		private static DateTime ParseLogTimeToUtc(string value, Department department)
		{
			return ConvertLogTimeToUtc(DateTime.Parse(value), department);
		}

		private static DateTime ConvertLogTimeToUtc(DateTime localTime, Department department)
		{
			if (department == null || String.IsNullOrWhiteSpace(department.TimeZone) || localTime == DateTime.MinValue)
				return localTime;

			return DateTimeHelpers.ConvertToUtc(localTime, department.TimeZone, true);
		}

		private async Task<NewLogView> PopulateLogViewModel(NewLogView model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.User = _usersService.GetUserById(UserId);
			// Values stay the enum names the form binds; the text is the department's own name for each type (setting 118).
			var logTypes = new List<SelectListItem>();
			foreach (LogTypes type in Enum.GetValues(typeof(LogTypes)))
				logTypes.Add(new SelectListItem { Value = type.ToString(), Text = await _terms.RecordTypeAsync((int)type) });
			model.Types = new SelectList(logTypes, "Value", "Text", model.LogType.ToString());
			model.CallPriorities = model.CallPriority.ToSelectList();
			model.Users.Add(String.Empty, ScreenTexts.Get("Logs.NotApplicable"));
			await model.SetUsers(await _departmentsService.GetAllUsersForDepartment(DepartmentId));
			var groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup
			{
				Name = ScreenTexts.Get("Logs.NotApplicable")
			});
			groups.AddRange(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId));
			model.Stations = groups;

			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = "No Type" });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			// The posted value stays "No Type" (compared when the log is saved); only the shown text is translated.
			model.CallTypes = new SelectList(types.Select(t => new SelectListItem { Value = t.Type, Text = t.CallTypeId == 0 ? ScreenTexts.Get("Lists.NoType") : t.Type }), "Value", "Text");

			return model;
		}
	}
}
