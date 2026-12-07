using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Rotations
{
	/// <summary>A ready-made rotation (R01, R23). Names and help are localized under "Preset.{Key}" and "PresetHelp.{Key}".</summary>
	public sealed class RotationPreset
	{
		public string Key { get; set; }

		public int CycleDays { get; set; }

		public string[] Crews { get; set; }

		/// <summary>One row of tokens per crew.</summary>
		public string[][] Rows { get; set; }

		/// <summary>Length of one tour in hours.</summary>
		public int HoursPerTour { get; set; }

		/// <summary>Suggested start time per work code (D 07:00, N 19:00, W 07:00).</summary>
		public Dictionary<string, string> StartTimes { get; set; }

		/// <summary>Kelly presets suggest a relief rule: one tour in N off.</summary>
		public int? SuggestedReliefEveryNthTour { get; set; }

		/// <summary>The segment the preset is written for (fire, ecc, ert, general): the guides group presets by it.</summary>
		public string Segment { get; set; }

		public string Grid => RotationGrid.Serialize(Rows);

		public string CrewsText => String.Join(",", Crews);

		public RotationPattern ToPattern(int departmentId, string name) => new RotationPattern
		{
			DepartmentId = departmentId,
			Name = name,
			CycleDays = CycleDays,
			Crews = CrewsText,
			Grid = Grid,
			PresetKey = Key
		};
	}

	/// <summary>The built-in presets (shifts plan SM3). Keys are stored on patterns; never rename one.</summary>
	public static class RotationPresets
	{
		public const string TwentyFourFortyEight = "24-48";
		public const string TwentyFourSeventyTwo = "24-72";
		public const string FortyEightNinetySix = "48-96";
		public const string California = "california";
		public const string Kelly = "kelly";
		public const string Pitman = "pitman";
		public const string DuPont = "dupont";
		public const string FourOnFourOff = "4on4off";
		public const string FiveTwo = "5-2";

		private static readonly Dictionary<string, string> TwentyFourHour = new Dictionary<string, string> { ["W"] = "07:00" };
		private static readonly Dictionary<string, string> DayNight = new Dictionary<string, string> { ["D"] = "07:00", ["N"] = "19:00" };

		public static readonly IReadOnlyList<RotationPreset> All = new List<RotationPreset>
		{
			new RotationPreset
			{
				Key = TwentyFourFortyEight, CycleDays = 3, Crews = new[] { "A", "B", "C" }, HoursPerTour = 24, StartTimes = TwentyFourHour, Segment = "fire",
				Rows = Staggered("W,O,O", 3, 1)
			},
			new RotationPreset
			{
				Key = TwentyFourSeventyTwo, CycleDays = 4, Crews = new[] { "A", "B", "C", "D" }, HoursPerTour = 24, StartTimes = TwentyFourHour, Segment = "fire",
				Rows = Staggered("W,O,O,O", 4, 1)
			},
			new RotationPreset
			{
				Key = FortyEightNinetySix, CycleDays = 6, Crews = new[] { "A", "B", "C" }, HoursPerTour = 24, StartTimes = TwentyFourHour, Segment = "fire",
				Rows = Staggered("W,W,O,O,O,O", 3, 2)
			},
			new RotationPreset
			{
				Key = California, CycleDays = 9, Crews = new[] { "A", "B", "C" }, HoursPerTour = 24, StartTimes = TwentyFourHour, Segment = "fire",
				Rows = Staggered("W,O,W,O,W,O,O,O,O", 3, 3)
			},
			new RotationPreset
			{
				Key = Kelly, CycleDays = 3, Crews = new[] { "A", "B", "C" }, HoursPerTour = 24, StartTimes = TwentyFourHour, Segment = "fire",
				Rows = Staggered("W,O,O", 3, 1), SuggestedReliefEveryNthTour = 7
			},
			new RotationPreset
			{
				Key = Pitman, CycleDays = 14, Crews = new[] { "A", "B", "C", "D" }, HoursPerTour = 12, StartTimes = DayNight, Segment = "ecc",
				Rows = new[]
				{
					Row("D,D,O,O,D,D,D,O,O,D,D,O,O,O"),
					Row("O,O,D,D,O,O,O,D,D,O,O,D,D,D"),
					Row("N,N,O,O,N,N,N,O,O,N,N,O,O,O"),
					Row("O,O,N,N,O,O,O,N,N,O,O,N,N,N")
				}
			},
			new RotationPreset
			{
				Key = DuPont, CycleDays = 28, Crews = new[] { "A", "B", "C", "D" }, HoursPerTour = 12, StartTimes = DayNight, Segment = "ert",
				Rows = Staggered("N,N,N,N,O,O,O,D,D,D,O,N,N,N,O,O,O,D,D,D,D,O,O,O,O,O,O,O", 4, 7)
			},
			new RotationPreset
			{
				Key = FourOnFourOff, CycleDays = 8, Crews = new[] { "A", "B", "C", "D" }, HoursPerTour = 12, StartTimes = DayNight, Segment = "ert",
				Rows = new[]
				{
					Row("D,D,D,D,O,O,O,O"),
					Row("O,O,O,O,D,D,D,D"),
					Row("N,N,N,N,O,O,O,O"),
					Row("O,O,O,O,N,N,N,N")
				}
			},
			new RotationPreset
			{
				Key = FiveTwo, CycleDays = 7, Crews = new[] { "A" }, HoursPerTour = 8, StartTimes = TwentyFourHour, Segment = "general",
				Rows = new[] { Row("W,W,W,W,W,O,O") }
			}
		};

		public static RotationPreset Find(string key) => All.FirstOrDefault(p => String.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

		private static string[] Row(string tokens) => tokens.Split(',');

		/// <summary>Each crew's row is the first crew's row shifted right by <paramref name="step"/> days per crew.</summary>
		private static string[][] Staggered(string firstRow, int crews, int step)
		{
			var baseRow = Row(firstRow);
			var cycle = baseRow.Length;
			var rows = new string[crews][];
			for (var c = 0; c < crews; c++)
			{
				rows[c] = new string[cycle];
				for (var i = 0; i < cycle; i++)
					rows[c][i] = baseRow[(((i - c * step) % cycle) + cycle) % cycle];
			}

			return rows;
		}
	}
}
