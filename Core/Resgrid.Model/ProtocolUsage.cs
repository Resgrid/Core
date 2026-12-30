using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>Where a protocol was read (ProtocolUsageDaily.Surface). Persisted: append only.</summary>
	public enum ProtocolUsageSurfaces
	{
		/// <summary>The web app (the protocol reading view, a call's protocols).</summary>
		Web = 0,

		/// <summary>The v4 API (Omni and the other apps).</summary>
		Api = 1
	}

	/// <summary>
	/// P5 analytics: how often each protocol version was read, counted per department, protocol, version, surface and UTC day. Never
	/// names who read it.
	/// <list type="bullet">
	/// <item><see cref="Opens"/>: every time a member opened the protocol to read it (the reading view, the v4 protocol read).</item>
	/// <item><see cref="Readers"/>: the members who opened it that day, each counted once a day.</item>
	/// <item><see cref="Views"/>: the members who saw it on a call that day (a call's protocols on the web or through v4), each counted once a
	/// day, so an app that refreshes a call does not inflate it.</item>
	/// </list>
	/// No foreign keys: department deletion clears it (UnlinkedDepartmentCleanup on both databases).
	/// </summary>
	[Table("ProtocolUsageDaily")]
	public class ProtocolUsageDaily : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public long ProtocolUsageDailyId { get; set; }

		public int DepartmentId { get; set; }

		public int DispatchProtocolId { get; set; }

		/// <summary>The version read; 0 when the protocol had no version (a protocol older than P1 that was never backfilled).</summary>
		public int ProtocolVersionId { get; set; }

		/// <summary><see cref="ProtocolUsageSurfaces"/>.</summary>
		public int Surface { get; set; }

		/// <summary>The UTC day counted.</summary>
		public DateTime Day { get; set; }

		public int Opens { get; set; }

		public int Readers { get; set; }

		public int Views { get; set; }

		public DateTime LastSeenOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ProtocolUsageDailyId; }
			set { ProtocolUsageDailyId = Convert.ToInt64(value); }
		}

		[NotMapped]
		public string TableName => "ProtocolUsageDaily";

		[NotMapped]
		public string IdName => "ProtocolUsageDailyId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>One protocol version's reads summed over a period.</summary>
	public sealed class ProtocolUsageSummaryRow
	{
		public int DispatchProtocolId { get; set; }
		public int ProtocolVersionId { get; set; }
		public int Opens { get; set; }
		public int Readers { get; set; }
		public int Views { get; set; }
	}

	/// <summary>The department's reads on one UTC day.</summary>
	public sealed class ProtocolUsageDayTotal
	{
		public DateTime Day { get; set; }
		public int Opens { get; set; }
		public int Readers { get; set; }
		public int Views { get; set; }
	}

	/// <summary>The read counts the analytics add to their rows (pure, so tests pin it).</summary>
	public static class ProtocolUsageMath
	{
		/// <summary>
		/// Adds the period's reads to the report: each protocol row's opens, readers and call views, each version's opens, the totals and
		/// the daily series (every day of the period, zero-filled, oldest first).
		/// </summary>
		public static void Apply(ProtocolAnalyticsReport report, IEnumerable<ProtocolUsageSummaryRow> summary, IEnumerable<ProtocolUsageDayTotal> days)
		{
			if (report == null)
				return;

			var rows = (summary ?? Enumerable.Empty<ProtocolUsageSummaryRow>()).Where(r => r != null).ToList();
			var byProtocol = rows.ToLookup(r => r.DispatchProtocolId);
			foreach (var row in report.Rows)
			{
				var reads = byProtocol[row.DispatchProtocolId].ToList();
				row.Opens = reads.Sum(r => r.Opens);
				row.Readers = reads.Sum(r => r.Readers);
				row.CallViews = reads.Sum(r => r.Views);
				foreach (var version in reads.GroupBy(r => r.ProtocolVersionId))
				{
					var versionId = version.Key > 0 ? (int?)version.Key : null;
					var usage = row.Versions.FirstOrDefault(v => v.ProtocolVersionId == versionId);
					if (usage == null)
					{
						usage = new ProtocolVersionUsage { ProtocolVersionId = versionId };
						row.Versions.Add(usage);
					}
					usage.Opens += version.Sum(r => r.Opens);
				}
			}

			report.TotalOpens = report.Rows.Sum(r => r.Opens);
			report.TotalReaders = report.Rows.Sum(r => r.Readers);
			report.TotalCallViews = report.Rows.Sum(r => r.CallViews);

			var byDay = (days ?? Enumerable.Empty<ProtocolUsageDayTotal>()).Where(d => d != null).GroupBy(d => d.Day.Date)
				.ToDictionary(g => g.Key, g => new ProtocolUsageDayTotal { Day = g.Key, Opens = g.Sum(d => d.Opens), Readers = g.Sum(d => d.Readers), Views = g.Sum(d => d.Views) });
			report.Daily = new List<ProtocolUsageDayTotal>();
			var last = report.ToUtc.Date == report.ToUtc ? report.ToUtc.Date.AddDays(-1) : report.ToUtc.Date;
			for (var day = report.FromUtc.Date; day <= last && report.Daily.Count <= ProtocolAnalytics.MaxPeriodDays; day = day.AddDays(1))
				report.Daily.Add(byDay.TryGetValue(day, out var total) ? total : new ProtocolUsageDayTotal { Day = day });
		}
	}
}
