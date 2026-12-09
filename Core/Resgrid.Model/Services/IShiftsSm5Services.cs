using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	// Shifts SM5 contracts (shifts plan §4.10, SM5; free, SMS and voice metered by count, D2). Three services share them: IVacancyService
	// (vacancies, callback campaigns, the offer log), IRecallService (emergency recall, deployment poll, deployment holds and backfill) and
	// IShiftOutreachService (the one place offers and recalls reach members and their answers come back: push, SMS, voice, email, caps and
	// quiet hours). Implementations may add members; they must not change these signatures.

	/// <summary>What a vacancy offer or recall message is about.</summary>
	public enum OutreachKinds
	{
		VacancyOffer = 0,
		EmergencyRecall = 1,
		DeploymentPoll = 2,
		/// <summary>"The shift you accepted is yours" / "the seat was taken" confirmations.</summary>
		OfferOutcome = 3
	}

	/// <summary>One message to one member. The outreach service builds the text in the member's language from these facts.</summary>
	public sealed class OutreachRequest
	{
		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public OutreachKinds Kind { get; set; }

		/// <summary><see cref="OutreachChannels"/> to try (already narrowed by policy, caps and quiet hours by the caller).</summary>
		public int Channels { get; set; }

		/// <summary>The offer's or recall response's token: push code "VO:{token}" / "RC:{token}", voice handle.</summary>
		public string Token { get; set; }

		/// <summary>Emergency recall: the critical push channel (bypasses quiet hours and do-not-disturb where the device allows).</summary>
		public bool Critical { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary>When the offer stops being open (for "reply by" text).</summary>
		public DateTime? ExpiresOnUtc { get; set; }

		public string ShiftName { get; set; }

		/// <summary>The position, or the role the seat needs.</summary>
		public string SeatName { get; set; }

		public string GroupName { get; set; }

		/// <summary>Recall: the sender's operational message and where to report.</summary>
		public string Message { get; set; }

		public string ReportTo { get; set; }

		/// <summary>OfferOutcome: true "it's yours", false "it was taken".</summary>
		public bool? Won { get; set; }
	}

	public sealed class OutreachResult
	{
		/// <summary><see cref="OutreachChannels"/> that accepted the message.</summary>
		public int ChannelsDelivered { get; set; }

		public int Pushes { get; set; }

		/// <summary>SMS messages sent (one per recipient message, not segments).</summary>
		public int Sms { get; set; }

		public int VoiceCalls { get; set; }

		public int Emails { get; set; }

		public bool Delivered => ChannelsDelivered != 0;
	}

	/// <summary>The department's delivery policy with this month's metered use, for previews and cap checks.</summary>
	public sealed class OutreachBudget
	{
		public VacancyDeliveryPolicy Policy { get; set; }

		/// <summary>SMS and voice used since the start of the department-local month, campaigns and recalls together.</summary>
		public int MonthlySmsUsed { get; set; }

		public int MonthlyVoiceUsed { get; set; }

		/// <summary>Remaining this month; null when the policy has no monthly cap.</summary>
		public int? MonthlySmsRemaining => Policy == null || Policy.MonthlySmsCap == 0 ? (int?)null : Math.Max(0, Policy.MonthlySmsCap - MonthlySmsUsed);

		public int? MonthlyVoiceRemaining => Policy == null || Policy.MonthlyVoiceCap == 0 ? (int?)null : Math.Max(0, Policy.MonthlyVoiceCap - MonthlyVoiceUsed);

		/// <summary>The department-local time is inside quiet hours.</summary>
		public bool QuietNow { get; set; }
	}

	/// <summary>Delivery and answers for offers and recalls (shifts plan §4.10 "SMS and voice cost"; free, metered).</summary>
	public interface IShiftOutreachService
	{
		Task<OutreachBudget> GetBudgetAsync(int departmentId, DateTime nowUtc);

		/// <summary>
		/// Sends one message over the requested channels in the member's language. Honours the member's notification settings and SMS opt-out
		/// (STOP): a channel the member turned off is not used. Never throws for a delivery failure (logged; the channel is left out of the
		/// result).
		/// </summary>
		Task<OutreachResult> SendAsync(OutreachRequest request, CancellationToken cancellationToken = default);

		/// <summary>The channels a member can be reached on now (push enabled, verified mobile not opted out, email), for previews.</summary>
		Task<int> GetReachableChannelsAsync(int departmentId, string userId);

		// Added by the outreach implementation (sm5out): the kind-aware reachability, the SMS reply targets and the voice call script.

		/// <summary>As <see cref="GetReachableChannelsAsync(int, string)"/> for one kind: an emergency recall also counts the member's call
		/// (dispatch) opt-ins, the other kinds their notification opt-ins.</summary>
		Task<int> GetReachableChannelsAsync(int departmentId, string userId, OutreachKinds kind);

		/// <summary>
		/// The member's open offers and their responses on open recalls in the department, newest first, labelled in the member's language: the
		/// targets an SMS YES/NO answers.
		/// </summary>
		Task<List<OutreachReplyTarget>> GetReplyTargetsAsync(int departmentId, string userId, DateTime nowUtc);

		/// <summary>
		/// What a voice call for an offer (<see cref="OutreachKinds.VacancyOffer"/>) or a recall response (<see cref="OutreachKinds.EmergencyRecall"/>,
		/// the recall's own kind is returned) says, in the member's language. Never null; <see cref="OutreachVoiceScript.Found"/> false for an
		/// unknown token.
		/// </summary>
		Task<OutreachVoiceScript> GetVoiceScriptAsync(OutreachKinds kind, string token, DateTime nowUtc);
	}

	public enum OfferResponseOutcomes
	{
		/// <summary>The member accepted and the seat is theirs (the fill won).</summary>
		Filled = 0,
		Declined = 1,
		/// <summary>Another member's accept won first, or the vacancy was filled or cancelled.</summary>
		TooLate = 2,
		/// <summary>The offer's time ran out or the campaign ended.</summary>
		Expired = 3,
		/// <summary>Already answered (the earlier answer stands).</summary>
		AlreadyAnswered = 4,
		/// <summary>No such offer for this member.</summary>
		NotFound = 5,
		/// <summary>A labor rule now blocks the member from this seat (checked again at accept).</summary>
		Blocked = 6,
		/// <summary>The member is now rostered over the window or on leave.</summary>
		Conflict = 7,

		/// <summary>Workforce Pro SM6 overtime posting: the bid is recorded; list order awards the seat when bidding closes.</summary>
		BidRecorded = 8
	}

	public sealed class OfferResponseResult
	{
		public OfferResponseOutcomes Outcome { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? DepartmentId { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary>Shift or seat label for the reply text (names only).</summary>
		public string Label { get; set; }
	}

	/// <summary>A vacancy to open automatically (time off, analyzer, deployment); deduplicated by <see cref="StaffingVacancy.DedupeKey"/>.</summary>
	public sealed class AutomaticVacancyRequest
	{
		public int DepartmentId { get; set; }

		public VacancySources Source { get; set; }

		public VacancyCauses Cause { get; set; }

		public string SourceId { get; set; }

		public string DedupeKey { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public int? DepartmentGroupId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public string ReplacesUserId { get; set; }
	}

	/// <summary>Vacancies, first-come callback campaigns and the hash-chained offer log (shifts plan §4.10, SM5; free).</summary>
	public interface IVacancyService
	{
		/// <summary>The Shifts module is on and the Shifts.Vacancies flag is on for the department.</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>
		/// Opens an automatic vacancy, or returns the one already open for its dedupe key (null when the flag is off, the policy does not open
		/// this source, or the seat no longer needs filling). Logs VacancyOpened and raises VacancyCreated for a new one.
		/// </summary>
		Task<StaffingVacancy> OpenAutomaticAsync(AutomaticVacancyRequest request, CancellationToken cancellationToken = default);

		/// <summary>Cancels the open automatic vacancies of a source (the time off was cancelled, the deployed member came home).</summary>
		Task<int> CancelForSourceAsync(int departmentId, VacancySources source, string sourceId, VacancyReasonCodes reason,
			CancellationToken cancellationToken = default);

		/// <summary>Answers an offer by the token its push, SMS or voice message carried. The token's member is the one answering.</summary>
		Task<OfferResponseResult> RespondByTokenAsync(string token, bool accept, OutreachResponseChannels channel, CancellationToken cancellationToken = default);

		/// <summary>Answers a signed-in member's own offer (web, Omni).</summary>
		Task<OfferResponseResult> RespondAsync(int departmentId, int vacancyOfferId, string userId, bool accept, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default);

		/// <summary>The member's open offers (sent, not expired), newest first.</summary>
		Task<List<VacancyOffer>> GetOpenOffersForUserAsync(int departmentId, string userId);

		/// <summary>
		/// Worker pass (worker 106, every minute): sends due waves, times out offers, ends exhausted or expired campaigns, expires vacancies whose
		/// start passed, raises VacancyUnfilled at the policy's lead, opens vacancies from approved time off and (by policy) coverage alerts,
		/// and verifies offer-log chains weekly. Returns the number of changes.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		// ---- SM5 vacancy build (agent sm5vac): pages, v4 and the manual actions. Manage Vacancies (150) is checked on every call. ----

		/// <summary>What the member may do (Manage Vacancies 150 with its group lock; department admins always).</summary>
		Task<Resgrid.Model.Vacancies.VacancyAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>The vacancies the member may manage overlapping the filter's window (7 days back to 60 ahead by default), by start.</summary>
		Task<List<StaffingVacancy>> GetVacanciesAsync(int departmentId, string userId, Resgrid.Model.Vacancies.VacancyFilter filter);

		/// <summary>The overview tiles for the vacancies the member may manage (open, offering, filled and expired in 30 days).</summary>
		Task<Resgrid.Model.Vacancies.VacancyCounts> GetCountsAsync(int departmentId, string userId, DateTime nowUtc);

		/// <summary>One vacancy with campaigns, offers, its offer log rows and the chain status; null when missing or not the member's to manage.</summary>
		Task<Resgrid.Model.Vacancies.VacancyDetail> GetVacancyAsync(int departmentId, int staffingVacancyId, string userId);

		/// <summary>Opens a vacancy by hand (audited VacancyCreatedManually, logged VacancyOpened, raises VacancyCreated).</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<StaffingVacancy>> OpenVacancyAsync(Resgrid.Model.Vacancies.VacancyOpenInput input,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Cancels an open vacancy with a reason code; a running campaign stops and its open offers are withdrawn (audited VacancyCancelled).</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<StaffingVacancy>> CancelVacancyAsync(int departmentId, int staffingVacancyId, VacancyReasonCodes reason,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Fills an open vacancy by hand with a reason code: the member must be active, not rostered over the window and not on leave; labor
		/// rules are checked at Assign through the SM4 gate (a needed reason or a block comes back with the gate; <paramref name="laborRuleReason"/>
		/// goes ahead and records the override). The member is put on the shift day through the shift assignment path (audited VacancyFilledManually).
		/// </summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<StaffingVacancy>> FillVacancyAsync(int departmentId, int staffingVacancyId, string memberUserId,
			VacancyReasonCodes reason, string laborRuleReason, Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>What starting a campaign would do (no writes): candidates in order, skips with reasons, channels, waves and SMS/voice counts vs caps.</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<Resgrid.Model.Vacancies.CampaignPreview>> PreviewCampaignAsync(int departmentId, int staffingVacancyId,
			Resgrid.Model.Vacancies.CampaignOptions options, string userId, CancellationToken cancellationToken = default);

		/// <summary>Starts a first-come campaign: snapshots the candidates as offers, logs the skips and sends wave 1 (audited CampaignStarted).</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<VacancyCampaign>> StartCampaignAsync(int departmentId, int staffingVacancyId,
			Resgrid.Model.Vacancies.CampaignOptions options, Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Stops the vacancy's running campaign with a reason code; open offers are withdrawn and the vacancy is open again (audited CampaignStopped).</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<VacancyCampaign>> StopCampaignAsync(int departmentId, int staffingVacancyId, VacancyReasonCodes reason,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Fill rate, time to fill, offers per fill and answers by channel over the last <paramref name="days"/> days (managers).</summary>
		Task<Resgrid.Model.Vacancies.VacancyMetrics> GetMetricsAsync(int departmentId, string userId, int days, DateTime nowUtc);

		/// <summary>The department's delivery policy (setting 157; defaults when none).</summary>
		Task<VacancyDeliveryPolicy> GetDeliveryPolicyAsync(int departmentId);

		/// <summary>The delivery policy with this month's metered use (for the settings page and previews).</summary>
		Task<OutreachBudget> GetBudgetAsync(int departmentId, DateTime nowUtc);

		/// <summary>Saves the delivery policy (department-wide managers; audited VacancyDeliveryPolicyChanged).</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<VacancyDeliveryPolicy>> SaveDeliveryPolicyAsync(int departmentId, VacancyDeliveryPolicy policy,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>Verifies the department's whole offer log now against its checkpoint (department-wide managers); updates the checkpoint.</summary>
		Task<Resgrid.Model.Vacancies.VacancyOutcome<Resgrid.Model.Vacancies.VacancyChainStatus>> VerifyChainAsync(int departmentId, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>The member's open offers with their vacancies, soonest seat first.</summary>
		Task<List<Resgrid.Model.Vacancies.MyVacancyOffer>> GetMyOffersAsync(int departmentId, string userId);

		/// <summary>
		/// <see cref="RespondByTokenAsync(string, bool, OutreachResponseChannels, CancellationToken)"/> for a signed-in member (v4, the
		/// Responder app's "VO:{token}" push): the token's offer must be the member's own in the department, else NotFound.
		/// </summary>
		Task<OfferResponseResult> RespondByTokenAsync(int departmentId, string token, string userId, bool accept, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default);

		// ---- Workforce Pro SM6 hiring assistant (§4.11): ranked and posting callbacks, multi-vacancy batches and forced hire. Each needs the
		// Workforce.HiringAssistant gate, the add-on in force and the acting member's seat (D33); campaigns need Manage Vacancies (150), forced
		// hire Manage Callback Lists (156) too. After a lapse ranked starts are refused and first-come campaigns keep working (D34). ----

		/// <summary>What a ranked or posting start would do (no writes): the list chain, the ordered candidates and skips, the posting close.</summary>
		Task<Resgrid.Model.Hiring.HiringOutcome<Resgrid.Model.Hiring.RankedCampaignPreview>> PreviewRankedCampaignAsync(
			Resgrid.Model.Hiring.RankedCampaignRequest request, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Starts a ranked (list order, wave by wave) or posting (members bid until the close; list order awards) campaign for one vacancy, or a
		/// batch of linked campaigns sharing a batch key for several vacancies (each member hears once and picks a seat). Snapshots every list
		/// in the fallback chain, records skips on the ledger, and sends wave 1 (audited CampaignStarted).
		/// </summary>
		Task<Resgrid.Model.Hiring.HiringOutcome<List<VacancyCampaign>>> StartRankedCampaignAsync(Resgrid.Model.Hiring.RankedCampaignRequest request,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>What forced hire would pick now (no writes): the mandatory list's order with each member's skip reason.</summary>
		Task<Resgrid.Model.Hiring.HiringOutcome<Resgrid.Model.Hiring.ForcedHireResult>> PreviewForcedHireAsync(Resgrid.Model.Hiring.ForcedHireRequest request,
			string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Forced hire (mandatory overtime, holdover order): the mandatory list's next member who can sit in the seat, or a chosen one with an
		/// override reason (members above are recorded Bypassed). Fills the vacancy (FilledVia ForcedHire), assigns through the shift path,
		/// charges the ledger per policy (default: no hours), snapshots the list and notifies the member. Audited ForcedHireAssigned (and
		/// CallbackOrderOverridden); raises ForcedHireAssigned and VacancyFilled.
		/// </summary>
		Task<Resgrid.Model.Hiring.HiringOutcome<Resgrid.Model.Hiring.ForcedHireResult>> ForceHireAsync(Resgrid.Model.Hiring.ForcedHireRequest request,
			Resgrid.Model.Vacancies.VacancyActor actor, CancellationToken cancellationToken = default);

		/// <summary>The member's open offers in a multi-vacancy batch (the seats they can pick between).</summary>
		Task<List<Resgrid.Model.Vacancies.MyVacancyOffer>> GetBatchOffersAsync(int departmentId, string batchKey, string userId);
	}

	public enum RecallResponseOutcomes
	{
		Recorded = 0,
		/// <summary>The recall is closed; the answer was not recorded.</summary>
		Closed = 1,
		NotFound = 2
	}

	public sealed class RecallResponseResult
	{
		public RecallResponseOutcomes Outcome { get; set; }

		public int? RecallId { get; set; }

		public int? DepartmentId { get; set; }

		/// <summary><see cref="RecallKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The recall's report-to text, for the reply.</summary>
		public string ReportTo { get; set; }
	}

	/// <summary>Emergency recall with headcount, deployment availability poll and home-station backfill (shifts plan §4.10, SM5; free).</summary>
	public interface IRecallService
	{
		/// <summary>The Shifts module is on and the Shifts.Recall flag is on for the department.</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>Answers a recall by the token its push, SMS or voice message carried. <paramref name="etaMinutes"/> only with Coming.</summary>
		Task<RecallResponseResult> RespondByTokenAsync(string token, bool coming, int? etaMinutes, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default);

		/// <summary>Answers a signed-in member's own recall response (web, Omni).</summary>
		Task<RecallResponseResult> RespondAsync(int departmentId, int recallId, string userId, bool coming, int? etaMinutes, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default);

		/// <summary>The member's responses on open recalls (answered or not).</summary>
		Task<List<RecallResponse>> GetOpenForUserAsync(int departmentId, string userId);

		/// <summary>
		/// Worker pass (called by worker 106): closes recalls past their close time (RecallClosed), and every 15 minutes syncs deployment holds
		/// (deployed members off home rosters through a Deployment-source leave period, backfill vacancies through
		/// <see cref="IVacancyService.OpenAutomaticAsync"/>, release on return). Returns the number of changes.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		// Added by the recall service (agent sm5rec) for the web pages and the v4 API.

		/// <summary>What the member may do: an active member answers their own recalls; Start Recall (151) holders and admins run them.</summary>
		Task<RecallAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>
		/// Starts an emergency recall: a critical message to active members of the group and roles who are off duty now (unless
		/// <see cref="StartRecallRequest.IncludeOnDuty"/>), not on off-duty leave and not held on a deployment. Ignores quiet hours and the
		/// caps (its SMS and voice still count toward the month). Audited (RecallStarted) and raises RecallStarted.
		/// </summary>
		Task<RecallOutcome> StartRecallAsync(StartRecallRequest request, RecallActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Starts a deployment availability poll ("Available" / "Can't") about an open deployment; honours quiet hours and the caps. Members
		/// already on the deployment's roster are not asked.
		/// </summary>
		Task<RecallOutcome> StartDeploymentPollAsync(StartRecallRequest request, RecallActor actor, CancellationToken cancellationToken = default);

		/// <summary>Closes a recall by hand (pending answers read No answer); <paramref name="standDown"/> tells the members coming to stand down.</summary>
		Task<RecallOutcome> CloseRecallAsync(int departmentId, int recallId, bool standDown, RecallActor actor, CancellationToken cancellationToken = default);

		/// <summary>The department's recalls started in [fromUtc, toUtc], newest first.</summary>
		Task<List<Recall>> GetRecallsAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<List<Recall>> GetOpenRecallsAsync(int departmentId);

		Task<Recall> GetRecallAsync(int departmentId, int recallId);

		/// <summary>The console: the recall, its headcount and every recipient's answer (null when not found).</summary>
		Task<RecallConsole> GetConsoleAsync(int departmentId, int recallId);

		/// <summary>How many members a recall with these filters would reach now (the start form's preview).</summary>
		Task<int> CountRecipientsAsync(StartRecallRequest request, RecallKinds kind, DateTime nowUtc);

		/// <summary>The member's own response on a recall with the recall (null when they were not asked).</summary>
		Task<MemberRecall> GetMemberRecallAsync(int departmentId, int recallId, string userId);

		/// <summary>The member's open recalls with their responses, newest first.</summary>
		Task<List<MemberRecall>> GetMyOpenRecallsAsync(int departmentId, string userId);

		/// <summary>The department's deployment holds (active ones only when asked) with their backfill vacancies.</summary>
		Task<List<DeploymentHoldRow>> GetHoldsAsync(int departmentId, bool activeOnly);

		/// <summary>
		/// The hold sync (part of <see cref="RunAsync"/> every 15 minutes; callable on its own): holds for the members of Active and
		/// Demobilizing deployments, their off-duty leave periods and backfill vacancies, and their release. Returns the number of changes.
		/// </summary>
		Task<int> SyncDeploymentHoldsAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
	}
}
