using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	// Shifts SM4 availability, labor classes, segment adjustments, labor rules and the coverage analyzer (shifts plan SM4). Every query is
	// department-scoped except the workers' cross-department reads, which return rows only.

	public interface IMemberAvailabilitiesRepository : IRepository<MemberAvailability>
	{
		/// <summary>The member's live (not deleted) windows, recurring and one-off.</summary>
		Task<List<MemberAvailability>> GetForUserAsync(int departmentId, string userId);

		/// <summary>The department's live windows: every recurring one, and one-off ones that overlap [fromUtc, toUtc].</summary>
		Task<List<MemberAvailability>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<MemberAvailability> GetByIdForDepartmentAsync(int departmentId, int memberAvailabilityId);

		/// <summary>Live windows carrying a staffing level, every department (the staffing worker).</summary>
		Task<List<MemberAvailability>> GetWithStaffingLevelAsync(CancellationToken cancellationToken = default);
	}

	public interface IMemberLaborClassesRepository : IRepository<MemberLaborClass>
	{
		Task<List<MemberLaborClass>> GetForDepartmentAsync(int departmentId);

		Task<List<MemberLaborClass>> GetForUserAsync(int departmentId, string userId);

		Task<MemberLaborClass> GetByIdForDepartmentAsync(int departmentId, int memberLaborClassId);
	}

	public interface IShiftSegmentAdjustmentsRepository : IRepository<ShiftSegmentAdjustment>
	{
		/// <summary>The live adjustments on the given shift days.</summary>
		Task<List<ShiftSegmentAdjustment>> GetForShiftDaysAsync(int departmentId, IEnumerable<int> shiftDayIds);

		/// <summary>The department's live adjustments overlapping [fromUtc, toUtc].</summary>
		Task<List<ShiftSegmentAdjustment>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<ShiftSegmentAdjustment> GetByIdForDepartmentAsync(int departmentId, int shiftSegmentAdjustmentId);
	}

	public interface ILaborRuleSetsRepository : IRepository<LaborRuleSet>
	{
		/// <summary>The department's live (not deleted) sets, by name.</summary>
		Task<List<LaborRuleSet>> GetForDepartmentAsync(int departmentId);

		Task<LaborRuleSet> GetByIdForDepartmentAsync(int departmentId, int laborRuleSetId);

		/// <summary>
		/// Activates the set and advances its version only while it is still inactive, live and at <paramref name="expectedVersion"/> (the
		/// version the activation preview evaluated). False: the set changed or was activated since; preview it again.
		/// </summary>
		Task<bool> TryActivateAsync(int departmentId, int laborRuleSetId, int expectedVersion, string userId, DateTime nowUtc,
			CancellationToken cancellationToken = default);
	}

	public interface ILaborRulesRepository : IRepository<LaborRule>
	{
		Task<List<LaborRule>> GetForSetAsync(int departmentId, int laborRuleSetId);

		Task<List<LaborRule>> GetForDepartmentAsync(int departmentId);

		Task<LaborRule> GetByIdForDepartmentAsync(int departmentId, int laborRuleId);
	}

	public interface ILaborRuleOverridesRepository : IRepository<LaborRuleOverride>
	{
		/// <summary>The department's overrides made in [fromUtc, toUtc], newest first.</summary>
		Task<List<LaborRuleOverride>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>The overrides for one member, newest first.</summary>
		Task<List<LaborRuleOverride>> GetForUserAsync(int departmentId, string userId);

		/// <summary>How many overrides the department made in [fromUtc, toUtc] (Admin Assist "frequent overrides").</summary>
		Task<int> CountForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>
		/// Writes the (sealed) reason onto a row that has none yet: the one write after the insert (the seal is bound to the row's id). The table
		/// is append-only otherwise: UpdateAsync and DeleteAsync throw. True when the row took the reason.
		/// </summary>
		Task<bool> SetReasonAsync(int departmentId, int laborRuleOverrideId, string reason, bool isProtected, int protectedCatalogVersion,
			CancellationToken cancellationToken = default);
	}

	public interface ILaborRuleOptOutsRepository : IRepository<LaborRuleOptOut>
	{
		Task<List<LaborRuleOptOut>> GetForDepartmentAsync(int departmentId);

		Task<List<LaborRuleOptOut>> GetForUserAsync(int departmentId, string userId);

		Task<LaborRuleOptOut> GetByIdForDepartmentAsync(int departmentId, int laborRuleOptOutId);
	}

	public interface IShiftCoverageAlertsRepository : IRepository<ShiftCoverageAlert>
	{
		/// <summary>Alerts (open and resolved) on department-local days in [fromLocal, toLocal].</summary>
		Task<List<ShiftCoverageAlert>> GetForDaysAsync(int departmentId, DateTime fromLocal, DateTime toLocal);

		/// <summary>Open alerts (ResolvedOn null) on department-local days in [fromLocal, toLocal].</summary>
		Task<List<ShiftCoverageAlert>> GetOpenAsync(int departmentId, DateTime fromLocal, DateTime toLocal);

		Task<ShiftCoverageAlert> GetByFingerprintAsync(int departmentId, string fingerprint);

		/// <summary>Every department with a shift day on a date in [fromDate, toDate] (the analyzer worker's starting set).</summary>
		Task<List<int>> GetDepartmentIdsWithShiftDaysAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

		/// <summary>Every department with an open alert on a date from <paramref name="fromDate"/> on (so a removed shift day's alert still resolves).</summary>
		Task<List<int>> GetDepartmentIdsWithOpenAlertsAsync(DateTime fromDate, CancellationToken cancellationToken = default);
	}
}
