using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Web.Areas.User.Models.TimePay
{
	/// <summary>What every time and pay page's shell needs (TimePay/_Shell): the module access, the flashed messages and the dunning grace.</summary>
	public sealed class TimePayShellView
	{
		public WorkforcePayModuleAccess Access { get; set; } = new WorkforcePayModuleAccess();
		/// <summary>When the Workforce Pro dunning grace ends (UTC); set for department admins only.</summary>
		public DateTime? GraceEndsUtc { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>My timecard: the acting member's card for a period, or why there is none (not seated, pay not set up yet).</summary>
	public sealed class TimePayHomeView
	{
		public TimecardPageView Card { get; set; }
		/// <summary>"SeatRequired", "PayNotConfigured" or "TimecardsOff" when there is no card to show.</summary>
		public string Notice { get; set; }
		public DateTime PeriodDate { get; set; }
	}

	/// <summary>A timecard page (mine or a member's), with the ADP grant the page holds after a reveal (null on a plain load).</summary>
	public sealed class TimecardPageView
	{
		public WorkforceTimecardDetailView Detail { get; set; }
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }
		/// <summary>The line being edited (null: the add form is empty).</summary>
		public TimeEntryForm EntryForm { get; set; } = new TimeEntryForm();
	}

	/// <summary>The add / change line form. Numbers are posted as invariant strings (browsers send "7.5" from number inputs in every UI culture).</summary>
	public sealed class TimeEntryForm
	{
		public string Id { get; set; }
		public string WorkDate { get; set; }
		public string StartsOn { get; set; }
		public string EndsOn { get; set; }
		public string Hours { get; set; }
		public string Units { get; set; }
		public string PayCodeId { get; set; }
		public int Source { get; set; } = (int)TimeEntrySources.Manual;
		public bool SleepInterrupted { get; set; }
		public int? CallId { get; set; }
		public string Note { get; set; }
		public string Amount { get; set; }
		public int Revision { get; set; }
	}

	public sealed class TimePayClockView
	{
		public WorkforcePunchStatus Status { get; set; } = new WorkforcePunchStatus();
		/// <summary>Supervisors: the member whose punches are listed (null: the acting member).</summary>
		public string UserId { get; set; }
		public string MemberName { get; set; }
		public DateTime From { get; set; }
		public DateTime To { get; set; }
		public List<WorkforceTimePunch> Punches { get; set; } = new List<WorkforceTimePunch>();
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		public bool CanCorrect { get; set; }
		/// <summary>From a kiosk screen's scanned link: the kiosk and the code it showed (the member's punch form opens with them).</summary>
		public string KioskId { get; set; }
		public string KioskCode { get; set; }
		/// <summary>Pay setup managers and approvers: the station kiosks list (managers edit it) and its screens.</summary>
		public bool CanOpenKiosk { get; set; }
	}

	public sealed class TimePayKiosksView
	{
		public List<WorkforceTimeClockKiosk> Kiosks { get; set; } = new List<WorkforceTimeClockKiosk>();
		public List<SelectListItem> Stations { get; set; } = new List<SelectListItem>();
		public Dictionary<int, string> StationNames { get; set; } = new Dictionary<int, string>();
		public bool CanEdit { get; set; }
	}

	public sealed class TimePayKioskView
	{
		public WorkforceKioskScreen Screen { get; set; }
		/// <summary>The link a member scans: their own clock page with this kiosk and the current code filled in.</summary>
		public string PunchUrl { get; set; }
	}

	public sealed class TimePayBalancesView
	{
		public WorkforceAccrualLedgerView Ledger { get; set; }
		public string UserId { get; set; }
		public string BankId { get; set; }
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Banks { get; set; } = new List<SelectListItem>();
		public bool CanAdjust { get; set; }
	}

	public sealed class TimePayImportView
	{
		public string Csv { get; set; }
		public WorkforceImportResult Result { get; set; }
	}

	public sealed class TimePayMemberView
	{
		public WorkforcePayMemberView Member { get; set; }
		public List<SelectListItem> RuleSets { get; set; } = new List<SelectListItem>();
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }
	}

	public sealed class TimePayMemberForm
	{
		public string UserId { get; set; }
		public string RuleSetId { get; set; }
		public string CostCenter { get; set; }
		public string ServiceStartDate { get; set; }
		public string ExternalEmployeeId { get; set; }
		public int? PayBasis { get; set; }
		public string BaseAmount { get; set; }
		public string Currency { get; set; }
		public string RateEffectiveOn { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>One setup row's edit page (pay code, calendar, rule set, bank, accrual rule or export profile).</summary>
	public sealed class TimePaySetupEditView<T>
	{
		public T Item { get; set; }
		public WorkforcePaySetupView Setup { get; set; }
		/// <summary>Rule sets: the rules as indented JSON; export profiles: the columns and the pay code map.</summary>
		public string Json { get; set; }
		public string Json2 { get; set; }
		public bool IsNew { get; set; }
		/// <summary>The department's roles (rule sets and accrual rules apply to roles).</summary>
		public List<SelectListItem> Roles { get; set; } = new List<SelectListItem>();
		public bool Selected(string csv, string roleId) => !string.IsNullOrEmpty(csv) && csv.Split(',').Any(id => id.Trim() == roleId);
	}

	public sealed class TimePayExportView
	{
		public List<WorkforcePayCalendar> Calendars { get; set; } = new List<WorkforcePayCalendar>();
		public List<WorkforcePayrollExportProfile> Profiles { get; set; } = new List<WorkforcePayrollExportProfile>();
		public string CalendarId { get; set; }
		public string ProfileId { get; set; }
		public DateTime PeriodDate { get; set; }
		public WorkforcePayrollExportPreview Preview { get; set; }
		public List<WorkforcePayrollExportBatch> Batches { get; set; } = new List<WorkforcePayrollExportBatch>();
	}

	public sealed class TimePayReportView
	{
		public WorkforceLaborCostReport Report { get; set; }
		public DateTime From { get; set; }
		public DateTime To { get; set; }
		public string GroupBy { get; set; }
		/// <summary>The grant that revealed the pay amounts (ReportRevealed), for the page's reveal timer; null when nothing was revealed.</summary>
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }
	}

	/// <summary>Invariant parsing of the posted numbers and dates (see <see cref="TimeEntryForm"/>).</summary>
	public static class TimePayForm
	{
		public static decimal? Decimal(string value)
		{
			if (string.IsNullOrWhiteSpace(value)) return null;
			value = value.Trim();
			if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var invariant)) return invariant;
			if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.CurrentCulture, out var local)) return local;
			return null;
		}

		public static DateTime? Date(string value)
		{
			if (string.IsNullOrWhiteSpace(value)) return null;
			var formats = new[] { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.fff", "yyyy-MM-dd HH:mm" };
			return DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
				? DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified) : null;
		}

		public static string Number(decimal? value, int places = 2) => value?.ToString("0." + new string('#', Math.Max(places, 1)), CultureInfo.InvariantCulture);
		public static string DateInput(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		/// <summary>A datetime-local value to the second (the input needs <c>step="1"</c>), so a save that did not touch the time keeps it.</summary>
		public static string DateTimeInput(DateTime? value) => value?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
		public static string Hours(decimal value) => value.ToString("0.##", CultureInfo.CurrentCulture);
		public static string Money(decimal? value, string currency)
		{
			if (!value.HasValue) return null;
			return value.Value.ToString("N2", CultureInfo.CurrentCulture) + (string.IsNullOrWhiteSpace(currency) ? "" : " " + currency);
		}
	}
}
