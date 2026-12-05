using System;
using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// A lifeguard agency's annual statistics in the categories of the United States Lifesaving Association's national statistics
	/// (lifeguard use case, gap G4). The totals are the sum of the finalized Daily Tower / Beach Activity Logs dated in the year;
	/// <see cref="UslaStatisticsCategory.FromReports"/> is the same category counted from the individual incident reports, as a
	/// cross-check. Counts only: no names, narratives or restricted values. Nothing here is submitted to USLA.
	/// </summary>
	public sealed class UslaAnnualStatistics
	{
		public int Year { get; set; }
		/// <summary>True for the current year: the totals run to <see cref="ThroughDate"/>, the department's today.</summary>
		public bool YearToDate { get; set; }
		/// <summary>The last department-local calendar day counted (December 31, or today for the current year).</summary>
		public DateTime ThroughDate { get; set; }
		public DateTime GeneratedOnUtc { get; set; }
		/// <summary>False when the department has no definition cloned from the daily log template; everything else is then empty.</summary>
		public bool Available { get; set; }
		public int DailyLogs { get; set; }
		/// <summary>Daily logs dated in the year that are not finalized yet, so not counted.</summary>
		public int DraftLogs { get; set; }
		/// <summary>The runner sees only the stations their role covers, so the totals may be incomplete.</summary>
		public bool GroupScoped { get; set; }
		/// <summary>The scan stopped at its record limit; some records were not counted.</summary>
		public bool Truncated { get; set; }
		public List<UslaStatisticsCategory> Categories { get; set; } = new List<UslaStatisticsCategory>();
		public List<UslaStatisticsBeach> Beaches { get; set; } = new List<UslaStatisticsBeach>();
		/// <summary>
		/// Daily log definitions that lack a USLA count field, so that category counts nothing from their logs. Each counted definition
		/// version is checked once: a field can be missing from every version counted, or from some of them only.
		/// </summary>
		public List<UslaMissingField> MissingFields { get; set; } = new List<UslaMissingField>();
		public List<string> DefinitionNames { get; set; } = new List<string>();
	}

	/// <summary>A USLA count field missing from the pinned versions of a daily log definition that had logs counted.</summary>
	public sealed class UslaMissingField
	{
		public string DefinitionName { get; set; }
		/// <summary>The daily log field key (the category).</summary>
		public string FieldKey { get; set; }
		/// <summary>The definition versions without the field, ascending; empty when no counted version has it.</summary>
		public List<int> Versions { get; set; } = new List<int>();
	}

	public sealed class UslaStatisticsCategory
	{
		/// <summary>The daily log field key (RecordTemplateCatalog.LifeguardUslaCountFields).</summary>
		public string Key { get; set; }
		/// <summary>The category as USLA names it.</summary>
		public string UslaLabel { get; set; }
		/// <summary>The department's label of the daily log field.</summary>
		public string FieldLabel { get; set; }
		/// <summary>The sum of the logs' values. For a currency category it means something only when <see cref="TotalsByCurrency"/> has one code.</summary>
		public decimal Total { get; set; }
		/// <summary>The same category counted from individual reports; null when no report kind counts it or the department has no such definition.</summary>
		public decimal? FromReports { get; set; }
		/// <summary>
		/// Currency categories (the vessel value): the logs' amounts by ISO currency code. Each stored amount keeps its own code, so amounts
		/// in different currencies are totalled separately and never shown as one figure.
		/// </summary>
		public Dictionary<string, decimal> TotalsByCurrency { get; set; } = new Dictionary<string, decimal>(StringComparer.Ordinal);
		/// <summary>The individual reports' amounts by currency code, as <see cref="TotalsByCurrency"/>.</summary>
		public Dictionary<string, decimal> FromReportsByCurrency { get; set; } = new Dictionary<string, decimal>(StringComparer.Ordinal);
	}

	public sealed class UslaStatisticsBeach
	{
		/// <summary>The station group id, or empty when a log names no beach.</summary>
		public string Key { get; set; }
		public string Name { get; set; }
		public int DailyLogs { get; set; }
		public Dictionary<string, decimal> Totals { get; set; } = new Dictionary<string, decimal>(StringComparer.Ordinal);
	}

	/// <summary>The USLA statistics cannot be built for this department (Records off, or no lifeguard daily log definition).</summary>
	public sealed class UslaStatisticsUnavailableException : Exception
	{
		public UslaStatisticsUnavailableException(string message) : base(message) { }
	}
}
