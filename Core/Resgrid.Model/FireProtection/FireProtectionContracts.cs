using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.FireProtection
{
	public sealed class FireProtectionActor
	{
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
	}

	public sealed class FireImpairmentSystemInput
	{
		public FireProtectionSystemType SystemType { get; set; } = FireProtectionSystemType.SprinklerZone;
		public string Label { get; set; }
		public string InventoryAssetId { get; set; }
		public int? PoiId { get; set; }
	}

	public sealed class FireImpairmentInput
	{
		public string Id { get; set; }
		public int Revision { get; set; }
		public string Title { get; set; }
		public FireImpairmentKind Kind { get; set; } = FireImpairmentKind.Planned;
		public string Area { get; set; }
		public string RmsOccupancyId { get; set; }
		public int? PoiId { get; set; }
		public string CoordinatorUserId { get; set; }
		public string TagNumber { get; set; }
		public DateTime? PlannedStartOn { get; set; }
		public DateTime? ExpectedRestoreOn { get; set; }
		/// <summary>Threshold in hours (decimal, preset 10). Stored as minutes.</summary>
		public decimal? ThresholdHours { get; set; }
		public List<FireImpairmentPrecautions> Precautions { get; set; } = new List<FireImpairmentPrecautions>();
		public List<FireImpairmentSystemInput> Systems { get; set; } = new List<FireImpairmentSystemInput>();
		/// <summary>An emergency impairment (or a planned one authorized now) is out of service from the moment it is saved.</summary>
		public bool StartNow { get; set; }
	}

	public sealed class FireNotificationInput
	{
		public string ImpairmentId { get; set; }
		public FireNotificationParty Party { get; set; }
		public FireNotificationPhase Phase { get; set; }
		public FireNotificationMethod Method { get; set; }
		public DateTime? NotifiedOn { get; set; }
		public string ContactName { get; set; }
		public string Reference { get; set; }
	}

	public sealed class FireNotificationRequirement
	{
		public FireNotificationParty Party { get; set; }
		public FireNotificationPhase Phase { get; set; }
		public FireImpairmentNotification Done { get; set; }
	}

	public sealed class FireImpairmentView
	{
		public FireImpairment Impairment { get; set; }
		public List<FireImpairmentSystem> Systems { get; set; } = new List<FireImpairmentSystem>();
		public List<FireImpairmentInterval> Intervals { get; set; } = new List<FireImpairmentInterval>();
		public List<FireImpairmentNotification> Notifications { get; set; } = new List<FireImpairmentNotification>();
		public List<FireNotificationRequirement> Requirements { get; set; } = new List<FireNotificationRequirement>();
		public double RollingMinutes { get; set; }
		public double TotalMinutes { get; set; }
		public DateTime? ReachesThresholdOn { get; set; }
		public bool OverThreshold { get; set; }
		/// <summary>Over the threshold with no measure recorded (no watch, evacuation or other approved measure).</summary>
		public bool NeedsMeasure { get; set; }
		public FireWatch Watch { get; set; }
		public bool CanManage { get; set; }
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>();
	}

	public sealed class FireImpairmentSummary
	{
		public FireImpairment Impairment { get; set; }
		public int Systems { get; set; }
		public double RollingMinutes { get; set; }
		public bool OverThreshold { get; set; }
		public bool NeedsMeasure { get; set; }
	}

	public sealed class FireWatchTypeInput
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public FireWatchKind Kind { get; set; } = FireWatchKind.PostHotWork;
		public int MinimumMinutes { get; set; } = 60;
		public int MonitoringMinutes { get; set; } = 180;
		public int RoundIntervalMinutes { get; set; } = 15;
		public int GraceMinutes { get; set; } = 5;
		public int StepMinutes { get; set; } = 5;
		public string SupervisorUserId { get; set; }
		public int? SupervisorRoleId { get; set; }
		public string LeadUserId { get; set; }
		public int? LeadGroupId { get; set; }
		public int? PageGroupId { get; set; }
		public bool RequireScan { get; set; }
		public bool IsActive { get; set; } = true;
	}

	public sealed class FireWatchStartInput
	{
		/// <summary>The client's id for the start, so a repeated submit (or an offline start synced twice) makes one watch.</summary>
		public string RequestId { get; set; }
		public string FireWatchTypeId { get; set; }
		public FireWatchSource Source { get; set; }
		public string RmsPermitId { get; set; }
		public string FireImpairmentId { get; set; }
		public int? CallId { get; set; }
		public string Title { get; set; }
		public string Area { get; set; }
		public string OperatorUserId { get; set; }
		/// <summary>When the watch clock starts (a permit's "work completed at"); now when empty. Never in the future.</summary>
		public DateTime? StartedOn { get; set; }
		public List<string> WatcherUserIds { get; set; } = new List<string>();
		/// <summary>Checkpoint label ids (department checkpoint labels), in route order.</summary>
		public List<string> CheckpointLabelIds { get; set; } = new List<string>();
		/// <summary>Further checkpoints without a label (manual attestation only), in route order after the labelled ones.</summary>
		public List<string> CheckpointNames { get; set; } = new List<string>();
	}

	public sealed class FireWatchRoundInput
	{
		public string WatchId { get; set; }
		public string RequestId { get; set; }
		public FireWatchRoundMethod Method { get; set; } = FireWatchRoundMethod.Attestation;
		public FireWatchObservation Observation { get; set; } = FireWatchObservation.AllClear;
		/// <summary>Scanned label codes (from /r/{code}); matched to the watch's checkpoints.</summary>
		public List<string> LabelCodes { get; set; } = new List<string>();
		/// <summary>Checkpoint ids confirmed directly (manual attestation per checkpoint).</summary>
		public List<string> CheckpointIds { get; set; } = new List<string>();
		public DateTime? DeviceRecordedOn { get; set; }
		public bool RecordedOffline { get; set; }
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
	}

	public sealed class FireWatchView
	{
		public FireWatch Watch { get; set; }
		public FireWatchType Type { get; set; }
		public List<FireWatchWatcher> Watchers { get; set; } = new List<FireWatchWatcher>();
		public List<FireWatchCheckpoint> Checkpoints { get; set; } = new List<FireWatchCheckpoint>();
		public List<FireWatchRound> Rounds { get; set; } = new List<FireWatchRound>();
		public List<FireWatchEvent> Events { get; set; } = new List<FireWatchEvent>();
		public bool CanManage { get; set; }
		public bool IsWatcher { get; set; }
		public bool HasPendingAssignment { get; set; }
		public bool CanRecord { get; set; }
		public bool CanClose { get; set; }
		public bool Overdue { get; set; }
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>();
		public Dictionary<string, string> LabelCodes { get; set; } = new Dictionary<string, string>();
	}

	public sealed class FireWatchSummary
	{
		public FireWatch Watch { get; set; }
		public List<string> Watchers { get; set; } = new List<string>();
		public bool Overdue { get; set; }
		public bool Mine { get; set; }
		public bool PendingForMe { get; set; }
	}

	public sealed class FireProtectionBoard
	{
		public List<FireImpairmentSummary> Impairments { get; set; } = new List<FireImpairmentSummary>();
		public List<FireWatchSummary> Watches { get; set; } = new List<FireWatchSummary>();
		public bool CanManage { get; set; }
		public int ImpairedSystems { get; set; }
		public int OverThreshold { get; set; }
		public int OverdueWatches { get; set; }
		public int WatchesWithoutWatcher { get; set; }
	}

	public sealed class FireProtectionSweepResult
	{
		public int Departments { get; set; }
		public int ImpairmentsChecked { get; set; }
		public int ThresholdAlerts { get; set; }
		public int WatchesChecked { get; set; }
		public int RoundsMissed { get; set; }
		public int EscalationsSent { get; set; }
		public int Failures { get; set; }
	}

	/// <summary>Counts for the dashboard widgets and the management report (G11 MR1/MR2).</summary>
	public sealed class FireProtectionCounts
	{
		public int ActiveImpairments { get; set; }
		public int ImpairedSystems { get; set; }
		public int OverThreshold { get; set; }
		public int NeedsMeasure { get; set; }
		public int ActiveWatches { get; set; }
		public int OverdueWatches { get; set; }
		public int WatchesWithoutWatcher { get; set; }
		public int ImpairmentsOpened { get; set; }
		public int ImpairmentsRestored { get; set; }
		public int WatchesClosed { get; set; }
		public int RoundsRecorded { get; set; }
		public int RoundsMissed { get; set; }
	}
}

