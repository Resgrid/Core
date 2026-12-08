using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NodaTime;
using Newtonsoft.Json;
using Resgrid.Model.Helpers;
using TimeZoneConverter;

namespace Resgrid.Model.DepartmentTasks
{
	// Workforce Pro SM12 Shift log and handover (shifts-scheduling-modernization-plan.md §11.6, D31, D33, D34, D37). A shift log is a Records
	// record on the add-on definition "Shift log" (template pack.workforce.shift-log); these tables only anchor it to the shift calendar:
	// ShiftLogAnchors say when logs open, ShiftLogLinks tie one record to one anchor window and carry the handover state. Every column here
	// is operational (ids, states, times, the crew's member ids); the entry text and the handover summary are Records fields with
	// ProtectionRequired under the Records catalog (§12.5). Values are stored as ints; never renumber.

	/// <summary>What opens a department's shift logs (D37). Crew (2026-12-07, after SM3) opens one log per tour of an SM3 crew: the shift days of
	/// every shift the crew label is bound to, for the anchor's group.</summary>
	public enum ShiftLogAnchorKinds { ShiftGroup = 1, DailyGroup = 2, Crew = 3 }

	/// <summary>Where one log stands (derived from its link and record; never stored).</summary>
	public enum ShiftLogStates { Open = 1, HandoverSigned = 2, HandoverAcknowledged = 3, Finalized = 4 }

