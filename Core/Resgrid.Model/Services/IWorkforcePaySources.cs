using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The operational facts Workforce Pro time and pay builds timecard lines from beyond the roster, time off and punches (shifts plan §4.13,
	/// §4.15): SM4 segment adjustments (holdover, early relief, partial), SM5 filled vacancies and recall answers (callbacks), call responses
	/// (per-call pay) and station positions (time clock geofence). System reads: no permission checks (the pay service has already gated the
	/// caller). Each read returns an empty list rather than throw for a department that has none.
	/// </summary>
	public interface IWorkforcePaySources
	{
		/// <summary>Live segment adjustments overlapping the window (every member).</summary>
		Task<List<ShiftSegmentAdjustment>> GetSegmentAdjustmentsAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>Filled vacancies overlapping the window (every filler).</summary>
		Task<List<StaffingVacancy>> GetFilledVacanciesAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>"Coming" answers to emergency recalls started in the window.</summary>
		Task<List<WorkforceRecallCallback>> GetRecallCallbacksAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>Call responses (status toward a call, check-in on it) in the window, one per member and call.</summary>
		Task<List<WorkforceCallActivity>> GetCallActivityAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>The department's stations that have a point (their coordinates, else geocoded address, else polygon centroid).</summary>
		Task<List<(int DepartmentGroupId, GeoMath.GeoPoint Point)>> GetStationPointsAsync(int departmentId);
	}
}
