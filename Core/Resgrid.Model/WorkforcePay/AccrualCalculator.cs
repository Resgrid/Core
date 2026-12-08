using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>A member's balance in one bank.</summary>
	public sealed class AccrualBalance
	{
		public string BankId { get; set; }
		public string BankName { get; set; }
		public string BankCode { get; set; }
		public int Kind { get; set; }
		public decimal Hours { get; set; }
		public decimal? MaxBalanceHours { get; set; }
		public bool AllowNegative { get; set; }
	}

	/// <summary>Pure leave-bank arithmetic (shifts plan §4.8): which rule applies, what a timecard or a grant earns, caps and year-end expiry.</summary>
	public static class AccrualCalculator
	{
		public static int ServiceMonths(DateTime? serviceStart, DateTime asOf)
		{
			if (!serviceStart.HasValue || serviceStart.Value.Date > asOf.Date) return 0;
			var start = serviceStart.Value.Date;
			var months = (asOf.Year - start.Year) * 12 + asOf.Month - start.Month;
			if (asOf.Day < start.Day) months--;
			return Math.Max(0, months);
		}

		public static IReadOnlyCollection<int> RoleIds(string csv) =>
			string.IsNullOrWhiteSpace(csv) ? Array.Empty<int>() : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).Distinct().ToArray();

		public static bool Applies(WorkforceAccrualRule rule, IReadOnlyCollection<int> memberRoleIds, DateTime? serviceStart, DateTime asOf)
		{
			if (rule == null || rule.IsArchived) return false;
			var roles = RoleIds(rule.RoleIdsCsv);
			if (roles.Count > 0 && (memberRoleIds == null || !roles.Any(memberRoleIds.Contains))) return false;
			var months = ServiceMonths(serviceStart, asOf);
			if (rule.MinServiceMonths.HasValue && months < rule.MinServiceMonths.Value) return false;
			if (rule.MaxServiceMonths.HasValue && months >= rule.MaxServiceMonths.Value) return false;
			if (rule.WaitingDays > 0 && (!serviceStart.HasValue || (asOf.Date - serviceStart.Value.Date).TotalDays < rule.WaitingDays)) return false;
			return true;
		}

		/// <summary>The rules that apply to a member in one bank: per method, the most senior matching tier (highest minimum service).</summary>
		public static List<WorkforceAccrualRule> Effective(IEnumerable<WorkforceAccrualRule> rules, string bankId, IReadOnlyCollection<int> memberRoleIds, DateTime? serviceStart, DateTime asOf) =>
			(rules ?? Enumerable.Empty<WorkforceAccrualRule>())
				.Where(r => string.Equals(r.BankId, bankId, StringComparison.OrdinalIgnoreCase) && Applies(r, memberRoleIds, serviceStart, asOf))
				.GroupBy(r => r.Method)
				.Select(g => g.OrderByDescending(r => r.MinServiceMonths ?? 0).ThenBy(r => r.Id, StringComparer.Ordinal).First())
				.ToList();

		/// <summary>What one timecard earns under a rule (per hour worked or per pay period); grants earn nothing here.</summary>
		public static decimal ForTimecard(WorkforceAccrualRule rule, decimal hoursWorked) => (AccrualMethods)rule.Method switch
		{
			AccrualMethods.PerHourWorked => Round(Math.Max(0m, hoursWorked) * rule.RateHours),
			AccrualMethods.PerPayPeriod => Round(rule.RateHours),
			_ => 0m
		};

		/// <summary>Earned hours limited by the bank's maximum balance.</summary>
		public static decimal Capped(WorkforceAccrualBank bank, decimal balance, decimal earned)
		{
			if (earned <= 0) return 0m;
			if (bank?.MaxBalanceHours == null) return Round(earned);
			return Round(Math.Max(0m, Math.Min(earned, bank.MaxBalanceHours.Value - balance)));
		}

		/// <summary>Hours that expire at the fiscal year start (balance above the carry-over maximum).</summary>
		public static decimal YearEndExpiry(WorkforceAccrualBank bank, decimal balance) =>
			bank?.CarryoverMaxHours == null || balance <= bank.CarryoverMaxHours.Value ? 0m : Round(balance - bank.CarryoverMaxHours.Value);

		/// <summary>The fiscal year start on or before <paramref name="asOf"/>.</summary>
		public static DateTime FiscalYearStart(WorkforceAccrualBank bank, DateTime asOf)
		{
			var month = Math.Max(1, Math.Min(12, bank?.FiscalYearStartMonth ?? 1));
			var start = new DateTime(asOf.Year, month, 1);
			return start > asOf.Date ? start.AddYears(-1) : start;
		}

		/// <summary>The grant key of a monthly or annual rule for a date ("2026-12", "2027"), or null for the other methods.</summary>
		public static string GrantKey(WorkforceAccrualRule rule, WorkforceAccrualBank bank, DateTime asOf) => (AccrualMethods)rule.Method switch
		{
			AccrualMethods.Monthly => asOf.ToString("yyyy-MM", CultureInfo.InvariantCulture),
			AccrualMethods.Annual => FiscalYearStart(bank, asOf).ToString("yyyy-MM", CultureInfo.InvariantCulture),
			_ => null
		};

		public static decimal Balance(IEnumerable<WorkforceAccrualEntry> entries) => Round((entries ?? Enumerable.Empty<WorkforceAccrualEntry>()).Sum(e => e.Hours));

		/// <summary>
		/// The lowest balance a change of <paramref name="hours"/> effective on <paramref name="effectiveOn"/> leaves: on that date (entries effective
		/// on or before it, the same day's credits included) and on every later date an entry is effective, so a credit dated later never covers
		/// the change and a debit already dated later still counts against it.
		/// </summary>
		public static decimal LowestBalanceFrom(IEnumerable<WorkforceAccrualEntry> entries, DateTime effectiveOn, decimal hours)
		{
			var list = (entries ?? Enumerable.Empty<WorkforceAccrualEntry>()).ToList();
			var day = effectiveOn.Date;
			return list.Select(e => e.EffectiveOn.Date).Where(d => d > day).Append(day).Distinct()
				.Min(d => Round(Balance(list.Where(e => e.EffectiveOn.Date <= d)) + hours));
		}

		/// <summary>
		/// The highest balance from <paramref name="from"/> through <paramref name="through"/>: on <paramref name="from"/> (entries effective on or
		/// before it) and on every later date in the window an entry is effective. A credit backdated to <paramref name="from"/> is capped by this,
		/// so it never lifts the balance over the bank's maximum on a day between its date and today; entries dated after
		/// <paramref name="through"/> are not in the bank yet and take no part.
		/// </summary>
		public static decimal HighestBalanceBetween(IEnumerable<WorkforceAccrualEntry> entries, DateTime from, DateTime through)
		{
			var list = (entries ?? Enumerable.Empty<WorkforceAccrualEntry>()).Where(e => e.EffectiveOn.Date <= through.Date).ToList();
			var day = from.Date;
			return list.Select(e => e.EffectiveOn.Date).Where(d => d > day).Append(day).Distinct()
				.Max(d => Balance(list.Where(e => e.EffectiveOn.Date <= d)));
		}

		public static decimal Round(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);
	}
}
