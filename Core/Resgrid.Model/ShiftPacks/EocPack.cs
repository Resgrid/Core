using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>A position an activation level needs.</summary>
	public sealed class EocPositionRequirement
	{
		public string Name { get; set; }
		/// <summary>The role that qualifies a member for it (null: any active member).</summary>
		public int? RoleId { get; set; }
		/// <summary>Seats at once in each operational period.</summary>
		public int Count { get; set; } = 1;
		/// <summary>Qualified people wanted per seat (2 = "two-deep", 3 = "three-deep").</summary>
		public int DepthTarget { get; set; } = 3;
	}

	public sealed class EocActivationLevel
	{
		/// <summary>Lowest and highest level number (every entry point, the editor's inputs included, uses this range).</summary>
		public const int MinLevel = 0;
		public const int MaxLevel = 99;

		/// <summary>The level's number as the department uses it (for example 3 monitoring, 2 partial, 1 full), <see cref="MinLevel"/> to <see cref="MaxLevel"/>.</summary>
		public int Level { get; set; }
		public string Name { get; set; }
		public List<EocPositionRequirement> Positions { get; set; } = new List<EocPositionRequirement>();
	}

	public sealed class EocPeriodTemplate
	{
		public string Key { get; set; }
		public string Name { get; set; }
		/// <summary>Length of one operational period.</summary>
		public int Hours { get; set; } = 12;
		/// <summary>Start of the first period of the day (minutes after local midnight).</summary>
		public int StartMinute { get; set; } = 7 * 60;
	}

	/// <summary>The EOC pack's settings (pack "eoc").</summary>
	public sealed class EocPackSettings
	{
		/// <summary>Most activation levels, positions on one level, and period templates a pack holds.</summary>
		public const int MaxLevels = 10;
		public const int MaxPositionsPerLevel = 60;
		public const int MaxPeriodTemplates = 10;

		public List<EocActivationLevel> Levels { get; set; } = new List<EocActivationLevel>();
		public List<EocPeriodTemplate> PeriodTemplates { get; set; } = new List<EocPeriodTemplate>();

		public List<string> Validate()
		{
			var errors = new List<string>();
			var levels = Levels ?? new List<EocActivationLevel>();
			if (levels.Count == 0 || levels.Count > MaxLevels) errors.Add("Levels");
			if (levels.Select(l => l?.Level).Distinct().Count() != levels.Count) errors.Add("LevelNumbers");
			foreach (var level in levels.Where(l => l != null))
			{
				if (level.Level < EocActivationLevel.MinLevel || level.Level > EocActivationLevel.MaxLevel) errors.Add("LevelNumber:" + level.Level);
				if (string.IsNullOrWhiteSpace(level.Name) || level.Name.Length > 100) errors.Add("LevelName:" + level.Level);
				if ((level.Positions?.Count ?? 0) > MaxPositionsPerLevel) errors.Add("LevelPositions:" + level.Level);
				foreach (var p in level.Positions ?? new List<EocPositionRequirement>())
					if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 || p.Count < 1 || p.Count > 50 || p.DepthTarget < 1 || p.DepthTarget > 10)
						errors.Add("Position:" + level.Level);
			}
			var templates = PeriodTemplates ?? new List<EocPeriodTemplate>();
			if (templates.Count > MaxPeriodTemplates) errors.Add("PeriodTemplates");
			foreach (var t in templates)
				if (t == null || string.IsNullOrWhiteSpace(t.Key) || string.IsNullOrWhiteSpace(t.Name) || t.Hours < 1 || t.Hours > 48 || t.StartMinute < 0 || t.StartMinute >= 1440)
					errors.Add("PeriodTemplate");
			return errors.Distinct().ToList();
		}
	}

	/// <summary>
	/// Starting EOC structure in the NIMS EOC style (an ICS-like section structure with three activation levels). Names, counts and depth are the
	/// department's to change; the levels are numbered as many jurisdictions do (3 monitoring, 2 partial, 1 full).
	/// </summary>
	public static class EocPresets
	{
		public const string Source = "NIMS EOC structures (FEMA National Incident Management System, 3rd edition, 2017): an ICS-like section structure; activation level names and numbers vary by jurisdiction";

		public static EocPackSettings NimsStyle()
		{
			EocPositionRequirement P(string name, int count = 1, int depth = 3) => new EocPositionRequirement { Name = StarterLists.Text(name), Count = count, DepthTarget = depth };
			return new EocPackSettings
			{
				Levels = new List<EocActivationLevel>
				{
					new EocActivationLevel { Level = 3, Name = StarterLists.Text("Monitoring"), Positions = new List<EocPositionRequirement> { P("EOC director", 1, 2), P("Situation unit", 1, 2) } },
					new EocActivationLevel
					{
						Level = 2, Name = StarterLists.Text("Partial activation"),
						Positions = new List<EocPositionRequirement> { P("EOC director"), P("Public information officer"), P("Operations section chief"), P("Planning section chief"), P("Logistics section chief"), P("Situation unit") }
					},
					new EocActivationLevel
					{
						Level = 1, Name = StarterLists.Text("Full activation"),
						Positions = new List<EocPositionRequirement>
						{
							P("EOC director"), P("Public information officer"), P("Safety officer"), P("Liaison officer"), P("Operations section chief"),
							P("Planning section chief"), P("Logistics section chief"), P("Finance/administration section chief"), P("Situation unit", 2), P("Resources unit")
						}
					}
				},
				PeriodTemplates = new List<EocPeriodTemplate>
				{
					new EocPeriodTemplate { Key = "12h", Name = StarterLists.Text("12-hour periods (07:00 / 19:00)"), Hours = 12, StartMinute = 7 * 60 },
					new EocPeriodTemplate { Key = "24h", Name = StarterLists.Text("24-hour periods (07:00)"), Hours = 24, StartMinute = 7 * 60 }
				}
			};
		}
	}

	public sealed class EocPositionDepth
	{
		public string Name { get; set; }
		public int? RoleId { get; set; }
		public int Count { get; set; }
		public int DepthTarget { get; set; }
		/// <summary>Qualified people wanted: seats × depth target.</summary>
		public int Wanted { get; set; }
		/// <summary>Active members holding the role (or every active member when the position has no role).</summary>
		public int Qualified { get; set; }
		public int Gap => Math.Max(0, Wanted - Qualified);
		/// <summary>How many deep the department is: qualified ÷ seats, one decimal.</summary>
		public decimal Depth { get; set; }
		/// <summary>Seats the qualified people can fill in each of the periods a day needs.</summary>
		public bool CanStaffEveryPeriod { get; set; }
	}

	public sealed class EocOperationalPeriod
	{
		public int Number { get; set; }
		public DateTime StartLocal { get; set; }
		public DateTime EndLocal { get; set; }
	}

	public sealed class EocActivationPlan
	{
		public int Level { get; set; }
		public string LevelName { get; set; }
		public EocPeriodTemplate Template { get; set; }
		public List<EocOperationalPeriod> Periods { get; set; } = new List<EocOperationalPeriod>();
		public List<EocPositionDepth> Positions { get; set; } = new List<EocPositionDepth>();
		public int SeatsPerPeriod { get; set; }
		public int PositionsShort { get; set; }
	}

	/// <summary>Activation level → required positions, depth and operational periods (R22; pure).</summary>
	public static class EocPlanner
	{
		/// <summary>
		/// The periods <see cref="Periods"/> would build from the start day all end on a representable date (a start day near the end of the
		/// calendar cannot hold them). No template, or no periods, always fits.
		/// </summary>
		public static bool Fits(EocPeriodTemplate template, DateTime startDayLocal, int count)
		{
			if (template == null || template.Hours < 1 || count < 1) return true;
			var end = (decimal)startDayLocal.Date.Ticks + (decimal)TimeSpan.TicksPerMinute * Math.Max(0, template.StartMinute)
				+ (decimal)TimeSpan.TicksPerHour * template.Hours * Math.Min(count, 60);
			return end <= DateTime.MaxValue.Ticks;
		}

		public static List<EocOperationalPeriod> Periods(EocPeriodTemplate template, DateTime startDayLocal, int count)
		{
			var periods = new List<EocOperationalPeriod>();
			if (template == null || template.Hours < 1 || count < 1) return periods;
			var start = startDayLocal.Date.AddMinutes(template.StartMinute);
			for (var i = 0; i < Math.Min(count, 60); i++)
			{
				var periodStart = start.AddHours(template.Hours * i);
				periods.Add(new EocOperationalPeriod { Number = i + 1, StartLocal = periodStart, EndLocal = periodStart.AddHours(template.Hours) });
			}
			return periods;
		}

		/// <param name="qualifiedByRole">Active members per role id.</param>
		/// <param name="activeMembers">Active members (positions with no role draw on everyone).</param>
		public static EocActivationPlan Plan(EocActivationLevel level, EocPeriodTemplate template, DateTime startDayLocal, int periodCount,
			IReadOnlyDictionary<int, int> qualifiedByRole, int activeMembers)
		{
			if (level == null) throw new ArgumentNullException(nameof(level));
			var plan = new EocActivationPlan { Level = level.Level, LevelName = level.Name, Template = template, Periods = Periods(template, startDayLocal, periodCount) };
			var periodsPerDay = template != null && template.Hours > 0 ? Math.Max(1, (int)Math.Ceiling(24d / template.Hours)) : 1;
			foreach (var p in level.Positions ?? new List<EocPositionRequirement>())
			{
				if (p == null) continue;
				var qualified = p.RoleId.HasValue ? (qualifiedByRole != null && qualifiedByRole.TryGetValue(p.RoleId.Value, out var n) ? n : 0) : activeMembers;
				var row = new EocPositionDepth
				{
					Name = p.Name, RoleId = p.RoleId, Count = p.Count, DepthTarget = p.DepthTarget, Wanted = p.Count * p.DepthTarget, Qualified = qualified,
					Depth = p.Count > 0 ? ShiftPackMath.Round((decimal)qualified / p.Count, 1) : 0m,
					CanStaffEveryPeriod = qualified >= p.Count * periodsPerDay
				};
				plan.Positions.Add(row);
				plan.SeatsPerPeriod += p.Count;
			}
			plan.PositionsShort = plan.Positions.Count(p => p.Gap > 0);
			return plan;
		}
	}
}
