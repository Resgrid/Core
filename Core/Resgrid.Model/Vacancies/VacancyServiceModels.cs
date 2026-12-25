using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using Resgrid.Model.Services;

namespace Resgrid.Model.Vacancies
{
	// Shifts SM5 vacancy service models (shifts plan §4.10, SM5; free): access, outcomes, campaign preview, detail, metrics and the pure rules
	// the service and its tests share (candidate order, waves, channels under caps and quiet hours, the chain checkpoint verdict).

	/// <summary>Why a vacancy action was refused.</summary>
	public enum VacancyErrors
	{
		None = 0,
		/// <summary>The Shifts module or the Shifts.Vacancies flag is off.</summary>
		Disabled = 1,
		NotAllowed = 2,
		NotFound = 3,
		/// <summary>The window is missing, ends before it starts, has already ended or is longer than allowed.</summary>
		InvalidWindow = 4,
		/// <summary>The shift day, position, role or group is not the department's (or not the shift's).</summary>
		InvalidSeat = 5,
		InvalidCause = 6,
		/// <summary>A reason code is needed (cancel, fill by hand, stop) and none or an unknown one was given.</summary>
		InvalidReason = 7,
		/// <summary>The vacancy is no longer open (filled, cancelled, expired) or a campaign already runs for it.</summary>
		NotOpen = 8,
		CampaignRunning = 9,
		/// <summary>No campaign is running for the vacancy.</summary>
		NoCampaign = 10,
		/// <summary>Nobody can be offered the seat (every member was skipped).</summary>
		NoCandidates = 11,
		/// <summary>The member is not an active member of the department, or is the member whose seat it is.</summary>
		InvalidMember = 12,
		/// <summary>The member is already rostered over the window.</summary>
		Conflict = 13,
		/// <summary>The member is on an off-duty leave period over the window.</summary>
		OnLeave = 14,
		/// <summary>A labor rule needs a reason (RequireReason, or a Block the actor may override): give one to go ahead.</summary>
		LaborRuleReasonRequired = 15,
		/// <summary>A labor rule blocks the member and the actor may not override it.</summary>
		LaborRuleBlocked = 16,
		/// <summary>The roster could not be read (SF-13): nothing was offered.</summary>
		RosterUnavailable = 17,
		/// <summary>The seat started (or starts too soon to offer).</summary>
		AlreadyStarted = 18,
		RetryAdmission = 19,
		/// <summary>The department passed its abuse cap on messages (AbuseProtectionConfig).</summary>
		TooMany = 20
	}

	/// <summary>The result of a vacancy action: the value, or why it was refused (with the labor rule gate when a rule stopped it).</summary>
	public sealed class VacancyOutcome<T>
	{
		public VacancyErrors Error { get; set; }

		public T Value { get; set; }

		/// <summary>Fill by hand refused by a labor rule: the findings, and whether a reason lets the actor go ahead.</summary>
		public LaborRuleGate LaborGate { get; set; }

		public bool Succeeded => Error == VacancyErrors.None;

		public static VacancyOutcome<T> Ok(T value) => new VacancyOutcome<T> { Value = value };

		public static VacancyOutcome<T> Fail(VacancyErrors error, LaborRuleGate gate = null) => new VacancyOutcome<T> { Error = error, LaborGate = gate };
	}

	/// <summary>Who is acting, for the audit row (§12.3 rule 2: IP, user agent; the server name is added by the service).</summary>
	public sealed class VacancyActor
	{
		public VacancyActor()
		{
		}

		public VacancyActor(string userId, string ipAddress = null, string userAgent = null)
		{
			UserId = userId;
			IpAddress = ipAddress;
			UserAgent = userAgent;
		}

