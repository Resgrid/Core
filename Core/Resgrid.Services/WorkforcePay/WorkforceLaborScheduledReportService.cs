using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Scheduled delivery of the Workforce Pro SM7 labor reports (ReportTypes 20 WorkforceLaborHours and 21 WorkforceWorkingTimeAverage). The
	/// report is read through <see cref="IWorkforcePayService"/> as the subscriber, so the time and pay gate and the subscriber's approval
	/// scope apply to each run; a new delivery also needs the add-on licensed (a lapsed department stops receiving it). The working time
	/// average marks the members' SM4 working-time opt-outs. A subscriber or department that no longer qualifies gets
	/// <see cref="WorkforcePayException"/> 402/403/404 (the worker logs and skips the occurrence). Hours only, as a PDF.
	/// </summary>
	public sealed class WorkforceLaborScheduledReportService : IWorkforceLaborScheduledReportService
	{
		/// <summary>The labor hours delivery covers the pay periods overlapping the last 30 days up to today (department-local dates).</summary>
		public const int LaborHoursRangeDays = 30;

		private readonly IWorkforcePayService _pay;
		private readonly IScheduledTasksService _scheduled;
		private readonly IUsersService _users;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentsService _departments;
		private readonly IPdfProvider _pdf;
		private readonly ILaborRulesService _laborRules;

		public WorkforceLaborScheduledReportService(IWorkforcePayService pay, IScheduledTasksService scheduled, IUsersService users, IUserProfileService profiles,
			IDepartmentsService departments, IPdfProvider pdf, ILaborRulesService laborRules)
		{
			_pay = pay; _scheduled = scheduled; _users = users; _profiles = profiles; _departments = departments; _pdf = pdf; _laborRules = laborRules;
		}

		private static string Type(ReportTypes type) => ((int)type).ToString(CultureInfo.InvariantCulture);

		/// <summary>Whether a scheduled task's report type is one of the labor reports.</summary>
		public static bool IsLaborReport(string data) => data == Type(ReportTypes.WorkforceLaborHours) || data == Type(ReportTypes.WorkforceWorkingTimeAverage);

		private static bool Eligible(WorkforcePayModuleAccess access) =>
			access != null && access.Offered && access.TimecardsEnabled && access.Writable && (access.CanManagePay || access.CanApproveTimecards);

		public async Task<bool> CanReceiveScheduledAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return false;
			return Eligible(await _pay.GetAccessAsync(new WorkforcePayActor { DepartmentId = departmentId, UserId = userId }));
		}

		public async Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask)
		{
			var task = queuedTask == null ? null : await _scheduled.GetScheduledTaskByIdAsync(queuedTask.ScheduledTaskId);
			if (task == null || !task.Active || task.DepartmentId != queuedTask.DepartmentId || task.UserId != queuedTask.UserId || task.TaskType != (int)TaskTypes.ReportDelivery
				|| !IsLaborReport(task.Data))
				throw new WorkforcePayException(403, "PermissionRequired");
			var member = await _departments.GetDepartmentMemberAsync(task.UserId, task.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, task.DepartmentId)) throw new WorkforcePayException(403, "MembershipRequired");

			var actor = new WorkforcePayActor { DepartmentId = task.DepartmentId, UserId = task.UserId };
			var access = await _pay.GetAccessAsync(actor);
			if (access == null || !access.Offered || !access.TimecardsEnabled) throw new WorkforcePayException(404, "PayUnavailable");
			if (!access.Writable) throw new WorkforcePayException(402, "WorkforceProRequired");
			if (!access.CanManagePay && !access.CanApproveTimecards) throw new WorkforcePayException(403, "PermissionRequired");
			var user = _users.GetUserById(task.UserId, true);
			if (string.IsNullOrWhiteSpace(user?.Email)) throw new WorkforcePayException(403, "PermissionRequired");

			var language = (await _profiles.GetProfileByUserIdAsync(task.UserId))?.Language;
			var culture = CultureInfo.GetCultureInfo(!string.IsNullOrWhiteSpace(language) && SupportedLocales.GetSupportedCultures().Contains(language) ? language : "en");
			var department = await _departments.GetDepartmentByIdAsync(task.DepartmentId, false);
			var today = (department == null ? DateTime.UtcNow : DateTime.UtcNow.TimeConverter(department)).Date;

			string html, subject, file;
			if (task.Data == Type(ReportTypes.WorkforceLaborHours))
			{
				var report = await _pay.GetLaborHoursReportAsync(actor, today.AddDays(-LaborHoursRangeDays), today);
				html = WorkforceLaborReportDocuments.LaborHoursHtml(report, department, culture);
				subject = WorkforceLaborReportDocuments.Localized("ScheduleNameLaborHours", "Labor hours (Workforce Pro)", culture);
				file = "labor-hours-";
			}
			else
			{
				var report = await _pay.GetWorkingTimeAverageReportAsync(actor, today);
				WorkingTimeAverageCalculator.ApplyOptOuts(report, await _laborRules.GetOptOutsAsync(task.DepartmentId));
				html = WorkforceLaborReportDocuments.WorkingTimeHtml(report, department, culture);
				subject = WorkforceLaborReportDocuments.Localized("ScheduleNameWorkingTime", "Working time average (Workforce Pro)", culture);
				file = "working-time-average-";
			}

			var bytes = _pdf.ConvertHtmlToPdf(html);
			if (bytes == null || bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw new InvalidOperationException("Labor report PDF generation failed.");
			return new EmailNotification { To = user.Email, Subject = subject, AttachmentName = file + today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf", AttachmentData = bytes };
		}
	}
}
