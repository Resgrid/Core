using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.Tasks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM10b on the Tasks pages: completing under the category's policy (photo, L1 or L2 signature), files on the timeline and
	/// their download (the reveal path), promote to a Readiness Pro work order, skipping a recurrence occurrence, the Recurring tab, the board's
	/// bulk reassign and cancel, and the "Task completion and overdue" report (page, CSV, Excel). The service enforces every rule.
	/// </summary>
	public sealed partial class TasksController
	{
		/// <summary>One file (10 MB) plus the form, so uploads are refused by the service's own limit rather than the server's.</summary>
		public const int UploadRequestLimit = DepartmentTaskRules.MaxFileBytes + 512 * 1024;

		private SignatureProof SessionProof() => SignatureProof.SessionOnly(UserId, RequestIp(), Request?.Headers["User-Agent"].ToString());

		/// <summary>The upload as the service's input (null when no file was sent); larger than the limit reads as invalid.</summary>
		internal static async Task<DepartmentTaskFileUpload> UploadAsync(IFormFile file, CancellationToken cancellationToken)
		{
			if (file == null || file.Length == 0) return null;
			if (file.Length > DepartmentTaskRules.MaxFileBytes) throw new DepartmentTaskException(400, "InvalidFile");
			using var buffer = new MemoryStream();
			await file.CopyToAsync(buffer, cancellationToken);
			return new DepartmentTaskFileUpload { FileName = Path.GetFileName(file.FileName), ContentType = file.ContentType, Data = buffer.ToArray() };
		}

		// ---------------------------------------------------------------- completion, files, promote, skip

		/// <summary>Completes with the category's policy: a note, a photo (uploaded here or an attached file), an L1 signature (this session).</summary>
		[HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(UploadRequestLimit), RequestFormLimits(MultipartBodyLengthLimit = UploadRequestLimit)]
		public Task<IActionResult> Complete(string id, int revision, string note, IFormFile photo, string fileId, string statement, CancellationToken cancellationToken = default) =>
			CompleteCoreAsync(id, revision, note, photo, fileId, statement, SessionProof(), cancellationToken);

		/// <summary>Completes a task whose category asks for an L2 signature: the fresh step-up RequiresRecentTwoFactor put on this request.</summary>
		[HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(UploadRequestLimit), RequestFormLimits(MultipartBodyLengthLimit = UploadRequestLimit)]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.Signatures)]
		public Task<IActionResult> CompleteSigned(string id, int revision, string note, IFormFile photo, string fileId, string statement, CancellationToken cancellationToken = default) =>
			CompleteCoreAsync(id, revision, note, photo, fileId, statement, WebStepUpProof.Apply(SessionProof(), HttpContext), cancellationToken);

		private async Task<IActionResult> CompleteCoreAsync(string id, int revision, string note, IFormFile photo, string fileId, string statement, SignatureProof proof, CancellationToken cancellationToken)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(400, "InvalidInput");
			await _tasks.CompleteAsync(Actor, id, revision, new DepartmentTaskCompletionInput
			{
				Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), File = await UploadAsync(photo, cancellationToken), FileId = string.IsNullOrWhiteSpace(fileId) ? null : fileId.Trim(),
				Proof = proof, Statement = string.IsNullOrWhiteSpace(statement) ? null : statement.Trim()
			}, cancellationToken);
			Flash(L("TaskUpdated"));
			return RedirectToAction("View", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(UploadRequestLimit), RequestFormLimits(MultipartBodyLengthLimit = UploadRequestLimit)]
		public async Task<IActionResult> Attach(string id, IFormFile file, string note, CancellationToken cancellationToken = default)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(400, "InvalidInput");
			var upload = await UploadAsync(file, cancellationToken) ?? throw new DepartmentTaskException(400, "InvalidFile");
			await _tasks.AttachFileAsync(Actor, id, upload, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), cancellationToken);
			Flash(L("FileAdded"));
			return RedirectToAction("View", new { id });
		}

		/// <summary>A file of an unprotected department (or one whose grant rides a header).</summary>
		[HttpGet]
		public Task<IActionResult> DownloadFile(string id) => DownloadCoreAsync(id);

		/// <summary>The reveal path: the unlock form posts the grant (bound by the reveal module), as Work Orders' file download does.</summary>
		[HttpPost, ValidateAntiForgeryToken, ActionName("DownloadFile")]
		public Task<IActionResult> DownloadFileWithGrant(string id) => DownloadCoreAsync(id);

		private async Task<IActionResult> DownloadCoreAsync(string id)
		{
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(404, "FileNotFound");
			var file = await _tasks.GetFileAsync(Actor, id) ?? throw new DepartmentTaskException(404, "FileNotFound");
			Response.Headers["X-Content-Type-Options"] = "nosniff";
			// Images and PDFs open inline; the name never reaches a URL.
			return File(file.Data, file.ContentType, file.FileName);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Promote(string id, int revision, string note)
		{
			RequireManager();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(400, "InvalidInput");
			await _tasks.PromoteAsync(Actor, id, revision, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
			Flash(L("TaskPromoted"));
			return RedirectToAction("View", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Skip(string id, int revision, string note, string returnTo = null)
		{
			RequireManager();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(400, "InvalidInput");
			var skipped = await _tasks.SkipOccurrenceAsync(Actor, id, revision, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
			Flash(L("OccurrenceSkipped"));
			return !string.IsNullOrWhiteSpace(returnTo) && returnTo.Length <= 64 && returnTo.All(c => char.IsLetterOrDigit(c) || c == '-')
				? RedirectToAction("EditRecurrence", new { id = returnTo })
				: RedirectToAction("View", new { id = skipped?.Id ?? id });
		}

		// ---------------------------------------------------------------- board bulk actions

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Bulk(TaskBulkForm form)
		{
			RequireManager();
			if (form == null || form.Selected == null || form.Selected.Count == 0) throw new DepartmentTaskException(400, "NothingSelected");
			var items = new List<DepartmentTaskBulkItem>();
			foreach (var value in form.Selected.Where(v => !string.IsNullOrWhiteSpace(v)))
			{
				var colon = value.LastIndexOf(':');
				if (colon <= 0 || !int.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var revision)) throw new DepartmentTaskException(400, "InvalidInput");
				items.Add(new DepartmentTaskBulkItem { TaskId = value.Substring(0, colon), Revision = revision });
			}
			var input = new DepartmentTaskBulkInput { Items = items, Note = string.IsNullOrWhiteSpace(form.Note) ? null : form.Note.Trim() };
			switch (form.BulkAction)
			{
				case "reassign":
					if (!TaskAudienceValue.TryParse(form.Audience, out var kind, out var audienceId) || kind == 0) throw new DepartmentTaskException(400, "InvalidInput");
					input.Action = (int)DepartmentTaskBulkActions.Reassign; input.AudienceKind = kind; input.AudienceId = audienceId;
					break;
				case "cancel":
					input.Action = (int)DepartmentTaskBulkActions.Cancel;
					break;
				default:
					throw new DepartmentTaskException(400, "InvalidInput");
			}
			var result = await _tasks.BulkAsync(Actor, input) ?? new DepartmentTaskBulkResult();
			if (result.Succeeded.Count > 0)
				Flash(string.Format(CultureInfo.CurrentCulture, L("BulkDone"), result.Succeeded.Count));
			if (result.Failed.Count > 0)
				Flash(error: string.Format(CultureInfo.CurrentCulture, L("BulkFailed"), result.Failed.Count,
					string.Join("; ", result.Failed.GroupBy(f => f.Code).Select(g => Message(g.Key) + " (" + g.Count().ToString(CultureInfo.CurrentCulture) + ")"))));
			return RedirectToAction("Board");
		}

		// ---------------------------------------------------------------- recurring tasks

		[HttpGet]
		public async Task<IActionResult> Recurring(bool inactive = false)
		{
			RequireManagerRead();
			var items = await _tasks.GetRecurrencesAsync(Actor, inactive) ?? new List<DepartmentTaskRecurrenceView>();
			return View("Recurring", new TaskRecurringView { Items = items, ShowInactive = inactive, CanWrite = Access.CanManage });
		}

		/// <summary>The recurrence form (blank id: a new one) with the next starts and the open occurrences.</summary>
		[HttpGet]
		public async Task<IActionResult> EditRecurrence(string id = null)
		{
			RequireManagerRead();
			var view = new TaskRecurrenceEditView { CanWrite = Access.CanManage, ProtectionEnforced = _protectionEnforced, Categories = await ActiveCategoriesAsync() };
			if (string.IsNullOrWhiteSpace(id))
			{
				RequireManager();
				view.Input = new TaskRecurrenceFormInput { TimeZoneId = Time.ZoneId, StartDate = Time.Now.Date, Audience = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, UserId) };
			}
			else
			{
				var saved = await _tasks.GetRecurrenceAsync(Actor, id) ?? throw new DepartmentTaskException(404, "RecurrenceNotFound");
				var row = saved.Recurrence;
				view.View = saved;
				view.Locked = saved.DescriptionRedacted;
				view.Input = new TaskRecurrenceFormInput
				{
					Id = row.Id, Title = row.Title, Description = saved.DescriptionRedacted ? null : saved.Description, CategoryId = row.CategoryId, Priority = row.Priority,
					Audience = TaskAudienceValue.Format(row.AudienceKind, row.AudienceId), Frequency = row.Frequency, TimeZoneId = row.TimeZoneId, StartDate = row.StartDate,
					EndDate = row.EndDate, TimesOfDay = saved.TimesOfDay ?? "08:00", Weekdays = Enumerable.Range(0, 7).Where(d => (row.Weekdays & (1 << d)) != 0).ToList(),
					DayOfMonth = row.DayOfMonth, MonthOfYear = row.MonthOfYear, DueAfterMinutes = row.DueAfterMinutes,
					Anchor = !string.IsNullOrWhiteSpace(row.WorkshiftId) ? "w:" + row.WorkshiftId : row.ShiftId.HasValue ? "s:" + row.ShiftId.Value.ToString(CultureInfo.InvariantCulture)
						: !string.IsNullOrWhiteSpace(row.Crew) ? "c:" + row.Crew : null,
					IsActive = row.IsActive, Revision = row.Revision
				};
				if (!string.IsNullOrWhiteSpace(row.CategoryId) && view.Categories.All(c => c.Id != row.CategoryId))
					view.Categories.Add(new DepartmentTaskCategory { Id = row.CategoryId, Name = saved.CategoryName ?? row.CategoryId });
			}
			view.Audiences = await AudienceChoicesAsync(true, view.Input.Audience);
			view.Anchors = await AnchorChoicesAsync(view.Input.Anchor);
			view.TimeZones = TimeZoneChoices(view.Input.TimeZoneId);
			return View("EditRecurrence", view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRecurrence(TaskRecurrenceFormInput input)
		{
			RequireManager();
			if (input == null || string.IsNullOrWhiteSpace(input.Title)) throw new DepartmentTaskException(400, "InvalidInput");
			if (!TaskAudienceValue.TryParse(input.Audience, out var kind, out var audienceId) || kind == 0) throw new DepartmentTaskException(400, "InvalidInput");
			string workshift = null, crew = null; int? shift = null;
			if (!string.IsNullOrWhiteSpace(input.Anchor))
			{
				if (input.Anchor.StartsWith("w:", StringComparison.Ordinal)) workshift = input.Anchor.Substring(2);
				else if (input.Anchor.StartsWith("c:", StringComparison.Ordinal) && input.Anchor.Length > 2) crew = input.Anchor.Substring(2);
				else if (input.Anchor.StartsWith("s:", StringComparison.Ordinal) && int.TryParse(input.Anchor.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out var shiftId)) shift = shiftId;
				else throw new DepartmentTaskException(400, "InvalidSchedule");
			}
			var perShift = input.Frequency == (int)ChecklistScheduleFrequency.PerShift;
			var saved = await _tasks.SaveRecurrenceAsync(Actor, string.IsNullOrWhiteSpace(input.Id) ? null : input.Id, new DepartmentTaskRecurrenceInput
			{
				Title = input.Title.Trim(), Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
				CategoryId = string.IsNullOrWhiteSpace(input.CategoryId) ? null : input.CategoryId, Priority = input.Priority, AudienceKind = kind, AudienceId = audienceId,
				Frequency = input.Frequency, TimeZoneId = string.IsNullOrWhiteSpace(input.TimeZoneId) ? Time.ZoneId : input.TimeZoneId, StartDate = input.StartDate.Date,
				EndDate = input.EndDate?.Date, TimesOfDay = input.TimesOfDay, Weekdays = input.WeekdayMask, DayOfMonth = input.DayOfMonth, MonthOfYear = input.MonthOfYear,
				DueAfterMinutes = Math.Max(0, input.DueAfterMinutes), WorkshiftId = perShift ? workshift : null, ShiftId = perShift ? shift : null,
				Crew = perShift ? crew : null, IsActive = input.IsActive,
				Revision = input.Revision
			});
			Flash(L("RecurrenceSaved"));
			return RedirectToAction("EditRecurrence", new { id = saved?.Recurrence?.Id ?? input.Id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SetRecurrenceActive(string id, int revision, bool active)
		{
			RequireManager();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(400, "InvalidInput");
			await _tasks.SetRecurrenceActiveAsync(Actor, id, revision, active);
			Flash(L(active ? "RecurrenceResumed" : "RecurrencePaused"));
			return RedirectToAction("EditRecurrence", new { id });
		}

		/// <summary>The Recurring tab and the report read after a lapse too (Manage tasks; the seat while licensed, as the board).</summary>
		private void RequireManagerRead()
		{
			if (!Access.HasManagePermission) throw new DepartmentTaskException(403, "PermissionRequired");
			if (Access.Writable && !Access.HoldsSeat) throw new DepartmentTaskException(403, "SeatRequired");
		}

		/// <summary>Per-shift anchors: the department's static workshifts ("w:id"), shifts ("s:id") and SM3 crews ("c:label", a crew's tours on
		/// whichever shifts its label is bound to).</summary>
		private async Task<List<SelectListItem>> AnchorChoicesAsync(string selected)
		{
			var items = new List<SelectListItem>();
			var workshiftGroup = new SelectListGroup { Name = L("StaticShifts") };
			foreach (var workshift in ((await _workshifts.GetAllWorkshiftsByDepartmentAsync(DepartmentId)) ?? new List<Workshift>()).Where(w => w != null && w.DeletedOn == null)
				.OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = "w:" + workshift.WorkshiftId;
				items.Add(new SelectListItem(workshift.Name, value, value == selected) { Group = workshiftGroup });
			}
			var shiftGroup = new SelectListGroup { Name = L("ShiftDays") };
			foreach (var shift in ((await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId)) ?? new List<Shift>()).Where(s => s != null && s.DepartmentId == DepartmentId)
				.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = "s:" + shift.ShiftId.ToString(CultureInfo.InvariantCulture);
				items.Add(new SelectListItem(shift.Name, value, value == selected) { Group = shiftGroup });
			}
			var crewGroup = new SelectListGroup { Name = L("Crews") };
			foreach (var crew in await CrewChoicesAsync())
			{
				var value = "c:" + crew.Crew;
				items.Add(new SelectListItem(CrewText(crew), value, string.Equals(value, selected, StringComparison.OrdinalIgnoreCase)) { Group = crewGroup });
			}
			// A saved crew no longer bound stays selectable, so the form shows what is stored (saving it again is refused until it is bound).
			if (!string.IsNullOrWhiteSpace(selected) && selected.StartsWith("c:", StringComparison.Ordinal) && items.All(i => !string.Equals(i.Value, selected, StringComparison.OrdinalIgnoreCase)))
				items.Add(new SelectListItem(selected.Substring(2), selected, true) { Group = crewGroup });
			return items;
		}

		private static List<SelectListItem> TimeZoneChoices(string selected)
		{
			var ids = NodaTime.DateTimeZoneProviders.Tzdb.Ids.OrderBy(i => i, StringComparer.Ordinal).ToList();
			if (!string.IsNullOrWhiteSpace(selected) && !ids.Contains(selected)) ids.Insert(0, selected);
			return ids.Select(i => new SelectListItem(i, i, string.Equals(i, selected, StringComparison.Ordinal))).ToList();
		}

		// ---------------------------------------------------------------- report

		private DepartmentTaskReportQuery ReportQuery(TaskReportFilter filter)
		{
			var today = Time.Now.Date;
			var from = (filter?.From ?? today.AddDays(-30)).Date;
			var until = (filter?.Until ?? today).Date;
			if (until < from) (from, until) = (until, from);
			return new DepartmentTaskReportQuery
			{
				FromUtc = Time.ToUtc(DateTime.SpecifyKind(from, DateTimeKind.Unspecified)), UntilUtc = Time.ToUtc(DateTime.SpecifyKind(until.AddDays(1), DateTimeKind.Unspecified)),
				GroupBy = filter?.GroupBy == (int)DepartmentTaskReportGroupings.Category ? (int)DepartmentTaskReportGroupings.Category : (int)DepartmentTaskReportGroupings.Owner
			};
		}

		[HttpGet]
		public async Task<IActionResult> Reports(TaskReportFilter filter)
		{
			RequireManagerRead();
			filter ??= new TaskReportFilter();
			var query = ReportQuery(filter);
			filter.From = Time.Local(query.FromUtc).Date; filter.Until = Time.Local(query.UntilUtc).Date.AddDays(-1); filter.GroupBy = query.GroupBy;
			var report = await _tasks.GetReportAsync(Actor, query) ?? new DepartmentTaskReport();
			return View("Reports", new TaskReportView { Filter = filter, Report = report });
		}

		/// <summary>The report as CSV or Excel: operational counts only, so no protected-export acknowledgement is needed.</summary>
		[HttpGet]
		public async Task<IActionResult> ReportExport(TaskReportFilter filter, string format = "csv")
		{
			RequireManagerRead();
			var query = ReportQuery(filter);
			var report = await _tasks.GetReportAsync(Actor, query) ?? new DepartmentTaskReport();
			var headers = new[]
			{
				L(query.GroupBy == (int)DepartmentTaskReportGroupings.Category ? "ColCategory" : "ColOwner"), L("ReportCreated"), L("ReportDue"), L("ReportCompleted"),
				L("ReportOnTime"), L("ReportLate"), L("Overdue"), L("ReportCancelled"), L("ReportAverageHours")
			};
			var name = "task-completion-" + Time.Local(query.FromUtc).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-" + Time.Local(query.UntilUtc).AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
			if (string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase))
				return File(DepartmentTaskReportDocuments.Xlsx(headers, DepartmentTaskReportDocuments.Rows(report), L("ReportSheet")), DepartmentTaskReportDocuments.XlsxContentType, name + ".xlsx");
			return File(DepartmentTaskReportDocuments.Csv(headers, DepartmentTaskReportDocuments.Rows(report)), DepartmentTaskReportDocuments.CsvContentType, name + ".csv");
		}
	}
}
