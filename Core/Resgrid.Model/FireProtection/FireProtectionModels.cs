using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Readiness;

namespace Resgrid.Model.FireProtection
{
	// Industrial ERT G3 (Readiness Pro, gap plan REQ-G3-01..10): fire-protection impairments (FW1) and timed-round fire watches (FW2).
	// Values are stored as ints; never renumber.

	public enum FireImpairmentKind { Planned = 1, Emergency = 2 }

	/// <summary>Planned (authorized in advance, not yet shut off), Active (out of service), Suspended (back in service between work
	/// periods; the out-of-service clock stops), Restored (closed), Cancelled (a planned impairment that never started).</summary>
	public enum FireImpairmentState { Planned = 1, Active = 2, Suspended = 3, Restored = 4, Cancelled = 5 }

	public enum FireProtectionSystemType
	{
		SprinklerZone = 1, SprinklerRiser = 2, FireAlarm = 3, FirePump = 4, Standpipe = 5, SpecialSuppression = 6, Detection = 7,
		FireDoors = 8, WaterSupply = 9, Other = 99
	}

	/// <summary>The measure recorded for an impairment over its threshold (NFPA 25 ch. 15: evacuate, a fire watch or another approved measure).</summary>
	public enum FireImpairmentMeasure { None = 0, FireWatch = 1, Evacuation = 2, OtherApproved = 3 }

	[Flags]
	public enum FireImpairmentPrecautions
	{
		None = 0, HotWorkProhibited = 1, ExtraExtinguishers = 2, StandbyHose = 4, OccupantsNotified = 8, AreaPatrolled = 16, ValvesTagged = 32,
		CombustiblesLimited = 64
	}

	public enum FireNotificationParty { FireDepartment = 1, Insurer = 2, AlarmMonitoring = 3, Internal = 4, Occupants = 5 }
	public enum FireNotificationPhase { ShutOff = 1, Restoration = 2 }
	public enum FireNotificationMethod { Phone = 1, Email = 2, InPerson = 3, Portal = 4, Radio = 5, Other = 9 }

	public enum FireWatchKind { PostHotWork = 1, Impairment = 2, Standby = 3 }
	public enum FireWatchSource { Standalone = 0, Permit = 1, Impairment = 2, Call = 3 }
	public enum FireWatchState { Active = 1, Closed = 2, Cancelled = 3 }
	public enum FireWatchRoundMethod { Scan = 1, Gps = 2, Attestation = 3 }
	public enum FireWatchObservation { AllClear = 1, IssueFound = 2 }
	public enum FireWatchEventKind
	{
		Started = 1, RoundMissed = 2, Escalated = 3, HandoverOffered = 4, HandoverAccepted = 5, WatcherAssigned = 6, WatcherAccepted = 7,
		Closed = 8, Cancelled = 9, IssueReported = 10
	}

