using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;

namespace Resgrid.Model.LaborRules
{
	/// <summary>Why a rule's parameters were refused (shifts plan §4.12). Persisted nowhere; the web and v4 map these to text and codes.</summary>
	public enum LaborRuleParameterErrors
	{
		None = 0,
		/// <summary>The JSON could not be read.</summary>
		Unreadable = 1,
		HoursOutOfRange = 2,
		RatioOutOfRange = 3,
		WindowHoursOutOfRange = 4,
		DaysOutOfRange = 5,
		DaysOffOutOfRange = 6,
		WindowDaysOutOfRange = 7,
		ReferenceWeeksOutOfRange = 8,
		JoinGapOutOfRange = 9,
		NightWindowInvalid = 10,
		MinNightHoursOutOfRange = 11,
		/// <summary>Weekly rest needs a rest shorter than its window.</summary>
		RestLongerThanWindow = 12,
		TooLong = 13
	}

	/// <summary>The parameter fields a rule kind uses (the forms show these and only these, in this order).</summary>
	public enum LaborRuleParameterFields
	{
		Hours = 1,
		Ratio = 2,
		WindowHours = 3,
		Days = 4,
		DaysOff = 5,
		WindowDays = 6,
		ReferenceWeeks = 7,
		JoinGapMinutes = 8,
		NightStartMinute = 9,
		NightEndMinute = 10,
		MinNightHours = 11
	}

	/// <summary>
	/// A labor rule's parameters (<see cref="LaborRule.Parameters"/> JSON, shifts plan §4.12): one shape for every kind, each kind reading only
	/// its own fields (<see cref="FieldsFor"/>). Pure: <see cref="Parse"/> fills the kind's defaults for anything missing, <see cref="Validate"/>
	/// checks the ranges and <see cref="Serialize"/> writes only the kind's fields. Hours are elapsed hours (DST-correct).
	/// </summary>
	public sealed class LaborRuleParameters
	{
		/// <summary>The longest lookback any rule may need (EU WTD art. 16(b): a reference period of at most four months, 17 weeks).</summary>
		public const int MaxReferenceWeeks = 17;

		/// <summary>
		/// The limit in hours: MaxContinuousHours, MinRestBetweenShifts (minimum), MaxShiftLength, WeeklyRest (minimum uninterrupted rest),
		/// NightWorkAverage (average per 24 h), BreakAfterHours, RollingAverageHours (average per week).
		/// </summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public decimal? Hours { get; set; }

		/// <summary>RollingWindowWorkRest: work hours allowed per rest hour (2 = NWCG 2:1).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public decimal? Ratio { get; set; }

		/// <summary>RollingWindowWorkRest: the rolling window, hours (24).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public decimal? WindowHours { get; set; }

		/// <summary>MaxConsecutiveDays: the most consecutive days; MinDaysOffAfter: the consecutive work days after which days off are due.</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? Days { get; set; }

		/// <summary>MinDaysOffAfter: consecutive days off due after <see cref="Days"/> work days.</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? DaysOff { get; set; }

		/// <summary>WeeklyRest: the rolling window in days (7).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? WindowDays { get; set; }

		/// <summary>RollingAverageHours and NightWorkAverage: the rolling reference period, weeks (at most <see cref="MaxReferenceWeeks"/>).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? ReferenceWeeks { get; set; }

		/// <summary>MaxContinuousHours and MinRestBetweenShifts: segments with a gap up to this many minutes are one work period (a break, not rest).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? JoinGapMinutes { get; set; }

		/// <summary>NightWorkAverage: night time start, minute of the department-local day (23:00 = 1380).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? NightStartMinute { get; set; }

		/// <summary>NightWorkAverage: night time end, minute of the department-local day (06:00 = 360; before the start means the next day).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public int? NightEndMinute { get; set; }

		/// <summary>NightWorkAverage: a work period with at least this many hours of night time is night work (UK WTR reg. 2: three hours).</summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public decimal? MinNightHours { get; set; }

