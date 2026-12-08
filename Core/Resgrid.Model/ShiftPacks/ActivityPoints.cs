using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>The activities a points category credits (shifts plan §4.15).</summary>
	public enum ActivityKinds
	{
		/// <summary>Calls the member responded to (a status on the call's record). One credit per call.</summary>
		CallResponse = 1,
		/// <summary>Calls the member was on scene at (an on-scene status on the call's record). One credit per call.</summary>
		OnScene = 2,
		/// <summary>Completed trainings (the Trainings module). One credit per training.</summary>
		Training = 3,
		/// <summary>Calendar events of the types the category lists that the member attended (drills).</summary>
		Drill = 4,
		/// <summary>Shift days the member was on the roster for.</summary>
		DutyShift = 5,
		/// <summary>Calendar events of the listed types (stand-by, sleep-in).</summary>
		Standby = 6,
		/// <summary>Calendar events of the listed types (meetings).</summary>
		Meeting = 7,
		/// <summary>An elected or appointed office: manual credits only.</summary>
		Office = 8,
		/// <summary>Calendar events of the listed types (public events, fund-raising).</summary>
		Event = 9,
		/// <summary>Anything else: manual credits only.</summary>
		Other = 10
	}

	/// <summary>How a category turns quantity into points.</summary>
	public enum ActivityCreditUnits
	{
		/// <summary>Points per credit (a call, a drill, a meeting).</summary>
		Occurrence = 0,
		/// <summary>Points per hour (training hours, stand-by hours).</summary>
		Hour = 1,
		/// <summary>The category's points once any credit exists (an office held during the year).</summary>
		Flat = 2
	}

	/// <summary>Per credit (the default) or by the share of the department's calls the member responded to (LOSAP "%-of-calls", R15).</summary>
	public enum ActivityPointsModes
	{
		PerUnit = 0,
		PercentOfCalls = 1
	}

	/// <summary>Where a ledger entry came from.</summary>
	public enum ActivityCreditSourceKinds
	{
		Manual = 0,
		Call = 1,
		Training = 2,
		Calendar = 3,
		ShiftDay = 4,
		/// <summary>An approved correction request (a reversal of the disputed entry and/or a new credit).</summary>
		Correction = 5
	}

	public enum ActivityCorrectionStates
	{
		Pending = 0,
		Approved = 1,
		Denied = 2,
		Withdrawn = 3
	}

	/// <summary>
	/// One credit in the append-only ledger (shifts plan §4.15). Quantity is occurrences or hours; points are computed from the program when a
	/// report is built, so a program edit re-prices the year. A disputed entry is never edited: an approved correction appends a reversal
	/// (negative quantity, <see cref="ReversesEntryId"/>) and/or a new credit. Derived credits carry a source reference that makes posting
	/// idempotent (unique per department, member, category and reference).
	/// </summary>
	public sealed class ActivityCreditEntry : WorkforceRow
	{
		public string UserId { get; set; }
		public string CategoryKey { get; set; }
		/// <summary>Department-local date of the activity (time part zero).</summary>
		public DateTime OccurredOn { get; set; }
		public decimal Quantity { get; set; }
		/// <summary><see cref="ActivityCreditSourceKinds"/>.</summary>
		public int SourceKind { get; set; }
		/// <summary>"call:123", "training:45", "calendar:67", "shiftday:89", "correction:{id}"; null for a manual credit.</summary>
		public string SourceRef { get; set; }
		public string ReversesEntryId { get; set; }
		/// <summary>A short operational label (the call number, the training or event name, "Secretary"). Never a note about the person.</summary>
		public string Label { get; set; }
	}

	/// <summary>A member's request to correct the ledger: a missing credit, or a disputed entry (<see cref="EntryId"/>).</summary>
	public sealed class ActivityCreditCorrection : WorkforceRow
	{
		public const int MaxReasonLength = 500;

		public string UserId { get; set; }
		public string EntryId { get; set; }
		public string CategoryKey { get; set; }
		public DateTime OccurredOn { get; set; }
		/// <summary>The quantity the member says is right (0 = remove the disputed entry).</summary>
		public decimal Quantity { get; set; }
		/// <summary>The member's explanation, shown to the member and points managers only.</summary>
		public string Reason { get; set; }
		/// <summary><see cref="ActivityCorrectionStates"/>.</summary>
		public int State { get; set; }
		public string DecidedByUserId { get; set; }
		public DateTime? DecidedOn { get; set; }
		public string ResultEntryId { get; set; }
		public int Revision { get; set; } = 1;
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
	}

	/// <summary>
	/// A percent-of-calls tier: at least <see cref="MinPercent"/> of the department's calls earns <see cref="Points"/>. Tiers can be banded by
	/// the department's call volume: only the tiers of the band the year's calls fall in apply (the band is the highest
	/// <see cref="MinDepartmentCalls"/> at or below the year's calls), so "10% of calls below 500 calls a year, 2.5% above 1,500" is four tiers.
	/// </summary>
	public sealed class ActivityPointsTier
	{
		public decimal MinPercent { get; set; }
		public decimal Points { get; set; }
		/// <summary>The band's lower bound of department calls in the year (0 = every volume).</summary>
		public int MinDepartmentCalls { get; set; }
	}

	/// <summary>One category of the program.</summary>
	public sealed class ActivityPointsCategory
	{
		public const int MaxKeyLength = 50;

		/// <summary>Stable key ("calls", "drills"); entries refer to it.</summary>
		public string Key { get; set; }
		public string Name { get; set; }
		/// <summary><see cref="ActivityKinds"/>.</summary>
		public int Kind { get; set; }
		/// <summary><see cref="ActivityCreditUnits"/>.</summary>
		public int Unit { get; set; }
		public decimal PointsPerUnit { get; set; }
		/// <summary>The most points the category gives in a program year; null = no cap.</summary>
		public decimal? AnnualCap { get; set; }
		/// <summary><see cref="ActivityPointsModes"/> (PercentOfCalls only for CallResponse and OnScene).</summary>
		public int Mode { get; set; }
		public List<ActivityPointsTier> PercentTiers { get; set; } = new List<ActivityPointsTier>();
		/// <summary>Drill, Standby, Meeting, Event: the calendar item types whose attendance is credited (empty: manual credits only).</summary>
		public List<int> CalendarTypeIds { get; set; } = new List<int>();
		public bool Enabled { get; set; } = true;
	}

	/// <summary>
	/// The department's points program (one per department, the settings row of pack "activity-points"). Every number is the department's own:
	/// a preset is a starting point, never a statement of what a law or a plan requires.
	/// </summary>
	public sealed class ActivityPointsProgram
	{
		public const int MaxCategories = 30;

		public string Name { get; set; }
		/// <summary>The month (1-12) a program year starts in; the year is named by the calendar year it starts in.</summary>
		public int YearStartMonth { get; set; } = 1;
		/// <summary>Points that earn one year of service credit.</summary>
		public decimal AnnualThreshold { get; set; }
		/// <summary>The preset it was made from (<see cref="ActivityPointsPresets"/>), shown with its source.</summary>
		public string PresetKey { get; set; }
		/// <summary>Members may see their own points and ask for corrections.</summary>
		public bool MembersSeeOwnPoints { get; set; } = true;
		public List<ActivityPointsCategory> Categories { get; set; } = new List<ActivityPointsCategory>();

		public ActivityPointsCategory Category(string key) =>
			string.IsNullOrWhiteSpace(key) ? null : Categories?.FirstOrDefault(c => c != null && string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));

		/// <summary>Validation codes (empty when the program can be saved).</summary>
		public List<string> Validate()
		{
			var errors = new List<string>();
			if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100) errors.Add("Name");
			if (YearStartMonth < 1 || YearStartMonth > 12) errors.Add("YearStartMonth");
			if (AnnualThreshold < 0 || AnnualThreshold > 100000) errors.Add("AnnualThreshold");
			var categories = Categories ?? new List<ActivityPointsCategory>();
			if (categories.Count == 0 || categories.Count > MaxCategories) errors.Add("Categories");
			var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var c in categories)
			{
				if (c == null) { errors.Add("Category"); continue; }
				if (string.IsNullOrWhiteSpace(c.Key) || c.Key.Length > ActivityPointsCategory.MaxKeyLength || !keys.Add(c.Key.Trim())) errors.Add("CategoryKey");
				if (string.IsNullOrWhiteSpace(c.Name) || c.Name.Length > 100) errors.Add("CategoryName:" + c.Key);
				if (!Enum.IsDefined(typeof(ActivityKinds), c.Kind)) errors.Add("CategoryKind:" + c.Key);
				if (!Enum.IsDefined(typeof(ActivityCreditUnits), c.Unit)) errors.Add("CategoryUnit:" + c.Key);
				if (c.PointsPerUnit < 0 || c.PointsPerUnit > 10000) errors.Add("CategoryPoints:" + c.Key);
				if (c.AnnualCap.HasValue && (c.AnnualCap < 0 || c.AnnualCap > 100000)) errors.Add("CategoryCap:" + c.Key);
				if (!Enum.IsDefined(typeof(ActivityPointsModes), c.Mode)) errors.Add("CategoryMode:" + c.Key);
				if (c.Mode == (int)ActivityPointsModes.PercentOfCalls)
				{
					if (c.Kind != (int)ActivityKinds.CallResponse && c.Kind != (int)ActivityKinds.OnScene) errors.Add("CategoryPercentKind:" + c.Key);
					if (c.PercentTiers == null || c.PercentTiers.Count == 0 || c.PercentTiers.Any(t => t == null || t.MinPercent <= 0 || t.MinPercent > 100 || t.Points < 0 || t.MinDepartmentCalls < 0))
						errors.Add("CategoryTiers:" + c.Key);
				}
			}
			return errors.Distinct().ToList();
		}
	}

	/// <summary>
	/// Starter programs. Values are editable presets with their source; never a statement that a program, plan or law requires them. The UI shows
	/// the not-legal-advice notice wherever these are chosen, edited or activated.
	/// </summary>
	public static class ActivityPointsPresets
	{
		/// <summary>
		/// A LOSAP-style point system modelled on the point schedule of New York General Municipal Law §217(c) (read 2026-12-08, statute revision
		/// 2023-01-20): drills, sleep-in/stand-by and meetings 1 point each up to 20; an office held 25; department responses 25 points for
		/// a share of the year's calls that depends on the call volume (10% up to 500 calls, 7.5% from 500, 5% from 1,000, 2.5% from 1,500);
		/// miscellaneous 1 each up to 15; fire-prevention classes 1 each up to 5; a 50-point year. The statute's per-course training points
		/// (by course hours) are approximated as 1 point per training hour up to 25, and disability months are manual credits. A sponsor may set
		/// lower caps. Confirm against the current statute and your own plan document.
		/// </summary>
		public const string LosapStyle = "losap-style";

		/// <summary>An empty program the department fills in.</summary>
		public const string Custom = "custom";

		public static readonly IReadOnlyList<string> All = new[] { LosapStyle, Custom };

		public const string LosapStyleSource = "Modelled on the point schedule of New York General Municipal Law §217(c) (service award programs, revision of 2023-01-20); confirm against the current statute and your plan document";

		public static string SourceOf(string key) => key == LosapStyle ? LosapStyleSource : string.Empty;

		public static ActivityPointsProgram Build(string key, string name = null)
		{
			var program = new ActivityPointsProgram { Name = string.IsNullOrWhiteSpace(name) ? "Service credit points" : name.Trim(), PresetKey = key, YearStartMonth = 1 };
			if (key != LosapStyle)
			{
				program.PresetKey = Custom;
				program.AnnualThreshold = 50m;
				program.Categories.Add(new ActivityPointsCategory { Key = "calls", Name = "Call responses", Kind = (int)ActivityKinds.CallResponse, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m });
				return program;
			}

			program.AnnualThreshold = 50m;
			program.Categories.AddRange(new[]
			{
				new ActivityPointsCategory { Key = "training", Name = "Training courses", Kind = (int)ActivityKinds.Training, Unit = (int)ActivityCreditUnits.Hour, PointsPerUnit = 1m, AnnualCap = 25m },
				new ActivityPointsCategory { Key = "drills", Name = "Drills", Kind = (int)ActivityKinds.Drill, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, AnnualCap = 20m },
				new ActivityPointsCategory { Key = "standby", Name = "Sleep-in or stand-by", Kind = (int)ActivityKinds.Standby, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, AnnualCap = 20m },
				new ActivityPointsCategory { Key = "office", Name = "Elected or appointed position", Kind = (int)ActivityKinds.Office, Unit = (int)ActivityCreditUnits.Flat, PointsPerUnit = 25m, AnnualCap = 25m },
				new ActivityPointsCategory { Key = "meetings", Name = "Meetings", Kind = (int)ActivityKinds.Meeting, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, AnnualCap = 20m },
				new ActivityPointsCategory
				{
					Key = "calls", Name = "Department responses", Kind = (int)ActivityKinds.CallResponse, Unit = (int)ActivityCreditUnits.Occurrence, Mode = (int)ActivityPointsModes.PercentOfCalls,
					AnnualCap = 25m,
					PercentTiers = new List<ActivityPointsTier>
					{
						new ActivityPointsTier { MinDepartmentCalls = 0, MinPercent = 10m, Points = 25m },
						new ActivityPointsTier { MinDepartmentCalls = 500, MinPercent = 7.5m, Points = 25m },
						new ActivityPointsTier { MinDepartmentCalls = 1000, MinPercent = 5m, Points = 25m },
						new ActivityPointsTier { MinDepartmentCalls = 1500, MinPercent = 2.5m, Points = 25m }
					}
				},
				new ActivityPointsCategory { Key = "misc", Name = "Miscellaneous activities", Kind = (int)ActivityKinds.Other, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, AnnualCap = 15m },
				new ActivityPointsCategory { Key = "fire-prevention", Name = "Fire-prevention classes", Kind = (int)ActivityKinds.Event, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, AnnualCap = 5m },
				new ActivityPointsCategory { Key = "disability", Name = "Line-of-duty disability (months)", Kind = (int)ActivityKinds.Other, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 5m }
			});
			return program;
		}
	}

	/// <summary>Program-year arithmetic (department-local dates).</summary>
	public static class ActivityPointsYears
	{
		/// <summary>[start, end) of the program year named <paramref name="year"/>.</summary>
		public static (DateTime Start, DateTime End) Range(int year, int startMonth)
		{
			var month = Math.Max(1, Math.Min(12, startMonth));
			var start = new DateTime(year, month, 1);
			return (start, start.AddYears(1));
		}

		/// <summary>The program year a department-local date falls in.</summary>
		public static int YearOf(DateTime local, int startMonth)
		{
			var month = Math.Max(1, Math.Min(12, startMonth));
			return local.Month >= month ? local.Year : local.Year - 1;
		}
	}

	public sealed class ActivityPointsCategoryResult
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int Kind { get; set; }
		public decimal Quantity { get; set; }
		/// <summary>Points before the cap.</summary>
		public decimal RawPoints { get; set; }
		/// <summary>Points after the cap.</summary>
		public decimal Points { get; set; }
		public bool Capped { get; set; }
		/// <summary>PercentOfCalls categories: the member's share of the department's calls, 0-100.</summary>
		public decimal? Percent { get; set; }
	}

	public sealed class ActivityPointsMemberResult
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public List<ActivityPointsCategoryResult> Categories { get; set; } = new List<ActivityPointsCategoryResult>();
		public decimal TotalPoints { get; set; }
		public decimal Threshold { get; set; }
		public bool MeetsThreshold { get; set; }
		/// <summary>Points still needed for the year's credit (0 when met).</summary>
		public decimal PointsShort { get; set; }
		/// <summary>Credits on a category the program no longer has (kept in the ledger, worth nothing).</summary>
		public decimal UnmappedQuantity { get; set; }
	}

	/// <summary>
	/// The points engine (pure): one member's year from their net ledger quantities per category. Caps apply per category per program year;
	/// a percent-of-calls category takes the highest tier the member's share reaches; the year counts when the total reaches the threshold.
	/// </summary>
	public static class ActivityPointsEngine
	{
		/// <param name="quantities">Net quantity per category key for the member's year (reversals already netted).</param>
		/// <param name="departmentCalls">Calls the department had in the year (the percent-of-calls denominator).</param>
		public static ActivityPointsMemberResult Calculate(ActivityPointsProgram program, IReadOnlyDictionary<string, decimal> quantities, int departmentCalls,
			string userId = null, string name = null)
		{
			if (program == null) throw new ArgumentNullException(nameof(program));
			var lookup = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in quantities ?? new Dictionary<string, decimal>())
				if (!string.IsNullOrWhiteSpace(pair.Key))
					lookup[pair.Key] = (lookup.TryGetValue(pair.Key, out var existing) ? existing : 0m) + pair.Value;

			var result = new ActivityPointsMemberResult { UserId = userId, Name = name, Threshold = program.AnnualThreshold };
			var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var category in program.Categories ?? new List<ActivityPointsCategory>())
			{
				if (category == null || string.IsNullOrWhiteSpace(category.Key)) continue;
				known.Add(category.Key);
				if (!category.Enabled) continue;
				var quantity = Math.Max(0m, lookup.TryGetValue(category.Key, out var q) ? q : 0m);
				var row = new ActivityPointsCategoryResult { Key = category.Key, Name = category.Name, Kind = category.Kind, Quantity = quantity };
				if (category.Mode == (int)ActivityPointsModes.PercentOfCalls)
				{
					var percent = departmentCalls > 0 ? ShiftPackMath.Round(quantity * 100m / departmentCalls, 2) : 0m;
					row.Percent = percent;
					row.RawPoints = BandTiers(category.PercentTiers, departmentCalls).Where(t => percent >= t.MinPercent)
						.Select(t => t.Points).DefaultIfEmpty(0m).Max();
				}
				else
				{
					row.RawPoints = (ActivityCreditUnits)category.Unit switch
					{
						ActivityCreditUnits.Flat => quantity > 0 ? category.PointsPerUnit : 0m,
						_ => ShiftPackMath.Round(quantity * category.PointsPerUnit, 2)
					};
				}
				row.Points = category.AnnualCap.HasValue ? Math.Min(row.RawPoints, category.AnnualCap.Value) : row.RawPoints;
				row.Capped = category.AnnualCap.HasValue && row.RawPoints > category.AnnualCap.Value;
				result.Categories.Add(row);
			}
			result.UnmappedQuantity = lookup.Where(p => !known.Contains(p.Key)).Sum(p => Math.Max(0m, p.Value));
			result.TotalPoints = ShiftPackMath.Round(result.Categories.Sum(c => c.Points), 2);
			result.MeetsThreshold = result.TotalPoints >= program.AnnualThreshold;
			result.PointsShort = result.MeetsThreshold ? 0m : ShiftPackMath.Round(program.AnnualThreshold - result.TotalPoints, 2);
			return result;
		}

		/// <summary>The tiers of the band the department's year falls in (see <see cref="ActivityPointsTier.MinDepartmentCalls"/>).</summary>
		public static List<ActivityPointsTier> BandTiers(IEnumerable<ActivityPointsTier> tiers, int departmentCalls)
		{
			var all = (tiers ?? Enumerable.Empty<ActivityPointsTier>()).Where(t => t != null).ToList();
			var bands = all.Select(t => Math.Max(0, t.MinDepartmentCalls)).Where(b => b <= Math.Max(0, departmentCalls)).ToList();
			if (bands.Count == 0) return new List<ActivityPointsTier>();
			var band = bands.Max();
			return all.Where(t => Math.Max(0, t.MinDepartmentCalls) == band).ToList();
		}

		/// <summary>Net quantity per category of a member's entries in [start, end) (reversals carry negative quantities).</summary>
		public static Dictionary<string, decimal> NetQuantities(IEnumerable<ActivityCreditEntry> entries, DateTime start, DateTime end)
		{
			var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			foreach (var entry in entries ?? Enumerable.Empty<ActivityCreditEntry>())
			{
				if (entry == null || string.IsNullOrWhiteSpace(entry.CategoryKey)) continue;
				if (entry.OccurredOn.Date < start.Date || entry.OccurredOn.Date >= end.Date) continue;
				map[entry.CategoryKey] = (map.TryGetValue(entry.CategoryKey, out var value) ? value : 0m) + entry.Quantity;
			}
			return map;
		}
	}
}