	/// <summary>
	/// One anchor (D37): ShiftGroup opens one log per shift day of <see cref="ShiftId"/> for the shift group <see cref="GroupId"/> at the day's
	/// start (ShiftTimeWindow.GetWindow); DailyGroup opens one log per day for <see cref="GroupId"/> at <see cref="DailyStartMinute"/> in
	/// <see cref="TimeZoneId"/>, running to the next day's start (23 or 25 elapsed hours across DST). <see cref="OpensFromUtc"/> is when the
	/// anchor was created or last switched on: no window that started before it is ever opened (no backfill, REQ-G2-07). Crew opens one log per
	/// shift day of each shift the SM3 crew label <see cref="Crew"/> is bound to (read at each sweep, so a rebinding moves the logs with the crew),
	/// for the group <see cref="GroupId"/>: the crew is that day's on-duty roster in the group.
	/// </summary>
	public sealed class ShiftLogAnchor : WorkforceRow
	{
		public int Kind { get; set; }
		public int? ShiftId { get; set; }
		public int GroupId { get; set; }
		/// <summary>Crew: the SM3 crew label (ShiftRotations.Crew).</summary>
		public string Crew { get; set; }
		/// <summary>DailyGroup: minutes after local midnight the log opens (0-1439).</summary>
		public int? DailyStartMinute { get; set; }
		/// <summary>The zone the anchor's local times are read in (the department's zone when it was saved).</summary>
		public string TimeZoneId { get; set; }
		public bool IsActive { get; set; } = true;
		public DateTime OpensFromUtc { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// One log: the Records record <see cref="RecordId"/> for one window of one anchor (unique on DepartmentId, AnchorId, WindowStartUtc, so a
	/// re-run or a concurrent sweep opens nothing twice), the crew used (<see cref="RosterUserIdsJson"/>, the roster at open, shown as-is
	/// while SF-02/SF-05 affect rosters), the handover (the outgoing L1 sign-off and the incoming acknowledgement) and the supervisor review
	/// of the finalized log (§11.5 "My reviews", §11.6).
	/// </summary>
	public sealed class ShiftLogLink : WorkforceRow
	{
		public string RecordId { get; set; }
		public string AnchorId { get; set; }
		public int? ShiftId { get; set; }
		public int? ShiftDayId { get; set; }
		public int GroupId { get; set; }
		public DateTime WindowStartUtc { get; set; }
		public DateTime WindowEndUtc { get; set; }
		public string HandoverSignedByUserId { get; set; }
		public DateTime? HandoverSignedOn { get; set; }
		public int? HandoverSignatureId { get; set; }
		public string AcknowledgedByUserId { get; set; }
		public DateTime? AcknowledgedOn { get; set; }
		public DateTime? FinalizedOn { get; set; }
		public string FinalizedByUserId { get; set; }
		/// <summary>The seated manager who marked the finalized log reviewed (never its signer or finalizer), and when; a reopen clears both.</summary>
		public string ReviewedByUserId { get; set; }
		public DateTime? ReviewedOn { get; set; }
		/// <summary>JSON array of the crew's user ids at open (operational).</summary>
		public string RosterUserIdsJson { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;

		[System.ComponentModel.DataAnnotations.Schema.NotMapped, JsonIgnore]
		public List<string> RosterUserIds => ShiftLogRules.ReadIds(RosterUserIdsJson);
	}

	// ---------------------------------------------------------------- digest (references and counts only, §11.2 item 3)

	/// <summary>The kinds of computed (ActivityDigest) fields on the Shift log definition, carried in the field's ReferenceType.</summary>
	public static class ShiftLogDigestKinds
	{
		public const string Activity = "shift-log.activity";
		public const string OpenTasks = "shift-log.open-tasks";
		public const string HandoverSignoff = "shift-log.handover-signoff";
		public const string HandoverAcknowledgement = "shift-log.handover-ack";
		public const string Crew = "shift-log.crew";

		public static readonly IReadOnlyCollection<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Activity, OpenTasks, HandoverSignoff, HandoverAcknowledgement, Crew };
	}

	/// <summary>The sources a digest counts (a section of the activity digest each). Stable keys: they are stored in frozen logs.</summary>
	public static class ShiftLogDigestSources
	{
		public const string Calls = "calls";
		public const string UnitStatusChanges = "unit-status-changes";
		public const string UnitsOutOfService = "units-out-of-service";
		public const string ChecklistsDone = "checklists-done";
		public const string ChecklistsMissed = "checklists-missed";
		public const string TasksDone = "tasks-done";
		public const string TasksOverdue = "tasks-overdue";
		public const string TrainingSessions = "training-sessions";
		public const string InventoryUsage = "inventory-usage";
		public const string WorkOrdersOpened = "work-orders-opened";
		public const string WorkOrdersClosed = "work-orders-closed";
		/// <summary>Readiness Pro fire watches running in the window (the group's, or with no lead group, or with a crew member on watch).</summary>
		public const string FireWatches = "fire-watches";
		/// <summary>Readiness Pro impairments active in the window (the register is department-wide).</summary>
		public const string Impairments = "impairments";
		/// <summary>Open SM10 tasks of the crew carried over at handover (a link, not a copy).</summary>
		public const string TasksOpen = "tasks-open";
		public const string Crew = "crew";
		public const string HandoverSignoff = "handover-signoff";
		public const string HandoverAcknowledgement = "handover-ack";

		/// <summary>The activity digest's sources in display order.</summary>
		public static readonly IReadOnlyList<string> Activity = new[]
		{
			Calls, UnitStatusChanges, UnitsOutOfService, ChecklistsDone, ChecklistsMissed, TasksDone, TasksOverdue, TrainingSessions, InventoryUsage,
			WorkOrdersOpened, WorkOrdersClosed, FireWatches, Impairments
		};

		/// <summary>English labels for the record's own display text (snapshot, PDF); the web page localizes from the key.</summary>
		public static readonly IReadOnlyDictionary<string, string> EnglishLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			[Calls] = "Calls", [UnitStatusChanges] = "Unit status changes", [UnitsOutOfService] = "Units out of service", [ChecklistsDone] = "Checks done",
			[ChecklistsMissed] = "Checks missed", [TasksDone] = "Tasks done", [TasksOverdue] = "Tasks overdue", [TrainingSessions] = "Training sessions",
			[InventoryUsage] = "Inventory used", [WorkOrdersOpened] = "Work orders opened", [WorkOrdersClosed] = "Work orders closed",
			[FireWatches] = "Fire watches", [Impairments] = "Impairments",
			[TasksOpen] = "Open tasks carried over", [Crew] = "Crew", [HandoverSignoff] = "Outgoing sign-off", [HandoverAcknowledgement] = "Incoming acknowledgement"
		};
	}