		private static readonly IReadOnlyDictionary<LaborRuleKinds, LaborRuleParameterFields[]> Fields = new Dictionary<LaborRuleKinds, LaborRuleParameterFields[]>
		{
			[LaborRuleKinds.MaxContinuousHours] = new[] { LaborRuleParameterFields.Hours, LaborRuleParameterFields.JoinGapMinutes },
			[LaborRuleKinds.MinRestBetweenShifts] = new[] { LaborRuleParameterFields.Hours, LaborRuleParameterFields.JoinGapMinutes },
			[LaborRuleKinds.MaxShiftLength] = new[] { LaborRuleParameterFields.Hours },
			[LaborRuleKinds.RollingWindowWorkRest] = new[] { LaborRuleParameterFields.Ratio, LaborRuleParameterFields.WindowHours },
			[LaborRuleKinds.MaxConsecutiveDays] = new[] { LaborRuleParameterFields.Days },
			[LaborRuleKinds.MinDaysOffAfter] = new[] { LaborRuleParameterFields.Days, LaborRuleParameterFields.DaysOff },
			[LaborRuleKinds.WeeklyRest] = new[] { LaborRuleParameterFields.Hours, LaborRuleParameterFields.WindowDays },
			[LaborRuleKinds.NightWorkAverage] = new[]
			{
				LaborRuleParameterFields.Hours, LaborRuleParameterFields.ReferenceWeeks, LaborRuleParameterFields.NightStartMinute,
				LaborRuleParameterFields.NightEndMinute, LaborRuleParameterFields.MinNightHours
			},
			[LaborRuleKinds.BreakAfterHours] = new[] { LaborRuleParameterFields.Hours },
			[LaborRuleKinds.RollingAverageHours] = new[] { LaborRuleParameterFields.Hours, LaborRuleParameterFields.ReferenceWeeks }
		};

		/// <summary>The free (safety) kinds, in the order the forms list them.</summary>
		public static IReadOnlyList<LaborRuleKinds> FreeKinds { get; } = new[]
		{
			LaborRuleKinds.MaxShiftLength, LaborRuleKinds.MaxContinuousHours, LaborRuleKinds.MinRestBetweenShifts, LaborRuleKinds.RollingWindowWorkRest,
			LaborRuleKinds.MaxConsecutiveDays, LaborRuleKinds.MinDaysOffAfter, LaborRuleKinds.WeeklyRest, LaborRuleKinds.RollingAverageHours,
			LaborRuleKinds.NightWorkAverage, LaborRuleKinds.BreakAfterHours
		};

		/// <summary>True for a kind this engine evaluates (1–99, the free safety kinds).</summary>
		public static bool IsKnownKind(int kind) => Enum.IsDefined(typeof(LaborRuleKinds), kind) && Fields.ContainsKey((LaborRuleKinds)kind);

		/// <summary>Kinds a member may opt out of (EU WTD art. 22 / UK WTR reg. 5: the 48-hour average only).</summary>
		public static bool IsOptOutKind(int kind) => kind == (int)LaborRuleKinds.RollingAverageHours;

		/// <summary>The kind's fields (empty for an unknown kind).</summary>
		public static IReadOnlyList<LaborRuleParameterFields> FieldsFor(LaborRuleKinds kind) =>
			Fields.TryGetValue(kind, out var fields) ? fields : Array.Empty<LaborRuleParameterFields>();

