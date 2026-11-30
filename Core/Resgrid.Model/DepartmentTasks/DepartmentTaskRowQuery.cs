using System;
using System.Collections.Generic;

namespace Resgrid.Model.DepartmentTasks
{
	/// <summary>
	/// The task list filters <see cref="Repositories.IWorkforceRowRepository"/> applies in the database, before it counts and pages (every filter
	/// given narrows the list; null means "no limit", an empty list matches nothing). A predicate the service needs on a whole list belongs here,
	/// never on a capped page in memory.
	/// </summary>
	public sealed class DepartmentTaskRowQuery
	{
		/// <summary>Null: open work (Open, InProgress, Blocked) and Done.</summary>
		public IReadOnlyCollection<int> States { get; set; }

		/// <summary>(AudienceKind, AudienceId) pairs; ids match case-insensitively.</summary>
		public IReadOnlyCollection<(int Kind, string Id)> Audiences { get; set; }

		public string ClaimedBy { get; set; }

		public string CreatedBy { get; set; }

		/// <summary>A shared task nobody took (a Person task is the member's own whether or not it was started).</summary>
		public bool UnclaimedOnly { get; set; }

		public string CategoryId { get; set; }

		/// <summary>Due on or before (inclusive).</summary>
		public DateTime? DueBefore { get; set; }

		/// <summary>Due on or after (inclusive).</summary>
		public DateTime? DueFrom { get; set; }

		/// <summary>The member's own work: the Person audience is them, or they claimed it.</summary>
		public string MineOf { get; set; }

		/// <summary>Leaves out tasks a member made for themselves (a Person audience equal to the creator, D35).</summary>
		public bool ExcludeSelfTasks { get; set; }

		/// <summary>A Done task only while it awaits verification (its category requires verification); other states are unaffected.</summary>
		public bool DoneAwaitingVerificationOnly { get; set; }

		/// <summary>True when a filter beyond the positional <c>QueryTasksAsync</c> parameters is set.</summary>
		public bool HasExtendedFilters => DueFrom.HasValue || MineOf != null || ExcludeSelfTasks || DoneAwaitingVerificationOnly;
	}

	/// <summary>How many tasks of a query share one owner (the claimer, else the Person audience; null for an unclaimed shared task).</summary>
	public sealed class DepartmentTaskOwnerCount
	{
		public string OwnerUserId { get; set; }

		/// <summary>The audience is shared (not a Person).</summary>
		public bool Shared { get; set; }

		public int Count { get; set; }
	}
}
