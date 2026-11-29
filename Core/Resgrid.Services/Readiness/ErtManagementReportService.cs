using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Resources;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Model.Services
{
	/// <summary>The ERT management report numbers (G11 MR2): counts only, never names, narratives, targets or protected values.</summary>
	public sealed class ErtManagementReport
	{
		public DateTime FromUtc { get; set; }
		public DateTime UntilUtc { get; set; }
		public int? ChecksExpected { get; set; }
		public int? ChecksDone { get; set; }
		public int? ChecksMissed { get; set; }
		public int? WorkOrdersOpen { get; set; }
		public int? WorkOrdersOverdue { get; set; }
		public decimal? PreventiveCompliancePercent { get; set; }
		public FireProtectionCounts FireProtection { get; set; }
		public int? EquipmentDueSoon { get; set; }
		public int? EquipmentOverdue { get; set; }
		public int? EquipmentFailed { get; set; }
	}

	/// <summary>Industrial ERT G11 MR2 (Readiness Pro): the ERT management report, on demand and as scheduled report type 17.</summary>
	public interface IErtManagementReportService
	{
		Task<ErtManagementReport> BuildAsync(ChecklistActor actor, DateTime fromUtc, DateTime untilUtc);
		string Html(ErtManagementReport report, Department department, CultureInfo culture);
		/// <summary>Scheduled delivery (ReportTypes.ErtManagement): checks the task and the subscriber, then a counts-only PDF.</summary>
		Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask);
	}
}

namespace Resgrid.Services
{
	public sealed class ErtManagementReportService : IErtManagementReportService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.FireProtection.FireProtection", typeof(SupportedLocales).Assembly);
		private readonly IReadinessAccessService _access;
		private readonly IChecklistsService _checklists;
		private readonly IWorkOrderReportingService _orders;
		private readonly IFireProtectionService _fire;
		private readonly IAssetLifecycleService _lifecycle;
		private readonly IScheduledTasksService _tasks;
		private readonly IUsersService _users;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentsService _departments;
		private readonly IPdfProvider _pdf;

		public ErtManagementReportService(IReadinessAccessService access, IChecklistsService checklists, IWorkOrderReportingService orders, IFireProtectionService fire,
			IAssetLifecycleService lifecycle, IScheduledTasksService tasks, IUsersService users, IUserProfileService profiles, IDepartmentsService departments, IPdfProvider pdf)
		{
			_access = access; _checklists = checklists; _orders = orders; _fire = fire; _lifecycle = lifecycle; _tasks = tasks; _users = users; _profiles = profiles;
			_departments = departments; _pdf = pdf;
		}

		private static async Task<T> TryAsync<T>(Func<Task<T>> read) where T : class
		{
			try { return await read(); }
			catch (Exception ex) when (ex is ChecklistException or WorkOrderException or FireProtectionException or UnauthorizedAccessException) { return null; }
		}