	/// <summary>One referenced item: its id, the time it happened and, where it concerns a member, the member's id. Never module text.</summary>
	public sealed class ShiftLogDigestReference
	{
		public string Id { get; set; }
		/// <summary>The item the reference belongs to (the unit of a status change, the occurrence of a run); null when none.</summary>
		public string ParentId { get; set; }
		public DateTime? At { get; set; }
		public string UserId { get; set; }
	}

	/// <summary>One source's count and references (capped; <see cref="Count"/> is the true count). Unavailable: the source failed or was
	/// not readable when computed, so the log shows "unavailable" instead of failing.</summary>
	public sealed class ShiftLogDigestSource
	{
		public string Key { get; set; }
		public int Count { get; set; }
		public bool Unavailable { get; set; }
		public List<ShiftLogDigestReference> References { get; set; } = new List<ShiftLogDigestReference>();
	}

	/// <summary>The stored value of an ActivityDigest field: JSON of references and counts for the window, frozen at finalize.</summary>
	public sealed class ShiftLogDigest
	{
		public const int CurrentVersion = 1;
		public const int MaxReferencesPerSource = 200;

		public int Version { get; set; } = CurrentVersion;
		public string Kind { get; set; }
		public DateTime WindowStartUtc { get; set; }
		public DateTime WindowEndUtc { get; set; }
		public DateTime ComputedOn { get; set; }
		public List<ShiftLogDigestSource> Sources { get; set; } = new List<ShiftLogDigestSource>();

		public ShiftLogDigestSource Source(string key) => Sources?.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

		public int CountOf(string key) => Source(key)?.Count ?? 0;

		private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
		{
			NullValueHandling = NullValueHandling.Ignore, Formatting = Formatting.None, DateFormatString = "yyyy-MM-ddTHH:mm:ss.fffZ",
			DateTimeZoneHandling = DateTimeZoneHandling.Utc
		};

		/// <summary>The canonical stored form (sources in order, references in order): its SHA-256 is the digest's fingerprint.</summary>
		public static string Serialize(ShiftLogDigest digest) => digest == null ? null : JsonConvert.SerializeObject(digest, Settings);

		public static ShiftLogDigest Parse(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return null;
			try { return JsonConvert.DeserializeObject<ShiftLogDigest>(json, Settings); }
			catch (JsonException) { return null; }
		}

		public static string Fingerprint(string json) => string.IsNullOrEmpty(json) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();

		/// <summary>
		/// The record's display text for the field (detail page, snapshot, PDF): one line per source with its count, "unavailable" where the
		/// source could not be read, then the reference fingerprint, so a revision's checksum covers every reference without printing them.
		/// </summary>
		public static string Display(ShiftLogDigest digest, string fingerprint)
		{
			if (digest == null) return null;
			var lines = new List<string>();
			foreach (var source in digest.Sources ?? new List<ShiftLogDigestSource>())
			{
				var label = ShiftLogDigestSources.EnglishLabels.TryGetValue(source.Key ?? string.Empty, out var english) ? english : source.Key;
				lines.Add(label + ": " + (source.Unavailable ? "unavailable" : source.Count.ToString(CultureInfo.InvariantCulture)));
			}
			if (lines.Count == 0) lines.Add("None");
			if (!string.IsNullOrEmpty(fingerprint))
				lines.Add("References " + digest.Sources.Sum(s => s.References?.Count ?? 0).ToString(CultureInfo.InvariantCulture) + " · sha256 " + fingerprint.Substring(0, Math.Min(16, fingerprint.Length)));
			return string.Join("\n", lines);
		}
	}

	/// <summary>One digest line for a page: the source, the item's id, a label resolved live, when, and the path to the live item.</summary>
	public sealed class ShiftLogDigestLine
	{
		public string Source { get; set; }
		public string Id { get; set; }
		public string Label { get; set; }
		public DateTime? Time { get; set; }
		public string UserId { get; set; }
		/// <summary>The live item's page (it opens under that module's own permission); null when the item has no page.</summary>
		public string Path { get; set; }
	}

	public sealed class ShiftLogDigestSection
	{
		public string Source { get; set; }
		public int Count { get; set; }
		public bool Unavailable { get; set; }
		public List<ShiftLogDigestLine> Lines { get; set; } = new List<ShiftLogDigestLine>();
	}