		/// <summary>The kind's defaults (the common safety numbers; a pack overrides them).</summary>
		public static LaborRuleParameters Defaults(LaborRuleKinds kind)
		{
			switch (kind)
			{
				case LaborRuleKinds.MaxContinuousHours: return new LaborRuleParameters { Hours = 24m, JoinGapMinutes = 60 };
				case LaborRuleKinds.MinRestBetweenShifts: return new LaborRuleParameters { Hours = 8m, JoinGapMinutes = 60 };
				case LaborRuleKinds.MaxShiftLength: return new LaborRuleParameters { Hours = 24m };
				case LaborRuleKinds.RollingWindowWorkRest: return new LaborRuleParameters { Ratio = 2m, WindowHours = 24m };
				case LaborRuleKinds.MaxConsecutiveDays: return new LaborRuleParameters { Days = 7 };
				case LaborRuleKinds.MinDaysOffAfter: return new LaborRuleParameters { Days = 14, DaysOff = 2 };
				case LaborRuleKinds.WeeklyRest: return new LaborRuleParameters { Hours = 24m, WindowDays = 7 };
				case LaborRuleKinds.NightWorkAverage:
					return new LaborRuleParameters { Hours = 8m, ReferenceWeeks = 17, NightStartMinute = 23 * 60, NightEndMinute = 6 * 60, MinNightHours = 3m };
				case LaborRuleKinds.BreakAfterHours: return new LaborRuleParameters { Hours = 6m };
				case LaborRuleKinds.RollingAverageHours: return new LaborRuleParameters { Hours = 48m, ReferenceWeeks = 17 };
				default: return new LaborRuleParameters();
			}
		}

		/// <summary>Reads a rule's JSON, filling the kind's defaults for anything missing. Unreadable JSON gives the defaults and false.</summary>
		public static bool TryParse(LaborRuleKinds kind, string json, out LaborRuleParameters parameters)
		{
			parameters = Defaults(kind);
			if (string.IsNullOrWhiteSpace(json))
				return true;
			if (json.Length > LaborRule.MaxParametersLength)
				return false;

			LaborRuleParameters read;
			try
			{
				read = JsonConvert.DeserializeObject<LaborRuleParameters>(json);
			}
			catch (JsonException)
			{
				return false;
			}

			if (read != null)
				parameters = read.WithDefaults(kind);
			return true;
		}

		/// <summary>The rule's parameters with the kind's defaults (unreadable JSON: the defaults).</summary>
		public static LaborRuleParameters Parse(LaborRuleKinds kind, string json)
		{
			TryParse(kind, json, out var parameters);
			return parameters;
		}

		/// <summary>A copy holding only the kind's fields, each missing one filled from the defaults.</summary>
		public LaborRuleParameters WithDefaults(LaborRuleKinds kind)
		{
			var defaults = Defaults(kind);
			var result = new LaborRuleParameters();
			foreach (var field in FieldsFor(kind))
			{
				switch (field)
				{
					case LaborRuleParameterFields.Hours: result.Hours = Hours ?? defaults.Hours; break;
					case LaborRuleParameterFields.Ratio: result.Ratio = Ratio ?? defaults.Ratio; break;
					case LaborRuleParameterFields.WindowHours: result.WindowHours = WindowHours ?? defaults.WindowHours; break;
					case LaborRuleParameterFields.Days: result.Days = Days ?? defaults.Days; break;
					case LaborRuleParameterFields.DaysOff: result.DaysOff = DaysOff ?? defaults.DaysOff; break;
					case LaborRuleParameterFields.WindowDays: result.WindowDays = WindowDays ?? defaults.WindowDays; break;
					case LaborRuleParameterFields.ReferenceWeeks: result.ReferenceWeeks = ReferenceWeeks ?? defaults.ReferenceWeeks; break;
					case LaborRuleParameterFields.JoinGapMinutes: result.JoinGapMinutes = JoinGapMinutes ?? defaults.JoinGapMinutes; break;
					case LaborRuleParameterFields.NightStartMinute: result.NightStartMinute = NightStartMinute ?? defaults.NightStartMinute; break;
					case LaborRuleParameterFields.NightEndMinute: result.NightEndMinute = NightEndMinute ?? defaults.NightEndMinute; break;
					case LaborRuleParameterFields.MinNightHours: result.MinNightHours = MinNightHours ?? defaults.MinNightHours; break;
				}
			}
			return result;
		}

