using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM9 ECC pack (free, shifts plan SM9, R18): console position presets turned into SM3 positions, CTO/trainee pairing checked against
	/// the roster ahead, and the net-available-hours / FTE calculator (RETAINS method). Department admins only; every call throws
	/// <see cref="ShiftPackException"/> (404 PackDisabled while Shifts.EccPack or the Shifts module is off, 403 PermissionRequired, 400 InvalidSettings,
	/// 409 Conflict).
	/// </summary>
	public interface IEccPackService
	{
		Task<EccPackView> GetAsync(int departmentId, string userId);

		/// <summary>Validates role and shift ids against the department, then saves through <see cref="IShiftPacksService.SaveSettingsAsync{T}"/>.</summary>
		Task<int> SaveSettingsAsync(int departmentId, string userId, EccPackSettings settings, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>The calculator on any input (nothing saved); 400 InvalidSettings with the input's validation codes.</summary>
		NetAvailableHoursResult Calculate(NetAvailableHoursInput input);

		/// <summary>
		/// Adds the chosen console presets to a shift as SM3 positions through <see cref="IShiftPositionsService"/> (which applies Shifts.Rotations and
		/// Manage Rotations). A preset whose name the shift already has (any case), or that was added to it before (by <see cref="ShiftPosition.PresetKey"/>,
		/// renamed or not), is reported as existing; two requests adding the same preset at once insert it once (M0464's unique index on the key).
		/// </summary>
		Task<EccPositionsResult> AddConsolePositionsAsync(int departmentId, string userId, int shiftId, IReadOnlyCollection<string> presetKeys,
			CancellationToken cancellationToken = default);

		/// <summary>Trainees on a shift day in the next <paramref name="days"/> days (department local, today first) without a CTO.</summary>
		Task<EccPairingView> GetPairingFindingsAsync(int departmentId, string userId, int days, CancellationToken cancellationToken = default);
	}

	/// <summary>Shifts SM9 EMS demand pack (free, R18): the hour-of-week demand curve and unit hour utilization. Department admins only.</summary>
	public interface IEmsDemandService
	{
		Task<EmsDemandView> GetAsync(int departmentId, string userId);

		Task<int> SaveSettingsAsync(int departmentId, string userId, EmsDemandSettings settings, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>The curve over the settings' weeks up to the start of today (department local): call starts and unit committed time.</summary>
		Task<EmsDemandCurveView> BuildCurveAsync(int departmentId, string userId, CancellationToken cancellationToken = default);
	}

	/// <summary>Shifts SM9 EOC pack (free, R22): activation levels → positions, depth targets and operational periods. Department admins only.</summary>
	public interface IEocPackService
	{
		/// <summary>The saved settings, or the NIMS-style preset when the department never saved any.</summary>
		Task<EocPackView> GetAsync(int departmentId, string userId);

		Task<int> SaveSettingsAsync(int departmentId, string userId, EocPackSettings settings, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>The plan of a level with a period template: qualified active members per role, depth, gaps and the periods. 400 when the level or
		/// template is unknown.</summary>
		Task<EocActivationPlan> PlanAsync(int departmentId, string userId, int level, string templateKey, DateTime startDayLocal, int periodCount);
	}

	/// <summary>
	/// Shifts SM9 SAR/WL deployment rotation alerts (free, R20): who is deployed (Business Ops deployments, Active or Demobilizing) and their day
	/// count, the alert settings, and the daily sweep (worker 106) that sends the latest due alert day per member once.
	/// </summary>
	public interface IDeploymentAlertsService
	{
		Task<DeploymentAlertsView> GetAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		Task<int> SaveSettingsAsync(int departmentId, string userId, DeploymentAlertSettings settings, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>
		/// Every department with an Active or Demobilizing deployment and the pack on, once per department-local day after the morning send hour:
		/// each deployed member's latest due alert day is claimed (unique row) and sent; earlier due days are recorded and never sent. Bounded and
		/// exception-safe per department. Returns alerts sent.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>One department's sweep (the testable core of <see cref="RunAsync"/>); returns alerts sent.</summary>
		Task<int> SweepDepartmentAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default);
	}

	public sealed class EccPackView
	{
		public EccPackSettings Settings { get; set; }
		/// <summary>0 when never saved.</summary>
		public int Revision { get; set; }
		/// <summary>The saved calculator's result.</summary>
		public NetAvailableHoursResult Calculator { get; set; }
		public IReadOnlyList<EccConsolePreset> ConsolePresets { get; set; }
		public string Source { get; set; }
	}

	public enum EccPositionOutcomes
	{
		Added = 0,
		/// <summary>The shift already has a position with the preset's name.</summary>
		Exists = 1,
		Failed = 2,
		/// <summary>Not a preset key.</summary>
		Unknown = 3
	}

	public sealed class EccPositionOutcome
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public EccPositionOutcomes Outcome { get; set; }
		/// <summary>The positions service's error (<see cref="RotationErrors"/>) when it refused.</summary>
		public string Error { get; set; }
		public int? ShiftPositionId { get; set; }
	}

	public sealed class EccPositionsResult
	{
		public int ShiftId { get; set; }
		public List<EccPositionOutcome> Positions { get; set; } = new List<EccPositionOutcome>();
	}

	public sealed class EccPairingView
	{
		/// <summary>Pairing is on and both role lists are set.</summary>
		public bool Configured { get; set; }
		public int Days { get; set; }
		public DateTime FromLocal { get; set; }
		public DateTime ToLocal { get; set; }
		/// <summary>Shift days checked.</summary>
		public int ShiftDays { get; set; }
		/// <summary>Same position was asked for, but the seat fill of some days could not be read (Shifts.Rotations off or a read failed).</summary>
		public bool PositionsUnavailable { get; set; }
		public List<PairingFinding> Findings { get; set; } = new List<PairingFinding>();
	}

	public sealed class EmsDemandView
	{
		public EmsDemandSettings Settings { get; set; }
		public int Revision { get; set; }
		/// <summary>The department's call type names.</summary>
		public List<string> CallTypes { get; set; } = new List<string>();
		/// <summary>The department's unit type names.</summary>
		public List<string> UnitTypes { get; set; } = new List<string>();
	}

	public sealed class EmsDemandCurveView
	{
		public EmsDemandSettings Settings { get; set; }
		public DemandCurve Curve { get; set; }
		/// <summary>Unit commitments counted (after the unit type filter).</summary>
		public int Commitments { get; set; }
		/// <summary>The department's time zone id the hours are in.</summary>
		public string TimeZone { get; set; }
	}

	public sealed class EocPackView
	{
		public EocPackSettings Settings { get; set; }
		public int Revision { get; set; }
		/// <summary>Nothing saved yet: <see cref="Settings"/> is the NIMS-style preset.</summary>
		public bool IsPreset { get; set; }
		public string Source { get; set; }
		/// <summary>Department role id → name.</summary>
		public Dictionary<int, string> Roles { get; set; } = new Dictionary<int, string>();
		public int ActiveMembers { get; set; }
	}

	public sealed class DeploymentAlertsView
	{
		/// <summary>The saved settings, or the NWCG preset as a suggestion when nothing is saved (nothing is sent until saved).</summary>
		public DeploymentAlertSettings Settings { get; set; }
		public int Revision { get; set; }
		public string Source { get; set; }
		public DateTime TodayLocal { get; set; }
		public List<DeploymentDayCount> Members { get; set; } = new List<DeploymentDayCount>();
		/// <summary>Deployments Active or Demobilizing.</summary>
		public int Deployments { get; set; }
		/// <summary>Deployments whose members <see cref="Members"/> lists: the most recent, at most the page's limit (the sweep still reaches every one).</summary>
		public int DeploymentsShown { get; set; }
	}
}