		public string UserId { get; set; }

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }
	}

	/// <summary>What the member may do with vacancies (Manage Vacancies, 150; <see cref="VacancyPermissionCatalog"/>).</summary>
	public sealed class VacancyAccess
	{
		public bool Enabled { get; set; }

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Manage Vacancies (department admins always).</summary>
		public bool CanManage { get; set; }

		/// <summary>The permission is locked to the holder's group: they work their own groups' vacancies only.</summary>
		public bool LockedToGroup { get; set; }

		/// <summary>The member's own group and the groups they administer.</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		/// <summary>Department-wide work (the delivery policy, the whole offer log, vacancies with no group): admins or unlocked holders.</summary>
		public bool CanManageDepartment => Enabled && (IsDepartmentAdmin || (CanManage && !LockedToGroup));

		/// <summary>Any vacancy work at all (the Callbacks pages beyond My offers).</summary>
		public bool CanManageAny => Enabled && (IsDepartmentAdmin || CanManage);

		/// <summary>
		/// A vacancy whose seat belongs to <paramref name="groupIds"/> (its group, else its shift's groups): department-wide managers, or locked
		/// holders when one of the groups is theirs.
		/// </summary>
		public bool CanManageGroups(IEnumerable<int> groupIds)
		{
			if (!Enabled)
				return false;
			if (CanManageDepartment)
				return true;
			if (!CanManage)
				return false;
			foreach (var id in groupIds ?? Array.Empty<int>())
				if (GroupIds.Contains(id))
					return true;
			return false;
		}
	}

	/// <summary>A vacancy opened by hand. A shift day sets the window, the shift and (with a position) the role and group.</summary>
	public sealed class VacancyOpenInput
	{
		public int DepartmentId { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public int? DepartmentGroupId { get; set; }

		/// <summary>Without a shift day: the window (UTC). With one: a part of the day (null: the whole day).</summary>
		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary><see cref="VacancyCauses"/>.</summary>
		public int Cause { get; set; } = (int)VacancyCauses.Understaffed;

		/// <summary>The member whose seat it is (left out of the callback), when there is one.</summary>
		public string ReplacesUserId { get; set; }
	}

	/// <summary>Campaign settings; null takes the delivery policy's value.</summary>
	public sealed class CampaignOptions
	{
		/// <summary><see cref="OutreachChannels"/> flags (narrowed by the policy; push is always kept).</summary>
		public int? Channels { get; set; }

		public int? WaveSize { get; set; }

		public int? WaveMinutes { get; set; }

		public int? OfferMinutes { get; set; }

		public bool? RespectQuietHours { get; set; }

		public int? SmsCap { get; set; }

		public int? VoiceCap { get; set; }
	}

	/// <summary>One member considered for a campaign.</summary>
	public sealed class CampaignCandidate
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>1-based place in the offer order (0 for a skip).</summary>
		public int ListPosition { get; set; }

		/// <summary>1-based wave (0 for a skip).</summary>
		public int Wave { get; set; }

		public VacancySkipReasons SkipReason { get; set; }

		/// <summary><see cref="OutreachChannels"/> the member can be reached on.</summary>
		public int ReachableChannels { get; set; }

		/// <summary><see cref="OutreachChannels"/> the campaign would use for the member (reachable ∩ campaign).</summary>
		public int Channels { get; set; }

		/// <summary>Said they are available for the whole window (offered first).</summary>
		public bool AvailableWholeWindow { get; set; }

		/// <summary>In the vacancy's own group (offered after the available members).</summary>
		public bool InVacancyGroup { get; set; }

		/// <summary>A labor rule warns (offered anyway).</summary>
		public bool LaborWarning { get; set; }

		public bool IsSkipped => SkipReason != VacancySkipReasons.None;

		/// <summary>Workforce Pro SM6 ranked campaigns: the ranking list the member was taken from.</summary>
		public int? CallbackListId { get; set; }

		/// <summary>Workforce Pro SM6 ranked campaigns: the member's 1-based place on that list.</summary>
		public int? ListRank { get; set; }

		/// <summary>Workforce Pro SM6 forced hire: passed over by a manager's override (not a skip).</summary>
		public bool Bypassed { get; set; }
	}

	/// <summary>What starting a campaign would do: who is offered in which wave, who is skipped and why, and the SMS and voice counts against the caps.</summary>
	public sealed class CampaignPreview
	{
		public int StaffingVacancyId { get; set; }

		public int Channels { get; set; }

		public int WaveSize { get; set; }

		public int WaveMinutes { get; set; }

		public int OfferMinutes { get; set; }

		public bool RespectQuietHours { get; set; }

		public int Waves { get; set; }

		public DateTime FirstWaveOnUtc { get; set; }

		public DateTime? LastWaveOnUtc { get; set; }

		/// <summary>The members offered, in order.</summary>
		public List<CampaignCandidate> Candidates { get; set; } = new List<CampaignCandidate>();

		/// <summary>The members left out, with the reason.</summary>
		public List<CampaignCandidate> Skipped { get; set; } = new List<CampaignCandidate>();

		public int EstimatedPushes { get; set; }

		/// <summary>SMS if every candidate is sent to (counts, not money: D2 bills at the existing rates).</summary>
		public int EstimatedSms { get; set; }

		public int EstimatedVoice { get; set; }

		public int EstimatedEmails { get; set; }

		/// <summary>The campaign's caps (0: none).</summary>
		public int SmsCap { get; set; }

		public int VoiceCap { get; set; }

		/// <summary>Left this month (null: no monthly cap).</summary>
		public int? MonthlySmsRemaining { get; set; }

		public int? MonthlyVoiceRemaining { get; set; }

		/// <summary>Department-local quiet hours now (SMS and voice wait when the campaign respects them).</summary>
		public bool QuietNow { get; set; }

		/// <summary>The estimate goes past a cap: later SMS (voice) sends drop to push and email.</summary>
		public bool SmsCapped => VacancyCampaignRules.Exceeds(EstimatedSms, SmsCap, MonthlySmsRemaining);

		public bool VoiceCapped => VacancyCampaignRules.Exceeds(EstimatedVoice, VoiceCap, MonthlyVoiceRemaining);
	}

	/// <summary>The vacancy list filter (null: any).</summary>
	public sealed class VacancyFilter
	{
		/// <summary><see cref="VacancyStatuses"/>.</summary>
		public int? Status { get; set; }

		public int? GroupId { get; set; }

		/// <summary><see cref="VacancyCauses"/>.</summary>
		public int? Cause { get; set; }

		/// <summary>Vacancies overlapping [FromUtc, ToUtc] (defaults: 7 days back, 60 days ahead).</summary>
		public DateTime? FromUtc { get; set; }

		public DateTime? ToUtc { get; set; }
	}

	/// <summary>The Callbacks overview tiles.</summary>
	public sealed class VacancyCounts
	{
		public int Open { get; set; }

		public int Offering { get; set; }

		/// <summary>Filled in the last 30 days.</summary>
		public int Filled30Days { get; set; }

		/// <summary>Expired unfilled in the last 30 days.</summary>
		public int Unfilled30Days { get; set; }
	}

	/// <summary>A department's offer log chain as last verified (or verified now).</summary>
	public sealed class VacancyChainStatus
	{
		public int DepartmentId { get; set; }

		/// <summary>A verify ran (now or by the weekly worker).</summary>
		public bool Verified { get; set; }

		public bool IsBroken { get; set; }

		/// <summary>The first sequence that failed (a verify run now only).</summary>
		public long? BrokenAtSequence { get; set; }

		/// <summary>The last verified sequence and its hash.</summary>
		public long Sequence { get; set; }

		public string Hash { get; set; }

		public DateTime? VerifiedOn { get; set; }

		/// <summary>Rows read by a verify run now.</summary>
		public int RowsChecked { get; set; }
	}

	/// <summary>One vacancy with its campaigns, offers and offer log.</summary>
	public sealed class VacancyDetail
	{
		public StaffingVacancy Vacancy { get; set; }

		public List<VacancyCampaign> Campaigns { get; set; } = new List<VacancyCampaign>();

		public List<VacancyOffer> Offers { get; set; } = new List<VacancyOffer>();

		/// <summary>The vacancy's offer log rows, in sequence order.</summary>
		public List<VacancyOfferEvent> Log { get; set; } = new List<VacancyOfferEvent>();

		/// <summary>Log rows whose stored hash does not match their content (each row is checked on its own).</summary>
		public List<long> TamperedSequences { get; set; } = new List<long>();

		/// <summary>The department chain as the weekly verify last left it.</summary>
		public VacancyChainStatus Chain { get; set; }

		public bool CanManage { get; set; }

		public VacancyCampaign RunningCampaign => Campaigns.FirstOrDefault(c => c.IsRunning);
	}

	/// <summary>A member's open offer with its vacancy.</summary>
	public sealed class MyVacancyOffer
	{
		public VacancyOffer Offer { get; set; }

		public StaffingVacancy Vacancy { get; set; }

		/// <summary>The offer's campaign (mode, batch key, posting close); null when it could not be read.</summary>
		public VacancyCampaign Campaign { get; set; }
	}

	/// <summary>Callback metrics over the last <see cref="Days"/> days (vacancies opened in the period).</summary>
	public sealed class VacancyMetrics
	{
		public int Days { get; set; }

		public int Opened { get; set; }

		public int Filled { get; set; }

		public int FilledByOffer { get; set; }

		public int FilledManually { get; set; }

		public int Expired { get; set; }

		public int Cancelled { get; set; }

		public int StillOpen { get; set; }

		/// <summary>Filled ÷ (filled + expired); null when none closed.</summary>
		public decimal? FillRate { get; set; }

		/// <summary>Hours from opened to filled.</summary>
		public double? AverageHoursToFill { get; set; }

		public double? MedianHoursToFill { get; set; }

		/// <summary>Offers sent per vacancy filled by offer.</summary>
		public decimal? OffersPerFill { get; set; }

		public int OffersSent { get; set; }

		public int Accepted { get; set; }

		public int Declined { get; set; }

		public int NoAnswer { get; set; }

		/// <summary>Answers (accept, decline, too late) by <see cref="OutreachResponseChannels"/> value.</summary>
		public Dictionary<int, int> AnswersByChannel { get; set; } = new Dictionary<int, int>();
	}

	/// <summary>The verdict of one full offer log verify against the department's checkpoint.</summary>
	public sealed class VacancyChainVerdict
	{
		public bool IsBroken => BrokenAtSequence.HasValue;

		public long? BrokenAtSequence { get; set; }

		public long TailSequence { get; set; }

		public string TailHash { get; set; }

		public int RowsChecked { get; set; }
	}

	/// <summary>Pure rules of SM5 callbacks, shared by the service and its tests.</summary>
	public static class VacancyCampaignRules
	{
		/// <summary>Longest vacancy window (a deployment or event can run long; a shift seat is a day).</summary>
		public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(14);

		/// <summary>How far ahead time-off vacancies open (seats the member holds in the next 14 days).</summary>
		public static readonly TimeSpan TimeOffLookAhead = TimeSpan.FromDays(14);

		/// <summary>How far ahead analyzer vacancies open (open coverage alerts in the next 7 days).</summary>
		public const int AnalyzerDaysAhead = 7;

		/// <summary>The offer log is verified once a week per department.</summary>
		public static readonly TimeSpan VerifyEvery = TimeSpan.FromDays(7);

		/// <summary>Rows read per verify page.</summary>
		public const int VerifyPageSize = 1000;

		/// <summary>A fresh 32-character lowercase hex token (128 random bits): the push code, voice handle and link of one offer.</summary>
		public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(VacancyOffer.TokenLength / 2)).ToLowerInvariant();

		/// <summary>The wave of the <paramref name="index"/>-th (0-based) candidate: everyone in wave 1 when the size is 0.</summary>
		public static int WaveFor(int index, int waveSize) => waveSize <= 0 ? 1 : index / waveSize + 1;

		/// <summary>
		/// The free order (not ranked): members who said they are available for the whole window first, then the vacancy's own group, then by
		/// name, then by user id (deterministic).
		/// </summary>
		public static List<CampaignCandidate> Order(IEnumerable<CampaignCandidate> candidates) =>
			(candidates ?? Enumerable.Empty<CampaignCandidate>()).Where(c => c != null)
				.OrderByDescending(c => c.AvailableWholeWindow)
				.ThenByDescending(c => c.InVacancyGroup)
				.ThenBy(c => (c.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
				.ThenBy(c => c.UserId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
				.ToList();

		/// <summary>Numbers the offered candidates (list position and wave) in order; skipped ones get 0.</summary>
		public static void Number(IList<CampaignCandidate> ordered, int waveSize)
		{
			var index = 0;
			foreach (var candidate in ordered)
			{
				if (candidate.IsSkipped)
				{
					candidate.ListPosition = 0;
					candidate.Wave = 0;
					continue;
				}
				candidate.ListPosition = index + 1;
				candidate.Wave = WaveFor(index, waveSize);
				index++;
			}
		}

		/// <summary>Remaining under a cap (0 = no cap → null).</summary>
		public static int? Remaining(int cap, int used) => cap <= 0 ? (int?)null : Math.Max(0, cap - used);

		/// <summary>The smaller of two optional remainders (null: unlimited).</summary>
		public static int? Least(int? a, int? b) => !a.HasValue ? b : !b.HasValue ? a : Math.Min(a.Value, b.Value);

		/// <summary>True when <paramref name="estimate"/> goes past the campaign cap or the month's remainder.</summary>
		public static bool Exceeds(int estimate, int cap, int? monthlyRemaining) =>
			(cap > 0 && estimate > cap) || (monthlyRemaining.HasValue && estimate > monthlyRemaining.Value);

		/// <summary>
		/// The channels one send may use now: the planned channels less SMS (voice) once its remainder is 0 and less both during quiet hours.
		/// Push and email always go.
		/// </summary>
		public static int ChannelsNow(int planned, int? smsLeft, int? voiceLeft, bool quiet)
		{
			var channels = (OutreachChannels)planned;
			if (quiet || (smsLeft.HasValue && smsLeft.Value <= 0))
				channels &= ~OutreachChannels.Sms;
			if (quiet || (voiceLeft.HasValue && voiceLeft.Value <= 0))
				channels &= ~OutreachChannels.Voice;
			return (int)channels;
		}

		/// <summary>The planned channels the caps alone leave (quiet hours ignored): 0 means the caps took every channel.</summary>
		public static int ChannelsUnderCaps(int planned, int? smsLeft, int? voiceLeft) => ChannelsNow(planned, smsLeft, voiceLeft, false);

		/// <summary>When an offer sent at <paramref name="nowUtc"/> stops being open: after the offer minutes, never after the seat starts.</summary>
		public static DateTime OfferExpiry(DateTime nowUtc, int offerMinutes, DateTime vacancyStartsOnUtc)
		{
			var expiry = nowUtc.AddMinutes(Math.Max(1, offerMinutes));
			return vacancyStartsOnUtc > nowUtc && vacancyStartsOnUtc < expiry ? vacancyStartsOnUtc : expiry;
		}

		/// <summary>The next wave's time after sending <paramref name="wave"/> of <paramref name="lastWave"/>, or null when it was the last.</summary>
		public static DateTime? NextWaveOn(int wave, int lastWave, DateTime nowUtc, int waveMinutes) =>
			wave >= lastWave ? (DateTime?)null : nowUtc.AddMinutes(Math.Max(1, waveMinutes));

		/// <summary>Counts per channel if every offered candidate is sent to on their planned channels.</summary>
		public static (int Pushes, int Sms, int Voice, int Emails) Estimate(IEnumerable<CampaignCandidate> offered)
		{
			int pushes = 0, sms = 0, voice = 0, emails = 0;
			foreach (var c in (offered ?? Enumerable.Empty<CampaignCandidate>()).Where(c => c != null && !c.IsSkipped))
			{
				var channels = (OutreachChannels)c.Channels;
				if (channels.HasFlag(OutreachChannels.Push)) pushes++;
				if (channels.HasFlag(OutreachChannels.Sms)) sms++;
				if (channels.HasFlag(OutreachChannels.Voice)) voice++;
				if (channels.HasFlag(OutreachChannels.Email)) emails++;
			}
			return (pushes, sms, voice, emails);
		}

		/// <summary>
		/// Verifies the offer log pages read in sequence order against the department's checkpoint: a page that fails
		/// <see cref="VacancyOfferChain.VerifySegment"/>, a row at the checkpoint's sequence with another hash, or a chain shorter than the
		/// checkpoint is a break.
		/// </summary>
		public static VacancyChainVerdict Verify(int departmentId, IEnumerable<IReadOnlyList<VacancyOfferEvent>> pages, VacancyOfferChainCheckpoint checkpoint)
		{
			var verdict = StartVerify();
			foreach (var page in pages ?? Enumerable.Empty<IReadOnlyList<VacancyOfferEvent>>())
				if (page == null || page.Count == 0 || !VerifyPage(departmentId, page, checkpoint, verdict))
					break;
			return FinishVerify(verdict, checkpoint);
		}

		/// <summary>A verdict before the first page: the chain starts at the genesis hash.</summary>
		public static VacancyChainVerdict StartVerify() => new VacancyChainVerdict { TailSequence = 0, TailHash = VacancyOfferChain.Genesis };

		/// <summary>Checks the next page (sequence order) into <paramref name="verdict"/>; false once a break is found (stop reading).</summary>
		public static bool VerifyPage(int departmentId, IReadOnlyList<VacancyOfferEvent> page, VacancyOfferChainCheckpoint checkpoint, VacancyChainVerdict verdict)
		{
			if (verdict == null || verdict.IsBroken)
				return false;
			if (page == null || page.Count == 0)
				return true;
			if (checkpoint != null && checkpoint.Sequence > 0)
			{
				var atMark = page.FirstOrDefault(r => r != null && r.Sequence == checkpoint.Sequence);
				if (atMark != null && !string.Equals(atMark.Hash, checkpoint.Hash, StringComparison.Ordinal))
				{
					verdict.BrokenAtSequence = checkpoint.Sequence;
					return false;
				}
			}
			var bad = VacancyOfferChain.VerifySegment(page, departmentId, verdict.TailSequence, verdict.TailHash, out var tailSequence, out var tailHash);
			verdict.RowsChecked += page.Count;
			if (bad.HasValue)
			{
				verdict.BrokenAtSequence = bad.Value;
				return false;
			}
			verdict.TailSequence = tailSequence;
			verdict.TailHash = tailHash;
			return true;
		}

		/// <summary>After the last page: a chain shorter than the checkpoint (rows removed from its end) is a break.</summary>
		public static VacancyChainVerdict FinishVerify(VacancyChainVerdict verdict, VacancyOfferChainCheckpoint checkpoint)
		{
			if (verdict != null && !verdict.IsBroken && checkpoint != null && checkpoint.Sequence > 0 && verdict.TailSequence < checkpoint.Sequence)
				verdict.BrokenAtSequence = verdict.TailSequence + 1;
			return verdict;
		}

		/// <summary>The dedupe key of a time-off vacancy: one per request, shift day, group and position.</summary>
		public static string TimeOffKey(int timeOffRequestId, int shiftDayId, int? groupId, int? positionId) =>
			string.Format(CultureInfo.InvariantCulture, "TO:{0}:{1}:{2}:{3}", timeOffRequestId, shiftDayId, groupId ?? 0, positionId ?? 0);

		/// <summary>The dedupe key of the <paramref name="index"/>-th vacancy opened for an analyzer alert (a reopened alert takes the next index).</summary>
		public static string AnalyzerKey(int shiftCoverageAlertId, int index) =>
			string.Format(CultureInfo.InvariantCulture, "AN:{0}:{1}", shiftCoverageAlertId, index);

		/// <summary>The index of an analyzer dedupe key, or 0.</summary>
		public static int AnalyzerKeyIndex(string dedupeKey)
		{
			var parts = (dedupeKey ?? string.Empty).Split(':');
			return parts.Length == 3 && parts[0] == "AN" && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : 0;
		}

		/// <summary>
		/// How many more vacancies an open analyzer alert needs: its shortfall less the vacancies already working on it (open ones, fills the
		/// analyzer has not seen yet, and ones a person cancelled since the system last closed the alert's vacancies).
		/// </summary>
		public static int AnalyzerNeed(int shortfall, DateTime alertLastSeenOnUtc, IEnumerable<StaffingVacancy> forAlert)
		{
			var rows = (forAlert ?? Enumerable.Empty<StaffingVacancy>()).Where(v => v != null).ToList();
			var epoch = rows.Where(v => v.Status == (int)VacancyStatuses.Cancelled && string.IsNullOrWhiteSpace(v.UpdatedByUserId))
				.Select(v => v.UpdatedOn ?? v.CreatedOn).DefaultIfEmpty(DateTime.MinValue).Max();
			var handled = rows.Count(v => v.IsOpen ||
				(v.Status == (int)VacancyStatuses.Filled && v.FilledOn.HasValue && v.FilledOn.Value > alertLastSeenOnUtc) ||
				(v.Status == (int)VacancyStatuses.Cancelled && !string.IsNullOrWhiteSpace(v.UpdatedByUserId) && (v.UpdatedOn ?? v.CreatedOn) > epoch));
			return Math.Max(0, shortfall - handled);
		}
	}
}