		/// <summary>Checks the kind's fields (after <see cref="WithDefaults"/>, so nothing the kind needs is missing).</summary>
		public LaborRuleParameterErrors Validate(LaborRuleKinds kind)
		{
			var p = WithDefaults(kind);
			switch (kind)
			{
				case LaborRuleKinds.MaxContinuousHours:
					if (!Between(p.Hours, 1m, 336m)) return LaborRuleParameterErrors.HoursOutOfRange;
					return Between(p.JoinGapMinutes, 0, 240) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.JoinGapOutOfRange;
				case LaborRuleKinds.MinRestBetweenShifts:
					if (!Between(p.Hours, 1m, 72m)) return LaborRuleParameterErrors.HoursOutOfRange;
					return Between(p.JoinGapMinutes, 0, 240) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.JoinGapOutOfRange;
				case LaborRuleKinds.MaxShiftLength:
					return Between(p.Hours, 1m, 336m) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.HoursOutOfRange;
				case LaborRuleKinds.RollingWindowWorkRest:
					if (!Between(p.Ratio, 0.25m, 10m)) return LaborRuleParameterErrors.RatioOutOfRange;
					return Between(p.WindowHours, 4m, 168m) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.WindowHoursOutOfRange;
				case LaborRuleKinds.MaxConsecutiveDays:
					return Between(p.Days, 1, 60) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.DaysOutOfRange;
				case LaborRuleKinds.MinDaysOffAfter:
					if (!Between(p.Days, 1, 60)) return LaborRuleParameterErrors.DaysOutOfRange;
					return Between(p.DaysOff, 1, 14) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.DaysOffOutOfRange;
				case LaborRuleKinds.WeeklyRest:
					if (!Between(p.WindowDays, 1, 28)) return LaborRuleParameterErrors.WindowDaysOutOfRange;
					if (!Between(p.Hours, 1m, 336m)) return LaborRuleParameterErrors.HoursOutOfRange;
					return p.Hours.Value < p.WindowDays.Value * 24m ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.RestLongerThanWindow;
				case LaborRuleKinds.NightWorkAverage:
					if (!Between(p.Hours, 1m, 24m)) return LaborRuleParameterErrors.HoursOutOfRange;
					if (!Between(p.ReferenceWeeks, 1, MaxReferenceWeeks)) return LaborRuleParameterErrors.ReferenceWeeksOutOfRange;
					if (!Between(p.NightStartMinute, 0, 1439) || !Between(p.NightEndMinute, 0, 1439) || p.NightStartMinute == p.NightEndMinute)
						return LaborRuleParameterErrors.NightWindowInvalid;
					return Between(p.MinNightHours, 0.5m, 12m) && p.MinNightHours.Value <= NightWindowHours(p.NightStartMinute.Value, p.NightEndMinute.Value)
						? LaborRuleParameterErrors.None
						: LaborRuleParameterErrors.MinNightHoursOutOfRange;
				case LaborRuleKinds.BreakAfterHours:
					return Between(p.Hours, 1m, 24m) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.HoursOutOfRange;
				case LaborRuleKinds.RollingAverageHours:
					if (!Between(p.Hours, 1m, 168m)) return LaborRuleParameterErrors.HoursOutOfRange;
					return Between(p.ReferenceWeeks, 1, MaxReferenceWeeks) ? LaborRuleParameterErrors.None : LaborRuleParameterErrors.ReferenceWeeksOutOfRange;
				default:
					return LaborRuleParameterErrors.Unreadable;
			}
		}

		/// <summary>The kind's fields as JSON (invariant culture; fields of other kinds are dropped).</summary>
		public string Serialize(LaborRuleKinds kind)
		{
			var json = JsonConvert.SerializeObject(WithDefaults(kind), new JsonSerializerSettings { Culture = CultureInfo.InvariantCulture, NullValueHandling = NullValueHandling.Ignore });
			return json;
		}

		/// <summary>The value of one field (null when the kind does not use it).</summary>
		public decimal? Get(LaborRuleParameterFields field)
		{
			switch (field)
			{
				case LaborRuleParameterFields.Hours: return Hours;
				case LaborRuleParameterFields.Ratio: return Ratio;
				case LaborRuleParameterFields.WindowHours: return WindowHours;
				case LaborRuleParameterFields.Days: return Days;
				case LaborRuleParameterFields.DaysOff: return DaysOff;
				case LaborRuleParameterFields.WindowDays: return WindowDays;
				case LaborRuleParameterFields.ReferenceWeeks: return ReferenceWeeks;
				case LaborRuleParameterFields.JoinGapMinutes: return JoinGapMinutes;
				case LaborRuleParameterFields.NightStartMinute: return NightStartMinute;
				case LaborRuleParameterFields.NightEndMinute: return NightEndMinute;
				case LaborRuleParameterFields.MinNightHours: return MinNightHours;
				default: return null;
			}
		}