		public async Task<ErtManagementReport> BuildAsync(ChecklistActor actor, DateTime fromUtc, DateTime untilUtc)
		{
			if (!await _access.CanUseMaintenanceAsync(actor.DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
			var report = new ErtManagementReport { FromUtc = fromUtc, UntilUtc = untilUtc };
			var compliance = await TryAsync(() => _checklists.GetComplianceSummaryAsync(actor, new ChecklistReportQuery { FromUtc = fromUtc, UntilUtc = untilUtc }));
			// A summary that left a source out (restricted checks are omitted and listed in UnavailableSources) is incomplete: its figures stay
			// unavailable (a dash) rather than presenting the visible checks as the whole picture.
			if (compliance != null && !compliance.IsRedacted && (compliance.UnavailableSources?.Count ?? 0) == 0)
			{
				var expected = compliance.Entries.Where(e => e.Expected).ToList();
				// Missed is the compliance report's own classification (not done on time, so a late check counts as done and as missed).
				report.ChecksExpected = expected.Count; report.ChecksDone = expected.Count(e => e.Completed); report.ChecksMissed = expected.Count(e => e.Missed);
			}
			var stats = await TryAsync(() => _orders.GetWorkOrderStatsAsync(actor, new WorkOrderReportQuery { FromUtc = fromUtc, UntilUtc = untilUtc }));
			if (stats != null) { report.WorkOrdersOpen = stats.Open; report.WorkOrdersOverdue = stats.Overdue; report.PreventiveCompliancePercent = stats.PreventiveCompliancePercent; }
			if (await _fire.IsAvailableAsync(actor.DepartmentId)) report.FireProtection = await _fire.CountsAsync(actor.DepartmentId, fromUtc, untilUtc);
			// Equipment figures from every asset or none: a class past the report limit leaves them unavailable (a dash), not undercounted.
			var due = await TryAsync(async () => { var (rows, complete) = await _lifecycle.DueReportAsync(actor); return complete ? rows : null; });
			if (due != null)
			{
				report.EquipmentDueSoon = due.Count(d => d.Status == AssetDueStatus.DueSoon);
				report.EquipmentOverdue = due.Count(d => d.Status == AssetDueStatus.Overdue);
				report.EquipmentFailed = due.Count(d => d.Status == AssetDueStatus.Failed);
			}
			return report;
		}

		private static string T(string key, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? key; } catch (MissingManifestResourceException) { return key; }
		}

		public string Html(ErtManagementReport report, Department department, CultureInfo culture)
		{
			string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
			string N(int? value) => value.HasValue ? value.Value.ToString("N0", culture) : "—";
			string Day(DateTime utc) => (department == null ? utc : utc.TimeConverter(department)).ToString("d", culture);
			var html = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#222}h1{font-size:18px}" +
				"h2{font-size:14px;border-bottom:1px solid #999;margin-top:18px}table{border-collapse:collapse;width:100%}td{border:1px solid #ccc;padding:4px 6px}td.n{text-align:right;width:120px;font-weight:bold}</style></head><body>");
			html.Append("<h1>").Append(E(T("MrTitle", culture))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ").Append(E(Day(report.FromUtc))).Append(" – ").Append(E(Day(report.UntilUtc))).Append("</p>");
			void Section(string title, params (string Label, string Value)[] rows)
			{
				html.Append("<h2>").Append(E(T(title, culture))).Append("</h2><table>");
				foreach (var row in rows) html.Append("<tr><td>").Append(E(T(row.Label, culture))).Append("</td><td class=\"n\">").Append(E(row.Value)).Append("</td></tr>");
				html.Append("</table>");
			}
			Section("MrChecks", ("MrChecksExpected", N(report.ChecksExpected)), ("MrChecksDone", N(report.ChecksDone)), ("MrChecksMissed", N(report.ChecksMissed)));
			Section("MrWorkOrders", ("MrWorkOrdersOpen", N(report.WorkOrdersOpen)), ("MrWorkOrdersOverdue", N(report.WorkOrdersOverdue)),
				("MrPreventiveOnTime", report.PreventiveCompliancePercent.HasValue ? Math.Round(report.PreventiveCompliancePercent.Value, 0).ToString(culture) + " %" : "—"));
			if (report.FireProtection != null)
			{
				var f = report.FireProtection;
				Section("MrFireProtection", ("ActiveImpairments", N(f.ActiveImpairments)), ("ImpairedSystems", N(f.ImpairedSystems)), ("MeasureRequired", N(f.NeedsMeasure)),
					("MrImpairmentsOpened", N(f.ImpairmentsOpened)), ("MrImpairmentsRestored", N(f.ImpairmentsRestored)), ("ActiveWatches", N(f.ActiveWatches)),
					("MrWatchesClosed", N(f.WatchesClosed)), ("MrRoundsRecorded", N(f.RoundsRecorded)), ("MrRoundsMissed", N(f.RoundsMissed)), ("NoWatcher", N(f.WatchesWithoutWatcher)));
			}
			Section("MrEquipment", ("MrEquipmentDueSoon", N(report.EquipmentDueSoon)), ("MrEquipmentOverdue", N(report.EquipmentOverdue)), ("MrEquipmentFailed", N(report.EquipmentFailed)));
			html.Append("<p style=\"color:#666\">").Append(E(T("MrFooter", culture))).Append("</p></body></html>");
			return html.ToString();
		}

		public async Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask)
		{
			var task = await _tasks.GetScheduledTaskByIdAsync(queuedTask.ScheduledTaskId);
			if (task == null || !task.Active || task.DepartmentId != queuedTask.DepartmentId || task.UserId != queuedTask.UserId || task.TaskType != (int)TaskTypes.ReportDelivery
				|| task.Data != ((int)ReportTypes.ErtManagement).ToString(CultureInfo.InvariantCulture))
				throw new WorkOrderException(403, "PermissionRequired");
			var member = await _departments.GetDepartmentMemberAsync(task.UserId, task.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, task.DepartmentId)) throw new WorkOrderException(403, "PermissionRequired");
			var user = _users.GetUserById(task.UserId, true);
			if (string.IsNullOrWhiteSpace(user?.Email)) throw new WorkOrderException(403, "PermissionRequired");
			var language = (await _profiles.GetProfileByUserIdAsync(task.UserId))?.Language;
			var culture = CultureInfo.GetCultureInfo(SupportedLocales.GetSupportedCultures().Contains(language) ? language : "en");
			var department = await _departments.GetDepartmentByIdAsync(task.DepartmentId, false);
			var until = DateTime.UtcNow;
			var report = await BuildAsync(new ChecklistActor { DepartmentId = task.DepartmentId, UserId = task.UserId }, until.AddDays(-30), until);
			var bytes = _pdf.ConvertHtmlToPdf(Html(report, department, culture));
			if (bytes == null || bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw new InvalidOperationException("ERT management report PDF generation failed.");
			return new EmailNotification { To = user.Email, Subject = T("MrTitle", culture), AttachmentName = "ert-management-" + until.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf", AttachmentData = bytes };
		}
	}
}
