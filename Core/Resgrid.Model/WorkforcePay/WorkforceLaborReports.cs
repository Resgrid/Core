using System;
using System.Collections.Generic;

namespace Resgrid.Model.WorkforcePay
{
	// Workforce Pro SM7 labor reports (shifts plan SM7 "Reports: EU/UK averaging; overtime and labor reports"): labor hours by member and pay
	// period, and the average weekly working time over a reference period (EU Working Time Directive art. 6 and 16, UK Working Time
	// Regulations reg. 4). Hours only, never money. "Resgrid calculates; your department confirms": every figure is a calculation for the
	// department to review, never a compliance claim.

	/// <summary>A group a labor report can be filtered by: every group for pay setup managers and unrestricted approvers, their own group for an
	/// approver locked to it.</summary>
	public sealed class WorkforceLaborReportGroup
	{
		public int GroupId { get; set; }
		public string Name { get; set; }
	}

	/// <summary>Labor hours by member and pay period: every timecard in the reader's scope whose pay period overlaps the range, shown whole.</summary>
	public sealed class WorkforceLaborHoursReport
	{
		/// <summary>The longest range one report reads, in days (as the labor cost report).</summary>
		public const int MaxRangeDays = 400;

		public DateTime From { get; set; }
		public DateTime To { get; set; }
		/// <summary>The group filter applied, or null for every member in scope.</summary>
		public int? GroupId { get; set; }
		public int TimecardCount { get; set; }
		public int MemberCount { get; set; }
		/// <summary>One row per member and pay period, by member name then period start.</summary>
		public List<WorkforceLaborHoursRow> Rows { get; set; } = new List<WorkforceLaborHoursRow>();
		public WorkforceLaborHoursRow Totals { get; set; } = new WorkforceLaborHoursRow();
		public List<WorkforceLaborReportGroup> Groups { get; set; } = new List<WorkforceLaborReportGroup>();
	}

	/// <summary>One member's timecard for one pay period, its stored hour totals (never an amount).</summary>
	public sealed class WorkforceLaborHoursRow
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string GroupName { get; set; }
		public string TimecardId { get; set; }
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		/// <summary><see cref="TimecardStates"/>.</summary>
		public int State { get; set; }
		public decimal TotalHours { get; set; }
		public decimal RegularHours { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal OtherHours { get; set; }
		public decimal CompEarnedHours { get; set; }
	}

	/// <summary>Whether a member's working-time opt-out (SM4 <see cref="LaborRuleOptOut"/>) was in force over the reference period.</summary>
	public enum WorkingTimeOptOutStates
	{
		None = 0,
		/// <summary>Signed on or before the first day and not withdrawn before the last.</summary>
		WholePeriod = 1,
		/// <summary>In force for some of the period only (signed or withdrawn inside it).</summary>
		PartOfPeriod = 2
	}

	/// <summary>
	/// Average weekly working time per member over a reference period of whole weeks ending on <see cref="EndDate"/>, against a weekly limit:
	/// the hours worked on the members' timecards in the period (leave, holiday not worked, payouts, premiums and shifts traded away left out;
	/// traded shifts worked for someone else counted) divided by the number of weeks. Days without a timecard count as no hours.
	/// </summary>
	public sealed class WorkforceWorkingTimeAverageReport
	{
		public DateTime StartDate { get; set; }
		public DateTime EndDate { get; set; }
		public int Weeks { get; set; }
		public decimal WeeklyLimit { get; set; }
		/// <summary>The weeks and limit came from the rolling-average check (106) of the department's default rule set.</summary>
		public bool FromRuleSet { get; set; }
		public string RuleSetName { get; set; }
		public int? GroupId { get; set; }
		public int TimecardCount { get; set; }
		public int OverLimitCount { get; set; }
		/// <summary>The members' working-time opt-outs were read (the opted-out column is shown).</summary>
		public bool OptOutsChecked { get; set; }
		public int DaysInPeriod => Weeks * 7;
		/// <summary>One row per member with a timecard in the period, highest average first.</summary>
		public List<WorkforceWorkingTimeAverageRow> Rows { get; set; } = new List<WorkforceWorkingTimeAverageRow>();
		public List<WorkforceLaborReportGroup> Groups { get; set; } = new List<WorkforceLaborReportGroup>();
	}

	public sealed class WorkforceWorkingTimeAverageRow
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string GroupName { get; set; }
		/// <summary>Hours worked in the reference period.</summary>
		public decimal WorkedHours { get; set; }
		/// <summary>Leave and holiday hours in the period: shown, never counted as working time.</summary>
		public decimal LeaveHours { get; set; }
		public decimal AverageWeeklyHours { get; set; }
		/// <summary>The most hours worked in one of the period's weeks (weeks counted back from the end date).</summary>
		public decimal HighestWeekHours { get; set; }
		/// <summary>Days of the period inside one of the member's timecards; fewer than the period's days means part of it has no timecard.</summary>
		public int DaysCovered { get; set; }
		/// <summary>The average is above the weekly limit.</summary>
		public bool OverLimit { get; set; }
		public WorkingTimeOptOutStates OptOut { get; set; }
	}
}
