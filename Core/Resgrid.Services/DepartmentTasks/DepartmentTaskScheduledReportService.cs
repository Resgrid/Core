using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Scheduled delivery of "Task completion and overdue" (ReportTypes.DepartmentTaskCompletion, 18): the managers' report for the last 30 days by
	/// owner, read through <see cref="IDepartmentTasksService.GetReportAsync"/> as the subscriber, so the Tasks gate applies to each recipient
	/// (Workforce Pro offered with Workforce.Tasks, Manage tasks, the seat while licensed, a locked manager's group only). Operational counts only: the
	/// report query never reads a description, note or comment. A subscriber who no longer passes the gate gets 403/404 (the worker logs and skips).
	/// </summary>
	public sealed class DepartmentTaskScheduledReportService : IDepartmentTaskScheduledReportService
	{
		public const int RangeDays = 30;

		private readonly IDepartmentTasksService _tasks;
		private readonly IScheduledTasksService _scheduled;
		private readonly IUsersService _users;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentsService _departments;
		private readonly IPdfProvider _pdf;

		public DepartmentTaskScheduledReportService(IDepartmentTasksService tasks, IScheduledTasksService scheduled, IUsersService users, IUserProfileService profiles,
			IDepartmentsService departments, IPdfProvider pdf)
		{
			_tasks = tasks; _scheduled = scheduled; _users = users; _profiles = profiles; _departments = departments; _pdf = pdf;
		}

		private static string T(string key, string fallback, CultureInfo culture) => DepartmentTasksService.Localized(key, fallback, culture);

		public async Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask)
		{
			var task = queuedTask == null ? null : await _scheduled.GetScheduledTaskByIdAsync(queuedTask.ScheduledTaskId);
			if (task == null || !task.Active || task.DepartmentId != queuedTask.DepartmentId || task.UserId != queuedTask.UserId || task.TaskType != (int)TaskTypes.ReportDelivery
				|| task.Data != ((int)ReportTypes.DepartmentTaskCompletion).ToString(CultureInfo.InvariantCulture))
				throw new DepartmentTaskException(403, "PermissionRequired");
			var member = await _departments.GetDepartmentMemberAsync(task.UserId, task.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, task.DepartmentId)) throw new DepartmentTaskException(403, "MembershipRequired");
			var user = _users.GetUserById(task.UserId, true);
			if (string.IsNullOrWhiteSpace(user?.Email)) throw new DepartmentTaskException(403, "PermissionRequired");
			var language = (await _profiles.GetProfileByUserIdAsync(task.UserId))?.Language;
			var culture = CultureInfo.GetCultureInfo(!string.IsNullOrWhiteSpace(language) && SupportedLocales.GetSupportedCultures().Contains(language) ? language : "en");
			var department = await _departments.GetDepartmentByIdAsync(task.DepartmentId, false);

			var until = DateTime.UtcNow;
			var query = new DepartmentTaskReportQuery { FromUtc = until.AddDays(-RangeDays), UntilUtc = until, GroupBy = (int)DepartmentTaskReportGroupings.Owner };
			var previous = CultureInfo.CurrentUICulture;
			DepartmentTaskReport report;
			try
			{
				CultureInfo.CurrentUICulture = culture; // the report's own labels (the total row) in the subscriber's language
				report = await _tasks.GetReportAsync(new DepartmentTaskActor { DepartmentId = task.DepartmentId, UserId = task.UserId }, query) ?? new DepartmentTaskReport();
			}
			finally { CultureInfo.CurrentUICulture = previous; }

			var bytes = _pdf.ConvertHtmlToPdf(Html(report, department, culture));
			if (bytes == null || bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw new InvalidOperationException("Task completion report PDF generation failed.");
			return new EmailNotification
			{
				To = user.Email, Subject = T("CompletionReport", "Task completion and overdue", culture),
				AttachmentName = "task-completion-" + until.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf", AttachmentData = bytes
			};
		}

		/// <summary>The report as a counts-only page: owner labels (member names, as the Reports tab shows them) and the counts.</summary>
		public static string Html(DepartmentTaskReport report, Department department, CultureInfo culture)
		{
			string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
			string Day(DateTime utc) => (department == null ? utc : utc.TimeConverter(department)).ToString("d", culture);
			var html = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#222}h1{font-size:18px}" +
				"table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:4px 6px}td.n{text-align:right}th{background:#f3f3f3;text-align:left}</style></head><body>");
			html.Append("<h1>").Append(E(T("CompletionReport", "Task completion and overdue", culture))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ")
				.Append(E(Day(report.FromUtc))).Append(" – ").Append(E(Day(report.UntilUtc))).Append("</p>");
			var headers = new[]
			{
				T("ColOwner", "Owner", culture), T("ReportCreated", "Created", culture), T("ReportDue", "Due", culture), T("ReportCompleted", "Completed", culture),
				T("ReportOnTime", "On time", culture), T("ReportLate", "Late", culture), T("Overdue", "Overdue", culture), T("ReportCancelled", "Cancelled", culture),
				T("ReportAverageHours", "Average hours to complete", culture)
			};
			html.Append("<table><tr>");
			foreach (var header in headers) html.Append("<th>").Append(E(header)).Append("</th>");
			html.Append("</tr>");
			foreach (var row in DepartmentTaskReportDocuments.Rows(report, culture)) // the reader's number format, as the dates
			{
				html.Append("<tr>");
				for (var i = 0; i < row.Length; i++) html.Append(i == 0 ? "<td>" : "<td class=\"n\">").Append(E(row[i])).Append("</td>");
				html.Append("</tr>");
			}
			html.Append("</table>");
			if (report.Truncated) html.Append("<p>").Append(E(T("ReportTruncated", "The range has more tasks than one report reads.", culture))).Append("</p>");
			html.Append("<p>").Append(E(T("ReportHelp", "Descriptions and notes are never included.", culture))).Append("</p></body></html>");
			return html.ToString();
		}
	}
}
