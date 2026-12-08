using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM2 roster changes in bulk (VS9 / VS10): one-time changes on a set of days, permanent changes to the effective-dated standing
	/// roster from a day, copying a day or week, and day roster / shift definition templates. Every write has a preview (nothing written)
	/// that lists each change with its state, the labor rule findings and the warnings; applying re-plans and re-checks. The caller's
	/// <see cref="RosterChangeActor.Scope"/> is enforced per change (a group admin's change in another group is skipped as not_allowed).
	/// Day-level writes go through <see cref="IShiftsService"/> (assignment, group removal, move) so every changed day publishes as a single
	/// edit does; a standing change is one transaction per shift.
	/// </summary>
	public interface IShiftRosterChangesService
	{
		/// <summary>Most dates in one request.</summary>
		int MaxDates { get; }

		/// <summary>Most changes x dates in one request.</summary>
		int MaxOperations { get; }

		/// <summary>Most days copied at once.</summary>
		int MaxCopyDays { get; }

		Task<RosterChangeOutcome> PreviewBulkAsync(RosterChangeActor actor, RosterChangeRequest request, CancellationToken cancellationToken = default);

		/// <summary>Applies the changes (re-planned). Refused as a whole by a labor rule (requires_reason / labor_rule_blocked) before any write.</summary>
		Task<RosterChangeOutcome> ApplyBulkAsync(RosterChangeActor actor, RosterChangeRequest request, CancellationToken cancellationToken = default);

		Task<RosterChangeOutcome> PreviewCopyAsync(RosterChangeActor actor, RosterCopyRequest request, CancellationToken cancellationToken = default);

		Task<RosterChangeOutcome> ApplyCopyAsync(RosterChangeActor actor, RosterCopyRequest request, CancellationToken cancellationToken = default);

		/// <summary>The department's live templates, newest change first; <paramref name="kind"/> / <paramref name="shiftId"/> filter when given.</summary>
		Task<List<ShiftTemplate>> GetTemplatesAsync(int departmentId, int? kind = null, int? shiftId = null);

		/// <summary>A live template of the department, or null.</summary>
		Task<ShiftTemplate> GetTemplateAsync(int departmentId, int shiftTemplateId);

		/// <summary>Saves the day's roster (one group, or the whole shift) as a template. Outcome.Id = the template id.</summary>
		Task<RosterChangeOutcome> SaveDayTemplateAsync(RosterChangeActor actor, int shiftDayId, string name, int? groupId,
			CancellationToken cancellationToken = default);

		/// <summary>Saves a shift's times, groups with their role needs and its positions as a template. Outcome.Id = the template id.</summary>
		Task<RosterChangeOutcome> SaveDefinitionTemplateAsync(RosterChangeActor actor, int shiftId, string name, CancellationToken cancellationToken = default);

		Task<RosterChangeOutcome> RenameTemplateAsync(RosterChangeActor actor, int shiftTemplateId, string name, CancellationToken cancellationToken = default);

		/// <summary>Soft delete.</summary>
		Task<RosterChangeOutcome> DeleteTemplateAsync(RosterChangeActor actor, int shiftTemplateId, CancellationToken cancellationToken = default);

		Task<RosterChangeOutcome> PreviewApplyTemplateAsync(RosterChangeActor actor, RosterTemplateApplyRequest request, CancellationToken cancellationToken = default);

		Task<RosterChangeOutcome> ApplyTemplateAsync(RosterChangeActor actor, RosterTemplateApplyRequest request, CancellationToken cancellationToken = default);

		/// <summary>
		/// Creates a shift from a shift definition template (groups and roles that no longer exist are dropped) with the given days, then its
		/// positions (best effort). Outcome.Id = the new shift id. The caller raises ShiftCreatedEvent as the v4 CreateShift does.
		/// </summary>
		Task<RosterChangeOutcome> CreateShiftFromTemplateAsync(RosterChangeActor actor, int shiftTemplateId, string name, List<DateTime> days,
			CancellationToken cancellationToken = default);
	}
}
