using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftBids
{
	/// <summary>What one member's seniority is read from (a snapshot: the effective date already resolved).</summary>
	public sealed class SeniorityKey
	{
		public string UserId { get; set; }

		/// <summary>The effective seniority date (entered, or the default); null sorts last.</summary>
		public DateTime? SeniorityDate { get; set; }

		public SeniorityDateSources DateSource { get; set; }

		/// <summary>The rank's sort order (lower first, D11); null (no rank) sorts after every rank.</summary>
		public int? RankOrder { get; set; }

		public int? RankId { get; set; }

		/// <summary>The seniority list number (lower first); null sorts last.</summary>
		public int? ListNumber { get; set; }

		/// <summary>Employment or service start (earlier first); null sorts last.</summary>
		public DateTime? EmploymentStart { get; set; }

		public string LastName { get; set; }
		public string FirstName { get; set; }
	}

	/// <summary>
	/// The seniority order (D11, SF-37) as pure functions: rank order first when asked (lower sort order first), then the seniority date
	/// (earlier first), then the department's tie-breaks in order, then the user id so the order is total and repeatable. A missing value
	/// always sorts after a present one.
	/// </summary>
	public static class SeniorityOrdering
	{
		public const string DefaultTieBreaks = "ListNumber,EmploymentStart,Name";

		/// <summary>The tie-breaks named in <paramref name="text"/> (unknown names dropped, each once); the default order when none are valid.</summary>
		public static IReadOnlyList<SeniorityTieBreaks> ParseTieBreaks(string text)
		{
			var list = new List<SeniorityTieBreaks>();
			foreach (var part in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
				if (Enum.TryParse<SeniorityTieBreaks>(part.Trim(), true, out var value) && Enum.IsDefined(typeof(SeniorityTieBreaks), value) && !list.Contains(value))
					list.Add(value);
			return list.Count > 0 ? list : ParseTieBreaks(DefaultTieBreaks);
		}

		public static string FormatTieBreaks(IEnumerable<SeniorityTieBreaks> tieBreaks) =>
			string.Join(",", (tieBreaks ?? Enumerable.Empty<SeniorityTieBreaks>()).Distinct().Select(t => t.ToString()));

		private static int NullsLast<T>(T? a, T? b) where T : struct, IComparable<T>
		{
			if (a.HasValue && b.HasValue) return a.Value.CompareTo(b.Value);
			if (a.HasValue) return -1;
			if (b.HasValue) return 1;
			return 0;
		}

		private static int Text(string a, string b)
		{
			var x = string.IsNullOrWhiteSpace(a) ? null : a.Trim();
			var y = string.IsNullOrWhiteSpace(b) ? null : b.Trim();
			if (x != null && y != null) return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
			if (x != null) return -1;
			if (y != null) return 1;
			return 0;
		}

		/// <summary>Negative when <paramref name="a"/> is more senior than <paramref name="b"/>.</summary>
		public static int Compare(SeniorityKey a, SeniorityKey b, bool rankFirst, IReadOnlyList<SeniorityTieBreaks> tieBreaks)
		{
			if (ReferenceEquals(a, b)) return 0;
			if (a == null) return 1;
			if (b == null) return -1;
			int c;
			if (rankFirst && (c = NullsLast(a.RankOrder, b.RankOrder)) != 0) return c;
			if ((c = NullsLast(a.SeniorityDate?.Date, b.SeniorityDate?.Date)) != 0) return c;
			foreach (var tieBreak in tieBreaks ?? ParseTieBreaks(null))
			{
				switch (tieBreak)
				{
					case SeniorityTieBreaks.ListNumber:
						c = NullsLast(a.ListNumber, b.ListNumber);
						break;
					case SeniorityTieBreaks.EmploymentStart:
						c = NullsLast(a.EmploymentStart?.Date, b.EmploymentStart?.Date);
						break;
					case SeniorityTieBreaks.Name:
						c = Text(a.LastName, b.LastName);
						if (c == 0) c = Text(a.FirstName, b.FirstName);
						break;
					default:
						c = 0;
						break;
				}
				if (c != 0) return c;
			}
			return string.Compare(a.UserId ?? string.Empty, b.UserId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>The members most senior first.</summary>
		public static List<SeniorityKey> Order(IEnumerable<SeniorityKey> keys, bool rankFirst, IReadOnlyList<SeniorityTieBreaks> tieBreaks)
		{
			var list = (keys ?? Enumerable.Empty<SeniorityKey>()).Where(k => k != null && !string.IsNullOrWhiteSpace(k.UserId))
				.GroupBy(k => k.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
			list.Sort((x, y) => Compare(x, y, rankFirst, tieBreaks));
			return list;
		}

		/// <summary>
		/// The effective seniority date: the entered date; else, when the policy defaults from employment, the employment start, else the
		/// service start; else none.
		/// </summary>
		public static (DateTime? Date, SeniorityDateSources Source) Effective(DateTime? entered, bool defaultFromEmployment, DateTime? employmentStart, DateTime? serviceStart)
		{
			if (entered.HasValue) return (entered.Value.Date, SeniorityDateSources.Manual);
			if (defaultFromEmployment && employmentStart.HasValue) return (employmentStart.Value.Date, SeniorityDateSources.Employment);
			if (defaultFromEmployment && serviceStart.HasValue) return (serviceStart.Value.Date, SeniorityDateSources.ServiceStart);
			return (null, SeniorityDateSources.None);
		}
	}
}
