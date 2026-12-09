using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Localization;
using Resgrid.Localization.Areas.User.ActivityPoints;
using Resgrid.Localization.Areas.User.ResponseObjectives;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Scheduled delivery of the free SM9 pack reports, the way SM7 delivers ReportTypes 20/21 (<see cref="WorkforceLaborScheduledReportService"/>):
	/// the worker re-reads the task, checks the subscriber is still an active member with the right, builds the report and returns a PDF in the
	/// subscriber's language. ReportTypes 22 (VolunteerServiceCredit): the annual service-credit report of the current program year (the previous
	/// one during a program year's first month), after a bounded credit sync, for Manage Activity Points holders. ReportTypes 23
	/// (ResponseObjectives): the last 30 days, for department admins. A task, pack or subscriber that no longer qualifies gets
	/// <see cref="ShiftPackException"/> 403/404 (the worker logs and skips the occurrence).
	/// </summary>
	public sealed class ShiftPackScheduledReportService : IShiftPackScheduledReportService
	{
		private readonly IShiftPacksService _packs;
		private readonly IActivityPointsService _points;
		private readonly IResponseObjectivesService _objectives;
		private readonly IScheduledTasksService _scheduled;
		private readonly IUsersService _users;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentsService _departments;
		private readonly IPdfProvider _pdf;
		private readonly TimeProvider _clock;

		public ShiftPackScheduledReportService(IShiftPacksService packs, IActivityPointsService points, IResponseObjectivesService objectives, IScheduledTasksService scheduled,
			IUsersService users, IUserProfileService profiles, IDepartmentsService departments, IPdfProvider pdf, TimeProvider clock = null)
		{
			_packs = packs; _points = points; _objectives = objectives; _scheduled = scheduled; _users = users; _profiles = profiles; _departments = departments; _pdf = pdf;
			_clock = clock ?? TimeProvider.System;
		}

		private static string Type(ReportTypes type) => ((int)type).ToString(CultureInfo.InvariantCulture);

		/// <summary>Whether a scheduled task's report type is one of the free SM9 pack reports (22, 23).</summary>
		public static bool IsPackReport(string data) => data == Type(ReportTypes.VolunteerServiceCredit) || data == Type(ReportTypes.ResponseObjectives);

		/// <summary>
		/// Whether the member may subscribe to the report: the rule every delivery checks again (an active member, not deleted, disabled or hidden,
		/// with the right), so a schedule saved here is not one the worker then refuses with nothing changed.
		/// </summary>
		public async Task<bool> CanReceiveScheduledAsync(int departmentId, string userId, ReportTypes type)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return false;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) return false;
			return await RefusalAsync(departmentId, userId, type) == null;
		}

		/// <summary>The live report page a delivery links to, from the report type the delivery was built for.</summary>
		public static string LivePath(ReportTypes type) => type == ReportTypes.VolunteerServiceCredit ? "/User/ActivityPoints/Report" : "/User/ResponseObjectives/Report";

		/// <summary>Why the member may not receive the report (null when they may).</summary>
		private async Task<ShiftPackException> RefusalAsync(int departmentId, string userId, ReportTypes type)
		{
			var pack = type == ReportTypes.VolunteerServiceCredit ? ShiftPackKeys.ActivityPoints : type == ReportTypes.ResponseObjectives ? ShiftPackKeys.ResponseObjectives : null;
			if (pack == null) return new ShiftPackException(403, "PermissionRequired");
			if (!await _packs.IsPackEnabledAsync(departmentId, pack)) return new ShiftPackException(404, "PackDisabled");
			var access = await _packs.GetAccessAsync(departmentId, userId);
			if (access == null || !access.IsMember) return new ShiftPackException(403, "MembershipRequired");
			var allowed = type == ReportTypes.VolunteerServiceCredit ? access.ActivityPoints && access.CanManageActivityPoints : access.ResponseObjectives && access.IsDepartmentAdmin;
			return allowed ? null : new ShiftPackException(403, "PermissionRequired");
		}

		public async Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask, CancellationToken cancellationToken = default)
		{
			var task = queuedTask == null ? null : await _scheduled.GetScheduledTaskByIdAsync(queuedTask.ScheduledTaskId);
			if (task == null || !task.Active || task.DepartmentId != queuedTask.DepartmentId || task.UserId != queuedTask.UserId || task.TaskType != (int)TaskTypes.ReportDelivery
				|| !IsPackReport(task.Data))
				throw new ShiftPackException(403, "PermissionRequired");
			var member = await _departments.GetDepartmentMemberAsync(task.UserId, task.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, task.DepartmentId)) throw new ShiftPackException(403, "MembershipRequired");
			var type = (ReportTypes)int.Parse(task.Data, CultureInfo.InvariantCulture);
			var refusal = await RefusalAsync(task.DepartmentId, task.UserId, type);
			if (refusal != null) throw refusal;
			var user = _users.GetUserById(task.UserId, true);
			if (string.IsNullOrWhiteSpace(user?.Email)) throw new ShiftPackException(403, "PermissionRequired");

			var language = (await _profiles.GetProfileByUserIdAsync(task.UserId))?.Language;
			var culture = CultureInfo.GetCultureInfo(!string.IsNullOrWhiteSpace(language) && SupportedLocales.GetSupportedCultures().Contains(language) ? language : "en");
			var department = await _departments.GetDepartmentByIdAsync(task.DepartmentId, false);
			var today = ActivityPointsService.Local(department, _clock.GetUtcNow().UtcDateTime).Date;

			string html, subject, file;
			if (type == ReportTypes.VolunteerServiceCredit)
			{
				var context = await _points.GetContextAsync(task.DepartmentId, task.UserId);
				if (context?.Program == null) throw new ShiftPackException(404, "NoProgram");
				var report = await _points.GetReportForDeliveryAsync(task.DepartmentId, DeliveryYear(today, context.Program.YearStartMonth), cancellationToken);
				// The report reloads the program: when its start month changed after the context was read, the year is worked out again from the
				// program the report was built with, so the delivery covers that program's current (or just-ended) year.
				var built = report == null || report.Start == default ? (int?)null : DeliveryYear(today, report.Start.Month);
				if (built.HasValue && built.Value != report.Year)
					report = await _points.GetReportForDeliveryAsync(task.DepartmentId, built.Value, cancellationToken);
				if (report == null) throw new ShiftPackException(404, "NoProgram");
				html = ShiftPackReportDocuments.ActivityPointsHtml(report, department, culture);
				subject = ActivityPointsText.Get("ScheduleName", culture, "Annual service credit (activity points)");
				file = "service-credit-" + report.Year.ToString(CultureInfo.InvariantCulture) + "-";
			}
			else
			{
				var report = await _objectives.GetReportForDeliveryAsync(task.DepartmentId, cancellationToken);
				if (string.IsNullOrWhiteSpace(report?.SetName) && (report?.Results.Count ?? 0) == 0) throw new ShiftPackException(404, "NoSettings");
				html = ShiftPackReportDocuments.ResponseObjectivesHtml(report, department, culture);
				subject = ResponseObjectivesText.Get("ScheduleName", culture, "Response objectives");
				file = "response-objectives-";
			}

			var bytes = _pdf.ConvertHtmlToPdf(html);
			if (bytes == null || bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw new InvalidOperationException("Shift pack report PDF generation failed.");
			return new ShiftPackReportNotification
			{
				To = user.Email, Subject = subject, AttachmentName = file + today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf", AttachmentData = bytes,
				LivePath = LivePath(type)
			};
		}

		/// <summary>The program year a delivery covers: the current one, or the one just ended during a program year's first month.</summary>
		public static int DeliveryYear(DateTime todayLocal, int yearStartMonth)
		{
			var year = ActivityPointsYears.YearOf(todayLocal, yearStartMonth);
			var (start, _) = ActivityPointsYears.Range(year, yearStartMonth);
			return todayLocal < start.AddMonths(1) ? year - 1 : year;
		}
	}

	/// <summary>A built pack report delivery, with the live page of the report type it was built from (the task re-read at build time).</summary>
	public sealed class ShiftPackReportNotification : EmailNotification
	{
		/// <summary>Site-relative path of the live report ("/User/ActivityPoints/Report" or "/User/ResponseObjectives/Report").</summary>
		public string LivePath { get; set; }
	}
}
