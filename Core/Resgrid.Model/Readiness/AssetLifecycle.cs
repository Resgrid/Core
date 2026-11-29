using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Readiness
{
	// Industrial ERT G6 RDY4-WE (Readiness Pro, R-D8): the workplace-equipment slice of asset lifecycle. Asset classes group inventory
	// items (all assets of those items); service requirements say what each class needs and how often; a requirement applies to an asset
	// only once someone confirms it (REQ-G6-01: never inferred); service events are append-only; the next due date is computed and kept on
	// the per-asset state row for queries. Route mode records one requirement over every asset of a class at a location in one session.
	// Operational data only (ids, dates, results, names of vendors and technicians as on a service tag): no ADP slot.

	public enum AssetClassKind
	{
		Extinguisher = 1, HoseCabinet = 2, FireDoor = 3, EmergencyLighting = 4, EyewashShower = 5, Aed = 6, SpillKit = 7, GasDetector = 8,
		Scba = 9, Other = 99
	}

	public enum AssetIntervalUnit { Days = 1, Months = 2, Years = 3 }

	/// <summary>FromLastService: next due = last service + interval. FromAnchor: a fixed cycle from the confirmed anchor (manufacture or last
	/// hydrostatic test date), e.g. a 5- or 12-year hydrostatic test.</summary>
	public enum AssetDueBasis { FromLastService = 1, FromAnchor = 2 }

	public enum AssetServicePerformer { Member = 1, Contractor = 2 }

	public enum AssetServiceResult { Pass = 1, Fail = 2, Serviced = 3, Replaced = 4, Relocated = 5, Missing = 6, NotApplicable = 7 }

	public enum AssetServiceSource { Manual = 1, Route = 2, CsvImport = 3 }

	public enum AssetDueStatus { Unknown = 0, Ok = 1, DueSoon = 2, Overdue = 3, Failed = 4 }

	public sealed class AssetClass : ReadinessRow
	{
		public string Name { get; set; }
		public int Kind { get; set; }
		/// <summary>JSON array of the inventory item ids whose assets are in this class.</summary>
		public string ItemIdsJson { get; set; }
		public bool IsActive { get; set; } = true;
		public bool IsDeleted { get; set; }
		public DateTime UpdatedOn { get; set; }

		public List<string> ItemIds() => string.IsNullOrWhiteSpace(ItemIdsJson) ? new List<string>()
			: Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(ItemIdsJson) ?? new List<string>();
	}

	public sealed class AssetServiceRequirement : ReadinessRow
	{
		public string AssetClassId { get; set; }
		public string Name { get; set; }
		/// <summary>Short code used by the contractor CSV import ("annual", "6-year", "hydro").</summary>
		public string Code { get; set; }
		public int IntervalUnit { get; set; }
		public int Interval { get; set; }
		public int Basis { get; set; } = (int)AssetDueBasis.FromLastService;
		public int Performer { get; set; } = (int)AssetServicePerformer.Member;
		public int LeadDays { get; set; }
		public bool IsActive { get; set; } = true;
		public bool IsDeleted { get; set; }
		public DateTime UpdatedOn { get; set; }
	}

	/// <summary>One asset under one requirement: confirmed (applies), its anchor, last service and computed next due.</summary>
	public sealed class AssetRequirementState : ReadinessRow
	{
		public string AssetId { get; set; }
		public string ItemId { get; set; }
		public string AssetClassId { get; set; }
		public string RequirementId { get; set; }
		public bool Applies { get; set; }
		public string ConfirmedBy { get; set; }
		public DateTime? ConfirmedOn { get; set; }
		/// <summary>Manufacture date or last test date, for a FromAnchor requirement (confirmed from the label, never guessed).</summary>
		public DateTime? AnchorOn { get; set; }
		public DateTime? LastServiceOn { get; set; }
		public int? LastResult { get; set; }
		public DateTime? NextDueOn { get; set; }
		/// <summary>The due date the AssetServiceDue event was last raised for, so the sweep raises it once per cycle.</summary>
		public DateTime? DueEmittedFor { get; set; }
		public DateTime UpdatedOn { get; set; }
	}

	/// <summary>Append-only service history of an asset.</summary>
	public sealed class AssetServiceEvent : ReadinessRow
	{
		public string AssetId { get; set; }
		public string ItemId { get; set; }
		public string AssetClassId { get; set; }
		public string RequirementId { get; set; }
		public DateTime PerformedOn { get; set; }
		public int Result { get; set; }
		public string PerformedByUserId { get; set; }
		/// <summary>The service company, as on its tag.</summary>
		public string Vendor { get; set; }
		/// <summary>The technician's name or licence number, as on the tag.</summary>
		public string Technician { get; set; }
		public string TagNumber { get; set; }
		public int Source { get; set; }
		public string RouteRunId { get; set; }
		public string ImportBatchId { get; set; }
		public string WorkOrderId { get; set; }
	}

	/// <summary>A route: one requirement recorded over the assets of a class at one inventory location in a single session.</summary>
	public sealed class AssetRouteRun : ReadinessRow
	{
		public string AssetClassId { get; set; }
		public string RequirementId { get; set; }
		public string LocationId { get; set; }
		public DateTime? CompletedOn { get; set; }
		public int Assets { get; set; }
		public int Recorded { get; set; }
		public int Failed { get; set; }
		public int Missing { get; set; }
		public DateTime UpdatedOn { get; set; }
	}

	public static class AssetDue
	{
		public static DateTime Add(DateTime from, AssetIntervalUnit unit, int interval) => unit switch
		{
			AssetIntervalUnit.Days => from.AddDays(interval),
			AssetIntervalUnit.Months => from.AddMonths(interval),
			_ => from.AddYears(interval)
		};

		/// <summary>
		/// The next due date: from the last service (or, before any, the anchor). A FromAnchor cycle stays on the anchor's calendar (manufacture or
		/// last test date, as stamped): a service counts for the cycle date it was done for when it is no earlier than the lead window before it.
		/// </summary>
		public static DateTime? Next(AssetServiceRequirement requirement, AssetRequirementState state)
		{
			if (requirement == null || state == null || !state.Applies || requirement.Interval <= 0) return null;
			var unit = (AssetIntervalUnit)requirement.IntervalUnit;
			if (requirement.Basis == (int)AssetDueBasis.FromAnchor)
			{
				if (!state.AnchorOn.HasValue) return state.LastServiceOn.HasValue ? Add(state.LastServiceOn.Value, unit, requirement.Interval) : null;
				var due = Add(state.AnchorOn.Value, unit, requirement.Interval);
				var guard = 0;
				while (state.LastServiceOn.HasValue && due <= state.LastServiceOn.Value.AddDays(Math.Max(0, requirement.LeadDays)) && guard++ < 100) due = Add(due, unit, requirement.Interval);
				return due;
			}
			var from = state.LastServiceOn ?? state.AnchorOn;
			return from.HasValue ? Add(from.Value, unit, requirement.Interval) : null;
		}

		public static AssetDueStatus Status(AssetServiceRequirement requirement, AssetRequirementState state, DateTime now)
		{
			if (state == null || !state.Applies) return AssetDueStatus.Unknown;
			if (state.LastResult is (int)AssetServiceResult.Fail or (int)AssetServiceResult.Missing) return AssetDueStatus.Failed;
			if (!state.NextDueOn.HasValue) return AssetDueStatus.Unknown;
			if (state.NextDueOn.Value < now) return AssetDueStatus.Overdue;
			return state.NextDueOn.Value <= now.AddDays(Math.Max(0, requirement?.LeadDays ?? 0)) ? AssetDueStatus.DueSoon : AssetDueStatus.Ok;
		}
	}

	/// <summary>Class presets (REQ-G6-01/05). Paraphrased schedules; the department confirms each one applies to each asset.</summary>
	public static class AssetClassPresets
	{
		public sealed class Preset
		{
			public string Name { get; set; }
			public AssetClassKind Kind { get; set; }
			public List<AssetServiceRequirement> Requirements { get; set; } = new List<AssetServiceRequirement>();
		}

		private static AssetServiceRequirement R(string name, string code, AssetIntervalUnit unit, int interval, AssetServicePerformer performer, int lead, AssetDueBasis basis = AssetDueBasis.FromLastService) =>
			new AssetServiceRequirement { Name = name, Code = code, IntervalUnit = (int)unit, Interval = interval, Performer = (int)performer, LeadDays = lead, Basis = (int)basis };

		public static IReadOnlyList<Preset> All() => new[]
		{
			new Preset { Name = "Portable fire extinguishers", Kind = AssetClassKind.Extinguisher, Requirements =
			{
				R("Monthly inspection", "monthly", AssetIntervalUnit.Months, 1, AssetServicePerformer.Member, 5),
				R("Annual maintenance", "annual", AssetIntervalUnit.Years, 1, AssetServicePerformer.Contractor, 30),
				R("6-year maintenance (stored-pressure dry chemical)", "6-year", AssetIntervalUnit.Years, 6, AssetServicePerformer.Contractor, 60, AssetDueBasis.FromAnchor),
				R("Hydrostatic test (5 years)", "hydro-5", AssetIntervalUnit.Years, 5, AssetServicePerformer.Contractor, 60, AssetDueBasis.FromAnchor),
				R("Hydrostatic test (12 years)", "hydro-12", AssetIntervalUnit.Years, 12, AssetServicePerformer.Contractor, 90, AssetDueBasis.FromAnchor)
			} },
			new Preset { Name = "Hose cabinets and standpipes", Kind = AssetClassKind.HoseCabinet, Requirements =
			{
				R("Monthly inspection", "monthly", AssetIntervalUnit.Months, 1, AssetServicePerformer.Member, 5),
				R("Annual inspection", "annual", AssetIntervalUnit.Years, 1, AssetServicePerformer.Contractor, 30)
			} },
			new Preset { Name = "Fire doors", Kind = AssetClassKind.FireDoor, Requirements = { R("Annual inspection", "annual", AssetIntervalUnit.Years, 1, AssetServicePerformer.Contractor, 30) } },
			new Preset { Name = "Emergency lighting", Kind = AssetClassKind.EmergencyLighting, Requirements =
			{
				R("Monthly test", "monthly", AssetIntervalUnit.Months, 1, AssetServicePerformer.Member, 5),
				R("Annual duration test", "annual", AssetIntervalUnit.Years, 1, AssetServicePerformer.Contractor, 30)
			} },
			new Preset { Name = "Eyewash stations and showers", Kind = AssetClassKind.EyewashShower, Requirements =
			{
				R("Weekly activation", "weekly", AssetIntervalUnit.Days, 7, AssetServicePerformer.Member, 1),
				R("Annual inspection", "annual", AssetIntervalUnit.Years, 1, AssetServicePerformer.Member, 30)
			} },
			new Preset { Name = "AEDs", Kind = AssetClassKind.Aed, Requirements = { R("Monthly readiness check", "monthly", AssetIntervalUnit.Months, 1, AssetServicePerformer.Member, 5) } },
			new Preset { Name = "Spill kits", Kind = AssetClassKind.SpillKit, Requirements = { R("Monthly contents check", "monthly", AssetIntervalUnit.Months, 1, AssetServicePerformer.Member, 5) } },
			new Preset { Name = "Portable gas detectors", Kind = AssetClassKind.GasDetector, Requirements =
			{
				R("Calibration", "calibration", AssetIntervalUnit.Months, 6, AssetServicePerformer.Member, 14)
			} }
		};
	}

	public sealed class AssetClassInput
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public AssetClassKind Kind { get; set; } = AssetClassKind.Extinguisher;
		public List<string> ItemIds { get; set; } = new List<string>();
		public bool IsActive { get; set; } = true;
	}

	public sealed class AssetRequirementInput
	{
		public string Id { get; set; }
		public string AssetClassId { get; set; }
		public string Name { get; set; }
		public string Code { get; set; }
		public AssetIntervalUnit IntervalUnit { get; set; } = AssetIntervalUnit.Years;
		public int Interval { get; set; } = 1;
		public AssetDueBasis Basis { get; set; } = AssetDueBasis.FromLastService;
		public AssetServicePerformer Performer { get; set; } = AssetServicePerformer.Member;
		public int LeadDays { get; set; } = 14;
		public bool IsActive { get; set; } = true;
	}

	public sealed class AssetConfirmInput
	{
		public string RequirementId { get; set; }
		public List<string> AssetIds { get; set; } = new List<string>();
		public bool Applies { get; set; } = true;
		/// <summary>The anchor for FromAnchor requirements (manufacture or last test date from the label).</summary>
		public DateTime? AnchorOn { get; set; }
		/// <summary>The last service already done (from the tag), to start the clock without a service event.</summary>
		public DateTime? LastServiceOn { get; set; }
	}

	public sealed class AssetServiceInput
	{
		public string AssetId { get; set; }
		public string RequirementId { get; set; }
		public DateTime? PerformedOn { get; set; }
		public AssetServiceResult Result { get; set; } = AssetServiceResult.Pass;
		public string Vendor { get; set; }
		public string Technician { get; set; }
		public string TagNumber { get; set; }
		/// <summary>Raise a corrective work order on a Fail or Missing result (Readiness Pro).</summary>
		public bool CreateWorkOrder { get; set; }
		/// <summary>
		/// The form's submission identity (a GUID rendered with the form). A resubmission or retry with the same id records once and reuses the
		/// corrective work order of the first attempt; without it each call is a new recording.
		/// </summary>
		public string RequestId { get; set; }
	}

	public sealed class AssetRow
	{
		public string AssetId { get; set; }
		public string ItemId { get; set; }
		public string ItemName { get; set; }
		public string Tag { get; set; }
		public string Serial { get; set; }
		public string LocationId { get; set; }
		public string LocationName { get; set; }
		public int Status { get; set; }
	}

	public sealed class AssetDueRow
	{
		public AssetRow Asset { get; set; }
		public AssetServiceRequirement Requirement { get; set; }
		public AssetRequirementState State { get; set; }
		public AssetDueStatus Status { get; set; }
	}

	public sealed class AssetClassView
	{
		public AssetClass Class { get; set; }
		public List<AssetServiceRequirement> Requirements { get; set; } = new List<AssetServiceRequirement>();
		public List<AssetRow> Assets { get; set; } = new List<AssetRow>();
		public List<AssetDueRow> Due { get; set; } = new List<AssetDueRow>();
		public bool Truncated { get; set; }
		/// <summary>The member may change classes and requirements: Readiness Pro and Manage work orders, the gate the service applies.</summary>
		public bool CanManage { get; set; }
		/// <summary>The member may record service (contractor import, routes): Readiness Pro, and Manage work orders or Adjust inventory.</summary>
		public bool CanRecord { get; set; }
	}

	public sealed class AssetLifecycleView
	{
		public AssetRow Asset { get; set; }
		public List<AssetDueRow> Requirements { get; set; } = new List<AssetDueRow>();
		public List<AssetServiceEvent> History { get; set; } = new List<AssetServiceEvent>();
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>();
		/// <summary>Requirement names by id for the history, including requirements of classes the asset has left (an unknown id maps to itself).</summary>
		public Dictionary<string, string> RequirementNames { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public bool CanManage { get; set; }
		/// <summary>The member may record service (Readiness Pro, and Manage work orders or Adjust inventory): the page offers the form only then.</summary>
		public bool CanRecord { get; set; }
	}

	public sealed class AssetRouteView
	{
		public AssetRouteRun Run { get; set; }
		public AssetClass Class { get; set; }
		public AssetServiceRequirement Requirement { get; set; }
		public List<AssetDueRow> Assets { get; set; } = new List<AssetDueRow>();
		public HashSet<string> RecordedAssetIds { get; set; } = new HashSet<string>();
		/// <summary>The route's size: the assets at its location now plus the ones it recorded (a live route); the stored count once completed.</summary>
		public int Total { get; set; }
		/// <summary>The member may record results and complete the route (Readiness Pro, and Manage work orders or Adjust inventory).</summary>
		public bool CanRecord { get; set; }
		/// <summary>The result the route recorded for each asset. A completed route lists exactly these assets, not the location's inventory now.</summary>
		public Dictionary<string, AssetServiceResult> Results { get; set; } = new Dictionary<string, AssetServiceResult>(StringComparer.OrdinalIgnoreCase);
		/// <summary>An open route whose location holds more assets than one read covers: the list is partial and the route cannot be completed.</summary>
		public bool Truncated { get; set; }
	}

	public sealed class AssetImportRow
	{
		public int Line { get; set; }
		public string AssetKey { get; set; }
		public string RequirementCode { get; set; }
		public DateTime? PerformedOn { get; set; }
		public AssetServiceResult? Result { get; set; }
		public string Vendor { get; set; }
		public string Technician { get; set; }
		public string TagNumber { get; set; }
		public string AssetId { get; set; }
		public string RequirementId { get; set; }
		public string Error { get; set; }
	}

	public sealed class AssetImportResult
	{
		public string BatchId { get; set; }
		public bool Committed { get; set; }
		public List<AssetImportRow> Rows { get; set; } = new List<AssetImportRow>();
		public int Valid => Rows.Count(r => r.Error == null);
		public int Invalid => Rows.Count(r => r.Error != null);
		/// <summary>
		/// The preview's identity: the text as previewed and the asset and requirement each row resolved to. A commit names it, and a commit
		/// whose rows now resolve differently (a tag moved to another asset, a requirement code reassigned) writes nothing.
		/// </summary>
		public string Digest { get; set; }
		/// <summary>The commit found a different preview than the one it named and wrote nothing; <see cref="Rows"/> is the new preview.</summary>
		public bool PreviewChanged { get; set; }
	}

	public sealed class AssetLifecycleSweepResult { public int Departments { get; set; } public int DueRaised { get; set; } public int Failures { get; set; } }
}