	/// <summary>A digest as a page shows it: computed live while the log is open, the frozen references once finalized.</summary>
	public sealed class ShiftLogDigestView
	{
		public string RecordId { get; set; }
		public string Kind { get; set; }
		public bool Frozen { get; set; }
		/// <summary>
		/// The record's digest field is Protected under ADP and this reader may not reveal it (Records withholds the cell): no sections, no
		/// fingerprint; the page shows it as protected, as it shows a withheld entry or summary.
		/// </summary>
		public bool Withheld { get; set; }
		public DateTime WindowStartUtc { get; set; }
		public DateTime WindowEndUtc { get; set; }
		public DateTime ComputedOn { get; set; }
		public string Fingerprint { get; set; }
		public List<ShiftLogDigestSection> Sections { get; set; } = new List<ShiftLogDigestSection>();
	}

	// ---------------------------------------------------------------- service contracts

	public sealed class ShiftLogAnchorInput
	{
		public int Kind { get; set; } = (int)ShiftLogAnchorKinds.ShiftGroup;
		public int? ShiftId { get; set; }
		public int GroupId { get; set; }
		public int? DailyStartMinute { get; set; }
		/// <summary>Crew anchors: the SM3 crew label.</summary>
		public string Crew { get; set; }
		public bool IsActive { get; set; } = true;
		/// <summary>The stored revision when editing (0 creates).</summary>
		public int Revision { get; set; }
	}

	public sealed class ShiftLogAnchorView
	{
		public string Id { get; set; }
		public int Kind { get; set; }
		public int? ShiftId { get; set; }
		public string ShiftName { get; set; }
		public int GroupId { get; set; }
		public string GroupName { get; set; }
		public int? DailyStartMinute { get; set; }
		public string Crew { get; set; }
		public string TimeZoneId { get; set; }
		public bool IsActive { get; set; }
		public DateTime OpensFromUtc { get; set; }
		public int Revision { get; set; }
	}

	public sealed class ShiftLogEntryInput
	{
		/// <summary>When it happened (UTC); now when empty. Must fall inside the log's window (an hour of slack either side) and not in the future.</summary>
		public DateTime? TimeUtc { get; set; }
		public string Category { get; set; }
		public string Text { get; set; }
	}

	public sealed class ShiftLogSummary
	{
		public string Id { get; set; }
		public string RecordId { get; set; }
		public string RecordNumber { get; set; }
		public string AnchorId { get; set; }
		public int AnchorKind { get; set; }
		public int? ShiftId { get; set; }
		public int? ShiftDayId { get; set; }
		public string ShiftName { get; set; }
		public int GroupId { get; set; }
		public string GroupName { get; set; }
		public DateTime WindowStartUtc { get; set; }
		public DateTime WindowEndUtc { get; set; }
		public int State { get; set; }
		public bool IsCurrent { get; set; }
		public string HandoverSignedByUserId { get; set; }
		public DateTime? HandoverSignedOn { get; set; }
		public string AcknowledgedByUserId { get; set; }
		public DateTime? AcknowledgedOn { get; set; }
		public DateTime? FinalizedOn { get; set; }
		public string FinalizedByUserId { get; set; }
		/// <summary>The supervisor review of the finalized log (null until a seated manager marks it reviewed).</summary>
		public string ReviewedByUserId { get; set; }
		public DateTime? ReviewedOn { get; set; }
		public int CrewCount { get; set; }
		public int Revision { get; set; }
	}

	public sealed class ShiftLogEntryView
	{
		public string RowKey { get; set; }
		public DateTime? TimeUtc { get; set; }
		public string Category { get; set; }
		public string CategoryLabel { get; set; }
		/// <summary>The entry text (protected under ADP): null with <see cref="TextWithheld"/> when it could not be revealed.</summary>
		public string Text { get; set; }
		public bool TextWithheld { get; set; }
		public string AuthorUserId { get; set; }
		public string AuthorName { get; set; }
	}

	public sealed class ShiftLogPermissions
	{
		public bool CanAddEntry { get; set; }
		public bool CanEditSummary { get; set; }
		public bool CanSignHandover { get; set; }
		public bool CanAcknowledge { get; set; }
		public bool CanFinalize { get; set; }
		public bool CanReopen { get; set; }
		/// <summary>A finalized, unreviewed log, a seated manager of its group who neither signed its handover off nor finalized it.</summary>
		public bool CanMarkReviewed { get; set; }
	}

