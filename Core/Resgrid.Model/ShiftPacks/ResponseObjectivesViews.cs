using System;
using System.Collections.Generic;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>What the response objectives pages need first: whether the pack is on for a department admin, and the objective set.</summary>
	public sealed class ResponseObjectivesContext
	{
		/// <summary>The pack is on and the caller is a department admin (who configure and read the report).</summary>
		public bool Enabled { get; set; }

		/// <summary>The department's objective set; null until one is saved.</summary>
		public ResponseObjectiveSet Set { get; set; }

		public int Revision { get; set; }

		public DateTime TodayLocal { get; set; }
	}

	/// <summary>
	/// The response-objective report (R19) for a department-local date range: per objective the calls in scope, the samples, the share that met
	/// the objective and the time at the objective's percentile. Resgrid measures the department's calls against the department's own objectives;
	/// it never states compliance with a standard.
	/// </summary>
	public sealed class ResponseObjectivesReport
	{
		/// <summary>First and last department-local day of the range (both inclusive).</summary>
		public DateTime From { get; set; }
		public DateTime To { get; set; }

		/// <summary>Calls logged in the range (deleted calls left out).</summary>
		public int Calls { get; set; }

		/// <summary>The range held more than <see cref="ResponseObjectivesLimits.MaxCalls"/> calls: the first ones were measured.</summary>
		public bool Truncated { get; set; }

		public string SetName { get; set; }
		public string PresetKey { get; set; }

		/// <summary>One result per enabled objective, in set order.</summary>
		public List<ResponseObjectiveResult> Results { get; set; } = new List<ResponseObjectiveResult>();

		/// <summary>Sources that could not be read ("personnel dispatches", "group dispatches", "role dispatches", "units", "personnel statuses"): the
		/// metrics and group scopes that need them count as no data.</summary>
		public List<string> NotRead { get; set; } = new List<string>();

		/// <summary>Every call in the range was measured from every source: not truncated and nothing in <see cref="NotRead"/>.</summary>
		public bool Complete => !Truncated && (NotRead == null || NotRead.Count == 0);
	}

	public static class ResponseObjectivesLimits
	{
		/// <summary>The longest range one report covers.</summary>
		public const int MaxRangeDays = 366;

		/// <summary>The earliest and latest years a report range may touch.</summary>
		public const int MinYear = 2000;
		public const int MaxYear = 2200;

		/// <summary>The most calls one report measures.</summary>
		public const int MaxCalls = 25_000;

		/// <summary>The scheduled delivery (ReportTypes 23) covers the last 30 days.</summary>
		public const int ScheduledRangeDays = 30;
	}
}
