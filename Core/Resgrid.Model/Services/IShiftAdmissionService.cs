using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	public enum ShiftAdmissionKind { Signup, Assign, JoinWaitlist, LeaveWaitlist, Promote }

	/// <summary>Assign is reserved for authorized staffing workflows. Only the labor gate can authorize a labor override.</summary>
	public interface IShiftAdmissionService
	{
		/// <summary>Run the vacancy's labor check and claim under the day and member locks. If the member is busy, return false before calling fill.</summary>
		Task<bool> TryFillAsync(StaffingVacancy vacancy, string member, Func<Task<bool>> fill, CancellationToken cancellationToken);
		/// <summary>Check source authority and commit both sides of a day move under the same lock.</summary>
		Task<ShiftActionResult<ShiftSignup>> MoveAsync(int dayId, int? fromGroup, string member, string actor,
			Func<Task<ShiftActionResult<ShiftSignup>>> move, CancellationToken cancellationToken);
		Task AfterCommitAsync(Func<Task> publish);

		Task<(ShiftDaySchedule Schedule, ShiftActionResult<ShiftSignup> Result)> AdmitAsync(int dayId, int? groupId, string userId,
			ShiftAdmissionKind kind, string actor, string reason, CancellationToken cancellationToken);
	}
}