	public sealed class ShiftLogDetail
	{
		public ShiftLogSummary Log { get; set; }
		public List<string> CrewUserIds { get; set; } = new List<string>();
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public List<ShiftLogEntryView> Entries { get; set; } = new List<ShiftLogEntryView>();
		public string HandoverSummary { get; set; }
		public bool SummaryWithheld { get; set; }
		public ShiftLogDigestView Activity { get; set; }
		public ShiftLogDigestView OpenTasks { get; set; }
		/// <summary>The entry categories the definition offers (key to label).</summary>
		public List<KeyValuePair<string, string>> Categories { get; set; } = new List<KeyValuePair<string, string>>();
		public ShiftLogPermissions Can { get; set; } = new ShiftLogPermissions();
		/// <summary>The record's row version (entries and the summary save against it).</summary>
		public long RecordRowVersion { get; set; }
	}

	/// <summary>What the actor may do in the module (navigation, buttons, Omni rights).</summary>
	public sealed class ShiftLogModuleAccess
	{
		/// <summary>Workforce.Pro and Workforce.ShiftLog on (the module is visible).</summary>
		public bool Offered { get; set; }
		public bool Writable { get; set; }
		public bool ReadOnly { get; set; }
		public bool InDunningGrace { get; set; }
		public bool HoldsSeat { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		/// <summary>Department admin or a group admin (manages the logs of that group).</summary>
		public bool IsManager { get; set; }
		/// <summary>Anchors are set by a seated department administrator on a licensed department.</summary>
		public bool CanManageAnchors => Writable && HoldsSeat && IsDepartmentAdmin;
		/// <summary>Finalized logs are marked reviewed by a seated manager on a licensed department (the "awaiting review" list).</summary>
		public bool CanReview => Writable && HoldsSeat && IsManager;
	}

	/// <summary>
	/// The finalized logs waiting on the actor's review (§11.5 "My reviews" lane and the list's "awaiting review" filter): finalized within
	/// <see cref="ShiftLogRules.ReviewWindow"/>, not reviewed, in a group the actor manages, never one the actor signed off or finalized.
	/// <see cref="Count"/> is the true count; <see cref="Logs"/> the oldest-finalized first, as many as asked.
	/// </summary>
	public sealed class ShiftLogReviewQueue
	{
		public int Count { get; set; }
		public List<ShiftLogSummary> Logs { get; set; } = new List<ShiftLogSummary>();
		/// <summary>The department's zone (labels show the window's local start).</summary>
		public string TimeZoneId { get; set; }
	}

	public sealed class ShiftLogSweepResult
	{
		public int Opened { get; set; }
		public int AlreadyOpen { get; set; }
		public int Failed { get; set; }
		/// <summary>Anchors an administrator changed between the sweep's read and its lock: nothing opened from them this run.</summary>
		public int Skipped { get; set; }
	}

	/// <summary>A refusal of the shift log service: an HTTP status and a stable code ("ShiftLogUnavailable", "WorkforceProRequired", ...).</summary>
	public sealed class ShiftLogException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public ShiftLogException(int statusCode, string code) : base(code) { StatusCode = statusCode; Code = code; }
	}

	/// <summary>One window an anchor opens a log for.</summary>
	public sealed class ShiftLogWindow
	{
		public DateTime StartUtc { get; init; }
		public DateTime EndUtc { get; init; }
		/// <summary>The local day the window belongs to (the shift day, or the daily log's date).</summary>
		public DateTime LocalDay { get; init; }
		public int? ShiftDayId { get; init; }
		public bool Contains(DateTime utc) => utc >= StartUtc && utc < EndUtc;
	}

