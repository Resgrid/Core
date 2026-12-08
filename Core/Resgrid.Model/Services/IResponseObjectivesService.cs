using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM9 response objectives (free, R19): the department's objective set (the "response-objectives" pack settings, started from
	/// <see cref="ResponseObjectivePresets"/>, every value editable) and the report that measures the department's calls against it from the call
	/// timing data Resgrid already keeps (the call's logged time, its dispatches, its units' en route and on scene statuses, its members' on scene
	/// statuses). Department admins configure and read it. The report says how often an objective was met; it never states compliance. Refusals are
	/// <see cref="ShiftPackException"/>s (404 PackDisabled, 403 PermissionRequired, 400 InvalidRange / InvalidSettings, 409 Conflict).
	/// </summary>
	public interface IResponseObjectivesService
	{
		Task<ResponseObjectivesContext> GetContextAsync(int departmentId, string userId);

		/// <summary>A preset set with its objective names in <paramref name="culture"/>.</summary>
		ResponseObjectiveSet BuildPreset(string presetKey, System.Globalization.CultureInfo culture = null);

		Task<int> SaveSettingsAsync(int departmentId, string userId, ResponseObjectiveSet set, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>The report for department-local days [<paramref name="fromLocal"/>, <paramref name="toLocal"/>] (both inclusive, at most 366 days).</summary>
		Task<ResponseObjectivesReport> GetReportAsync(int departmentId, string userId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken = default);

		/// <summary>The report for the scheduled delivery (ReportTypes 23): a system read of the last 30 days ending today.</summary>
		Task<ResponseObjectivesReport> GetReportForDeliveryAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>One sample per call logged in [fromUtc, toUtc) with the times the objectives measure (system read, no permission check).</summary>
		Task<(List<ResponseCallSample> Samples, bool Truncated, List<string> NotRead)> BuildSamplesAsync(int departmentId, DateTime fromUtc, DateTime toUtc,
			CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// Scheduled e-mail delivery of the free SM9 pack reports: ReportTypes 22 (the annual service-credit report, Manage Activity Points holders)
	/// and 23 (response objectives, department admins), as a PDF of points, counts and times. The worker asks <see cref="BuildScheduledAsync"/>;
	/// the schedule picker and every schedule post ask <see cref="CanReceiveScheduledAsync"/>.
	/// </summary>
	public interface IShiftPackScheduledReportService
	{
		/// <summary>The member may subscribe to the report type: its pack is on and they hold its right.</summary>
		Task<bool> CanReceiveScheduledAsync(int departmentId, string userId, ReportTypes type);

		/// <summary>The subscriber's report as a PDF. Throws <see cref="ShiftPackException"/> 403/404 when the task, the pack or the subscriber no
		/// longer qualifies (the worker logs the occurrence and skips it).</summary>
		Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask, CancellationToken cancellationToken = default);
	}
}
