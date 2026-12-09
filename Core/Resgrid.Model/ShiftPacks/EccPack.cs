using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>A console position the ECC preset adds to a shift as an SM3 position.</summary>
	public sealed class EccConsolePreset
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int MinimumCount { get; set; } = 1;
		public bool IsRequired { get; set; } = true;
	}

	/// <summary>Leave and other time a scheduled member is not at a console (net-available-hours deductions).</summary>
	public sealed class NetHoursDeduction
	{
		public string Name { get; set; }
		public decimal Hours { get; set; }
	}

	/// <summary>A position to staff: hours a day, days a week, people at once.</summary>
	public sealed class CoveragePosition
	{
		public string Name { get; set; }
		public decimal HoursPerDay { get; set; } = 24m;
		public decimal DaysPerWeek { get; set; } = 7m;
		public int Staff { get; set; } = 1;
	}

	/// <summary>The inputs of the net-available-hours / FTE calculator (R18), saved with the ECC pack.</summary>
	public sealed class NetAvailableHoursInput
	{
		/// <summary>Hours a full-time member is scheduled in a year (2,080 for 40 h × 52 weeks).</summary>
		public decimal ScheduledHoursPerYear { get; set; } = 2080m;
		/// <summary>Weeks a position is covered in a year (52 as the RETAINS workbook counts: a 24×7 seat is 8,736 hours).</summary>
		public decimal WeeksPerYear { get; set; } = 52m;
		/// <summary>Extra staff for turnover and vacancies, as a percent of the base FTE (RETAINS adds it on top).</summary>
		public decimal TurnoverPercent { get; set; }
		public List<NetHoursDeduction> Deductions { get; set; } = new List<NetHoursDeduction>();
		public List<CoveragePosition> Positions { get; set; } = new List<CoveragePosition>();

		public List<string> Validate()
		{
			var errors = new List<string>();
			if (ScheduledHoursPerYear <= 0 || ScheduledHoursPerYear > 8784) errors.Add("ScheduledHoursPerYear");
			if (WeeksPerYear <= 0 || WeeksPerYear > 53) errors.Add("WeeksPerYear");
			if (TurnoverPercent < 0 || TurnoverPercent > 100) errors.Add("TurnoverPercent");
			if ((Deductions ?? new List<NetHoursDeduction>()).Any(d => d == null || d.Hours < 0 || d.Hours > 8784 || (d.Name?.Length ?? 0) > 100)) errors.Add("Deductions");
			if ((Deductions?.Sum(d => d?.Hours ?? 0m) ?? 0m) >= ScheduledHoursPerYear) errors.Add("DeductionsExceedSchedule");
			if ((Positions ?? new List<CoveragePosition>()).Any(p => p == null || p.HoursPerDay <= 0 || p.HoursPerDay > 24 || p.DaysPerWeek <= 0 || p.DaysPerWeek > 7
				|| p.Staff < 1 || p.Staff > 100 || (p.Name?.Length ?? 0) > 100)) errors.Add("Positions");
			if ((Deductions?.Count ?? 0) > 30 || (Positions?.Count ?? 0) > 50) errors.Add("TooMany");
			return errors;
		}
	}

	public sealed class CoveragePositionResult
	{
		public string Name { get; set; }
		/// <summary>Hours of coverage a year (hours a day × days a week × weeks a year × staff).</summary>
		public decimal HoursPerYear { get; set; }
		/// <summary>Full-time members the coverage takes (hours a year ÷ net available hours), unrounded to 2 places.</summary>
		public decimal Fte { get; set; }
	}

	public sealed class NetAvailableHoursResult
	{
		public decimal ScheduledHoursPerYear { get; set; }
		public decimal DeductedHours { get; set; }
		/// <summary>Net available work hours per full-time member a year.</summary>
		public decimal NetAvailableHours { get; set; }
		/// <summary>Net ÷ scheduled, 0-1.</summary>
		public decimal AvailabilityFactor { get; set; }
		public List<CoveragePositionResult> Positions { get; set; } = new List<CoveragePositionResult>();
		/// <summary>Coverage hours ÷ net available hours, before turnover.</summary>
		public decimal BaseFte { get; set; }
		public decimal TurnoverPercent { get; set; }
		/// <summary>Base FTE × (1 + turnover).</summary>
		public decimal TotalFte { get; set; }
		/// <summary>Whole members to hire: the total rounded up.</summary>
		public int TotalFteRoundedUp { get; set; }
	}

	/// <summary>
	/// The net-available-work-hours staffing method (APCO Project RETAINS style, R18): a full-time member's scheduled hours less leave, training
	/// and other time away give the hours each member really covers; a position's yearly coverage hours divided by that gives the members it
	/// takes, and a turnover allowance is added on top. Pure arithmetic on the department's own figures.
	/// </summary>
	public static class NetAvailableHoursCalculator
	{

		public static NetAvailableHoursResult Calculate(NetAvailableHoursInput input)
		{
			if (input == null) throw new ArgumentNullException(nameof(input));
			var deducted = (input.Deductions ?? new List<NetHoursDeduction>()).Where(d => d != null).Sum(d => Math.Max(0m, d.Hours));
			var net = input.ScheduledHoursPerYear - deducted;
			var result = new NetAvailableHoursResult
			{
				ScheduledHoursPerYear = input.ScheduledHoursPerYear, DeductedHours = deducted, NetAvailableHours = net,
				AvailabilityFactor = input.ScheduledHoursPerYear > 0 ? ShiftPackMath.Round(net / input.ScheduledHoursPerYear, 4) : 0m
			};
			foreach (var position in input.Positions ?? new List<CoveragePosition>())
			{
				if (position == null) continue;
				var hours = ShiftPackMath.Round(position.HoursPerDay * position.DaysPerWeek * input.WeeksPerYear * position.Staff, 2);
				result.Positions.Add(new CoveragePositionResult { Name = position.Name, HoursPerYear = hours, Fte = net > 0 ? ShiftPackMath.Round(hours / net, 2) : 0m });
			}
			result.TurnoverPercent = Math.Max(0m, input.TurnoverPercent);
			result.BaseFte = net > 0 ? ShiftPackMath.Round(result.Positions.Sum(p => p.HoursPerYear) / net, 2) : 0m;
			result.TotalFte = ShiftPackMath.Round(result.BaseFte * (1m + result.TurnoverPercent / 100m), 2);
			result.TotalFteRoundedUp = (int)Math.Ceiling(result.TotalFte);
			return result;
		}
	}

	/// <summary>The ECC pack's settings (pack "ecc").</summary>
	public sealed class EccPackSettings
	{
		/// <summary>Check that every trainee on a shift day has a communications training officer (CTO) on the same day.</summary>
		public bool PairingEnabled { get; set; }
		/// <summary>Roles that mark a member as a trainee.</summary>
		public List<int> TraineeRoleIds { get; set; } = new List<int>();
		/// <summary>Roles that mark a member as a CTO.</summary>
		public List<int> CtoRoleIds { get; set; } = new List<int>();
		/// <summary>The CTO must be on the same position (seat) as the trainee, not just the same day.</summary>
		public bool SamePosition { get; set; }
		/// <summary>Shifts the check covers (empty: every shift).</summary>
		public List<int> ShiftIds { get; set; } = new List<int>();
		public NetAvailableHoursInput Calculator { get; set; } = EccPresets.DefaultCalculator();
	}

	public static class EccPresets
	{
		/// <summary>The console positions a typical public safety answering point staffs; names are the department's to change.</summary>
		public static IReadOnlyList<EccConsolePreset> ConsolePositions { get; } = new[]
		{
			new EccConsolePreset { Key = "call-taker", Name = "Call taker" },
			new EccConsolePreset { Key = "fire-ems-dispatch", Name = "Fire/EMS dispatcher" },
			new EccConsolePreset { Key = "law-dispatch", Name = "Law enforcement dispatcher" },
			new EccConsolePreset { Key = "tac-radio", Name = "Tactical / radio", IsRequired = false },
			new EccConsolePreset { Key = "supervisor", Name = "Communications supervisor" },
			new EccConsolePreset { Key = "cto", Name = "Communications training officer", IsRequired = false }
		};

		public const string RetainsSource = "Net available work hours method of the APCO Project RETAINS Staffing Workbook (2005), Tables II-1 and II-3";

		/// <summary>Starting figures: a 40-hour week and the deduction lines of the RETAINS workbook with zero hours; every number is the
		/// department's to fill from its own leave and break history.</summary>
		public static NetAvailableHoursInput DefaultCalculator() => new NetAvailableHoursInput
		{
			ScheduledHoursPerYear = 2080m,
			WeeksPerYear = 52m,
			Deductions = new List<NetHoursDeduction>
			{
				new NetHoursDeduction { Name = "Vacation and holidays", Hours = 0m },
				new NetHoursDeduction { Name = "Sick leave", Hours = 0m },
				new NetHoursDeduction { Name = "Personal leave", Hours = 0m },
				new NetHoursDeduction { Name = "Training", Hours = 0m },
				new NetHoursDeduction { Name = "Military and family leave", Hours = 0m },
				new NetHoursDeduction { Name = "Meals and breaks", Hours = 0m },
				new NetHoursDeduction { Name = "Other", Hours = 0m }
			},
			Positions = new List<CoveragePosition> { new CoveragePosition { Name = "Call taker", HoursPerDay = 24m, DaysPerWeek = 7m, Staff = 1 } }
		};
	}

	/// <summary>A member on a shift day, as the pairing check needs it.</summary>
	public sealed class PairingDayMember
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public int? PositionId { get; set; }
		public HashSet<int> RoleIds { get; set; } = new HashSet<int>();
	}

	public sealed class PairingDay
	{
		public int ShiftDayId { get; set; }
		public int ShiftId { get; set; }
		public string ShiftName { get; set; }
		public DateTime Day { get; set; }
		public List<PairingDayMember> Members { get; set; } = new List<PairingDayMember>();
		/// <summary>The day's seats could not be read (the read failed, was incomplete, or was past the read limit): same-position matching does not
		/// apply, the day is checked by day only.</summary>
		public bool PositionsUnavailable { get; set; }
	}

	public sealed class PairingFinding
	{
		public int ShiftDayId { get; set; }
		public int ShiftId { get; set; }
		public string ShiftName { get; set; }
		public DateTime Day { get; set; }
		public string TraineeUserId { get; set; }
		public string TraineeName { get; set; }
		public int? PositionId { get; set; }
		/// <summary>CTOs on the day (any position), for the reader.</summary>
		public int CtosOnDay { get; set; }
	}

	/// <summary>CTO/trainee pairing (pure): a trainee on a shift day with no CTO (on the same position when the settings ask) is a finding.</summary>
	public static class EccPairingChecker
	{
		public static List<PairingFinding> Check(EccPackSettings settings, IEnumerable<PairingDay> days)
		{
			var findings = new List<PairingFinding>();
			if (settings == null || !settings.PairingEnabled) return findings;
			var trainee = new HashSet<int>(settings.TraineeRoleIds ?? new List<int>());
			var cto = new HashSet<int>(settings.CtoRoleIds ?? new List<int>());
			if (trainee.Count == 0 || cto.Count == 0) return findings;
			var shifts = new HashSet<int>(settings.ShiftIds ?? new List<int>());
			foreach (var day in days ?? Enumerable.Empty<PairingDay>())
			{
				if (day == null || (shifts.Count > 0 && !shifts.Contains(day.ShiftId))) continue;
				var members = day.Members ?? new List<PairingDayMember>();
				var ctos = members.Where(m => m.RoleIds != null && m.RoleIds.Overlaps(cto)).ToList();
				foreach (var member in members.Where(m => m.RoleIds != null && m.RoleIds.Overlaps(trainee)))
				{
					// A member who holds both roles is not their own CTO.
					var others = ctos.Where(c => !string.Equals(c.UserId, member.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
					// Same position only where the day's seats were read; a day without seat data is checked by day.
					var paired = settings.SamePosition && !day.PositionsUnavailable
						? others.Any(c => c.PositionId.HasValue && c.PositionId == member.PositionId)
						: others.Count > 0;
					if (paired) continue;
					findings.Add(new PairingFinding
					{
						ShiftDayId = day.ShiftDayId, ShiftId = day.ShiftId, ShiftName = day.ShiftName, Day = day.Day.Date, TraineeUserId = member.UserId,
						TraineeName = member.Name, PositionId = member.PositionId, CtosOnDay = others.Count
					});
				}
			}
			return findings.OrderBy(f => f.Day).ThenBy(f => f.ShiftName, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.TraineeName, StringComparer.CurrentCultureIgnoreCase).ToList();
		}
	}
}