	/// <summary>Pure shift-log rules: the windows of both anchor kinds in a zone (DST-correct elapsed), the sweep's open test and helpers.</summary>
	public static class ShiftLogRules
	{
		/// <summary>The definition key the add-on installs in a department (cloned from <see cref="TemplateKey"/>).</summary>
		public const string DefinitionKey = "workforce-shift-log";
		public const string TemplateKey = "pack.workforce.shift-log";
		public const int EntryTextMaxLength = 8000;
		public const int SummaryMaxLength = 16000;
		public const int MaxEntries = 500;
		/// <summary>How long after a window started the sweep still opens it (a worker outage); later only a seated manager opens it by hand.</summary>
		public static readonly TimeSpan OpenGrace = TimeSpan.FromHours(2);
		/// <summary>Slack either side of the window an entry's time may fall in.</summary>
		public static readonly TimeSpan EntrySlack = TimeSpan.FromHours(1);
		/// <summary>How long a finalized log waits in the review queue (the "My reviews" lane); older unreviewed logs drop out of it.</summary>
		public static readonly TimeSpan ReviewWindow = TimeSpan.FromDays(14);
		/// <summary>The most logs one review-queue read returns (the inbox lane and the list's "awaiting review" filter).</summary>
		public const int MaxReviewQueue = 200;
		/// <summary>The logs list's "awaiting review" filter value (/User/ShiftLogs/Index?filter=awaiting-review).</summary>
		public const string AwaitingReviewFilter = "awaiting-review";
		public const string AwaitingReviewPath = "/User/ShiftLogs/Index?filter=" + AwaitingReviewFilter;

		/// <summary>The web page of one log.</summary>
		public static string LogPath(string logId) => "/User/ShiftLogs/View/" + logId;

		/// <summary>The zone for an id (IANA or Windows, as departments store them); Pacific when unknown, like TimeConverterHelper.</summary>
		public static DateTimeZone Zone(string timeZoneId)
		{
			var id = string.IsNullOrWhiteSpace(timeZoneId) ? "Pacific Standard Time" : timeZoneId.Trim();
			try
			{
				id = Framework.DateTimeHelpers.ConvertTimeZoneString(id);
				var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(id);
				if (zone != null) return zone;
				return DateTimeZoneProviders.Tzdb.GetZoneOrNull(TZConvert.WindowsToIana(id)) ?? DateTimeZoneProviders.Tzdb["America/Los_Angeles"];
			}
			catch (Exception)
			{
				return DateTimeZoneProviders.Tzdb["America/Los_Angeles"];
			}
		}

		/// <summary>A local wall-clock time to UTC (DST gaps move forward, overlaps take the earlier instant), like DepartmentLocalToUtc.</summary>
		public static DateTime ToUtc(DateTime local, DateTimeZone zone) =>
			LocalDateTime.FromDateTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified)).InZoneLeniently(zone).ToDateTimeUtc();

		public static DateTime ToLocal(DateTime utc, DateTimeZone zone) =>
			Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(zone).ToDateTimeUnspecified();

		/// <summary>The DailyGroup window of a local date: from the set minute to the next day's set minute (23 or 25 hours across DST).</summary>
		public static ShiftLogWindow DailyWindow(DateTime localDate, int startMinute, DateTimeZone zone)
		{
			var minute = Math.Clamp(startMinute, 0, 1439);
			var day = localDate.Date;
			return new ShiftLogWindow { LocalDay = day, StartUtc = ToUtc(day.AddMinutes(minute), zone), EndUtc = ToUtc(day.AddDays(1).AddMinutes(minute), zone) };
		}

		/// <summary>The DailyGroup window containing <paramref name="utc"/>.</summary>
		public static ShiftLogWindow DailyWindowAt(DateTime utc, int startMinute, DateTimeZone zone)
		{
			var local = ToLocal(utc, zone);
			var window = DailyWindow(local.Date, startMinute, zone);
			if (utc < window.StartUtc) window = DailyWindow(local.Date.AddDays(-1), startMinute, zone);
			else if (utc >= window.EndUtc) window = DailyWindow(local.Date.AddDays(1), startMinute, zone);
			return window;
		}

		/// <summary>A shift day's window (ShiftTimeWindow.GetWindow in local time, each end converted on its own day: DST-correct elapsed).</summary>
		public static ShiftLogWindow ShiftDayWindow(DateTime shiftDay, string startTime, string endTime, int? hours, DateTimeZone zone, int? shiftDayId = null)
		{
			var (start, end) = ShiftTimeWindow.GetWindow(shiftDay, startTime, endTime, hours);
			var startUtc = ToUtc(start, zone);
			var endUtc = ToUtc(end, zone);
			if (endUtc <= startUtc) endUtc = startUtc.AddHours(1); // a one-hour shift that DST swallowed still has a window
			return new ShiftLogWindow { LocalDay = shiftDay.Date, StartUtc = startUtc, EndUtc = endUtc, ShiftDayId = shiftDayId };
		}

