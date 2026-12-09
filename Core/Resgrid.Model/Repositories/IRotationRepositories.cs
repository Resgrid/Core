using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	// Shifts SM3 rotations, relief and positions (shifts plan SM3). Every query is department-scoped except the worker's cross-department
	// reads (GetActiveAsync), which return rows only.

	public interface IRotationPatternsRepository : IRepository<RotationPattern>
	{
		/// <summary>The department's live (not deleted) patterns, by name.</summary>
		Task<List<RotationPattern>> GetForDepartmentAsync(int departmentId);

		Task<RotationPattern> GetByIdForDepartmentAsync(int departmentId, int rotationPatternId);
	}

	public interface IShiftRotationsRepository : IRepository<ShiftRotation>
	{
		Task<List<ShiftRotation>> GetForDepartmentAsync(int departmentId);

		Task<ShiftRotation> GetForShiftAsync(int departmentId, int shiftId);

		Task<List<ShiftRotation>> GetForPatternAsync(int departmentId, int rotationPatternId);

		/// <summary>Every active binding in every department (the generation worker).</summary>
		Task<List<ShiftRotation>> GetActiveAsync(CancellationToken cancellationToken = default);

		/// <summary>
		/// Records how far the binding generated and the pattern version it follows, only while the stored row is still the binding that was
		/// applied (active, same pattern, crew, code, anchor and horizon): a manager's edit or removal during a run is never overwritten.
		/// Returns false when the row changed.
		/// </summary>
		Task<bool> UpdateGenerationProgressAsync(ShiftRotation binding, DateTime generatedThrough, int patternVersion, CancellationToken cancellationToken = default);
	}

	public interface IShiftDayExceptionsRepository : IRepository<ShiftDayException>
	{
		/// <summary>The shift's exceptions on local dates in [fromLocal, toLocal] (by original day or moved-to day), by day.</summary>
		Task<List<ShiftDayException>> GetForShiftAsync(int departmentId, int shiftId, DateTime fromLocal, DateTime toLocal);

		Task<ShiftDayException> GetByIdForDepartmentAsync(int departmentId, int shiftDayExceptionId);
	}

	public interface IReliefRulesRepository : IRepository<ReliefRule>
	{
		Task<List<ReliefRule>> GetForDepartmentAsync(int departmentId);

		Task<List<ReliefRule>> GetForShiftAsync(int departmentId, int shiftId);

		Task<ReliefRule> GetByIdForDepartmentAsync(int departmentId, int reliefRuleId);

		/// <summary>Every active rule in every department (the generation worker).</summary>
		Task<List<ReliefRule>> GetActiveAsync(CancellationToken cancellationToken = default);

		/// <summary>
		/// Records how far the rule's relief days are written, only while the rule is still active (a rule turned off during a run stays off).
		/// Returns false when the rule is gone or off.
		/// </summary>
		Task<bool> UpdateAppliedThroughAsync(int departmentId, int reliefRuleId, DateTime appliedThroughLocal, CancellationToken cancellationToken = default);
	}

	public interface IReliefRuleMembersRepository : IRepository<ReliefRuleMember>
	{
		Task<List<ReliefRuleMember>> GetForRuleAsync(int departmentId, int reliefRuleId);

		/// <summary>Removes the rule's member groups (before the new set is written).</summary>
		Task<int> DeleteForRuleAsync(int departmentId, int reliefRuleId, CancellationToken cancellationToken = default);
	}

	public interface IShiftReliefDaysRepository : IRepository<ShiftReliefDay>
	{
		/// <summary>The rule's ledger rows on local dates in [fromLocal, toLocal], cancelled ones included.</summary>
		Task<List<ShiftReliefDay>> GetForRuleAsync(int departmentId, int reliefRuleId, DateTime fromLocal, DateTime toLocal);

		/// <summary>The department's ledger rows on local dates in [fromLocal, toLocal], cancelled ones included.</summary>
		Task<List<ShiftReliefDay>> GetForDepartmentAsync(int departmentId, DateTime fromLocal, DateTime toLocal);

		Task<ShiftReliefDay> GetByIdForDepartmentAsync(int departmentId, int shiftReliefDayId);
	}

	public interface IShiftSeatOverridesRepository : IRepository<ShiftSeatOverride>
	{
		/// <summary>The shift day's seat qualification overrides.</summary>
		Task<List<ShiftSeatOverride>> GetForDayAsync(int departmentId, int shiftDayId);
		Task<List<ShiftSeatOverride>> GetForDaysAsync(int departmentId, IReadOnlyCollection<int> ids);

		Task<ShiftSeatOverride> GetByIdForDepartmentAsync(int departmentId, int shiftSeatOverrideId);
	}

	public interface IShiftPositionsRepository : IRepository<ShiftPosition>
	{
		/// <summary>The shift's live positions in sort order.</summary>
		Task<List<ShiftPosition>> GetForShiftAsync(int departmentId, int shiftId);
		Task<List<ShiftPosition>> GetForShiftsAsync(int departmentId, IReadOnlyCollection<int> ids);

		/// <summary>The department's live positions.</summary>
		Task<List<ShiftPosition>> GetForDepartmentAsync(int departmentId);

		Task<ShiftPosition> GetByIdForDepartmentAsync(int departmentId, int shiftPositionId);
	}

	public interface IPersonnelRoleCoveragesRepository : IRepository<PersonnelRoleCoverage>
	{
		Task<List<PersonnelRoleCoverage>> GetForDepartmentAsync(int departmentId);

		Task<PersonnelRoleCoverage> GetByIdForDepartmentAsync(int departmentId, int personnelRoleCoverageId);
	}
}
