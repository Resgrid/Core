using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>
	/// A department's public conditions page (lifeguard use case G1, M0435): an opt-in, anonymous page listing the department's chosen
	/// locations (station groups: beaches, pools, parks, trails) with the condition staff set for each (a level such as a beach flag, hazards
	/// and a short public note), whether the location is staffed (from its units' current status), the notices the department publishes
	/// and, if chosen, its active weather alerts. One board per department. The page is reached by an unguessable token, never the
	/// department id; it is off until a department admin turns it on, and the feature flag <see cref="FeatureFlagKeys.PublicConditions"/>
	/// is the kill switch. Nothing on the page names a member.
	/// </summary>
	public class PublicConditionBoard : IEntity
	{
		public const int TitleMaxLength = 200;
		public const int IntroMaxLength = 1000;
		public const int WeatherAlertEventsMaxLength = 2000;
		public const int StaffingUnitTypesMaxLength = 1000;
		public const int MinStaffingMaxAgeHours = 1;
		public const int MaxStaffingMaxAgeHours = 72;
		public const int DefaultStaffingMaxAgeHours = 12;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int PublicConditionBoardId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The unguessable URL token (<see cref="ProtocolPublicPages.NewToken"/>, 32 url-safe characters); replaced to retire old links.</summary>
		[MaxLength(ProtocolPublicLink.TokenLength)]
		public string Token { get; set; }

		/// <summary>Whether the public page answers. Off: every public route is a plain 404 (the data and token are kept).</summary>
		public bool IsEnabled { get; set; }

		[MaxLength(TitleMaxLength)]
		public string Title { get; set; }

		[MaxLength(IntroMaxLength)]
		public string Intro { get; set; }

		/// <summary>The level set locations use (<see cref="PublicConditionCatalog.LevelSets"/>): beach flags, open/caution/closed, or none.</summary>
		public string LevelSet { get; set; }

		/// <summary><see cref="PublicStaffingWordings"/>: hidden, "lifeguard on duty" or "staffed".</summary>
		public int StaffingWording { get; set; }

		/// <summary>Unit type names whose units count for staffing (newline separated); blank = every unit of the location's station.</summary>
		[MaxLength(StaffingUnitTypesMaxLength)]
		public string StaffingUnitTypes { get; set; }

		/// <summary>A unit status older than this many hours no longer counts as on duty (a tower left "Guarded" overnight).</summary>
		public int StaffingMaxAgeHours { get; set; }

		/// <summary><see cref="PublicWeatherAlertModes"/>.</summary>
		public int WeatherAlertMode { get; set; }

		/// <summary>Weather alert event names to publish (newline separated, e.g. "Rip Current Statement"); blank = every event of the mode.</summary>
		[MaxLength(WeatherAlertEventsMaxLength)]
		public string WeatherAlertEvents { get; set; }

		/// <summary>Whether the /embed route answers (framed by <see cref="EmbedOrigins"/>, or any https site when blank).</summary>
		public bool EmbedEnabled { get; set; }

		[MaxLength(ProtocolPublicLink.EmbedOriginsMaxLength)]
		public string EmbedOrigins { get; set; }

		/// <summary>Whether each location shows its marine conditions (G5, M0436): water temperature, waves, tides and rip current risk from NOAA.</summary>
		public bool ShowMarineConditions { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PublicConditionBoardId; }
			set { PublicConditionBoardId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PublicConditionBoards";

		[NotMapped]
		public string IdName => "PublicConditionBoardId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A station group shown on the public page, with the condition staff last set for it.</summary>
	public class PublicConditionLocation : IEntity
	{
		public const int PublicNameMaxLength = 200;
		public const int NoteMaxLength = 500;
		public const int HazardsMaxLength = 500;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int PublicConditionLocationId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The station group (DepartmentGroups) this location is.</summary>
		public int DepartmentGroupId { get; set; }

		/// <summary>The name the public sees; blank = the station's name.</summary>
		[MaxLength(PublicNameMaxLength)]
		public string PublicName { get; set; }

		public int SortOrder { get; set; }

		/// <summary>False: kept (with its condition history) but not on the public page.</summary>
		public bool IsVisible { get; set; }

		/// <summary>A key of the board's level set, or null (not set).</summary>
		public string Level { get; set; }

		/// <summary>Hazard keys (<see cref="PublicConditionCatalog.Hazards"/>), comma separated.</summary>
		[MaxLength(HazardsMaxLength)]
		public string Hazards { get; set; }

		[MaxLength(NoteMaxLength)]
		public string Note { get; set; }

		public DateTime? ConditionUpdatedOn { get; set; }

		/// <summary>Who set the condition (staff screens and the change log only; never on the public page).</summary>
		public string ConditionUpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PublicConditionLocationId; }
			set { PublicConditionLocationId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PublicConditionLocations";

		[NotMapped]
		public string IdName => "PublicConditionLocationId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A notice published on the public page: for the whole page or one location, from a start until it expires or is removed.</summary>
	public class PublicConditionNotice : IEntity
	{
		public const int TitleMaxLength = 200;
		public const int BodyMaxLength = 2000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int PublicConditionNoticeId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The location the notice is for; null = the whole page.</summary>
		public int? PublicConditionLocationId { get; set; }

		/// <summary><see cref="PublicNoticeSeverities"/>.</summary>
		public int Severity { get; set; }

		[MaxLength(TitleMaxLength)]
		public string Title { get; set; }

		[MaxLength(BodyMaxLength)]
		public string Body { get; set; }

		public DateTime StartsOn { get; set; }

		public DateTime? ExpiresOn { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? RemovedOn { get; set; }

		public string RemovedByUserId { get; set; }

		/// <summary>Shown at <paramref name="utcNow"/>: started, not expired, not removed.</summary>
		public bool IsActiveAt(DateTime utcNow) => !RemovedOn.HasValue && StartsOn <= utcNow && (!ExpiresOn.HasValue || ExpiresOn.Value > utcNow);

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PublicConditionNoticeId; }
			set { PublicConditionNoticeId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PublicConditionNotices";

		[NotMapped]
		public string IdName => "PublicConditionNoticeId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// One condition change of a location (the flag log): what was set, when and by whom. Kept so an agency can show which flag flew when.
	/// </summary>
	public class PublicConditionChange : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public long PublicConditionChangeId { get; set; }

		public int DepartmentId { get; set; }

		public int PublicConditionLocationId { get; set; }

		public string Level { get; set; }

		[MaxLength(PublicConditionLocation.HazardsMaxLength)]
		public string Hazards { get; set; }

		[MaxLength(PublicConditionLocation.NoteMaxLength)]
		public string Note { get; set; }

		public DateTime ChangedOn { get; set; }

		public string ChangedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PublicConditionChangeId; }
			set { PublicConditionChangeId = Convert.ToInt64(value); }
		}

		[NotMapped]
		public string TableName => "PublicConditionChanges";

		[NotMapped]
		public string IdName => "PublicConditionChangeId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>How prominent a public notice is (persisted, append only).</summary>
	public enum PublicNoticeSeverities
	{
		Information = 0,
		Advisory = 1,
		Warning = 2,
		Closure = 3
	}

	/// <summary>Which of the department's active weather alerts the public page shows (persisted, append only).</summary>
	public enum PublicWeatherAlertModes
	{
		Off = 0,
		SevereAndExtreme = 1,
		All = 2
	}

	/// <summary>Whether and how the public page says a location is staffed (persisted, append only).</summary>
	public enum PublicStaffingWordings
	{
		Hidden = 0,
		/// <summary>"Lifeguard on duty" / "No lifeguard on duty".</summary>
		Lifeguard = 1,
		/// <summary>"Staffed" / "Not staffed".</summary>
		Staffed = 2
	}

	/// <summary>One level of a level set: its key, colors and rank (higher = more severe).</summary>
	public sealed class PublicConditionLevel
	{
		public PublicConditionLevel(string key, string color, string textColor, int rank)
		{
			Key = key;
			Color = color;
			TextColor = textColor;
			Rank = rank;
		}

		public string Key { get; }
		public string Color { get; }
		public string TextColor { get; }
		public int Rank { get; }
	}

	/// <summary>
	/// The fixed vocabulary of public conditions: level sets and hazards (keys are stored; names and meanings come from the PublicConditions
	/// resx as <c>Level.{set}.{key}</c>, <c>LevelMeaning.{set}.{key}</c> and <c>Hazard.{key}</c>), plus input limits and validation.
	/// </summary>
	public static class PublicConditionCatalog
	{
		public const string BeachFlags = "beach-flags";
		public const string OpenCautionClosed = "open-caution-closed";
		public const string NoLevels = "none";

		public const int MaxLocations = 100;
		public const int MaxActiveNotices = 50;
		public const int MaxHazardsPerLocation = 8;
		public const int MaxNoticeDays = 366;

		/// <summary>Level sets: the USLA-style beach warning flags, a generic open / caution / closed, or no level at all.</summary>
		public static readonly IReadOnlyDictionary<string, IReadOnlyList<PublicConditionLevel>> LevelSets = new Dictionary<string, IReadOnlyList<PublicConditionLevel>>(StringComparer.Ordinal)
		{
			[BeachFlags] = new[]
			{
				new PublicConditionLevel("green", "#2e7d32", "#ffffff", 1),
				new PublicConditionLevel("yellow", "#f9a825", "#1b1b1b", 2),
				new PublicConditionLevel("red", "#c62828", "#ffffff", 3),
				new PublicConditionLevel("double-red", "#7f0000", "#ffffff", 4)
			},
			[OpenCautionClosed] = new[]
			{
				new PublicConditionLevel("open", "#2e7d32", "#ffffff", 1),
				new PublicConditionLevel("caution", "#f9a825", "#1b1b1b", 2),
				new PublicConditionLevel("closed", "#c62828", "#ffffff", 3)
			},
			[NoLevels] = Array.Empty<PublicConditionLevel>()
		};

		/// <summary>Hazard keys, in display order. Generic outdoor hazards; a department ticks the ones present at a location.</summary>
		public static readonly IReadOnlyList<string> Hazards = new[]
		{
			"rip-currents", "high-surf", "shorebreak", "strong-winds", "lightning", "dangerous-marine-life", "shark-sighting", "water-quality",
			"cold-water", "heat", "poor-visibility", "debris", "flooding", "air-quality", "ice"
		};

		/// <summary>Weather alert events a beach agency usually publishes (the default list when a lifeguard department first saves the board).</summary>
		public static readonly IReadOnlyList<string> CoastalWeatherEvents = new[]
		{
			"Rip Current Statement", "Beach Hazards Statement", "High Surf Advisory", "High Surf Warning", "Coastal Flood Advisory", "Coastal Flood Warning",
			"Special Marine Warning", "Severe Thunderstorm Warning", "Tornado Warning", "Tsunami Advisory", "Tsunami Warning", "Heat Advisory",
			"Excessive Heat Warning", "Air Quality Alert"
		};

		public static bool IsLevelSet(string set) => !string.IsNullOrEmpty(set) && LevelSets.ContainsKey(set);

		public static IReadOnlyList<PublicConditionLevel> LevelsOf(string set) =>
			set != null && LevelSets.TryGetValue(set, out var levels) ? levels : LevelSets[NoLevels];

		public static PublicConditionLevel Level(string set, string key) =>
			string.IsNullOrEmpty(key) ? null : LevelsOf(set).FirstOrDefault(l => string.Equals(l.Key, key, StringComparison.Ordinal));

		/// <summary>The known hazard keys of <paramref name="input"/>, deduplicated, in catalog order (unknown keys are dropped).</summary>
		public static List<string> NormalizeHazards(IEnumerable<string> input)
		{
			var wanted = new HashSet<string>((input ?? Enumerable.Empty<string>()).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim().ToLowerInvariant()), StringComparer.Ordinal);
			return Hazards.Where(wanted.Contains).Take(MaxHazardsPerLocation).ToList();
		}

		public static List<string> ParseHazards(string stored) =>
			NormalizeHazards((stored ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));

		/// <summary>Newline / comma separated names, trimmed, deduplicated (case-insensitive), each at most 100 characters.</summary>
		public static List<string> ParseNames(string stored)
		{
			var names = new List<string>();
			foreach (var raw in (stored ?? string.Empty).Split(new[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries))
			{
				var name = raw.Trim();
				if (name.Length == 0 || name.Length > 100 || names.Contains(name, StringComparer.OrdinalIgnoreCase))
					continue;
				names.Add(name);
			}
			return names;
		}

		/// <summary>Trims, removes control characters (keeps line breaks when <paramref name="multiline"/>) and cuts to <paramref name="max"/>.</summary>
		public static string CleanText(string input, int max, bool multiline = false)
		{
			if (string.IsNullOrWhiteSpace(input))
				return null;
			var chars = input.Replace("\r\n", "\n").Where(c => !char.IsControl(c) || (multiline && c == '\n')).ToArray();
			var text = new string(chars).Trim();
			if (text.Length == 0)
				return null;
			return text.Length > max ? text.Substring(0, max).TrimEnd() : text;
		}
	}

	/// <summary>Why a public conditions change was refused (status like HTTP, a resx key as code).</summary>
	public sealed class PublicConditionsException : Exception
	{
		public PublicConditionsException(int status, string code) : base(code)
		{
			Status = status;
			Code = code;
		}

		public int Status { get; }
		public string Code { get; }
	}

	/// <summary>
	/// The anonymous page (and its JSON feed): an explicit allowlist of fields. No ids except the location's position, no member names, no
	/// unit names or statuses (only a staffed / not staffed answer and counts), no call data.
	/// </summary>
	public sealed class PublicConditionsPage
	{
		public string DepartmentName { get; set; }
		public string Title { get; set; }
		public string Intro { get; set; }
		public string LevelSet { get; set; }
		public int StaffingWording { get; set; }
		public DateTime GeneratedOnUtc { get; set; }
		/// <summary>Department-local time of generation (the page shows today's times without a date).</summary>
		public DateTime GeneratedOnLocal { get; set; }
		/// <summary>The department's time zone offset at generation, for display (local times are already converted).</summary>
		public string TimeZoneName { get; set; }
		public List<PublicConditionsPageLocation> Locations { get; set; } = new List<PublicConditionsPageLocation>();
		/// <summary>Notices for the whole page (location notices sit on their location).</summary>
		public List<PublicConditionsPageNotice> Notices { get; set; } = new List<PublicConditionsPageNotice>();
		public List<PublicConditionsPageWeatherAlert> WeatherAlerts { get; set; } = new List<PublicConditionsPageWeatherAlert>();
	}

	public sealed class PublicConditionsPageLocation
	{
		public string Name { get; set; }
		public string Level { get; set; }
		public string LevelColor { get; set; }
		public string LevelTextColor { get; set; }
		public List<string> Hazards { get; set; } = new List<string>();
		public string Note { get; set; }
		/// <summary>Department-local time the condition was last set; null when never set.</summary>
		public DateTime? UpdatedOnLocal { get; set; }
		public DateTime? UpdatedOnUtc { get; set; }
		/// <summary>True / false when the board shows staffing and the location has counted units; null otherwise.</summary>
		public bool? Staffed { get; set; }
		public int StaffedPosts { get; set; }
		public int Posts { get; set; }
		public List<PublicConditionsPageNotice> Notices { get; set; } = new List<PublicConditionsPageNotice>();
		/// <summary>Marine conditions when the board shows them and the location has sources with a current reading; null otherwise.</summary>
		public PublicConditionsPageMarine Marine { get; set; }
	}

	/// <summary>
	/// A location's marine conditions on the public page (NOAA data, G5): water temperature, offshore waves, rip current risk from the NWS
	/// surf zone forecast and the next tides. No station ids. Metric values; the page also shows U.S. customary units.
	/// </summary>
	public sealed class PublicConditionsPageMarine
	{
		public decimal? WaterTemperatureC { get; set; }
		public decimal? WaveHeightM { get; set; }
		public decimal? WavePeriodS { get; set; }
		/// <summary>low, moderate or high; null when there is no surf zone forecast.</summary>
		public string RipCurrentRisk { get; set; }
		/// <summary>The surf zone forecast's surf height line for the first period, as written by the NWS (e.g. "3 to 5 feet").</summary>
		public string SurfHeight { get; set; }
		public DateTime? ObservedOnUtc { get; set; }
		public DateTime? ObservedOnLocal { get; set; }
		public DateTime? SurfForecastIssuedOnUtc { get; set; }
		public DateTime? SurfForecastIssuedOnLocal { get; set; }
		public List<PublicConditionsPageTide> NextTides { get; set; } = new List<PublicConditionsPageTide>();
	}

	public sealed class PublicConditionsPageTide
	{
		public bool High { get; set; }
		/// <summary>Metres above mean lower low water.</summary>
		public decimal HeightM { get; set; }
		public DateTime TimeUtc { get; set; }
		public DateTime TimeLocal { get; set; }
	}

	public sealed class PublicConditionsPageNotice
	{
		public int Severity { get; set; }
		public string Title { get; set; }
		public string Body { get; set; }
		public DateTime StartsOnLocal { get; set; }
		public DateTime? ExpiresOnLocal { get; set; }
		public DateTime StartsOnUtc { get; set; }
		public DateTime? ExpiresOnUtc { get; set; }
	}

	public sealed class PublicConditionsPageWeatherAlert
	{
		public string Event { get; set; }
		public string Headline { get; set; }
		public int Severity { get; set; }
		public string Area { get; set; }
		public string Instruction { get; set; }
		public DateTime? ExpiresOnLocal { get; set; }
		public DateTime? ExpiresOnUtc { get; set; }
	}

	/// <summary>The embed route's policy for a board: off unless enabled; the listed origins, else any https site.</summary>
	public sealed class PublicConditionsEmbedPolicy
	{
		public bool Enabled { get; set; }
		public string FrameAncestors { get; set; }
	}
}