namespace Resgrid.Model.Services
{
	using Resgrid.Model.FireProtection;

	/// <summary>
	/// Industrial ERT G3 FW1/FW2 (Readiness Pro + flag <c>Readiness.FireWatch</c>): the impairment register and the fire-watch engine.
	/// Reads are open to every active member while the module is available; changes need Manage fire protection (permission 137, no row:
	/// department admins), except that watchers accept, hand over, record rounds and close their own watch.
	/// </summary>
	public interface IFireProtectionService
	{
		Task<bool> IsAvailableAsync(int departmentId);
		/// <summary>The read gate alone (flag on, active member), without loading any board data; throws the same refusals as a read.</summary>
		Task RequireAccessAsync(FireProtectionActor actor);
		Task<bool> CanManageAsync(FireProtectionActor actor);
		Task<FireProtectionBoard> BoardAsync(FireProtectionActor actor);
		Task<FireProtectionCounts> CountsAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<List<FireImpairmentSummary>> ImpairmentsAsync(FireProtectionActor actor, bool includeClosed, int page = 0);
		/// <summary>The whole register for the CSV export (newest first), read so that rows recorded or restored during the export are neither repeated nor skipped.</summary>
		Task<List<FireImpairmentSummary>> ImpairmentRegisterAsync(FireProtectionActor actor, bool includeClosed);
		Task<FireImpairmentView> ImpairmentAsync(FireProtectionActor actor, string id);
		Task<string> SaveImpairmentAsync(FireProtectionActor actor, FireImpairmentInput input);
		Task AuthorizeImpairmentAsync(FireProtectionActor actor, string id, int revision);
		Task StartImpairmentAsync(FireProtectionActor actor, string id, int revision);
		Task SuspendImpairmentAsync(FireProtectionActor actor, string id, int revision);
		Task RestoreImpairmentAsync(FireProtectionActor actor, string id, int revision, bool tested);
		Task CancelImpairmentAsync(FireProtectionActor actor, string id, int revision);
		Task RecordNotificationAsync(FireProtectionActor actor, FireNotificationInput input);
		Task SetMeasureAsync(FireProtectionActor actor, string id, int revision, FireImpairmentMeasure measure);
		Task LinkWorkOrderAsync(FireProtectionActor actor, string id, string workOrderId);

