using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>The interval an objective measures (R19). Seconds, from the call's own times and its units' and members' statuses.</summary>
	public enum ResponseObjectiveMetrics
	{
		/// <summary>Call logged → first dispatch (alarm handling).</summary>
		AlarmHandling = 1,
		/// <summary>First dispatch → first unit en route (turnout).</summary>
		Turnout = 2,
		/// <summary>First unit en route → first unit on scene (travel).</summary>
		Travel = 3,
		/// <summary>First dispatch → first unit on scene.</summary>
		DispatchToArrival = 4,
		/// <summary>Call logged → first unit on scene.</summary>
		CallToArrival = 5,
		/// <summary>First dispatch → the moment <see cref="ResponseObjective.MinimumStaff"/> members are on scene (staff assembled).</summary>
		StaffAssembled = 6
	}

	/// <summary>One objective: a time for an interval and the share of calls that should meet it.</summary>
	public sealed class ResponseObjective
	{
		public string Key { get; set; }
		public string Name { get; set; }
		/// <summary><see cref="ResponseObjectiveMetrics"/>.</summary>
		public int Metric { get; set; }
		public int Seconds { get; set; }
		/// <summary>Target share of calls, 1-100 (90 = the 90th-percentile objective).</summary>
		public decimal TargetPercent { get; set; } = 90m;
		/// <summary>StaffAssembled: members on scene.</summary>
		public int MinimumStaff { get; set; }
		/// <summary>Only calls of these types (case-insensitive names); empty = every type.</summary>
		public List<string> CallTypes { get; set; } = new List<string>();
		/// <summary>Only calls of these priorities (department priority ids); empty = every priority.</summary>
		public List<int> Priorities { get; set; } = new List<int>();
		/// <summary>Only calls a unit of these station groups was dispatched to (a demand zone's first-due stations); empty = every call.</summary>
		public List<int> GroupIds { get; set; } = new List<int>();
		public bool Enabled { get; set; } = true;
	}

	/// <summary>The department's objective set (pack "response-objectives").</summary>
	public sealed class ResponseObjectiveSet
	{
		public const int MaxObjectives = 40;

		public string Name { get; set; }
		/// <summary><see cref="ResponseObjectivePresets"/> it was made from (shown with its source and edition).</summary>
		public string PresetKey { get; set; }
		public List<ResponseObjective> Objectives { get; set; } = new List<ResponseObjective>();

		public List<string> Validate()
		{
			var errors = new List<string>();
			if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100) errors.Add("Name");
			var objectives = Objectives ?? new List<ResponseObjective>();
			if (objectives.Count == 0 || objectives.Count > MaxObjectives) errors.Add("Objectives");
			var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var o in objectives)
			{
				if (o == null) { errors.Add("Objective"); continue; }
				if (string.IsNullOrWhiteSpace(o.Key) || o.Key.Length > 50 || !keys.Add(o.Key.Trim())) errors.Add("ObjectiveKey");
				if (string.IsNullOrWhiteSpace(o.Name) || o.Name.Length > 100) errors.Add("ObjectiveName:" + o.Key);
				if (!Enum.IsDefined(typeof(ResponseObjectiveMetrics), o.Metric)) errors.Add("ObjectiveMetric:" + o.Key);
				if (o.Seconds <= 0 || o.Seconds > 24 * 3600) errors.Add("ObjectiveSeconds:" + o.Key);
				if (o.TargetPercent <= 0 || o.TargetPercent > 100) errors.Add("ObjectiveTarget:" + o.Key);
				if (o.Metric == (int)ResponseObjectiveMetrics.StaffAssembled && (o.MinimumStaff < 1 || o.MinimumStaff > 500)) errors.Add("ObjectiveStaff:" + o.Key);
			}
			return errors.Distinct().ToList();
		}
	}

	/// <summary>
	/// Starter objective sets in the style of NFPA 1710 (career) and NFPA 1720 (volunteer) with editable values and their source and edition.
	/// Resgrid reports how calls measured against the department's own objectives; it never states that a department complies with a standard.
	/// </summary>
	public static class ResponseObjectivePresets
	{
		public const string Nfpa1710Style = "nfpa-1710-style";
		public const string Nfpa1720Style = "nfpa-1720-style";
		public const string Custom = "custom";

		public static readonly IReadOnlyList<string> All = new[] { Nfpa1710Style, Nfpa1720Style, Custom };

		public const string Nfpa1710Source = "Values in the style of NFPA 1710 (2020 edition), §4.1.2: alarm processing 64 s, turnout 60 s (EMS) / 80 s (fire), travel 240 s (first engine) and 480 s (ALS), 90% of the time; NFPA 1750 (2026) consolidates 1710 and 1720. Confirm against the edition your authority having jurisdiction adopted";
		public const string Nfpa1720Source = "Values in the style of NFPA 1720 (2020 edition), Table 4.3.2: staff and response time by demand zone, timed from completed dispatch notification; NFPA 1750 (2026) consolidates 1710 and 1720. Confirm against the edition your authority having jurisdiction adopted and map each zone to its stations";

		public static string SourceOf(string key) => key switch
		{
			Nfpa1710Style => Nfpa1710Source,
			Nfpa1720Style => Nfpa1720Source,
			_ => string.Empty
		};

		public static ResponseObjectiveSet Build(string key)
		{
			switch (key)
			{
				case Nfpa1710Style:
					return new ResponseObjectiveSet
					{
						Name = "Response objectives (NFPA 1710 style)", PresetKey = key,
						Objectives = new List<ResponseObjective>
						{
							new ResponseObjective { Key = "alarm-processing", Name = "Alarm processing", Metric = (int)ResponseObjectiveMetrics.AlarmHandling, Seconds = 64, TargetPercent = 90m },
							// Pick the EMS and the fire call types on each turnout objective so a call is measured against one of them.
							new ResponseObjective { Key = "turnout-ems", Name = "Turnout, EMS", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 60, TargetPercent = 90m },
							new ResponseObjective { Key = "turnout-fire", Name = "Turnout, fire and special operations", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 80, TargetPercent = 90m },
							new ResponseObjective { Key = "travel-first", Name = "Travel, first arriving unit", Metric = (int)ResponseObjectiveMetrics.Travel, Seconds = 240, TargetPercent = 90m },
							// ALS travel applies to ALS calls only: pick the call types before enabling it.
							new ResponseObjective { Key = "travel-als", Name = "Travel, ALS unit", Metric = (int)ResponseObjectiveMetrics.Travel, Seconds = 480, TargetPercent = 90m, Enabled = false }
						}
					};
				case Nfpa1720Style:
					return new ResponseObjectiveSet
					{
						Name = "Response objectives (NFPA 1720 style)", PresetKey = key,
						Objectives = new List<ResponseObjective>
						{
							new ResponseObjective { Key = "urban", Name = "Urban zone", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 9 * 60, TargetPercent = 90m, MinimumStaff = 15 },
							new ResponseObjective { Key = "suburban", Name = "Suburban zone", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 10 * 60, TargetPercent = 80m, MinimumStaff = 10 },
							new ResponseObjective { Key = "rural", Name = "Rural zone", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 14 * 60, TargetPercent = 80m, MinimumStaff = 6 },
							// Remote zones (travel of 8 miles or more): 4 staff, with the time depending on travel distance; set your own time.
							new ResponseObjective { Key = "remote", Name = "Remote zone", Metric = (int)ResponseObjectiveMetrics.StaffAssembled, Seconds = 30 * 60, TargetPercent = 90m, MinimumStaff = 4, Enabled = false }
						}
					};
				default:
					return new ResponseObjectiveSet
					{
						Name = "Response objectives", PresetKey = Custom,
						Objectives = new List<ResponseObjective> { new ResponseObjective { Key = "turnout", Name = "Turnout", Metric = (int)ResponseObjectiveMetrics.Turnout, Seconds = 90, TargetPercent = 90m } }
					};
			}
		}
	}

	/// <summary>One call's times for the objectives (UTC instants).</summary>
	public sealed class ResponseCallSample
	{
		public int CallId { get; set; }
		public string Number { get; set; }
		public string Type { get; set; }
		public int Priority { get; set; }
		public DateTime LoggedOnUtc { get; set; }
		public DateTime? FirstDispatchUtc { get; set; }
		public DateTime? FirstEnrouteUtc { get; set; }
		public DateTime? FirstOnSceneUtc { get; set; }
		/// <summary>Each member's first on-scene time on the call.</summary>
		public List<DateTime> StaffOnSceneUtc { get; set; } = new List<DateTime>();
		/// <summary>Station groups of the units dispatched to the call.</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();
		/// <summary>A dispatch source (personnel, group or role dispatches) could not be read: the first dispatch is unknown, so no interval that
		/// starts or ends at it is measured.</summary>
		public bool DispatchUnknown { get; set; }
		/// <summary>The units or the group dispatches could not be read: <see cref="GroupIds"/> may be missing groups, so a group-scoped objective
		/// cannot leave the call out.</summary>
		public bool GroupsUnknown { get; set; }
		/// <summary>The members' statuses could not be read: <see cref="StaffOnSceneUtc"/> is unknown, not "nobody arrived".</summary>
		public bool StaffUnknown { get; set; }
	}

	public sealed class ResponseObjectiveResult
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int Metric { get; set; }
		public int Seconds { get; set; }
		public decimal TargetPercent { get; set; }
		public int MinimumStaff { get; set; }
		/// <summary>Calls in scope.</summary>
		public int CallsInScope { get; set; }
		/// <summary>Calls with the times the metric needs.</summary>
		public int Samples { get; set; }
		/// <summary>Calls in scope without those times (not counted).</summary>
		public int NoData { get; set; }
		/// <summary>StaffAssembled: calls where fewer than the minimum ever arrived (counted, as not meeting the objective).</summary>
		public int NeverAssembled { get; set; }
		public int MetCount { get; set; }
		/// <summary>Share of samples within the time, 0-100.</summary>
		public decimal MetPercent { get; set; }
		/// <summary>The time at the objective's target percentile (nearest rank), seconds.</summary>
		public double? TimeAtTargetSeconds { get; set; }
		/// <summary>The share within the time reached the target share (the objective was met for this period).</summary>
		public bool ObjectiveMet { get; set; }
	}

	/// <summary>Measures calls against objectives (pure).</summary>
	public static class ResponseObjectiveEvaluator
	{
		public static bool InScope(ResponseObjective objective, ResponseCallSample call) => InScope(objective, call, true);

		private static bool InScope(ResponseObjective objective, ResponseCallSample call, bool checkGroups)
		{
			if (objective == null || call == null) return false;
			if (objective.CallTypes != null && objective.CallTypes.Count > 0
				&& !objective.CallTypes.Any(t => !string.IsNullOrWhiteSpace(t) && string.Equals(t.Trim(), call.Type?.Trim(), StringComparison.OrdinalIgnoreCase)))
				return false;
			if (objective.Priorities != null && objective.Priorities.Count > 0 && !objective.Priorities.Contains(call.Priority)) return false;
			if (checkGroups && objective.GroupIds != null && objective.GroupIds.Count > 0 && (call.GroupIds == null || !objective.GroupIds.Any(call.GroupIds.Contains)))
				return false;
			return true;
		}

		/// <summary>
		/// A call <see cref="InScope(ResponseObjective, ResponseCallSample)"/> leaves out only by its station groups while those could not be read
		/// (<see cref="ResponseCallSample.GroupsUnknown"/>): it may belong to the objective, so it is counted as no data, never as out of scope.
		/// </summary>
		public static bool ScopeUnknown(ResponseObjective objective, ResponseCallSample call) =>
			call != null && call.GroupsUnknown && objective?.GroupIds != null && objective.GroupIds.Count > 0 && !InScope(objective, call, true) && InScope(objective, call, false);

		/// <summary>The metric starts or ends at the first dispatch.</summary>
		private static bool NeedsDispatch(int metric) =>
			metric == (int)ResponseObjectiveMetrics.AlarmHandling || metric == (int)ResponseObjectiveMetrics.Turnout || metric == (int)ResponseObjectiveMetrics.DispatchToArrival ||
			metric == (int)ResponseObjectiveMetrics.StaffAssembled;

		/// <summary>The interval in seconds, or null when the call lacks the times (StaffAssembled: null also when the staff never assembled) or a
		/// source the metric needs could not be read.</summary>
		public static double? Measure(ResponseObjective objective, ResponseCallSample call)
		{
			static double? Between(DateTime? a, DateTime? b) => a.HasValue && b.HasValue && b.Value >= a.Value ? (b.Value - a.Value).TotalSeconds : null;
			if (call.DispatchUnknown && NeedsDispatch(objective.Metric)) return null;
			if (call.StaffUnknown && objective.Metric == (int)ResponseObjectiveMetrics.StaffAssembled) return null;
			switch ((ResponseObjectiveMetrics)objective.Metric)
			{
				case ResponseObjectiveMetrics.AlarmHandling: return Between(call.LoggedOnUtc, call.FirstDispatchUtc);
				case ResponseObjectiveMetrics.Turnout: return Between(call.FirstDispatchUtc, call.FirstEnrouteUtc);
				case ResponseObjectiveMetrics.Travel: return Between(call.FirstEnrouteUtc, call.FirstOnSceneUtc);
				case ResponseObjectiveMetrics.DispatchToArrival: return Between(call.FirstDispatchUtc, call.FirstOnSceneUtc);
				case ResponseObjectiveMetrics.CallToArrival: return Between(call.LoggedOnUtc, call.FirstOnSceneUtc);
				case ResponseObjectiveMetrics.StaffAssembled:
					if (!call.FirstDispatchUtc.HasValue || objective.MinimumStaff < 1) return null;
					var arrivals = (call.StaffOnSceneUtc ?? new List<DateTime>()).Where(t => t >= call.FirstDispatchUtc.Value).OrderBy(t => t).ToList();
					return arrivals.Count >= objective.MinimumStaff ? (arrivals[objective.MinimumStaff - 1] - call.FirstDispatchUtc.Value).TotalSeconds : null;
				default: return null;
			}
		}

		public static ResponseObjectiveResult Evaluate(ResponseObjective objective, IEnumerable<ResponseCallSample> calls)
		{
			var result = new ResponseObjectiveResult
			{
				Key = objective.Key, Name = objective.Name, Metric = objective.Metric, Seconds = objective.Seconds, TargetPercent = objective.TargetPercent,
				MinimumStaff = objective.MinimumStaff
			};
			var samples = new List<double>();
			foreach (var call in calls ?? Enumerable.Empty<ResponseCallSample>())
			{
				if (!InScope(objective, call))
				{
					// Left out only by station groups that could not be read: the call may belong here, so it is no data rather than dropped.
					if (!ScopeUnknown(objective, call)) continue;
					result.CallsInScope++;
					result.NoData++;
					continue;
				}
				result.CallsInScope++;
				var value = Measure(objective, call);
				if (value.HasValue) { samples.Add(value.Value); continue; }
				// A dispatched call whose staff never reached the minimum did not meet the objective; it is a sample that failed, not missing data.
				// Only when the dispatches and the members' statuses were read: an unread source is no data, never a failure.
				if (objective.Metric == (int)ResponseObjectiveMetrics.StaffAssembled && call.FirstDispatchUtc.HasValue && objective.MinimumStaff > 0
				    && !call.DispatchUnknown && !call.StaffUnknown)
				{
					result.NeverAssembled++;
					samples.Add(double.PositiveInfinity);
					continue;
				}
				result.NoData++;
			}
			result.Samples = samples.Count;
			result.MetCount = samples.Count(s => s <= objective.Seconds);
			result.MetPercent = samples.Count == 0 ? 0m : ShiftPackMath.Round(result.MetCount * 100m / samples.Count, 1);
			var atTarget = ShiftPackMath.NearestRank(samples, (double)objective.TargetPercent);
			result.TimeAtTargetSeconds = atTarget.HasValue && !double.IsInfinity(atTarget.Value) ? ShiftPackMath.Round(atTarget.Value, 0) : null;
			result.ObjectiveMet = samples.Count > 0 && result.MetPercent >= objective.TargetPercent;
			return result;
		}
	}
}