namespace Resgrid.Model.Services
{
	using Resgrid.Model.Readiness;

	/// <summary>
	/// Industrial ERT G6 RDY4-WE (Readiness Pro): asset classes, service requirements, per-asset confirmation, append-only service events,
	/// the due list, route mode and the contractor CSV import. Reads need Maintenance on and membership; changes need the Readiness Pro gate
	/// and Manage work orders (department-wide); recording a service event or a route result needs Adjust inventory or Manage work orders.
	/// </summary>
	public interface IAssetLifecycleService
	{
		Task<List<AssetClass>> ClassesAsync(Resgrid.Model.Checklists.ChecklistActor actor);
		/// <summary>Whether the member may manage classes and requirements (Readiness Pro and Manage work orders): pages show those commands only then.</summary>
		Task<bool> CanManageAsync(Resgrid.Model.Checklists.ChecklistActor actor);
		Task<AssetClassView> ClassAsync(Resgrid.Model.Checklists.ChecklistActor actor, string id);
		Task<string> SaveClassAsync(Resgrid.Model.Checklists.ChecklistActor actor, AssetClassInput input);
		Task<string> SaveRequirementAsync(Resgrid.Model.Checklists.ChecklistActor actor, AssetRequirementInput input);
		Task<string> AddPresetAsync(Resgrid.Model.Checklists.ChecklistActor actor, AssetClassKind kind, List<string> itemIds);
		Task<int> ConfirmAsync(Resgrid.Model.Checklists.ChecklistActor actor, AssetConfirmInput input);
		Task<AssetLifecycleView> AssetAsync(Resgrid.Model.Checklists.ChecklistActor actor, string assetId);
		Task<AssetServiceEvent> RecordAsync(Resgrid.Model.Checklists.ChecklistActor actor, AssetServiceInput input, AssetServiceSource source = AssetServiceSource.Manual, string routeRunId = null, string importBatchId = null);
		Task<List<AssetDueRow>> DueAsync(Resgrid.Model.Checklists.ChecklistActor actor, string classId = null, bool includeOk = false);
		/// <summary>
		/// The due list for a report: every active class read with the export asset limit; Complete is false when a class still held more
		/// assets, so a report shows the figures as unavailable instead of presenting a partial count.
		/// </summary>
		Task<(List<AssetDueRow> Rows, bool Complete)> DueReportAsync(Resgrid.Model.Checklists.ChecklistActor actor);
		/// <summary>The landing page's due list (the class page asset limit); Complete is false when a class held more assets than were read.</summary>
		Task<(List<AssetDueRow> Rows, bool Complete)> DueListAsync(Resgrid.Model.Checklists.ChecklistActor actor);
		Task<string> StartRouteAsync(Resgrid.Model.Checklists.ChecklistActor actor, string classId, string requirementId, string locationId);
		Task<AssetRouteView> RouteAsync(Resgrid.Model.Checklists.ChecklistActor actor, string runId);
		Task RecordRouteAsync(Resgrid.Model.Checklists.ChecklistActor actor, string runId, string assetId, AssetServiceResult result);
		Task CompleteRouteAsync(Resgrid.Model.Checklists.ChecklistActor actor, string runId);
		Task<AssetImportResult> ImportAsync(Resgrid.Model.Checklists.ChecklistActor actor, string classId, string csv, bool commit);
		/// <summary>
		/// Commits the import the user previewed: when the rows no longer resolve as in the preview named by <paramref name="previewDigest"/>,
		/// nothing is written and the result is the new preview with <see cref="AssetImportResult.PreviewChanged"/> set.
		/// </summary>
		Task<AssetImportResult> CommitImportAsync(Resgrid.Model.Checklists.ChecklistActor actor, string classId, string csv, string previewDigest);
		Task<string> RegisterCsvAsync(Resgrid.Model.Checklists.ChecklistActor actor, string classId);
		/// <summary>Worker 102, hourly: raise AssetServiceDue once per cycle when a confirmed requirement enters its lead window.</summary>
		Task<AssetLifecycleSweepResult> SweepAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}
}
