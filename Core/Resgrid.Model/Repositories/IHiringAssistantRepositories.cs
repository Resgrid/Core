using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Hiring;

namespace Resgrid.Model.Repositories
{
	// Workforce Pro SM6 ranking lists (shifts plan §4.11). Department-scoped except the worker's cross-department reads. The charge ledger is
	// append-only and hash-chained per department like the SM5 offer log.

	public interface ICallbackListsRepository : IRepository<CallbackList>
	{
		Task<CallbackList> GetByIdForDepartmentAsync(int departmentId, int callbackListId);

		Task<List<CallbackList>> GetForDepartmentAsync(int departmentId, bool includeArchived);

		/// <summary>
		/// Saves an edit only if the stored version is still <paramref name="expectedVersion"/> (the row's version goes up by one). True: saved.
		/// </summary>
		Task<bool> TryUpdateAsync(CallbackList list, int expectedVersion, CancellationToken cancellationToken = default);

		/// <summary>Active lists with a scheduled reset due at or before <paramref name="nowUtc"/>, every department (the worker).</summary>
		Task<List<CallbackList>> GetResetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// Moves the next reset only while it is still <paramref name="expectedNextUtc"/> (one host resets a list once) and moves the list's
		/// Version up by one, so an edit read before the move cannot write the old schedule back. <paramref name="resetOnUtc"/> becomes
		/// LastResetOn; null keeps it (a claim made before the reset row commits).
		/// </summary>
		Task<bool> TryClaimResetAsync(int departmentId, int callbackListId, DateTime? expectedNextUtc, DateTime? nextUtc, DateTime? resetOnUtc,
			CancellationToken cancellationToken = default);

		/// <summary>Records a committed reset as LastResetOn (never moves it back, never touches the schedule or the version: a manual reset).</summary>
		Task SetLastResetAsync(int departmentId, int callbackListId, DateTime resetOnUtc, CancellationToken cancellationToken = default);

		/// <summary>Departments with any active list (the worker's sync and escalation passes).</summary>
		Task<List<int>> GetDepartmentIdsWithActiveListsAsync(CancellationToken cancellationToken = default);
	}

	public interface ICallbackListMembersRepository : IRepository<CallbackListMember>
	{
		Task<List<CallbackListMember>> GetForListAsync(int departmentId, int callbackListId);

		Task<List<CallbackListMember>> GetForUserAsync(int departmentId, string userId);

		Task<CallbackListMember> GetForListAndUserAsync(int departmentId, int callbackListId, string userId);
	}

	/// <summary>The charge ledger (§4.11 "positions are derived from an append-only ledger"): no update or delete; a correction is a new row.</summary>
	public interface ICallbackListChargesRepository
	{
		/// <summary>
		/// Links the row after the department's tail (<see cref="CallbackChargeChain.Link"/>) and inserts it; a lost race on the unique
		/// department + sequence index re-reads the tail and retries. Commits on its own connection.
		/// </summary>
		Task<CallbackListCharge> AppendAsync(CallbackListCharge row, CancellationToken cancellationToken = default);

		/// <summary>
		/// <see cref="AppendAsync"/> only while the last row of the row's list is still <paramref name="expectedListTailSequence"/> (0: the list
		/// has no rows): a write validated against a fold commits against that fold. Null when another row reached the list first (the caller
		/// reads the list again and decides again). The unique department + sequence index makes the check and the insert one step.
		/// </summary>
		Task<CallbackListCharge> AppendAfterAsync(CallbackListCharge row, long expectedListTailSequence, CancellationToken cancellationToken = default);

		/// <summary>The correction rows that correct any of <paramref name="callbackListChargeIds"/> (a page's corrected and voided flags).</summary>
		Task<List<CallbackListCharge>> GetCorrectionsForAsync(int departmentId, IReadOnlyCollection<int> callbackListChargeIds,
			CancellationToken cancellationToken = default);

		/// <summary>Every row of one list in sequence order (the fold).</summary>
		Task<List<CallbackListCharge>> GetForListAsync(int departmentId, int callbackListId, CancellationToken cancellationToken = default);

		/// <summary>One list's rows newest first, optionally one member's.</summary>
		Task<List<CallbackListCharge>> GetPageForListAsync(int departmentId, int callbackListId, string userId, int skip, int take);

		Task<List<CallbackListCharge>> GetForUserAsync(int departmentId, string userId, int take);

		Task<List<CallbackListCharge>> GetForVacancyAsync(int departmentId, int staffingVacancyId);

		Task<List<CallbackListCharge>> GetForCampaignAsync(int departmentId, int vacancyCampaignId);

		/// <summary>The department's rows that occurred in [fromUtc, toUtc) (metrics).</summary>
		Task<List<CallbackListCharge>> GetOccurredBetweenAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);

		Task<CallbackListCharge> GetByIdForDepartmentAsync(int departmentId, int callbackListChargeId);

		/// <summary>One page in sequence order after <paramref name="afterSequence"/> (the verify).</summary>
		Task<List<CallbackListCharge>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default);

		Task<CallbackListCharge> GetTailAsync(int departmentId);

		Task<CallbackListCharge> GetAtSequenceAsync(int departmentId, long sequence);

		Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default);
	}

	public interface ICallbackChargeChainCheckpointsRepository
	{
		Task<CallbackChargeChainCheckpoint> GetAsync(int departmentId);

		Task UpsertAsync(CallbackChargeChainCheckpoint checkpoint, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes <paramref name="checkpoint"/> only while the stored one is still <paramref name="expected"/> (sequence, hash and broken flag;
		/// null: none stored yet). False when another verify committed first.
		/// </summary>
		Task<bool> TryUpsertAsync(CallbackChargeChainCheckpoint checkpoint, CallbackChargeChainCheckpoint expected, CancellationToken cancellationToken = default);

		/// <summary>Departments with a checkpoint (the weekly verify also checks a department whose ledger rows are all gone).</summary>
		Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default);
	}

	/// <summary>Snapshots are written once (sealed with their hash) and never changed.</summary>
	public interface ICallbackListSnapshotsRepository
	{
		Task<CallbackListSnapshot> AddAsync(CallbackListSnapshot snapshot, CancellationToken cancellationToken = default);

		Task<CallbackListSnapshot> GetByIdForDepartmentAsync(int departmentId, int callbackListSnapshotId);

		Task<List<CallbackListSnapshot>> GetForVacancyAsync(int departmentId, int staffingVacancyId);

		Task<List<CallbackListSnapshot>> GetForListAsync(int departmentId, int callbackListId, int take);
	}

	/// <summary>The department's ranks (in rank order: Ranks.SortWeight, lower first, as SM8 reads it) and each member's rank.</summary>
	public interface IRankWeightsRepository
	{
		Task<List<RankWeight>> GetRanksAsync(int departmentId);

		/// <summary>Member user id → rank id, for members with a rank (a deleted membership's rank never counts).</summary>
		Task<Dictionary<string, int>> GetMemberRanksAsync(int departmentId);
	}
}
