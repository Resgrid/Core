using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Resgrid.Model.Rotations
{
	/// <summary>Why a pattern's grid was refused.</summary>
	public enum RotationGridErrors
	{
		None = 0,
		CycleOutOfRange = 1,
		NoCrews = 2,
		DuplicateCrew = 3,
		RowCountMismatch = 4,
		RowLengthMismatch = 5,
		BadToken = 6,
		NoWorkDays = 7,
		TooManyCrews = 8,
		BadCrewName = 9
	}

	/// <summary>
	/// A parsed rotation grid (shifts plan SM3, R01). Pure: the generator, relief stagger, crew resolver and the "pattern leaves gaps" rule
	/// all read a pattern through here. Dates are department-local calendar dates; the cycle index of a date is its whole-day distance from
	/// the anchor, modulo the cycle, so it never drifts across DST or leap days.
	/// </summary>
	public sealed class RotationGrid
	{
		public const int MaxCycleDays = 366;
		public const int MaxCrews = 12;
		public const int MaxCrewLength = 16;
		public const int MaxTokenLength = 4;
		public const string Off = "O";

		private static readonly Regex TokenPattern = new Regex("^[A-Z0-9]{1," + MaxTokenLength + "}$", RegexOptions.CultureInvariant);
		private static readonly Regex CrewPattern = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N} _\-]{0," + (MaxCrewLength - 1) + "}$", RegexOptions.CultureInvariant);

		private readonly string[][] _rows;

		private RotationGrid(int cycleDays, List<string> crews, string[][] rows)
		{
			CycleDays = cycleDays;
			Crews = crews;
			_rows = rows;
		}

		public int CycleDays { get; }

		public IReadOnlyList<string> Crews { get; }

		/// <summary>Parses a stored pattern; null when it is not valid (see <see cref="Validate(int, string, string)"/>).</summary>
		public static RotationGrid Parse(RotationPattern pattern) => pattern == null ? null : Parse(pattern.CycleDays, pattern.Crews, pattern.Grid);

		public static RotationGrid Parse(int cycleDays, string crews, string grid) => TryParse(cycleDays, crews, grid, out var parsed) == RotationGridErrors.None ? parsed : null;

		public static RotationGridErrors Validate(int cycleDays, string crews, string grid) => TryParse(cycleDays, crews, grid, out _);

		public static RotationGridErrors TryParse(int cycleDays, string crews, string grid, out RotationGrid parsed)
		{
			parsed = null;
			if (cycleDays < 1 || cycleDays > MaxCycleDays)
				return RotationGridErrors.CycleOutOfRange;

			var crewList = SplitCrews(crews);
			if (crewList.Count == 0)
				return RotationGridErrors.NoCrews;
			if (crewList.Count > MaxCrews)
				return RotationGridErrors.TooManyCrews;
			if (crewList.Any(c => !CrewPattern.IsMatch(c)))
				return RotationGridErrors.BadCrewName;
			if (crewList.Distinct(StringComparer.OrdinalIgnoreCase).Count() != crewList.Count)
				return RotationGridErrors.DuplicateCrew;

			var rowTexts = (grid ?? String.Empty).Split('|');
			if (rowTexts.Length != crewList.Count)
				return RotationGridErrors.RowCountMismatch;

			var rows = new string[rowTexts.Length][];
			for (var r = 0; r < rowTexts.Length; r++)
			{
				var tokens = rowTexts[r].Split(',').Select(NormalizeToken).ToArray();
				if (tokens.Length != cycleDays)
					return RotationGridErrors.RowLengthMismatch;
				if (tokens.Any(t => !TokenPattern.IsMatch(t)))
					return RotationGridErrors.BadToken;
				rows[r] = tokens;
			}

			if (rows.All(row => row.All(t => t == Off)))
				return RotationGridErrors.NoWorkDays;

			parsed = new RotationGrid(cycleDays, crewList, rows);
			return RotationGridErrors.None;
		}

		/// <summary>Builds the stored grid text from rows of tokens.</summary>
		public static string Serialize(IEnumerable<IEnumerable<string>> rows) =>
			String.Join("|", (rows ?? Enumerable.Empty<IEnumerable<string>>()).Select(r => String.Join(",", (r ?? Enumerable.Empty<string>()).Select(NormalizeToken))));

		public string Serialize() => Serialize(_rows);

		public static List<string> SplitCrews(string crews) =>
			(crews ?? String.Empty).Split(',').Select(c => c.Trim()).Where(c => c.Length > 0).ToList();

		/// <summary>Blank, "-" and "0" read as off; everything else upper-cased.</summary>
		public static string NormalizeToken(string token)
		{
			var t = (token ?? String.Empty).Trim().ToUpperInvariant();
			return t.Length == 0 || t == "-" || t == "0" ? Off : t;
		}

		public bool IsOff(string token) => token == Off;

		public int CrewIndex(string crew)
		{
			for (var i = 0; i < Crews.Count; i++)
				if (String.Equals(Crews[i], crew?.Trim(), StringComparison.OrdinalIgnoreCase))
					return i;
			return -1;
		}

		/// <summary>The cycle index (0-based) of a local date given the anchor (cycle day 1).</summary>
		public int CycleIndex(DateTime anchorLocalDate, DateTime localDate) => Mod(DayNumber(localDate) - DayNumber(anchorLocalDate), CycleDays);

		/// <summary>The token a crew works on a local date ("O" when off or the crew is unknown).</summary>
		public string TokenOn(string crew, DateTime anchorLocalDate, DateTime localDate)
		{
			var c = CrewIndex(crew);
			return c < 0 ? Off : _rows[c][CycleIndex(anchorLocalDate, localDate)];
		}

		public string TokenAt(int crewIndex, int cycleIndex) => _rows[crewIndex][Mod(cycleIndex, CycleDays)];

		/// <summary>True when the token is a work day for the binding's code (null code: any work token).</summary>
		public static bool Matches(string token, string shiftCode) =>
			token != Off && (String.IsNullOrWhiteSpace(shiftCode) || String.Equals(token, NormalizeToken(shiftCode), StringComparison.Ordinal));

		public bool Works(string crew, string shiftCode, DateTime anchorLocalDate, DateTime localDate) =>
			Matches(TokenOn(crew, anchorLocalDate, localDate), shiftCode);

		/// <summary>The crew's work dates in [fromLocalDate, toLocalDate], ascending.</summary>
		public IEnumerable<DateTime> WorkDays(string crew, string shiftCode, DateTime anchorLocalDate, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var c = CrewIndex(crew);
			if (c < 0)
				yield break;
			for (var day = fromLocalDate.Date; day <= toLocalDate.Date; day = day.AddDays(1))
				if (Matches(_rows[c][CycleIndex(anchorLocalDate, day)], shiftCode))
					yield return day;
		}

		/// <summary>Work days of a crew per cycle for a code.</summary>
		public int WorkDaysPerCycle(string crew, string shiftCode)
		{
			var c = CrewIndex(crew);
			return c < 0 ? 0 : _rows[c].Count(t => Matches(t, shiftCode));
		}

		/// <summary>
		/// The tour number of a crew's work date, counted from the anchor (the first work day on or after the anchor is tour 0; earlier ones
		/// are negative). Pure arithmetic over whole cycles, so a tour keeps its number however far ahead the days are generated. Returns
		/// null when the date is not a work day for the code.
		/// </summary>
		public long? TourIndex(string crew, string shiftCode, DateTime anchorLocalDate, DateTime localDate)
		{
			var c = CrewIndex(crew);
			if (c < 0)
				return null;
			var offset = DayNumber(localDate) - DayNumber(anchorLocalDate);
			var index = Mod(offset, CycleDays);
			if (!Matches(_rows[c][index], shiftCode))
				return null;
			var perCycle = WorkDaysPerCycle(crew, shiftCode);
			var cycles = FloorDiv(offset, CycleDays);
			var before = 0;
			for (var i = 0; i < index; i++)
				if (Matches(_rows[c][i], shiftCode))
					before++;
			return cycles * perCycle + before;
		}

		/// <summary>Cycle days (0-based) on which no crew works: the "pattern leaves gaps" rule.</summary>
		public List<int> GapDays()
		{
			var gaps = new List<int>();
			for (var i = 0; i < CycleDays; i++)
				if (_rows.All(row => row[i] == Off))
					gaps.Add(i);
			return gaps;
		}

		/// <summary>Cycle days on which more than one crew works the same code (an overlap; fine for some patterns, shown as a hint).</summary>
		public List<int> OverlapDays()
		{
			var overlaps = new List<int>();
			for (var i = 0; i < CycleDays; i++)
				if (_rows.Select(row => row[i]).Where(t => t != Off).GroupBy(t => t).Any(g => g.Count() > 1))
					overlaps.Add(i);
			return overlaps;
		}

		/// <summary>The distinct work codes the grid uses.</summary>
		public List<string> Codes() => _rows.SelectMany(r => r).Where(t => t != Off).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();

		private static long DayNumber(DateTime date) => date.Date.Ticks / TimeSpan.TicksPerDay;

		private static int Mod(long value, int modulus) => (int)(((value % modulus) + modulus) % modulus);

		private static long FloorDiv(long value, int divisor) => value >= 0 ? value / divisor : -((-value + divisor - 1) / divisor);
	}
}