		Task<List<FireWatchType>> WatchTypesAsync(FireProtectionActor actor, bool includeInactive);
		Task<string> SaveWatchTypeAsync(FireProtectionActor actor, FireWatchTypeInput input);
		Task<int> AddPresetWatchTypesAsync(FireProtectionActor actor);

		Task<List<FireWatchSummary>> WatchesAsync(FireProtectionActor actor, bool includeClosed, int page = 0);
		Task<List<FireWatchSummary>> MyWatchesAsync(FireProtectionActor actor);
		Task<FireWatchView> WatchAsync(FireProtectionActor actor, string id);
		Task<string> StartWatchAsync(FireProtectionActor actor, FireWatchStartInput input);
		Task AssignWatcherAsync(FireProtectionActor actor, string watchId, string userId);
		Task AcceptWatchAsync(FireProtectionActor actor, string watchId);
		Task HandOverAsync(FireProtectionActor actor, string watchId, string toUserId);
		Task<FireWatchRound> RecordRoundAsync(FireProtectionActor actor, FireWatchRoundInput input);
		Task CloseWatchAsync(FireProtectionActor actor, string watchId, int revision);
		Task CancelWatchAsync(FireProtectionActor actor, string watchId, int revision);

		/// <summary>Worker 101, every minute: impairment thresholds, due and missed rounds, the escalation ladder.</summary>
		Task<FireProtectionSweepResult> SweepAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}

	/// <summary>Scan labels (G5 M3 / RDY2, core): create, list, retire and resolve <c>/r/{code}</c>.</summary>
	public interface IReadinessLabelService
	{
		Task<Resgrid.Model.Readiness.ReadinessLabel> CreateAsync(int departmentId, string userId, Resgrid.Model.Readiness.ReadinessLabelTarget target, string targetId, string caption);
		Task<List<Resgrid.Model.Readiness.ReadinessLabel>> ListAsync(int departmentId, Resgrid.Model.Readiness.ReadinessLabelTarget? target = null, string targetId = null, bool includeRetired = false);
		Task RetireAsync(int departmentId, string userId, string labelId);
		Task<Resgrid.Model.Readiness.ReadinessLabelResolution> ResolveAsync(int departmentId, string userId, string code);
		Task<bool> CanManageAsync(int departmentId, string userId, Resgrid.Model.Readiness.ReadinessLabelTarget target);
	}
}