	public sealed class FireImpairment : ReadinessRow
	{
		public string Title { get; set; }
		public int Kind { get; set; }
		public int State { get; set; }
		/// <summary>The area within the site (building, floor, zone): free text, a location.</summary>
		public string Area { get; set; }
		public string RmsOccupancyId { get; set; }
		public int? PoiId { get; set; }
		public string CoordinatorUserId { get; set; }
		public string AuthorizedBy { get; set; }
		public DateTime? AuthorizedOn { get; set; }
		/// <summary>The red-tag (or insurer permit) number on the tags at each control valve and fire department connection.</summary>
		public string TagNumber { get; set; }
		public DateTime? PlannedStartOn { get; set; }
		public DateTime? ExpectedRestoreOn { get; set; }
		public DateTime? StartedOn { get; set; }
		public DateTime? RestoredOn { get; set; }
		public string RestoredBy { get; set; }
		public bool RestorationTested { get; set; }
		public DateTime? CancelledOn { get; set; }
		/// <summary>Cumulative out-of-service minutes in any rolling 24 hours that require a recorded measure (preset 600, NFPA 25 15.5.2).</summary>
		public int ThresholdMinutes { get; set; }
		/// <summary>Set once when the rolling total first reached the threshold, so the alert and trigger 300 go out once per impairment.</summary>
		public DateTime? ThresholdExceededOn { get; set; }
		public int Measure { get; set; }
		public int Precautions { get; set; }
		public string FireWatchId { get; set; }
		public string WorkOrderId { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	public sealed class FireImpairmentSystem : ReadinessRow
	{
		public string FireImpairmentId { get; set; }
		public int SystemType { get; set; }
		/// <summary>The system's name on site ("Riser 2", "Zone 4 north").</summary>
		public string Label { get; set; }
		public string InventoryAssetId { get; set; }
		public int? PoiId { get; set; }
	}

	/// <summary>One out-of-service period. An impairment's clock is the sum of its intervals (open intervals run to now).</summary>
	public sealed class FireImpairmentInterval : ReadinessRow
	{
		public string FireImpairmentId { get; set; }
		public DateTime StartedOn { get; set; }
		public DateTime? EndedOn { get; set; }
		public string EndedBy { get; set; }
	}

	/// <summary>Append-only: who was told, when, how (fire department/AHJ, insurer, alarm company, internal, occupants).</summary>
	public sealed class FireImpairmentNotification : ReadinessRow
	{
		public string FireImpairmentId { get; set; }
		public int Party { get; set; }
		public int Phase { get; set; }
		public int Method { get; set; }
		public DateTime NotifiedOn { get; set; }
		/// <summary>The person or desk reached (a contact name, as a business card would show it).</summary>
		public string ContactName { get; set; }
		/// <summary>A ticket, call or confirmation number from the party.</summary>
		public string Reference { get; set; }
	}

	/// <summary>A department's watch preset (REQ-G3-01): duration, monitoring, round interval and the three-step escalation ladder (R-D3).</summary>
	public sealed class FireWatchType : ReadinessRow
	{
		public string Name { get; set; }
		public int Kind { get; set; }
		/// <summary>The watch itself (NFPA 51B 2019: at least 60 minutes after hot work ends); 0 = open-ended, until a person closes it.</summary>
		public int MinimumMinutes { get; set; }
		/// <summary>Further monitoring after the minimum (FM Global: 3 hours). Rounds stay due until it ends.</summary>
		public int MonitoringMinutes { get; set; }
		public int RoundIntervalMinutes { get; set; }
		/// <summary>Minutes after a round falls due before it counts as missed and the ladder starts.</summary>
		public int GraceMinutes { get; set; }
		/// <summary>Minutes between ladder steps (watcher, supervisor, lead/control room, page).</summary>
		public int StepMinutes { get; set; }
		public string SupervisorUserId { get; set; }
		public int? SupervisorRoleId { get; set; }
		public string LeadUserId { get; set; }
		public int? LeadGroupId { get; set; }
		/// <summary>Optional last step: every member of this group (the on-duty platoon or control room).</summary>
		public int? PageGroupId { get; set; }
		/// <summary>When on, a round needs every checkpoint scanned; attestation alone is refused.</summary>
		public bool RequireScan { get; set; }
		public bool IsActive { get; set; } = true;
		public bool IsDeleted { get; set; }
		public DateTime UpdatedOn { get; set; }
	}

	public sealed class FireWatch : ReadinessRow
	{
		public string FireWatchTypeId { get; set; }
		public int Kind { get; set; }
		public int Source { get; set; }
		public string RmsPermitId { get; set; }
		public string FireImpairmentId { get; set; }
		public int? CallId { get; set; }
		public string Title { get; set; }
		public string Area { get; set; }
		public string RmsOccupancyId { get; set; }
		public int? PoiId { get; set; }
		/// <summary>The hot-work operator (from the permit). Never a watcher on the same watch (REQ-G3-04).</summary>
		public string OperatorUserId { get; set; }
		public int State { get; set; }
		public DateTime StartedOn { get; set; }
		/// <summary>End of the watch proper; null for an open-ended watch (an impairment watch runs until it is closed).</summary>
		public DateTime? MinimumEndOn { get; set; }
		/// <summary>End of the monitoring period (rounds stay due until then); null for an open-ended watch.</summary>
		public DateTime? MonitoringEndOn { get; set; }
		public int RoundIntervalMinutes { get; set; }
		public int GraceMinutes { get; set; }
		public int StepMinutes { get; set; }
		/// <summary>When the next round falls due; null once the monitoring period is over.</summary>
		public DateTime? NextRoundDueOn { get; set; }
		/// <summary>When the overdue round became missed (due + grace); null while no round is missed.</summary>
		public DateTime? MissedSince { get; set; }
		/// <summary>0 = none; 1 watcher, 2 supervisor, 3 lead, 4 page group (the ladder step last sent for the current miss).</summary>
		public int EscalationStep { get; set; }
		public DateTime? LastEscalatedOn { get; set; }
		public DateTime? LastRoundOn { get; set; }
		public int Rounds { get; set; }
		public int MissedRounds { get; set; }
		public string SupervisorUserId { get; set; }
		public int? SupervisorRoleId { get; set; }
		public string LeadUserId { get; set; }
		public int? LeadGroupId { get; set; }
		public int? PageGroupId { get; set; }
		public bool RequireScan { get; set; }
		public DateTime? ClosedOn { get; set; }
		public string ClosedBy { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>A watcher assignment. AcceptedOn is the acknowledgement; a handover ends the giver's row when the taker accepts.</summary>
	public sealed class FireWatchWatcher : ReadinessRow
	{
		public string FireWatchId { get; set; }
		public string UserId { get; set; }
		public string HandoverFromUserId { get; set; }
		public DateTime? AcceptedOn { get; set; }
		public DateTime? EndedOn { get; set; }
	}

	public sealed class FireWatchCheckpoint : ReadinessRow
	{
		public string FireWatchId { get; set; }
		public int Sequence { get; set; }
		public string Name { get; set; }
		public string LabelId { get; set; }
		public bool IsDeleted { get; set; }
	}

	/// <summary>Append-only proof of presence (REQ-G3-06).</summary>
	public sealed class FireWatchRound : ReadinessRow
	{
		public string FireWatchId { get; set; }
		public int Sequence { get; set; }
		public DateTime? DueOn { get; set; }
		/// <summary>
		/// When the round was done, as accepted: the device time of a plausible offline round, otherwise the server receipt time (CreatedOn).
		/// The schedule, Late, the log, the exports and the reports all use this time.
		/// </summary>
		public DateTime PerformedOn { get; set; }
		/// <summary>The device's own time claim, as sent (offline rounds sync later); kept even when it failed the plausibility check.</summary>
		public DateTime? DeviceRecordedOn { get; set; }
		public string PerformedBy { get; set; }
		public int Method { get; set; }
		public int Observation { get; set; }
		/// <summary>JSON array of the checkpoint ids the round covered: scanned by label code, plus those confirmed by hand.</summary>
		public string CheckpointIdsJson { get; set; }
		/// <summary>Checkpoints matched by a scanned label code only (manual confirmations are in <see cref="CheckpointIdsJson"/>).</summary>
		public int CheckpointsScanned { get; set; }
		public int CheckpointsTotal { get; set; }
		public bool RecordedOffline { get; set; }
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
		public bool Late { get; set; }
		/// <summary>The client's id for the round, so a resent offline round is stored once.</summary>
		public string RequestId { get; set; }
	}

	/// <summary>Append-only watch log: starts, misses, each ladder step sent, handovers, close.</summary>
	public sealed class FireWatchEvent : ReadinessRow
	{
		public string FireWatchId { get; set; }
		public int Kind { get; set; }
		public int Step { get; set; }
		public DateTime? DueOn { get; set; }
		public int Recipients { get; set; }
		public string SubjectUserId { get; set; }
	}

	public sealed class FireProtectionException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public FireProtectionException(int statusCode, string code) : base(code) { StatusCode = statusCode; Code = code; }
	}

	/// <summary>The impairment clock (REQ-G3-08): out-of-service minutes inside the rolling window ending at <c>now</c>, from UTC instants.</summary>
	public static class FireImpairmentClock
	{
		public static readonly TimeSpan Window = TimeSpan.FromHours(24);
		public const int DefaultThresholdMinutes = 600;

		public static double RollingMinutes(IEnumerable<FireImpairmentInterval> intervals, DateTime now) => RollingMinutes(intervals, now, Window);

		public static double RollingMinutes(IEnumerable<FireImpairmentInterval> intervals, DateTime now, TimeSpan window)
		{
			var from = now - window;
			return (intervals ?? Enumerable.Empty<FireImpairmentInterval>()).Where(i => i != null).Sum(i =>
			{
				var start = i.StartedOn < from ? from : i.StartedOn;
				var end = i.EndedOn ?? now;
				if (end > now) end = now;
				return end > start ? (end - start).TotalMinutes : 0;
			});
		}

		public static double TotalMinutes(IEnumerable<FireImpairmentInterval> intervals, DateTime now) =>
			(intervals ?? Enumerable.Empty<FireImpairmentInterval>()).Where(i => i != null).Sum(i => Math.Max(0, ((i.EndedOn ?? now) - i.StartedOn).TotalMinutes));

		/// <summary>When the rolling total would reach the threshold if nothing changes (null when no interval is open or already reached).</summary>
		public static DateTime? ReachesThresholdOn(IReadOnlyCollection<FireImpairmentInterval> intervals, DateTime now, int thresholdMinutes)
		{
			if (intervals == null || !intervals.Any(i => i.EndedOn == null)) return null;
			if (RollingMinutes(intervals, now) >= thresholdMinutes) return null;
			// Closed intervals age out of the window as time passes, so step forward a minute at a time (at most a day) to find the crossing,
			// then to the second inside that minute, so the projection does not move with the time of the request.
			for (var minutes = 1; minutes <= 24 * 60; minutes++)
			{
				var at = now.AddMinutes(minutes);
				if (RollingMinutes(intervals, at) < thresholdMinutes) continue;
				for (var seconds = 1; seconds < 60; seconds++)
				{
					var earlier = at.AddSeconds(seconds - 60);
					if (RollingMinutes(intervals, earlier) >= thresholdMinutes) return earlier;
				}
				return at;
			}
			return null;
		}
	}

	/// <summary>The fire-watch clock (REQ-G3-05): rounds every N minutes from the start until the monitoring period ends.</summary>
	public static class FireWatchClock
	{
		/// <summary>The next round due after the last one (or the start), or null when it would fall after the monitoring end.</summary>
		public static DateTime? NextDue(FireWatch watch, DateTime? lastRoundOn)
		{
			if (watch == null || watch.RoundIntervalMinutes <= 0) return null;
			var next = (lastRoundOn ?? watch.StartedOn).AddMinutes(watch.RoundIntervalMinutes);
			return watch.MonitoringEndOn.HasValue && next > watch.MonitoringEndOn.Value ? null : next;
		}

		public static bool IsMonitoring(FireWatch watch, DateTime now) => watch?.MinimumEndOn != null && watch.MonitoringEndOn.HasValue && now >= watch.MinimumEndOn.Value && now < watch.MonitoringEndOn.Value;
		public static bool CanClose(FireWatch watch, DateTime now) => watch != null && watch.State == (int)FireWatchState.Active && (!watch.MonitoringEndOn.HasValue || now >= watch.MonitoringEndOn.Value);

		/// <summary>Window ends for a new watch of <paramref name="type"/> starting at <paramref name="start"/> (null, null when open-ended).</summary>
		public static (DateTime? MinimumEnd, DateTime? MonitoringEnd) Ends(FireWatchType type, DateTime start)
		{
			if (type == null || type.MinimumMinutes <= 0) return (null, null);
			var minimum = start.AddMinutes(type.MinimumMinutes);
			return (minimum, minimum.AddMinutes(Math.Max(0, type.MonitoringMinutes)));
		}
	}

	/// <summary>The three presets a department can add (REQ-G3-01; NFPA 51B 2019, FM Global hot-work permit, NFPA 25 ch. 15).</summary>
	public static class FireWatchPresets
	{
		public static IReadOnlyList<FireWatchType> All() => new[]
		{
			new FireWatchType { Name = "Post hot work fire watch", Kind = (int)FireWatchKind.PostHotWork, MinimumMinutes = 60, MonitoringMinutes = 180, RoundIntervalMinutes = 15, GraceMinutes = 5, StepMinutes = 5 },
			new FireWatchType { Name = "Impairment fire watch", Kind = (int)FireWatchKind.Impairment, MinimumMinutes = 0, MonitoringMinutes = 0, RoundIntervalMinutes = 60, GraceMinutes = 10, StepMinutes = 10 },
			new FireWatchType { Name = "Standby watch", Kind = (int)FireWatchKind.Standby, MinimumMinutes = 120, MonitoringMinutes = 0, RoundIntervalMinutes = 30, GraceMinutes = 5, StepMinutes = 10 }
		};
	}

	/// <summary>How a stored round reads in the round log and the evidence exports.</summary>
	public static class FireWatchRoundEvidence
	{
		/// <summary>
		/// The checkpoints the round covered (scanned or confirmed by hand), from its checkpoint id list. Rounds stored before scans were
		/// counted apart kept that total in <see cref="FireWatchRound.CheckpointsScanned"/>, which is the fallback for an unreadable list.
		/// </summary>
		public static int Covered(FireWatchRound round)
		{
			if (round == null) return 0;
			if (string.IsNullOrWhiteSpace(round.CheckpointIdsJson)) return round.CheckpointsScanned;
			try { return Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(round.CheckpointIdsJson)?.Count ?? round.CheckpointsScanned; }
			catch (Newtonsoft.Json.JsonException) { return round.CheckpointsScanned; }
		}
	}
}
