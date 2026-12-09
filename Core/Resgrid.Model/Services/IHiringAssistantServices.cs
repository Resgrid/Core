using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Hiring;
using Resgrid.Model.Vacancies;

namespace Resgrid.Model.Services
{
	// Workforce Pro SM6 Hiring Assistant (shifts plan §4.11, SM6): ranking lists, their hash-chained charge ledger, snapshots and replay,
	// forced hire, and the fill and equalization metrics. Gate: Workforce.Pro + Workforce.HiringAssistant; writes need the add-on in force
	// (lapse: lists read-only and vacancies fall back to first-come, D34); managing lists and forced hire need the acting member's seat (D33)
	// and Manage Callback Lists.

	/// <summary>Ranking lists: configuration, the ranking now, the ledger, resets, corrections, snapshots, replay and the member picklist.</summary>
	public interface ICallbackListService
	{
		/// <summary>What the member may do with lists (no member: the department's offer and license only).</summary>
		Task<CallbackListAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>Workforce.Pro and Workforce.HiringAssistant are on and the add-on is in force (ranked campaigns, charges, sweeps).</summary>
		Task<bool> IsLicensedAsync(int departmentId);

		/// <summary>The department's lists (archived ones when asked), by priority then name. Managers only (read-only after a lapse).</summary>
		Task<HiringOutcome<List<CallbackListSummary>>> GetListsAsync(int departmentId, string userId, bool includeArchived = false);

