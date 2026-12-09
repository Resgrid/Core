using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM4 labor rules as data (shifts plan §4.12, R11, R12, R26; free safety kinds). Values stored as ints are append only; never
	// renumber. Pay kinds (overtime thresholds, sleep exclusion, callback minimums...) are SM7 / Workforce Pro and take values from 100.

	/// <summary>
	/// A labor rule's kind. 1–98 are the free safety kinds; 99 is taken by <see cref="LaborRuleBuiltInKinds.OverlappingShift"/>; 100+ are reserved
	/// for Workforce Pro pay kinds (SM7).
	/// </summary>
	public enum LaborRuleKinds
	{
		/// <summary>Longest continuous work (segments with gaps under the rule's join gap count as one), hours.</summary>
		MaxContinuousHours = 1,
		/// <summary>Shortest rest between two separate work periods, hours.</summary>
		MinRestBetweenShifts = 2,
		/// <summary>Longest single segment, hours.</summary>
		MaxShiftLength = 3,
		/// <summary>In any rolling window (24 h), work hours may not exceed rest hours times the ratio (NWCG 2:1 work/rest).</summary>
		RollingWindowWorkRest = 4,
		/// <summary>Most consecutive department-local days with any work.</summary>
		MaxConsecutiveDays = 5,
		/// <summary>After N consecutive days with work, at least M days off (NWCG 14 → 2 or 3).</summary>
		MinDaysOffAfter = 6,
		/// <summary>Each rolling 7 days needs one uninterrupted rest of N hours (EU WTD 24 h + 11 h).</summary>
		WeeklyRest = 7,
		/// <summary>Average work per 24 h on night segments over a reference period may not exceed N hours (EU WTD art. 8).</summary>
		NightWorkAverage = 8,
		/// <summary>A segment longer than N hours needs a break (warn only: breaks are not recorded).</summary>
		BreakAfterHours = 9,
		/// <summary>Average weekly hours over a reference period of N weeks may not exceed the limit (EU 48 h / 17 weeks) unless opted out.</summary>
		RollingAverageHours = 10
	}

	/// <summary>
	/// Findings every check makes whether or not the department has a rule set (they are not rules: no set, rule, version or override). Their
	/// kinds sit outside <see cref="LaborRuleKinds"/> so no rule editor, pack or opt-out can offer them.
	/// </summary>
	public static class LaborRuleBuiltInKinds
	{
		/// <summary>
		/// The proposal overlaps another shift day the member is already on (a sign-up waiting for approval counts). Always
		/// <see cref="LaborRuleSeverities.Warn"/>: the action goes ahead. Measured = the overlapping hours, Detail = the other shift's name.
		/// </summary>
		public const int OverlappingShift = 99;

		/// <summary>The points the overlap is checked at: the interactive ones. Time off overlaps shifts by design; vacancy offers rank on-duty members already.</summary>
		public const LaborRulePoints OverlapPoints = LaborRulePoints.SignUp | LaborRulePoints.Assign | LaborRulePoints.Trade;
	}

	/// <summary>What happens when a rule is broken.</summary>
	public enum LaborRuleSeverities
	{
		Info = 0,
		Warn = 1,
		/// <summary>Refused unless someone with Override Labor Rules overrides it (with a reason).</summary>
		Block = 2,
		/// <summary>Allowed with a reason (recorded as an override).</summary>
		RequireReason = 3
	}

	/// <summary>Where a rule is checked (bit flags, <see cref="LaborRule.AppliesAt"/>).</summary>
	[Flags]
	public enum LaborRulePoints
	{
		None = 0,
		SignUp = 1,
		Assign = 2,
		Trade = 4,
		Offer = 8,
		TimeOff = 16,
		Timecard = 32,
		All = SignUp | Assign | Trade | Offer | TimeOff | Timecard
	}

	/// <summary>Rule-set packs (shifts plan §4.12). Free packs carry safety kinds only.</summary>
	public static class LaborRulePackKeys
	{
		public const string NwcgWorkRest = "NWCG-WorkRest";
		public const string EuWtd = "EU-WTD";
		public const string UkWtr = "UK-WTR";
		public const string CanadaFederal = "CA-Federal";
		public const string OntarioEsa = "CA-ON-ESA";
		public const string FatigueBasics = "Fatigue-Basics";
		public const string Custom = "Custom";
	}

	/// <summary>A department's rule set: a pack (or custom) with a version and the member classes it applies to.</summary>
	[Table("LaborRuleSets")]
	public class LaborRuleSet : IEntity
	{
		public const int MaxNameLength = 100;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int LaborRuleSetId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary><see cref="LaborRulePackKeys"/>.</summary>
		public string PackKey { get; set; }

		public string Name { get; set; }

		/// <summary>Bumped by every rule change; overrides and findings name the version they were made under.</summary>
		public int Version { get; set; } = 1;

		/// <summary>First department-local date the set applies.</summary>
		public DateTime EffectiveFrom { get; set; }

		/// <summary>Comma-separated <see cref="MemberLaborClassKinds"/> values; null or empty = every member.</summary>
		public string AppliesToClasses { get; set; }

		public bool IsActive { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		public bool IsDeleted { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return LaborRuleSetId; }
			set { LaborRuleSetId = (int)value; }
		}

		[NotMapped]
		public string TableName => "LaborRuleSets";

		[NotMapped]
		public string IdName => "LaborRuleSetId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>One rule of a set: kind, JSON parameters, severity and the points it is checked at.</summary>
	[Table("LaborRules")]
	public class LaborRule : IEntity
	{
		public const int MaxParametersLength = 2000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int LaborRuleId { get; set; }

		public int DepartmentId { get; set; }

		public int LaborRuleSetId { get; set; }

		/// <summary><see cref="LaborRuleKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The kind's parameters as JSON (hours, ratios, days, reference weeks; <c>LaborRuleParameters</c>).</summary>
		public string Parameters { get; set; }

		/// <summary><see cref="LaborRuleSeverities"/>.</summary>
		public int Severity { get; set; }

		/// <summary><see cref="LaborRulePoints"/> flags.</summary>
		public int AppliesAt { get; set; }

		public bool IsActive { get; set; }

		public int SortOrder { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return LaborRuleId; }
			set { LaborRuleId = (int)value; }
		}

		[NotMapped]
		public string TableName => "LaborRules";

		[NotMapped]
		public string IdName => "LaborRuleId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// Append-only record of a Block or RequireReason finding someone went ahead with (shifts plan §4.12, §12.3). The reason is private
	/// (ADP catalog 43, <see cref="LaborRuleProtectedFields"/>); the rest is operational.
	/// </summary>
	[Table("LaborRuleOverrides")]
	public class LaborRuleOverride : IEntity
	{
		public const int MaxReasonLength = 1000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int LaborRuleOverrideId { get; set; }

		public int DepartmentId { get; set; }

		public int LaborRuleSetId { get; set; }

		public int RuleSetVersion { get; set; }

		public int LaborRuleId { get; set; }

		/// <summary><see cref="LaborRuleKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="LaborRuleSeverities"/> of the finding.</summary>
		public int Severity { get; set; }

		/// <summary>The <see cref="LaborRulePoints"/> value it happened at (one bit).</summary>
		public int Point { get; set; }

		/// <summary>The member the rule protects.</summary>
		public string SubjectUserId { get; set; }

		/// <summary>What was being done: "ShiftDay", "Trade", "Offer", "Adjustment"...</summary>
		public string SubjectKind { get; set; }

		/// <summary>The id of what was being done (shift day id, trade id...).</summary>
		public string SubjectId { get; set; }

		/// <summary>The finding's measured value and limit, "26/24" (numbers only).</summary>
		public string Measure { get; set; }

		/// <summary>Why (private, catalog 43).</summary>
		public string Reason { get; set; }

		public bool IsProtected { get; set; }

		public int ProtectedCatalogVersion { get; set; }

		public string OverriddenByUserId { get; set; }

		public DateTime OverriddenOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return LaborRuleOverrideId; }
			set { LaborRuleOverrideId = (int)value; }
		}

		[NotMapped]
		public string TableName => "LaborRuleOverrides";

		[NotMapped]
		public string IdName => "LaborRuleOverrideId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// A member's working-time opt-out (EU WTD art. 22 / UK WTR reg. 5): while signed and not withdrawn, <see cref="LaborRuleKinds.RollingAverageHours"/>
	/// does not apply to them. Dates and who recorded it only (no document is stored).
	/// </summary>
	[Table("LaborRuleOptOuts")]
	public class LaborRuleOptOut : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int LaborRuleOptOutId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>The kind opted out of (<see cref="LaborRuleKinds.RollingAverageHours"/>).</summary>
		public int Kind { get; set; }

		/// <summary>The department-local date the member signed.</summary>
		public DateTime SignedOn { get; set; }

		/// <summary>The department-local date it stops applying (withdrawn), or null.</summary>
		public DateTime? WithdrawnOn { get; set; }

		public string RecordedByUserId { get; set; }

		public DateTime RecordedOn { get; set; }

		public string WithdrawnByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return LaborRuleOptOutId; }
			set { LaborRuleOptOutId = (int)value; }
		}

		[NotMapped]
		public string TableName => "LaborRuleOptOuts";

		[NotMapped]
		public string IdName => "LaborRuleOptOutId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// ADP catalog 43 (shifts plan §12.5, SM4): a labor rule override's reason can describe fatigue or health (Phi-capable, Personnel
	/// family). Rule, member, subject, measure and who overrode are operational.
	/// </summary>
	public static class LaborRuleProtectedFields
	{
		public const int CatalogVersion = 43;
		public const string Family = "Personnel";

		public static readonly IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)> Overrides =
			new Dictionary<string, (Func<LaborRuleOverride, string>, Action<LaborRuleOverride, string>)>(StringComparer.OrdinalIgnoreCase)
			{
				["laborruleoverrides.reason"] = (o => o.Reason, (o, v) => o.Reason = v)
			};

		/// <summary>(table, column, classification) for the catalog registration and the table bindings.</summary>
		public static IEnumerable<(string Table, string Column, string Classification)> All()
		{
			yield return ("LaborRuleOverrides", "Reason", "Phi");
		}

		/// <summary>The primary key column of each protected table.</summary>
		public static string KeyColumn(string table) => table switch
		{
			"LaborRuleOverrides" => "LaborRuleOverrideId",
			_ => throw new ArgumentOutOfRangeException(nameof(table), table, "Not a labor rule table.")
		};
	}
}
