using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.FireProtection;

namespace Resgrid.Model.Readiness
{
	/// <summary>
	/// A row of the small readiness registers (Industrial ERT G3/G5, M0424-M0426): fire-protection impairments, fire watches and their
	/// rounds, and the scan labels. Every row has a GUID text id and a department; the generic <c>IReadinessRowRepository</c> reads and
	/// writes them by the table named in <see cref="ReadinessTables"/>. These registers hold operational data only (ids, states, types,
	/// times, counts, locations and names: the 2026-10-17 ADP rule), so no column is in the protected-field catalog.
	/// </summary>
	public abstract class ReadinessRow : IEntity
	{
		[NotMapped, Newtonsoft.Json.JsonIgnore] public object IdValue { get => Id; set => Id = (string)value; }
		[NotMapped, Newtonsoft.Json.JsonIgnore] public string TableName => ReadinessTables.All[GetType()];
		[NotMapped, Newtonsoft.Json.JsonIgnore] public string IdName => "Id";
		[NotMapped, Newtonsoft.Json.JsonIgnore] public int IdType => 1;
		[NotMapped, Newtonsoft.Json.JsonIgnore] public IEnumerable<string> IgnoredProperties => new[] { "IdValue", "TableName", "IdName", "IdType", "IgnoredProperties" };
		public string Id { get; set; }
		public int DepartmentId { get; set; }
		public DateTime CreatedOn { get; set; }
		public string CreatedBy { get; set; }
	}

	public static class ReadinessTables
	{
		public static readonly IReadOnlyDictionary<Type, string> All = new Dictionary<Type, string>
		{
			[typeof(FireImpairment)] = "FireImpairments",
			[typeof(FireImpairmentSystem)] = "FireImpairmentSystems",
			[typeof(FireImpairmentInterval)] = "FireImpairmentIntervals",
			[typeof(FireImpairmentNotification)] = "FireImpairmentNotifications",
			[typeof(FireWatchType)] = "FireWatchTypes",
			[typeof(FireWatch)] = "FireWatches",
			[typeof(FireWatchWatcher)] = "FireWatchWatchers",
			[typeof(FireWatchCheckpoint)] = "FireWatchCheckpoints",
			[typeof(FireWatchRound)] = "FireWatchRounds",
			[typeof(FireWatchEvent)] = "FireWatchEvents",
			[typeof(ReadinessLabel)] = "ReadinessLabels",
			[typeof(AssetClass)] = "AssetClasses",
			[typeof(AssetServiceRequirement)] = "AssetServiceRequirements",
			[typeof(AssetRequirementState)] = "AssetRequirementStates",
			[typeof(AssetServiceEvent)] = "AssetServiceEvents",
			[typeof(AssetRouteRun)] = "AssetRouteRuns"
		};

		/// <summary>Rows written once and never changed (the evidence trail). The repository refuses an update of these.</summary>
		public static readonly IReadOnlyCollection<Type> AppendOnly = new HashSet<Type>
		{
			typeof(FireImpairmentNotification), typeof(FireWatchRound), typeof(FireWatchEvent), typeof(AssetServiceEvent)
		};
	}

	/// <summary>What a scan label points at (G5 M3 / RDY2). QR codes now; NFC tags carry the same /r/{code} URL on demand (R-D14).</summary>
	public enum ReadinessLabelTarget
	{
		InventoryAsset = 1,
		InventoryLocation = 2,
		Unit = 3,
		FireWatchCheckpoint = 4,
		ChecklistDefinition = 5,
		Station = 6
	}

	/// <summary>
	/// A printed or engraved label (QR) whose URL is <c>{base}/r/{Code}</c>. The code is random (not guessable from the target), unique
	/// across all departments, and resolves only for a signed-in member of the label's department. Retired labels stop resolving; the row
	/// stays so a scan of an old label can say it was retired. Core (free) capability.
	/// </summary>
	public sealed class ReadinessLabel : ReadinessRow
	{
		public string Code { get; set; }
		public int TargetType { get; set; }
		public string TargetId { get; set; }
		/// <summary>The label's caption (an asset tag, a checkpoint name).</summary>
		public string Caption { get; set; }
		public DateTime? RetiredOn { get; set; }
		public string RetiredBy { get; set; }
	}

	public sealed class ReadinessLabelResolution
	{
		public string Code { get; set; }
		public int TargetType { get; set; }
		public string TargetId { get; set; }
		public string Caption { get; set; }
		public bool Retired { get; set; }
		/// <summary>The web page the label opens (relative to the site root), or null when the target has no page.</summary>
		public string Path { get; set; }
	}

	public sealed class ReadinessLabelException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public ReadinessLabelException(int statusCode, string code) : base(code) { StatusCode = statusCode; Code = code; }
	}
}