		/// <summary>Sets one field (whole-number fields round to the nearest whole number; null clears it, so the default applies).</summary>
		public void Set(LaborRuleParameterFields field, decimal? value)
		{
			// Whole-number fields round; a value past the int range clamps (Validate then refuses it as out of range) instead of overflowing,
			// and decimal fields never go through the conversion.
			int? Whole()
			{
				if (!value.HasValue)
					return null;
				if (value.Value >= int.MaxValue)
					return int.MaxValue;
				if (value.Value <= int.MinValue)
					return int.MinValue;
				return (int)Math.Round(value.Value, MidpointRounding.AwayFromZero);
			}
			switch (field)
			{
				case LaborRuleParameterFields.Hours: Hours = value; break;
				case LaborRuleParameterFields.Ratio: Ratio = value; break;
				case LaborRuleParameterFields.WindowHours: WindowHours = value; break;
				case LaborRuleParameterFields.Days: Days = Whole(); break;
				case LaborRuleParameterFields.DaysOff: DaysOff = Whole(); break;
				case LaborRuleParameterFields.WindowDays: WindowDays = Whole(); break;
				case LaborRuleParameterFields.ReferenceWeeks: ReferenceWeeks = Whole(); break;
				case LaborRuleParameterFields.JoinGapMinutes: JoinGapMinutes = Whole(); break;
				case LaborRuleParameterFields.NightStartMinute: NightStartMinute = Whole(); break;
				case LaborRuleParameterFields.NightEndMinute: NightEndMinute = Whole(); break;
				case LaborRuleParameterFields.MinNightHours: MinNightHours = value; break;
			}
		}

		/// <summary>
		/// How many days back a check of this rule reads (the reference period it looks over), capped at <see cref="MaxReferenceWeeks"/> weeks.
		/// </summary>
		public static int LookbackDays(LaborRuleKinds kind, LaborRuleParameters parameters)
		{
			var p = (parameters ?? Defaults(kind)).WithDefaults(kind);
			int days;
			switch (kind)
			{
				case LaborRuleKinds.MaxContinuousHours:
				case LaborRuleKinds.MinRestBetweenShifts:
					days = (int)Math.Ceiling((p.Hours ?? 24m) / 24m) + 1;
					break;
				case LaborRuleKinds.RollingWindowWorkRest:
					days = (int)Math.Ceiling((p.WindowHours ?? 24m) / 24m) + 1;
					break;
				case LaborRuleKinds.MaxConsecutiveDays:
					days = (p.Days ?? 7) + 1;
					break;
				case LaborRuleKinds.MinDaysOffAfter:
					days = (p.Days ?? 14) + (p.DaysOff ?? 2) + 1;
					break;
				case LaborRuleKinds.WeeklyRest:
					days = (p.WindowDays ?? 7) + 1;
					break;
				case LaborRuleKinds.NightWorkAverage:
				case LaborRuleKinds.RollingAverageHours:
					days = (p.ReferenceWeeks ?? MaxReferenceWeeks) * 7;
					break;
				default:
					days = 1;
					break;
			}
			return Math.Max(1, Math.Min(MaxReferenceWeeks * 7, days));
		}

		/// <summary>The length of a night window in hours (an end at or before the start runs into the next day).</summary>
		public static decimal NightWindowHours(int startMinute, int endMinute)
		{
			var minutes = endMinute > startMinute ? endMinute - startMinute : 1440 - startMinute + endMinute;
			return minutes / 60m;
		}

		private static bool Between(decimal? value, decimal min, decimal max) => value.HasValue && value.Value >= min && value.Value <= max;

		private static bool Between(int? value, int min, int max) => value.HasValue && value.Value >= min && value.Value <= max;
	}
}
