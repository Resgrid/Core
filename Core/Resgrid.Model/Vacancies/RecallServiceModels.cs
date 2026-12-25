using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	// Shifts SM5 recall service shapes (shifts plan §4.10, SM5, VS26, VS28, VS45): what the web pages and the v4 API ask IRecallService for and
	// what it answers. Codes, counts and ids only; the recall's own message and report-to are the sender's operational text.

	/// <summary>Why a recall action was refused.</summary>
	public enum RecallErrors
	{
		None = 0,
		/// <summary>The Shifts module or the Shifts.Recall flag is off.</summary>
		Disabled = 1,
		/// <summary>The actor does not hold Start Recall (151) and is not a department admin.</summary>
		NotAllowed = 2,
		NotFound = 3,
		/// <summary>A message is required and at most <see cref="Recall.MaxMessageLength"/> characters.</summary>
		InvalidMessage = 4,
		InvalidReportTo = 5,
		InvalidGroup = 6,
		InvalidRoles = 7,
		/// <summary>The needed count is 1 to <see cref="RecallLimits.MaxNeeded"/> (or empty).</summary>
		InvalidNeeded = 8,
		/// <summary>Closes in is 1 minute to <see cref="RecallLimits.MaxClosesInMinutes"/> (or empty).</summary>
		InvalidCloses = 9,
		/// <summary>Nobody matched the group, roles and duty filters.</summary>
		NoRecipients = 10,
		/// <summary>The deployment is not in the department (or was deleted).</summary>
		DeploymentNotFound = 11,
		/// <summary>The deployment is completed or cancelled.</summary>
		DeploymentClosed = 12,
		/// <summary>The recall was already closed.</summary>
		AlreadyClosed = 13,
		/// <summary>An ETA is 0 to <see cref="RecallResponse.MaxEtaMinutes"/> minutes and only with Coming.</summary>
		InvalidEta = 14,
		/// <summary>The department passed its abuse cap on recalls or messages (AbuseProtectionConfig).</summary>
		TooMany = 15
	}

	public static class RecallLimits
	{
		public const int MaxNeeded = 10000;

		/// <summary>Seven days.</summary>
		public const int MaxClosesInMinutes = 7 * 24 * 60;

		/// <summary>Most role filters one recall may carry.</summary>
		public const int MaxRoles = 50;

		/// <summary>How far ahead a deployed member's home seats are backfilled and an open-ended hold's leave period reaches.</summary>
		public const int BackfillDaysAhead = 14;

		/// <summary>How often the worker's every-minute pass syncs deployment holds.</summary>
		public static readonly TimeSpan HoldSyncInterval = TimeSpan.FromMinutes(15);

		/// <summary>
		/// A send claimed this long ago that never recorded an outcome (nothing delivered, no answer) may be claimed again: the sender
		/// stopped between the claim and the delivery record. The member may then be paged twice; a recall prefers a repeated page to one
		/// never sent. A send that finished (something delivered, Bounced, or answered) is never sent again.
		/// </summary>
		public static readonly TimeSpan SendClaimLease = TimeSpan.FromMinutes(10);
	}

	/// <summary>Who is acting, for the audit row (§12.3 rule 2).</summary>
	public sealed class RecallActor
	{
		public string UserId { get; set; }

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }
	}

	/// <summary>What the caller may do with recalls.</summary>
	public sealed class RecallAccess
	{
		/// <summary>The Shifts module and the Shifts.Recall flag are on.</summary>
		public bool Enabled { get; set; }

		/// <summary>An active member of the department.</summary>
		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Start Recall (151) or is a department admin: starts and closes recalls and polls, sees every console and the holds.</summary>
		public bool CanStart { get; set; }
	}

	/// <summary>An emergency recall or a deployment poll to start.</summary>
	public sealed class StartRecallRequest
	{
		public int DepartmentId { get; set; }

		/// <summary>The operational text recipients read (like a dispatch nature), at most <see cref="Recall.MaxMessageLength"/>.</summary>
		public string Message { get; set; }

		/// <summary>Where to report (station or staging area), at most <see cref="Recall.MaxReportToLength"/>.</summary>
		public string ReportTo { get; set; }

		/// <summary>Only members of this group (and its child groups); null: the department.</summary>
		public int? DepartmentGroupId { get; set; }

		/// <summary>Only members holding any of these personnel roles; empty: any.</summary>
		public List<int> RoleIds { get; set; } = new List<int>();

		public int? NeededCount { get; set; }

		/// <summary><see cref="OutreachChannels"/> requested; the delivery policy narrows them (push always goes).</summary>
		public int Channels { get; set; } = (int)OutreachChannels.Push;

		/// <summary>Also page members on duty now (default off: off-duty only).</summary>
		public bool IncludeOnDuty { get; set; }

		/// <summary>Answers close this many minutes after the start; null: open until closed by hand.</summary>
		public int? ClosesInMinutes { get; set; }

		/// <summary>The call that prompted an emergency recall.</summary>
		public int? CallId { get; set; }

		/// <summary>The deployment a poll asks about (required for a poll).</summary>
		public string DeploymentId { get; set; }
	}

	/// <summary>The result of starting or closing a recall.</summary>
	public sealed class RecallOutcome
	{
		public RecallErrors Error { get; set; }

		public Recall Recall { get; set; }

		public int Recipients { get; set; }

		/// <summary>Responses sent while the request ran (the worker sends the rest within a minute).</summary>
		public int Sent { get; set; }

		public bool Success => Error == RecallErrors.None;

		public static RecallOutcome Fail(RecallErrors error) => new RecallOutcome { Error = error };
	}

	/// <summary>A recall's headcount (the console tiles).</summary>
	public sealed class RecallHeadcount
	{
		public int Recipients { get; set; }

		public int Coming { get; set; }

		public int Cant { get; set; }

		/// <summary>No answer yet while the recall is open.</summary>
		public int Pending { get; set; }

		/// <summary>Closed without an answer.</summary>
		public int NoAnswer { get; set; }

		/// <summary>Nothing could be delivered.</summary>
		public int Bounced { get; set; }

		/// <summary>Not sent yet (the start is still sending, or the worker will).</summary>
		public int Unsent { get; set; }

		public int? Needed { get; set; }

		/// <summary>Coming short of Needed (0 when met or no target).</summary>
		public int Short => Needed.HasValue ? Math.Max(0, Needed.Value - Coming) : 0;

		public static RecallHeadcount From(IEnumerable<RecallResponse> responses, int? needed)
		{
			var rows = (responses ?? Enumerable.Empty<RecallResponse>()).Where(r => r != null).ToList();
			return new RecallHeadcount
			{
				Recipients = rows.Count,
				Coming = rows.Count(r => r.Answer == (int)RecallAnswers.Coming),
				Cant = rows.Count(r => r.Answer == (int)RecallAnswers.Cant),
				Pending = rows.Count(r => r.Answer == (int)RecallAnswers.Pending),
				NoAnswer = rows.Count(r => r.Answer == (int)RecallAnswers.NoAnswer),
				Bounced = rows.Count(r => r.Answer == (int)RecallAnswers.Bounced),
				Unsent = rows.Count(r => !r.SentOn.HasValue),
				Needed = needed
			};
		}
	}

	/// <summary>Everything the recall console shows: the recall, its headcount and every recipient's answer.</summary>
	public sealed class RecallConsole
	{
		public Recall Recall { get; set; }

		public RecallHeadcount Headcount { get; set; }

		public List<RecallResponse> Responses { get; set; } = new List<RecallResponse>();

		/// <summary>A deployment poll's deployment name (null for an emergency recall or a deployment since deleted).</summary>
		public string DeploymentName { get; set; }

		/// <summary>A deployment poll: members already on the deployment's roster (no need to add them).</summary>
		public HashSet<string> OnDeploymentUserIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		/// <summary>The group the recall targeted (null: the department).</summary>
		public string GroupName { get; set; }

		/// <summary>The roles it targeted.</summary>
		public List<string> RoleNames { get; set; } = new List<string>();
	}

	/// <summary>A member's own response on an open recall, with the recall's facts (My recalls, the Respond page).</summary>
	public sealed class MemberRecall
	{
		public Recall Recall { get; set; }

		public RecallResponse Response { get; set; }
	}

	/// <summary>One deployment hold with its deployment and the backfill vacancies it opened (the Holds page).</summary>
	public sealed class DeploymentHoldRow
	{
		public ShiftDeploymentHold Hold { get; set; }

		/// <summary>Null when the deployment was deleted.</summary>
		public string DeploymentName { get; set; }

		/// <summary><see cref="Resgrid.Model.Invoicing.DeploymentStatuses"/>, null when deleted.</summary>
		public int? DeploymentStatus { get; set; }

		public List<StaffingVacancy> Vacancies { get; set; } = new List<StaffingVacancy>();
	}

	/// <summary>Pure rules of the recall service, public so the web pages and tests share them.</summary>
	public static class RecallRules
	{
		/// <summary>The role ids stored on a recall ("3,7"), parsed; bad entries are dropped.</summary>
		public static List<int> ParseRoleIds(string roleIds) =>
			(roleIds ?? string.Empty).Split(',').Select(x => int.TryParse(x.Trim(), out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();

		public static string FormatRoleIds(IEnumerable<int> roleIds) =>
			string.Join(",", (roleIds ?? Enumerable.Empty<int>()).Where(id => id > 0).Distinct().OrderBy(id => id));

		/// <summary>
		/// The channels a recall uses. An emergency recall takes every channel the policy allows, at any hour and past the caps (life safety;
		/// its SMS and voice still count toward the month). A deployment poll honours quiet hours and the caps: SMS and voice are withheld in
		/// quiet hours or once the poll's or the month's SMS (voice) are used up; push always goes.
		/// </summary>
		public static int ChannelsFor(RecallKinds kind, int requested, VacancyDeliveryPolicy policy, bool quietNow, int? smsRemaining, int? voiceRemaining)
		{
			var allowed = (OutreachChannels)(policy ?? new VacancyDeliveryPolicy()).AllowedChannels(requested);
			if (kind == RecallKinds.Emergency)
				return (int)allowed;
			if (quietNow)
				allowed &= ~(OutreachChannels.Sms | OutreachChannels.Voice);
			if (smsRemaining.HasValue && smsRemaining.Value <= 0)
				allowed &= ~OutreachChannels.Sms;
			if (voiceRemaining.HasValue && voiceRemaining.Value <= 0)
				allowed &= ~OutreachChannels.Voice;
			return (int)allowed;
		}

		/// <summary>The smaller of two optional limits (null: no limit).</summary>
		public static int? Min(int? a, int? b) => a.HasValue && b.HasValue ? Math.Min(a.Value, b.Value) : a ?? b;

		/// <summary>
		/// A hold's window from its deployment and roster row: from the later of the deployment start and the member's add, to the earlier of
		/// the deployment end and the member's removal (open-ended when neither is set).
		/// </summary>
		public static (DateTime StartsOnUtc, DateTime? EndsOnUtc) HoldWindow(DateTime? deploymentStartOn, DateTime? deploymentEndOn, DateTime addedOn, DateTime? removedOn)
		{
			var start = deploymentStartOn.HasValue && deploymentStartOn.Value > addedOn ? deploymentStartOn.Value : addedOn;
			DateTime? end = deploymentEndOn.HasValue && removedOn.HasValue
				? (deploymentEndOn.Value < removedOn.Value ? deploymentEndOn.Value : removedOn.Value)
				: deploymentEndOn ?? removedOn;
			return (DateTime.SpecifyKind(start, DateTimeKind.Utc), end.HasValue ? DateTime.SpecifyKind(end.Value, DateTimeKind.Utc) : (DateTime?)null);
		}

		/// <summary>The backfill vacancy's dedupe key: one per hold, shift day, position and role.</summary>
		public static string BackfillDedupeKey(int holdId, int shiftDayId, int? positionId, int? roleId) =>
			"Deployment:" + holdId + ":" + shiftDayId + ":" + (positionId ?? 0) + ":" + (roleId ?? 0);

		/// <summary>A new response token: 32 lowercase hex characters from a cryptographic generator.</summary>
		public static string NewToken()
		{
			var bytes = new byte[RecallResponse.TokenLength / 2];
			System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
			return Convert.ToHexString(bytes).ToLowerInvariant();
		}
	}
}