		/// <summary>
		/// A shift day's window under the SM1 time model: the day's stored instants when it has them (a started day keeps the window it ran with
		/// after a time edit), else the shift's start minute and duration in <paramref name="zone"/> (<see cref="Roster.ShiftTimes.UtcWindowIn"/>; a
		/// shift saved before SM1 reads its text times as before, and a day longer than 24 hours keeps its length).
		/// </summary>
		public static ShiftLogWindow ShiftDayWindow(ShiftDay day, Shift shift, DateTimeZone zone)
		{
			if (day == null) throw new ArgumentNullException(nameof(day));
			var (startUtc, endUtc) = Roster.ShiftTimes.UtcWindowIn(day, shift, local => ToUtc(local, zone));
			if (endUtc <= startUtc) endUtc = startUtc.AddHours(1); // a one-hour shift that DST swallowed still has a window
			return new ShiftLogWindow { LocalDay = day.Day.Date, StartUtc = startUtc, EndUtc = endUtc, ShiftDayId = day.ShiftDayId > 0 ? day.ShiftDayId : null };
		}

		/// <summary>
		/// The sweep opens a window only while it runs (start ≤ now &lt; end), when it started at or after the anchor's OpensFromUtc (no window
		/// from before the anchor existed or was switched back on) and no longer than <see cref="OpenGrace"/> ago (the sweep never opens a
		/// window long passed, e.g. one that started while the department was unlicensed).
		/// </summary>
		public static bool SweepMayOpen(ShiftLogWindow window, DateTime nowUtc, DateTime opensFromUtc) =>
			window != null && window.Contains(nowUtc) && window.StartUtc >= opensFromUtc && nowUtc - window.StartUtc <= OpenGrace;

		/// <summary>The record id of an anchor window, the same for every sweep (a retry or a concurrent sweep converges on one record).</summary>
		public static string RecordIdFor(int departmentId, string anchorId, DateTime windowStartUtc)
		{
			var seed = "shift-log|" + departmentId.ToString(CultureInfo.InvariantCulture) + "|" + (anchorId ?? string.Empty).ToLowerInvariant() + "|"
				+ DateTime.SpecifyKind(windowStartUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
			var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
			var bytes = new byte[16];
			Array.Copy(hash, bytes, 16);
			bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50); // version 5 style (name based)
			bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
			return new Guid(bytes).ToString("D");
		}

		public static List<string> ReadIds(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return new List<string>();
			try { return (JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
			catch (JsonException) { return new List<string>(); }
		}

		public static string WriteIds(IEnumerable<string> ids) =>
			JsonConvert.SerializeObject((ids ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToList());

		public static ShiftLogStates StateOf(ShiftLogLink link, bool recordFinalized)
		{
			if (recordFinalized || link?.FinalizedOn != null) return ShiftLogStates.Finalized;
			if (link?.AcknowledgedOn != null) return ShiftLogStates.HandoverAcknowledged;
			if (link?.HandoverSignedOn != null) return ShiftLogStates.HandoverSigned;
			return ShiftLogStates.Open;
		}

		/// <summary>The canonical handover artifact the L1 sign-off binds to (ids, window, counts and the digest fingerprint; never text).</summary>
		public static string HandoverArtifact(ShiftLogLink link, int entryCount, string activityFingerprint, string signerUserId) => JsonConvert.SerializeObject(new
		{
			kind = "shift-log-handover/1",
			department = link.DepartmentId,
			log = link.Id,
			record = link.RecordId,
			anchor = link.AnchorId,
			start = DateTime.SpecifyKind(link.WindowStartUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
			end = DateTime.SpecifyKind(link.WindowEndUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
			entries = entryCount,
			activity = activityFingerprint ?? string.Empty,
			signer = (signerUserId ?? string.Empty).ToLowerInvariant()
		});
	}
}
