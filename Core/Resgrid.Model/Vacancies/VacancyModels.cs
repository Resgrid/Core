using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM5 open shifts (shifts plan §4.10, SM5; free, SMS and voice metered by count, D2). Values stored as ints are append only.
	// No free text is stored on these tables: reasons are codes, and an SMS or voice answer is stored only as its parsed outcome
	// (§12.5 SM5 row), so nothing here is under Advanced Data Protection.

	/// <summary>
	/// Why a seat is open (F8 "Cause"). Time off and sick calls both read <see cref="Absence"/> (D14: the leave type stays with the
	/// approvers and the member).
	/// </summary>
	public enum VacancyCauses
	{
		Absence = 0,
		Understaffed = 1,
		Deployment = 2,
		Upstaff = 3,
		Event = 4
	}

	/// <summary>What opened the vacancy.</summary>
	public enum VacancySources
	{
		Manual = 0,
		/// <summary>The SM4 look-ahead analyzer (a ShiftCoverageAlert; SourceId is its id).</summary>
		Analyzer = 1,
		/// <summary>An approved SM4 time-off request for a rostered member (SourceId is the request id).</summary>
		TimeOff = 2,
		/// <summary>A deployed member's home seat (SourceId is the ShiftDeploymentHold id).</summary>
		Deployment = 3
	}

	public enum VacancyStatuses
	{
		Open = 0,
		/// <summary>A campaign is running for it.</summary>
		Offering = 1,
		Filled = 2,
		Cancelled = 3,
		/// <summary>The seat's start passed unfilled.</summary>
		Expired = 4
	}

	/// <summary>How a vacancy was filled (F8 "FilledVia").</summary>
	public enum VacancyFillMethods
	{
		Offer = 0,
		Manual = 1,
		/// <summary>Workforce Pro SM6 only.</summary>
		ForcedHire = 2
	}

	/// <summary>Coded reasons for cancelling a vacancy, stopping a campaign or filling by hand (no free text, §12.5).</summary>
	public enum VacancyReasonCodes
	{
		None = 0,
		NoLongerNeeded = 1,
		CoveredAnotherWay = 2,
		CreatedInError = 3,
		MemberReturned = 4,
		ShiftChanged = 5,
		SupervisorAssigned = 6,
		/// <summary>Workforce Pro SM6: stopped to escalate to a forced hire.</summary>
		Escalated = 7,
		Other = 99
	}

	public enum VacancyCampaignModes
	{
		/// <summary>Free: the first valid accept fills.</summary>
		FirstValidAccept = 0,
		/// <summary>Workforce Pro SM6 ranking lists.</summary>
		Ranked = 1,
		/// <summary>Workforce Pro SM6 overtime posting: members bid until the posting closes, then the list order awards the seat.</summary>
		Posting = 2
	}

	public enum VacancyCampaignStatuses
	{
		Running = 0,
		Filled = 1,
		Stopped = 2,
		/// <summary>Every candidate answered, was skipped or timed out.</summary>
		Exhausted = 3,
		/// <summary>The campaign's or the month's SMS or voice cap was reached before the next wave (push-only waves continue).</summary>
		CapReached = 4,
		/// <summary>The vacancy started, or the campaign's close time passed.</summary>
		Expired = 5,
		/// <summary>
		/// Workforce Pro SM6 ranked and posting starts: the snapshots and offers are still being written. The worker's due-wave and sweep passes
		/// read Running only, so they leave it alone until the start makes it Running; a start that never finished is stopped by the worker.
		/// </summary>
		Starting = 6
	}

	/// <summary>Outreach channels (flags). Push and in-app first; SMS and voice only when the policy says so (§4.10 cost).</summary>
	[Flags]
	public enum OutreachChannels
	{
		None = 0,
		Push = 1,
		Sms = 2,
		Voice = 4,
		Email = 8
	}

	/// <summary>Where an answer came from.</summary>
	public enum OutreachResponseChannels
	{
		Push = 0,
		Sms = 1,
		Voice = 2,
		Web = 3,
		Omni = 4,
		Api = 5
	}

	public enum VacancyOfferStatuses
	{
		/// <summary>Waiting for its wave.</summary>
		Queued = 0,
		Sent = 1,
		Accepted = 2,
		Declined = 3,
		NoAnswer = 4,
		/// <summary>Nothing could be delivered (no channel reached the member).</summary>
		Bounced = 5,
		/// <summary>Left out before sending; <see cref="VacancyOffer.SkipReason"/> says why.</summary>
		Skipped = 6,
		/// <summary>The campaign stopped or the seat filled before the member answered.</summary>
		Withdrawn = 7,
		/// <summary>Accepted after the seat was taken: told so, nothing changed.</summary>
		TooLate = 8,
		/// <summary>Workforce Pro SM6 posting: the member bid; the award at close decides.</summary>
		Bid = 9,
		/// <summary>Workforce Pro SM6 posting: the member bid and a higher-ranked bid won (or the award found them not free).</summary>
		NotAwarded = 10
	}

	/// <summary>Why a candidate was left out (§4.10).</summary>
	public enum VacancySkipReasons
	{
		None = 0,
		NotQualified = 1,
		NotRested = 2,
		OnLeave = 3,
		/// <summary>Already rostered over the window.</summary>
		Conflict = 4,
		Excluded = 5,
		Unavailable = 6,
		/// <summary>Opted out of every channel the campaign uses (STOP is honoured).</summary>
		NoChannel = 7,
		/// <summary>Workforce Pro SM6: exempt on the ranking list (leave, light duty, training, by request), with the list's exempt reason code.</summary>
		Exempt = 8,
		/// <summary>Workforce Pro SM6 posting: bid, but a member higher on the list was awarded the seat.</summary>
		OutrankedBid = 9
	}

	/// <summary>What one offer log row records.</summary>
	public enum VacancyOfferActions
	{
		VacancyOpened = 0,
		CampaignStarted = 1,
		Offered = 2,
		Skipped = 3,
		Accepted = 4,
		Declined = 5,
		NoAnswer = 6,
		Bounced = 7,
		TooLate = 8,
		Withdrawn = 9,
		Filled = 10,
		FilledManually = 11,
		CampaignStopped = 12,
		CampaignEnded = 13,
		VacancyCancelled = 14,
		VacancyExpired = 15,
		/// <summary>A correction is a compensating row (§12.3 rule 4).</summary>
		Correction = 16,
		/// <summary>Workforce Pro SM6: filled by a forced hire (mandatory overtime, holdover order).</summary>
		ForcedHire = 17,
		/// <summary>Workforce Pro SM6 posting: the member bid.</summary>
		Bid = 18,
		/// <summary>Workforce Pro SM6 posting: the list order awarded the seat to the member.</summary>
		Awarded = 19,
		/// <summary>Workforce Pro SM6 posting: the member's bid was not awarded.</summary>
		NotAwarded = 20,
		/// <summary>Workforce Pro SM6: the voluntary callback reached its escalation lead unfilled (managers told, or forced hire started).</summary>
		Escalated = 21
	}

	/// <summary>
	/// One open seat (shifts plan §4.10 <c>StaffingVacancy</c>). The fill is a conditional status write (Open/Offering → Filled), so the first
	/// valid accept wins and later accepts are told the seat was taken.
	/// </summary>
	[Table("StaffingVacancies")]
	public class StaffingVacancy : IEntity
	{
		public const int MaxSourceIdLength = 64;
		public const int MaxDedupeKeyLength = 128;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int StaffingVacancyId { get; set; }

		public int DepartmentId { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		/// <summary>The personnel role the seat needs, when it is a role need (or the position's role).</summary>
		public int? RoleId { get; set; }

		public int? DepartmentGroupId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary><see cref="VacancyCauses"/>.</summary>
		public int Cause { get; set; }

		/// <summary><see cref="VacancySources"/>.</summary>
		public int Source { get; set; }

		/// <summary>The source record's id (alert, time-off request, deployment hold); null for manual vacancies.</summary>
		public string SourceId { get; set; }

		/// <summary>
		/// Automatic vacancies only: one shortage occurrence's key, unique per department (a filtered unique index), so a re-run never opens
		/// the same seat twice. Built by the service from source, source id, shift day, position and role (and, for the analyzer, the alert's
		/// reopening); null for manual vacancies.
		/// </summary>
		public string DedupeKey { get; set; }

		/// <summary>The member whose seat this is (time off, deployment), when there is one.</summary>
		public string ReplacesUserId { get; set; }

		/// <summary><see cref="VacancyStatuses"/>.</summary>
		public int Status { get; set; }

		/// <summary>The campaign running (or last run) for it.</summary>
		public int? VacancyCampaignId { get; set; }

		public string FilledByUserId { get; set; }

		/// <summary><see cref="VacancyFillMethods"/>.</summary>
		public int? FilledVia { get; set; }

		public DateTime? FilledOn { get; set; }

		/// <summary><see cref="VacancyReasonCodes"/>: why it was cancelled or filled by hand.</summary>
		public int? ReasonCode { get; set; }

		/// <summary>When VacancyUnfilled was raised and schedulers were told (once per vacancy).</summary>
		public DateTime? UnfilledNotifiedOn { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		public bool IsOpen => Status == (int)VacancyStatuses.Open || Status == (int)VacancyStatuses.Offering;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return StaffingVacancyId; }
			set { StaffingVacancyId = (int)value; }
		}

		[NotMapped]
		public string TableName => "StaffingVacancies";

		[NotMapped]
		public string IdName => "StaffingVacancyId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsOpen" };
	}

	/// <summary>
	/// One callback run for one vacancy (shifts plan §4.10 <c>VacancyCampaign</c>; free campaigns cover one vacancy, multi-vacancy campaigns
	/// are Workforce Pro SM6). Candidates are snapshotted as <see cref="VacancyOffer"/> rows at start and sent in waves.
	/// </summary>
	[Table("VacancyCampaigns")]
	public class VacancyCampaign : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int VacancyCampaignId { get; set; }

		public int DepartmentId { get; set; }

		public int StaffingVacancyId { get; set; }

		/// <summary><see cref="VacancyCampaignModes"/>.</summary>
		public int Mode { get; set; }

		/// <summary><see cref="VacancyCampaignStatuses"/>.</summary>
		public int Status { get; set; }

		/// <summary><see cref="OutreachChannels"/> flags.</summary>
		public int Channels { get; set; }

		/// <summary>Candidates per wave (0: everyone in one wave).</summary>
		public int WaveSize { get; set; }

		/// <summary>Minutes between waves.</summary>
		public int WaveMinutes { get; set; }

		/// <summary>Minutes an offer stays open before it reads NoAnswer.</summary>
		public int OfferMinutes { get; set; }

		/// <summary>Waves sent so far.</summary>
		public int CurrentWave { get; set; }

		public DateTime? NextWaveOnUtc { get; set; }

		/// <summary>Hold SMS and voice inside the department's quiet hours (push still goes).</summary>
		public bool RespectQuietHours { get; set; }

		/// <summary>Most SMS this campaign may send (null: the policy's).</summary>
		public int? SmsCap { get; set; }

		/// <summary>Most voice calls this campaign may place (null: the policy's).</summary>
		public int? VoiceCap { get; set; }

		/// <summary>The preview's estimate at start (counts, not money: D2 bills at the existing message rates).</summary>
		public int EstimatedSms { get; set; }

		public int EstimatedVoice { get; set; }

		public int SmsSent { get; set; }

		public int VoiceCalls { get; set; }

		public int EmailsSent { get; set; }

		public int PushesSent { get; set; }

		public DateTime StartedOn { get; set; }

		public string StartedByUserId { get; set; }

		public DateTime? EndedOn { get; set; }

		public string EndedByUserId { get; set; }

		/// <summary><see cref="VacancyReasonCodes"/> when stopped by a person.</summary>
		public int? ReasonCode { get; set; }

		/// <summary>Workforce Pro SM6: the ranking list the candidates came from (ranked and posting campaigns).</summary>
		public int? CallbackListId { get; set; }

		/// <summary>Workforce Pro SM6: the list snapshot taken at start (the replay reads it).</summary>
		public int? CallbackListSnapshotId { get; set; }

		/// <summary>Workforce Pro SM6 multi-vacancy callbacks: campaigns started together share the key; a member hears once and picks a seat.</summary>
		public string BatchKey { get; set; }

		/// <summary>Workforce Pro SM6: <see cref="CallbackFillKinds"/> (0 for a free first-come campaign).</summary>
		public int FillKind { get; set; }

		/// <summary>Workforce Pro SM6 posting: when bidding closes and the list order awards the seat.</summary>
		public DateTime? PostingClosesOnUtc { get; set; }

		[NotMapped]
		public bool IsRunning => Status == (int)VacancyCampaignStatuses.Running;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return VacancyCampaignId; }
			set { VacancyCampaignId = (int)value; }
		}

		[NotMapped]
		public string TableName => "VacancyCampaigns";

		[NotMapped]
		public string IdName => "VacancyCampaignId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsRunning" };
	}

	/// <summary>
	/// One candidate in a campaign: the mutable delivery state (the immutable history is <see cref="VacancyOfferEvent"/>). One row per
	/// campaign and member (dedupe per member per vacancy). <see cref="Token"/> is the push code ("VO:{token}"), voice and link handle.
	/// </summary>
	[Table("VacancyOffers")]
	public class VacancyOffer : IEntity
	{
		public const int TokenLength = 32;
		public const string PushCodePrefix = "VO:";

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int VacancyOfferId { get; set; }

		public int DepartmentId { get; set; }

		public int VacancyCampaignId { get; set; }

		public int StaffingVacancyId { get; set; }

		public string UserId { get; set; }

		/// <summary>1-based wave.</summary>
		public int Wave { get; set; }

		/// <summary>1-based place in the candidate order at start (the "list position snapshot").</summary>
		public int ListPosition { get; set; }

		/// <summary><see cref="VacancyOfferStatuses"/>.</summary>
		public int Status { get; set; }

		/// <summary><see cref="VacancySkipReasons"/>.</summary>
		public int SkipReason { get; set; }

		/// <summary><see cref="OutreachChannels"/> actually delivered.</summary>
		public int ChannelsSent { get; set; }

		public string Token { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? ExpiresOn { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary><see cref="OutreachResponseChannels"/>.</summary>
		public int? ResponseChannel { get; set; }

		/// <summary>Workforce Pro SM6: the list the member was ranked on (a fallback chain can use several).</summary>
		public int? CallbackListId { get; set; }

		/// <summary>Workforce Pro SM6: the list snapshot that ranked the member.</summary>
		public int? CallbackListSnapshotId { get; set; }

		/// <summary>Workforce Pro SM6: the member's 1-based place on that list in the snapshot.</summary>
		public int? ListRank { get; set; }

		/// <summary>
		/// Workforce Pro SM6 multi-vacancy batch: stamped on the member's first offer of the batch (lowest id) when their one refusal of the
		/// batch is charged. The conditional stamp is the batch + member key, so two seats resolving at once charge the refusal once.
		/// </summary>
		public DateTime? RefusalChargedOn { get; set; }

		[NotMapped]
		public string PushCode => PushCodePrefix + Token;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return VacancyOfferId; }
			set { VacancyOfferId = (int)value; }
		}

		[NotMapped]
		public string TableName => "VacancyOffers";

		[NotMapped]
		public string IdName => "VacancyOfferId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "PushCode" };
	}

	/// <summary>
	/// The immutable offer log (shifts plan §4.10, §12.3 rules 4-5): append only, hash-chained per department like <see cref="AdpAuditEvent"/>.
	/// The repository has no update or delete path; a correction is a compensating row. Ids, codes and times only.
	/// </summary>
	[Table("VacancyOfferEvents")]
	public class VacancyOfferEvent : IEntity
	{
		public const int HashLength = 64;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int VacancyOfferEventId { get; set; }

		public string EventId { get; set; } = Guid.NewGuid().ToString("N");

		public int DepartmentId { get; set; }

		/// <summary>1-based, gap-free per department (unique).</summary>
		public long Sequence { get; set; }

		public int StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		public int? VacancyOfferId { get; set; }

		/// <summary>The candidate (offers, answers, skips) or the member filled (manual fills).</summary>
		public string UserId { get; set; }

		/// <summary><see cref="VacancyOfferActions"/>.</summary>
		public int Action { get; set; }

		/// <summary><see cref="OutreachChannels"/> (sends) or <see cref="OutreachResponseChannels"/> (answers), by action.</summary>
		public int? Channel { get; set; }

		public int? Wave { get; set; }

		public int? ListPosition { get; set; }

		/// <summary><see cref="VacancySkipReasons"/> or <see cref="VacancyReasonCodes"/>, by action.</summary>
		public int? ReasonCode { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredUtc { get; set; }

		public string PreviousHash { get; set; }

		public string Hash { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return VacancyOfferEventId; }
			set { VacancyOfferEventId = Convert.ToInt32(value); }
		}

		[NotMapped]
		public string TableName => "VacancyOfferEvents";

		[NotMapped]
		public string IdName => "VacancyOfferEventId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// The last verified point of a department's offer log (written by the weekly verify). A later chain shorter than the checkpoint, or
	/// one whose row at the checkpoint's sequence has another hash, was cut or rewritten.
	/// </summary>
	[Table("VacancyOfferChainCheckpoints")]
	public class VacancyOfferChainCheckpoint : IEntity
	{
		[Key]
		[Required]
		public int DepartmentId { get; set; }

		public long Sequence { get; set; }

		public string Hash { get; set; }

		public DateTime VerifiedOn { get; set; }

		/// <summary>The last verify found a break (an admin alert went out); cleared by the next clean verify.</summary>
		public bool IsBroken { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return DepartmentId; }
			set { DepartmentId = (int)value; }
		}

		[NotMapped]
		public string TableName => "VacancyOfferChainCheckpoints";

		[NotMapped]
		public string IdName => "DepartmentId";

		/// <summary>Not an identity: written by the repository's upsert only.</summary>
		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>The offer log's hash chain (the <see cref="AdpAuditChain"/> rules: versioned canonical form, millisecond precision).</summary>
	public static class VacancyOfferChain
	{
		public const string Genesis = AdpAuditChain.Genesis;

		public static string ComputeHash(VacancyOfferEvent row)
		{
			var canonical = JsonConvert.SerializeObject(new object[] { 1, row.PreviousHash, row.EventId, row.DepartmentId, row.Sequence,
				row.StaffingVacancyId, row.VacancyCampaignId, row.VacancyOfferId, row.UserId, row.Action, row.Channel, row.Wave,
				row.ListPosition, row.ReasonCode, row.ActorUserId,
				row.OccurredUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) });
			return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
		}

		/// <summary>Links <paramref name="row"/> after <paramref name="tail"/> (null: the first row) and sets its hash.</summary>
		public static void Link(VacancyOfferEvent row, VacancyOfferEvent tail)
		{
			row.OccurredUtc = new DateTime(row.OccurredUtc.Ticks - row.OccurredUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Unspecified);
			row.Sequence = (tail?.Sequence ?? 0) + 1;
			row.PreviousHash = tail?.Hash ?? Genesis;
			row.Hash = ComputeHash(row);
		}

		/// <summary>
		/// Verifies one page in sequence order continuing from an anchor (0 and <see cref="Genesis"/> for the first page). Returns the
		/// sequence of the first bad row, or null when the page is intact; <paramref name="tailSequence"/>/<paramref name="tailHash"/> carry
		/// the anchor for the next page.
		/// </summary>
		public static long? VerifySegment(IEnumerable<VacancyOfferEvent> rows, int departmentId, long anchorSequence, string anchorHash,
			out long tailSequence, out string tailHash)
		{
			tailSequence = anchorSequence;
			tailHash = anchorHash;
			foreach (var row in rows)
			{
				if (row.DepartmentId != departmentId || row.Sequence != tailSequence + 1 || row.PreviousHash != tailHash ||
					row.Hash != ComputeHash(row))
					return tailSequence + 1;
				tailSequence = row.Sequence;
				tailHash = row.Hash;
			}
			return null;
		}
	}
}
