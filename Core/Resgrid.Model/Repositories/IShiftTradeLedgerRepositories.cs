using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	// Shifts SM4 trade ledger (shifts plan §4.9). Every query is department-scoped.

	/// <summary>
	/// The append-only trade ledger. There is no update or delete path (UpdateAsync and DeleteAsync throw, §12.3 rule 4): a correction is a
	/// new row, and the rows go only with the department (UnlinkedDepartmentCleanup).
	/// </summary>
	public interface IShiftTradeLedgerEntriesRepository : IRepository<ShiftTradeLedgerEntry>
	{
		/// <summary>Every row of the department, oldest first.</summary>
		Task<List<ShiftTradeLedgerEntry>> GetForDepartmentAsync(int departmentId);

		/// <summary>Rows where the member owes or is owed (each row carries both members, including Reversed and Forgiven rows), oldest first.</summary>
		Task<List<ShiftTradeLedgerEntry>> GetForMemberAsync(int departmentId, string userId);

		/// <summary>Rows of one trade, oldest first.</summary>
		Task<List<ShiftTradeLedgerEntry>> GetForTradeAsync(int departmentId, int shiftSignupTradeId);

		Task<ShiftTradeLedgerEntry> GetByIdForDepartmentAsync(int departmentId, int shiftTradeLedgerEntryId);

		/// <summary>
		/// Inserts the row unless the department already has one with its <see cref="ShiftTradeLedgerEntry.EntryKey"/> (the unique key settles a
		/// race between two writers). Returns the stored row and whether this call inserted it.
		/// </summary>
		Task<(ShiftTradeLedgerEntry Entry, bool Inserted)> AppendAsync(ShiftTradeLedgerEntry entry, CancellationToken cancellationToken = default);

		/// <summary>
		/// Departments with a debt due before <paramref name="beforeUtc"/> (and after <paramref name="sinceUtc"/>) that is not reversed and has no
		/// overdue notice yet: the sweep works each one out (repaid and forgiven debts drop out there).
		/// </summary>
		Task<List<int>> GetDepartmentsWithDueDebtsAsync(DateTime sinceUtc, DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>Departments with a Worked row for a shift worked on or after <paramref name="fromDate"/> (the sweep checks the trade still stands).</summary>
		Task<List<int>> GetDepartmentsWithWorkedSinceAsync(DateTime fromDate, CancellationToken cancellationToken = default);
	}

	public interface IShiftTradePoliciesRepository : IRepository<ShiftTradePolicy>
	{
		/// <summary>The department's row, or null (the defaults apply).</summary>
		Task<ShiftTradePolicy> GetForDepartmentAsync(int departmentId);

		/// <summary>Departments with a trade (signup or static shift day) dated on or after <paramref name="fromDate"/> (the sweep's reconciliation).</summary>
		Task<List<int>> GetDepartmentsWithTradesSinceAsync(DateTime fromDate, CancellationToken cancellationToken = default);
	}
}