		/// <summary>One list with its ranking now, exempt and ineligible members and recent ledger rows. Syncs membership when licensed.</summary>
		Task<HiringOutcome<CallbackListDetail>> GetListAsync(int departmentId, int callbackListId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Validates a policy (no writes): the codes the editor and the AI helper (SM9) show.</summary>
		List<CallbackPolicyErrors> ValidatePolicy(CallbackListPolicy policy, int callbackListId = 0);

		/// <summary>
		/// Creates or edits a list (a new version; the policy is validated, fallback steps must name the department's lists). Members are placed
		/// on the ledger by the policy's new-member placement. Audited CallbackListChanged; raises CallbackListChanged.
		/// </summary>
		Task<HiringOutcome<CallbackList>> SaveListAsync(int departmentId, CallbackListInput input, VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Archives (or restores) a list; archived lists rank nothing and are skipped in fallback chains.</summary>
		Task<HiringOutcome<CallbackList>> SetActiveAsync(int departmentId, int callbackListId, bool active, VacancyActor actor,
			CancellationToken cancellationToken = default);

		/// <summary>Sets a member's tier (tiered call lists) and exemption with its reason code (audited CallbackListChanged).</summary>
		Task<HiringOutcome<CallbackListMember>> SetMemberAsync(int departmentId, int callbackListId, string memberUserId, int tier, bool exempt,
			int exemptReasonCode, VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Moves a member to a 1-based place on a rotating or static list (a ManualMove row with a reason code; audited).</summary>
		Task<HiringOutcome<CallbackListCharge>> MoveMemberAsync(int departmentId, int callbackListId, string memberUserId, int position, int reasonCode,
			VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Resets a list now (hours zeroed; order kept or re-seeded by the policy). Audited CallbackListReset; raises CallbackListReset.</summary>
		Task<HiringOutcome<CallbackListCharge>> ResetListAsync(int departmentId, int callbackListId, VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Corrects a ledger row with a compensating row (void, or an hours adjustment), with a reason code. Never by the member the row charges.
		/// Audited CallbackChargeCorrected.
		/// </summary>
		Task<HiringOutcome<CallbackListCharge>> CorrectChargeAsync(int departmentId, int callbackListChargeId, bool voidCharge, decimal hoursDelta,
			int reasonCode, VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>A list's ledger rows (newest first), optionally one member's.</summary>
		Task<HiringOutcome<List<CallbackChargeView>>> GetChargesAsync(int departmentId, int callbackListId, string userId, string memberUserId, int skip, int take);

		/// <summary>The member's own place, hours and ledger rows on every list they are on (the picklist; their own position only).</summary>
		Task<List<MyCallbackPosition>> GetMyListsAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>The member's own past offers with the list and charge each was made at (newest first).</summary>
		Task<List<MyOfferHistoryItem>> GetMyOfferHistoryAsync(int departmentId, string userId, int take = 50);

		/// <summary>Replays a campaign's or forced hire's snapshot: re-ranks the stored inputs, checks the ledger and the fairness property.</summary>
		Task<HiringOutcome<CallbackOfferReplay>> ReplayAsync(int departmentId, int callbackListSnapshotId, string userId, CancellationToken cancellationToken = default);

		/// <summary>The snapshots of one vacancy (campaign starts and forced hires).</summary>
		Task<HiringOutcome<List<CallbackListSnapshot>>> GetSnapshotsForVacancyAsync(int departmentId, int staffingVacancyId, string userId);

		/// <summary>Verifies the department's whole charge ledger now against its checkpoint (managers); updates the checkpoint.</summary>
		Task<HiringOutcome<CallbackChainStatus>> VerifyChainAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>The presets (neutral examples) a new list can start from.</summary>
		IReadOnlyList<CallbackListPreset> GetPresets();

		/// <summary>Raises the F9 workflow event (licensed departments only; ids and counts).</summary>
		void PublishForcedHire(CallbackList list, StaffingVacancy vacancy, string memberUserId, string actorUserId, DateTime nowUtc);

		// ---- used by the vacancy service (ranked and posting campaigns); not for controllers ----

		/// <summary>The active lists a vacancy matches for a fill kind, by priority (the first is the default list).</summary>
		Task<List<CallbackList>> MatchListsAsync(StaffingVacancy vacancy, CallbackFillKinds fillKind);

		/// <summary>One of the department's lists (system read for the vacancy service; no access check; null when not the department's).</summary>
		Task<CallbackList> FindListAsync(int departmentId, int callbackListId);

		/// <summary>
		/// The ranked members of a list for a vacancy (ledger synced first): every list member in rank order, with their tier and the snapshot
		/// entry the order used. Exempt members come back flagged (the campaign records them skipped with <c>Exempt</c>). With
		/// <paramref name="preview"/> nothing is written: the placements, removals and re-seeds a start would append are folded in memory only.
		/// </summary>
		Task<CallbackRanking> RankForVacancyAsync(int departmentId, int callbackListId, StaffingVacancy vacancy, string actorUserId,
			CancellationToken cancellationToken = default, bool preview = false);

		/// <summary>Seals and stores a snapshot of a ranking.</summary>
		Task<CallbackListSnapshot> SnapshotAsync(CallbackRanking ranking, CallbackSnapshotPurposes purpose, int? staffingVacancyId, int? vacancyCampaignId,
			string actorUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Records an outcome on the ledger with the policy's charge (moves and hours). Skipped and Bypassed take the reason code. A failed append
		/// is logged and never undoes the action it records. Null when the list is gone. Not licence-gated: callers only reach it from work started
		/// while licensed, and a campaign running past a lapse keeps charging so the ledger matches the offers made.
		/// </summary>
		Task<CallbackListCharge> RecordOutcomeAsync(int departmentId, int callbackListId, string memberUserId, CallbackChargeKinds outcome, StaffingVacancy vacancy,
			int? vacancyCampaignId, int? vacancyOfferId, int? callbackListSnapshotId, int? reasonCode, string actorUserId, decimal highestOfferedHours = 0m,
			CallbackChargeFlags flags = CallbackChargeFlags.None, CancellationToken cancellationToken = default);

		/// <summary>
		/// The fallback chain of a list: the list then its NextList / OncomingShiftList steps resolved for the vacancy (active lists only, no
		/// repeats); <paramref name="forcedHireLast"/> says the chain ends in a forced hire. The oncoming shift's list must support
		/// <paramref name="fillKind"/> (the campaign's; None: any fill kind of <paramref name="list"/>).
		/// </summary>
		Task<(List<CallbackList> Lists, bool ForcedHireLast)> ResolveChainAsync(CallbackList list, StaffingVacancy vacancy,
			CallbackFillKinds fillKind = CallbackFillKinds.None);

		/// <summary>
		/// Worker pass (rides worker 106 every minute): scheduled resets, membership sync (every 10 minutes), escalation to forced hire by policy
		/// and the weekly charge ledger verify. Licensed departments only. Returns the number of changes.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
	}

	/// <summary>A list ranked for one vacancy.</summary>
	public sealed class CallbackRanking
	{
		public CallbackList List { get; set; }

		public CallbackListPolicy Policy { get; set; }

		/// <summary>Every eligible member in rank order (exempt ones included, flagged).</summary>
		public List<CallbackRankedEntry> Entries { get; set; } = new List<CallbackRankedEntry>();

		public HashSet<string> Exempt { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, int> ExemptReasons { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		public long ChargeSequence { get; set; }
	}

	/// <summary>Fill and equalization metrics (actor-free system reads; callers authorize). SM9 builds on these.</summary>
	public interface IHiringMetricsService
	{
		Task<HiringFillMetrics> GetFillMetricsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int? callbackListId = null,
			CancellationToken cancellationToken = default);

		Task<CallbackEqualization> GetEqualizationAsync(int departmentId, int callbackListId, DateTime asOfUtc, CancellationToken cancellationToken = default);
	}

	/// <summary>Callback and holdover hours worked from timecards (hours lists counting worked time).</summary>
	public interface ICallbackHoursSource
	{
		/// <summary>Hours per member on non-excluded timecard lines of source Callback or Holdover dated in [fromLocal, toLocal).</summary>
		Task<Dictionary<string, decimal>> GetWorkedHoursAsync(int departmentId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken = default);
	}
}
