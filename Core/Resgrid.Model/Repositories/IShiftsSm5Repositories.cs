using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	// Shifts SM5 open shifts, offers, the hash-chained offer log, emergency recall and deployment holds (shifts plan §4.10, SM5). Every query
	// is department-scoped except the worker's cross-department reads and the token lookups (the token is the secret an answer carries).

	public interface IStaffingVacanciesRepository : IRepository<StaffingVacancy>
	{
		Task<StaffingVacancy> GetByIdForDepartmentAsync(int departmentId, int staffingVacancyId);

		/// <summary>The department's vacancies overlapping [fromUtc, toUtc], by start (open ones only when asked).</summary>
		Task<List<StaffingVacancy>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc, bool openOnly);

		Task<List<StaffingVacancy>> GetForShiftDaysAsync(int departmentId, IEnumerable<int> shiftDayIds);

		/// <summary>The vacancy an automatic source already opened for this key, any status.</summary>
		Task<StaffingVacancy> GetByDedupeKeyAsync(int departmentId, string dedupeKey);

		/// <summary>Open or Offering vacancies starting before <paramref name="beforeUtc"/>, every department (the worker: unfilled alert, expiry).</summary>
		Task<List<StaffingVacancy>> GetOpenStartingBeforeAsync(DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// The fill: Open/Offering → Filled with the member, method and time, only if the vacancy is still open. True: this caller won
		/// (two simultaneous accepts: exactly one gets true).
		/// </summary>
		Task<bool> TryFillAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Status <paramref name="fromStatus"/> → <paramref name="toStatus"/> (and the campaign and reason when given), only from that status.</summary>
		Task<bool> TryTransitionAsync(int departmentId, int staffingVacancyId, int fromStatus, int toStatus, int? vacancyCampaignId, int? reasonCode,
			string actorUserId, DateTime nowUtc, CancellationToken cancellationToken = default);

		// ---- added by the SM5 vacancy service (agent sm5vac) ----

		/// <summary>Every vacancy an automatic source opened for one source record, any status (the analyzer's per-alert count).</summary>
		Task<List<StaffingVacancy>> GetBySourceAsync(int departmentId, int source, string sourceId);

		/// <summary>The department's Open or Offering vacancies of one source (time off, analyzer, deployment), by start.</summary>
		Task<List<StaffingVacancy>> GetOpenBySourceAsync(int departmentId, int source);

		/// <summary>Stamps UnfilledNotifiedOn, only while it is empty: true for the one caller that raises VacancyUnfilled.</summary>
		Task<bool> TryMarkUnfilledNotifiedAsync(int departmentId, int staffingVacancyId, DateTime nowUtc, CancellationToken cancellationToken = default);

		// ---- Workforce Pro SM6 (PR #602 review) ----

		/// <summary>
		/// A posting award's fill, in one statement: Offering → Filled only while the vacancy is still held by <paramref name="vacancyCampaignId"/>,
		/// that campaign is still running and <paramref name="vacancyOfferId"/> (of that campaign) is still a standing bid. False: the campaign was
		/// stopped, the bid withdrawn or the seat filled another way meanwhile.
		/// </summary>
		Task<bool> TryFillForCampaignAsync(int departmentId, int staffingVacancyId, int vacancyCampaignId, int vacancyOfferId, string userId, int filledVia,
			DateTime filledOnUtc, string actorUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// A holdover forced hire of a seat the start-time sweep expired unfilled: Expired → Filled, only while the seat has not ended at
		/// <paramref name="filledOnUtc"/>. Ordinary fills never use it.
		/// </summary>
		Task<bool> TryFillHoldoverAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default);
	}

	public interface IVacancyCampaignsRepository : IRepository<VacancyCampaign>
	{
		Task<VacancyCampaign> GetByIdForDepartmentAsync(int departmentId, int vacancyCampaignId);

		Task<List<VacancyCampaign>> GetForVacancyAsync(int departmentId, int staffingVacancyId);

		/// <summary>Workforce Pro SM6: the campaigns of one multi-vacancy batch (they share <see cref="VacancyCampaign.BatchKey"/>).</summary>
		Task<List<VacancyCampaign>> GetForBatchAsync(int departmentId, string batchKey);

		/// <summary>Running campaigns whose next wave is due at <paramref name="nowUtc"/>, every department (the worker).</summary>
		Task<List<VacancyCampaign>> GetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Every running campaign, every department (the worker's exhaustion and expiry pass).</summary>
		Task<List<VacancyCampaign>> GetRunningAsync(CancellationToken cancellationToken = default);

		/// <summary>Running → <paramref name="toStatus"/>, only while running. True: this caller ended it.</summary>
		Task<bool> TryEndAsync(int departmentId, int vacancyCampaignId, int toStatus, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Claims wave <paramref name="toWave"/>: CurrentWave <paramref name="fromWave"/> → <paramref name="toWave"/> and the next wave time, only
		/// while running and still at <paramref name="fromWave"/> (two worker hosts never send one wave twice).
		/// </summary>
		Task<bool> TryClaimWaveAsync(int departmentId, int vacancyCampaignId, int fromWave, int toWave, DateTime? nextWaveOnUtc,
			CancellationToken cancellationToken = default);

		/// <summary>Adds to the sent counters (atomic increment).</summary>
		Task AddCountsAsync(int departmentId, int vacancyCampaignId, int pushes, int sms, int voice, int emails, CancellationToken cancellationToken = default);

		/// <summary>SMS sent and voice calls placed by campaigns started since <paramref name="sinceUtc"/> (the monthly cap).</summary>
		Task<(int Sms, int Voice)> GetUsageSinceAsync(int departmentId, DateTime sinceUtc);

		// ---- Workforce Pro SM6 (PR #602 review) ----

		/// <summary>
		/// A ranked or posting start is ready: Starting → Running with the start's snapshot and the first wave time, only while starting. True:
		/// this caller made it running (the worker reads it from here on).
		/// </summary>
		Task<bool> TryActivateAsync(int departmentId, int vacancyCampaignId, int? callbackListSnapshotId, DateTime nextWaveOnUtc,
			CancellationToken cancellationToken = default);

		/// <summary>A start that did not finish: Starting → Stopped with the reason, only while starting. True: this caller ended it.</summary>
		Task<bool> TryAbandonStartAsync(int departmentId, int vacancyCampaignId, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default);

		/// <summary>Campaigns still Starting that started before <paramref name="startedBeforeUtc"/>, every department (the worker's stalled-start pass).</summary>
		Task<List<VacancyCampaign>> GetStartingBeforeAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default);
	}

	public interface IVacancyOffersRepository : IRepository<VacancyOffer>
	{
		Task<List<VacancyOffer>> GetForCampaignAsync(int departmentId, int vacancyCampaignId);

		Task<List<VacancyOffer>> GetForVacancyAsync(int departmentId, int staffingVacancyId);

		/// <summary>The offer a push code, voice call or link carries; null when unknown.</summary>
		Task<VacancyOffer> GetByTokenAsync(string token);

		/// <summary>The member's Sent offers not yet expired at <paramref name="nowUtc"/> ("My offers").</summary>
		Task<List<VacancyOffer>> GetOpenForUserAsync(int departmentId, string userId, DateTime nowUtc);

		/// <summary>The member's standing overtime-posting bids (status Bid: waiting for the award at close).</summary>
		Task<List<VacancyOffer>> GetBidsForUserAsync(int departmentId, string userId);

		/// <summary>Sent offers whose time ran out by <paramref name="nowUtc"/>, every department (the worker marks them NoAnswer).</summary>
		Task<List<VacancyOffer>> GetSentExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Queued → Sent with the channels delivered and the expiry, only while queued.</summary>
		Task<bool> TryMarkSentAsync(int departmentId, int vacancyOfferId, int channelsSent, DateTime sentOnUtc, DateTime expiresOnUtc,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// <paramref name="fromStatus"/> → <paramref name="toStatus"/>, only from that status; an answer (Accepted, Declined, TooLate) also sets
		/// RespondedOn and the response channel, except from Bid: an awarded bid keeps the time and channel the member bid with.
		/// </summary>
		Task<bool> TryTransitionAsync(int departmentId, int vacancyOfferId, int fromStatus, int toStatus, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default);

		/// <summary>Every Queued or Sent offer of the campaign → Withdrawn; returns how many.</summary>
		Task<int> WithdrawOpenAsync(int departmentId, int vacancyCampaignId, DateTime nowUtc, CancellationToken cancellationToken = default);

		// ---- added by the SM5 vacancy service (agent sm5vac) ----

		/// <summary>Records the channels that took a claimed offer (the send is claimed Queued → Sent first, then delivered).</summary>
		Task<bool> SetChannelsSentAsync(int departmentId, int vacancyOfferId, int channelsSent, CancellationToken cancellationToken = default);

		/// <summary>The department's offers sent since <paramref name="sinceUtc"/> (metrics).</summary>
		Task<List<VacancyOffer>> GetSentSinceAsync(int departmentId, DateTime sinceUtc);

		// ---- Workforce Pro SM6 (PR #602 review) ----

		/// <summary>One member's offers across the campaigns of a multi-vacancy batch (user matched case-insensitively), by offer id.</summary>
		Task<List<VacancyOffer>> GetForBatchUserAsync(int departmentId, string batchKey, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Stamps <see cref="VacancyOffer.RefusalChargedOn"/> on one offer, only while it is empty. The batch refusal names the member's first
		/// offer of the batch, so the one caller that gets true charges the refusal.
		/// </summary>
		Task<bool> TryClaimBatchRefusalAsync(int departmentId, int vacancyOfferId, DateTime nowUtc, CancellationToken cancellationToken = default);
		// ---- PR #602 review (fork BC2) ----

		/// <summary>
		/// A posting accept: Sent → Bid with RespondedOn and the response channel, only while the offer is unexpired and its campaign still
		/// runs with bidding open at <paramref name="nowUtc"/> (so a request in flight cannot add a bid once the close has passed).
		/// </summary>
		Task<bool> TryBidAsync(int departmentId, int vacancyOfferId, int vacancyCampaignId, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Claims the batch seat for the offer's member: stamps <paramref name="claimKey"/> (batch + member) on the offer. A unique index holds
		/// one claim per key, so a second seat of the same batch for the same member is refused (false) instead of both filling.
		/// </summary>
		Task<bool> TryClaimBatchSeatAsync(int departmentId, int vacancyOfferId, string claimKey, CancellationToken cancellationToken = default);

		/// <summary>Releases the offer's batch seat claim (its fill did not happen), so another seat of the batch stays open to the member.</summary>
		Task<bool> ReleaseBatchSeatAsync(int departmentId, int vacancyOfferId, CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// The offer log (§12.3 rules 4-5): append only. There is no update or delete path; a correction is a compensating row.
	/// </summary>
	public interface IVacancyOfferEventsRepository
	{
		/// <summary>
		/// Links the row after the department's tail (<see cref="VacancyOfferChain.Link"/>) and inserts it; a lost race on the unique
		/// department + sequence index re-reads the tail and retries. Commits on its own connection, so evidence survives a rolled-back caller.
		/// </summary>
		Task<VacancyOfferEvent> AppendAsync(VacancyOfferEvent row, CancellationToken cancellationToken = default);

		/// <summary>One page in sequence order after <paramref name="afterSequence"/>.</summary>
		Task<List<VacancyOfferEvent>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default);

		Task<List<VacancyOfferEvent>> GetForVacancyAsync(int departmentId, int staffingVacancyId);

		Task<VacancyOfferEvent> GetTailAsync(int departmentId);

		/// <summary>The row at a sequence, or null.</summary>
		Task<VacancyOfferEvent> GetAtSequenceAsync(int departmentId, long sequence);

		/// <summary>Departments with any offer log rows (the weekly verify).</summary>
		Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default);
	}

	public interface IVacancyOfferChainCheckpointsRepository
	{
		Task<VacancyOfferChainCheckpoint> GetAsync(int departmentId);

		/// <summary>Insert or replace the department's checkpoint.</summary>
		Task UpsertAsync(VacancyOfferChainCheckpoint checkpoint, CancellationToken cancellationToken = default);
	}

	public interface IRecallsRepository : IRepository<Recall>
	{
		Task<Recall> GetByIdForDepartmentAsync(int departmentId, int recallId);

		/// <summary>Recalls started in [fromUtc, toUtc], newest first.</summary>
		Task<List<Recall>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<List<Recall>> GetOpenAsync(int departmentId);

		/// <summary>Open recalls whose close time passed, every department (the worker).</summary>
		Task<List<Recall>> GetOpenClosingBeforeAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Open → Closed, only while open. True: this caller closed it.</summary>
		Task<bool> TryCloseAsync(int departmentId, int recallId, string actorUserId, DateTime nowUtc, CancellationToken cancellationToken = default);

		Task AddCountsAsync(int departmentId, int recallId, int recipients, int sms, int voice, CancellationToken cancellationToken = default);

		/// <summary>SMS sent and voice calls placed by recalls started since <paramref name="sinceUtc"/> (the monthly cap).</summary>
		Task<(int Sms, int Voice)> GetUsageSinceAsync(int departmentId, DateTime sinceUtc);
	}

	public interface IRecallResponsesRepository : IRepository<RecallResponse>
	{
		Task<List<RecallResponse>> GetForRecallAsync(int departmentId, int recallId);

		Task<RecallResponse> GetByTokenAsync(string token);

		/// <summary>The member's responses on the department's open recalls.</summary>
		Task<List<RecallResponse>> GetOpenForUserAsync(int departmentId, string userId);

		/// <summary>
		/// Sets the answer (a member may change it while the recall is open). Only while the recall is open and before its close time, checked
		/// in the same statement, and never over the close's NoAnswer. False: nothing recorded (closed, or no such response).
		/// </summary>
		Task<bool> SetAnswerAsync(int departmentId, int recallResponseId, int answer, int? etaMinutes, int responseChannel, DateTime nowUtc,
			CancellationToken cancellationToken = default);

		/// <summary>Records delivery: the channels reached and when.</summary>
		Task<bool> MarkSentAsync(int departmentId, int recallResponseId, int channelsSent, DateTime sentOnUtc, CancellationToken cancellationToken = default);

		/// <summary>Headcount by answer (<see cref="RecallAnswers"/> value → count).</summary>
		Task<Dictionary<int, int>> CountByAnswerAsync(int departmentId, int recallId);

		// Added by RecallService (SM5 recall, agent sm5rec).

		/// <summary>One member's response on one recall, or null.</summary>
		Task<RecallResponse> GetForRecallAndUserAsync(int departmentId, int recallId, string userId);

		/// <summary>
		/// Claims a response for sending: SentOn → <paramref name="nowUtc"/>, only while unsent (or claimed more than
		/// <see cref="RecallLimits.SendClaimLease"/> ago with no outcome recorded) and only while the recall is open and before its close time.
		/// True: this caller sends it (the web request that started the recall and the worker's catch-up pass never send one response twice).
		/// </summary>
		Task<bool> TryClaimSendAsync(int departmentId, int recallResponseId, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// Responses of open recalls (close time not passed) that can be claimed for sending (see <see cref="TryClaimSendAsync"/>), every
		/// department, in id order after <paramref name="afterRecallResponseId"/> (the worker's catch-up pass pages with it).
		/// </summary>
		Task<List<RecallResponse>> GetUnsentAsync(int afterRecallResponseId, int take, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>On close: every Pending response of the recall → NoAnswer; returns how many.</summary>
		Task<int> MarkNoAnswerAsync(int departmentId, int recallId, CancellationToken cancellationToken = default);
	}

	public interface IShiftDeploymentHoldsRepository : IRepository<ShiftDeploymentHold>
	{
		Task<List<ShiftDeploymentHold>> GetForDepartmentAsync(int departmentId, bool activeOnly);

		Task<List<ShiftDeploymentHold>> GetForDeploymentAsync(int departmentId, string deploymentId);

		Task<ShiftDeploymentHold> GetByPersonnelAsync(int departmentId, string deploymentPersonnelId);

		// Added by RecallService (SM5 deployment holds, agent sm5rec).

		/// <summary>
		/// Departments the hold sync visits (every department): those with a non-deleted Active or Demobilizing deployment, those with a
		/// hold not yet released, and those with an open backfill vacancy (source Deployment; a released hold's cancel is retried).
		/// </summary>
		Task<List<int>> GetDepartmentsToSyncAsync(CancellationToken cancellationToken = default);
	}
}
