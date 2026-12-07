using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>One column of an export layout.</summary>
	public sealed class PayrollExportColumn
	{
		public string Header { get; set; }
		/// <summary>A <see cref="PayrollExportFields"/> value.</summary>
		public string Field { get; set; }
		/// <summary>Fixed width: the column width (values are padded or cut).</summary>
		public int? Width { get; set; }
		public bool AlignRight { get; set; }
		/// <summary>Fixed width pad character (default space; "0" for zero-filled numbers).</summary>
		public string PadChar { get; set; }
		/// <summary>The value of a Constant column.</summary>
		public string Constant { get; set; }
	}

	public static class PayrollExportFields
	{
		public const string EmployeeId = "employeeId";
		public const string FirstName = "firstName";
		public const string LastName = "lastName";
		public const string FullName = "fullName";
		public const string Email = "email";
		public const string PeriodStart = "periodStart";
		public const string PeriodEnd = "periodEnd";
		public const string WorkDate = "workDate";
		public const string PayCode = "payCode";
		public const string PayCodeName = "payCodeName";
		public const string Hours = "hours";
		public const string Units = "units";
		public const string Rate = "rate";
		public const string Amount = "amount";
		public const string CostCenter = "costCenter";
		public const string Group = "group";
		public const string TimecardId = "timecardId";
		public const string Constant = "constant";

		public static readonly IReadOnlyList<string> All = new[]
		{
			EmployeeId, FirstName, LastName, FullName, Email, PeriodStart, PeriodEnd, WorkDate, PayCode, PayCodeName, Hours, Units, Rate, Amount, CostCenter, Group,
			TimecardId, Constant
		};

		public static readonly IReadOnlyCollection<string> Money = new HashSet<string>(StringComparer.Ordinal) { Rate, Amount };
		private static readonly HashSet<string> Numbers = new HashSet<string>(StringComparer.Ordinal) { Hours, Units, Rate, Amount };
		public static bool IsNumber(string field) => Numbers.Contains(field);
	}

	/// <summary>A row before grouping: one pay line of one approved timecard, with the member's payroll details.</summary>
	public sealed class PayrollExportRow
	{
		public string EmployeeId { get; set; }
		public string FirstName { get; set; }
		public string LastName { get; set; }
		public string Email { get; set; }
		public string CostCenter { get; set; }
		public string Group { get; set; }
		public string TimecardId { get; set; }
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public DateTime? WorkDate { get; set; }
		public string PayCode { get; set; }
		public string PayCodeName { get; set; }
		public decimal Hours { get; set; }
		public decimal? Units { get; set; }
		public decimal? Rate { get; set; }
		public decimal? Amount { get; set; }
	}

	public sealed class PayrollExportLayout
	{
		public PayrollExportFormats Format { get; set; }
		public PayrollExportGroupings Grouping { get; set; }
		public bool IncludeHeader { get; set; } = true;
		public string DateFormat { get; set; } = "yyyy-MM-dd";
		public int DecimalPlaces { get; set; } = 2;
		public bool IncludeAmounts { get; set; }
		public List<PayrollExportColumn> Columns { get; set; } = new List<PayrollExportColumn>();

		public static PayrollExportLayout From(WorkforcePayrollExportProfile profile) => new PayrollExportLayout
		{
			Format = (PayrollExportFormats)profile.Format, Grouping = (PayrollExportGroupings)profile.Grouping, IncludeHeader = profile.IncludeHeader,
			DateFormat = string.IsNullOrWhiteSpace(profile.DateFormat) ? "yyyy-MM-dd" : profile.DateFormat, DecimalPlaces = Math.Max(0, Math.Min(6, profile.DecimalPlaces)),
			IncludeAmounts = profile.IncludeAmounts, Columns = PayrollExportFormatter.ParseColumns(profile.ColumnsJson)
		};
	}

	/// <summary>
	/// Pure payroll export rendering (shifts plan §4.14). Deterministic: rows sort by employee, date and pay code and numbers use the invariant
	/// culture, so the same timecards always produce the same bytes and checksum. Text cells that start with a formula character are prefixed
	/// with an apostrophe (spreadsheet formula injection); numbers never are.
	/// </summary>
	public static class PayrollExportFormatter
	{
		private const string LineBreak = "\r\n";

		public static List<PayrollExportColumn> ParseColumns(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return new List<PayrollExportColumn>();
			try { return JsonConvert.DeserializeObject<List<PayrollExportColumn>>(json) ?? new List<PayrollExportColumn>(); }
			catch (JsonException) { return new List<PayrollExportColumn>(); }
		}

		public static string WriteColumns(IEnumerable<PayrollExportColumn> columns) =>
			JsonConvert.SerializeObject((columns ?? Enumerable.Empty<PayrollExportColumn>()).ToList(), new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

		/// <summary>Validation codes of a layout (empty when valid).</summary>
		public static List<string> Validate(PayrollExportLayout layout)
		{
			var errors = new List<string>();
			if (layout.Columns == null || layout.Columns.Count == 0) errors.Add("export_columns_required");
			foreach (var column in layout.Columns ?? new List<PayrollExportColumn>())
			{
				if (!PayrollExportFields.All.Contains(column.Field)) errors.Add("export_field_invalid");
				if (layout.Format == PayrollExportFormats.FixedWidth && (!column.Width.HasValue || column.Width < 1 || column.Width > 200)) errors.Add("export_width_required");
				if (!layout.IncludeAmounts && PayrollExportFields.Money.Contains(column.Field)) errors.Add("export_amounts_off");
				if (layout.Grouping == PayrollExportGroupings.PerPeriod && column.Field == PayrollExportFields.WorkDate) errors.Add("export_date_per_period");
			}
			try { _ = DateTime.MinValue.ToString(layout.DateFormat ?? "yyyy-MM-dd", CultureInfo.InvariantCulture); }
			catch (FormatException) { errors.Add("export_date_format_invalid"); }
			return errors.Distinct().ToList();
		}

		/// <summary>Groups rows per line (as given), per day or per period (employee and pay code), summing hours, units and amounts.</summary>
		public static List<PayrollExportRow> Group(IEnumerable<PayrollExportRow> rows, PayrollExportGroupings grouping)
		{
			var list = (rows ?? Enumerable.Empty<PayrollExportRow>()).ToList();
			IEnumerable<PayrollExportRow> grouped = grouping switch
			{
				PayrollExportGroupings.PerDay => list.GroupBy(r => (r.TimecardId, r.EmployeeId, Date: r.WorkDate?.Date, r.PayCode)).Select(g => Sum(g, g.First().WorkDate?.Date)),
				PayrollExportGroupings.PerPeriod => list.GroupBy(r => (r.TimecardId, r.EmployeeId, r.PayCode)).Select(g => Sum(g, null)),
				_ => list
			};
			return grouped.OrderBy(r => r.LastName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.FirstName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
				.ThenBy(r => r.EmployeeId ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.TimecardId ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.WorkDate ?? DateTime.MinValue)
				.ThenBy(r => r.PayCode ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.Hours).ToList();
		}

		private static PayrollExportRow Sum(IEnumerable<PayrollExportRow> group, DateTime? date)
		{
			var rows = group.ToList();
			var first = rows[0];
			var hours = rows.Sum(r => r.Hours);
			var units = rows.Any(r => r.Units.HasValue) ? rows.Sum(r => r.Units ?? 0m) : (decimal?)null;
			var amount = rows.All(r => r.Amount.HasValue) ? rows.Sum(r => r.Amount.Value) : (decimal?)null;
			var rates = rows.Where(r => r.Rate.HasValue).Select(r => r.Rate.Value).Distinct().ToList();
			return new PayrollExportRow
			{
				EmployeeId = first.EmployeeId, FirstName = first.FirstName, LastName = first.LastName, Email = first.Email, CostCenter = first.CostCenter, Group = first.Group,
				TimecardId = first.TimecardId, PeriodStart = first.PeriodStart, PeriodEnd = first.PeriodEnd, WorkDate = date, PayCode = first.PayCode, PayCodeName = first.PayCodeName,
				Hours = hours, Units = units, Amount = amount, Rate = rates.Count == 1 ? rates[0] : (decimal?)null
			};
		}

		/// <summary>Renders grouped rows to the file text.</summary>
		public static string Render(PayrollExportLayout layout, IEnumerable<PayrollExportRow> rows)
		{
			var grouped = Group(rows, layout.Grouping);
			var columns = (layout.Columns ?? new List<PayrollExportColumn>()).Where(c => layout.IncludeAmounts || !PayrollExportFields.Money.Contains(c.Field)).ToList();
			switch (layout.Format)
			{
				case PayrollExportFormats.Json:
				{
					var items = grouped.Select(row =>
					{
						var item = new Dictionary<string, object>(StringComparer.Ordinal);
						foreach (var column in columns)
						{
							var key = string.IsNullOrWhiteSpace(column.Header) ? column.Field : column.Header;
							item[key] = PayrollExportFields.IsNumber(column.Field) ? Fixed(Number(row, column.Field, layout.DecimalPlaces), layout.DecimalPlaces) : Text(row, column, layout);
						}
						return item;
					}).ToList();
					return JsonConvert.SerializeObject(items, Formatting.Indented);
				}
				case PayrollExportFormats.FixedWidth:
				{
					var sb = new StringBuilder();
					if (layout.IncludeHeader)
						sb.Append(string.Concat(columns.Select(c => Pad(c.Header ?? c.Field, c, header: true)))).Append(LineBreak);
					foreach (var row in grouped)
						sb.Append(string.Concat(columns.Select(c => Pad(Cell(row, c, layout), c, header: false)))).Append(LineBreak);
					return sb.ToString();
				}
				default:
				{
					var delimiter = layout.Format == PayrollExportFormats.Tsv ? "\t" : ",";
					var sb = new StringBuilder();
					if (layout.IncludeHeader)
						sb.Append(string.Join(delimiter, columns.Select(c => Quote(Guard(c.Header ?? c.Field), delimiter)))).Append(LineBreak);
					foreach (var row in grouped)
						sb.Append(string.Join(delimiter, columns.Select(c => Quote(Cell(row, c, layout), delimiter)))).Append(LineBreak);
					return sb.ToString();
				}
			}
		}

		public static string ContentType(PayrollExportFormats format) => format switch
		{
			PayrollExportFormats.Json => "application/json",
			PayrollExportFormats.Tsv => "text/tab-separated-values",
			PayrollExportFormats.FixedWidth => "text/plain",
			_ => "text/csv"
		};

		public static string Extension(PayrollExportFormats format) => format switch
		{
			PayrollExportFormats.Json => "json",
			PayrollExportFormats.Tsv => "tsv",
			PayrollExportFormats.FixedWidth => "txt",
			_ => "csv"
		};

		/// <summary>SHA-256 of the UTF-8 bytes, lowercase hex.</summary>
		public static string Checksum(string text)
		{
			using var sha = SHA256.Create();
			var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
			return string.Concat(hash.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
		}

		private static string Cell(PayrollExportRow row, PayrollExportColumn column, PayrollExportLayout layout) =>
			PayrollExportFields.IsNumber(column.Field) ? FormatNumber(Number(row, column.Field, layout.DecimalPlaces), layout.DecimalPlaces) : Guard(Text(row, column, layout));

		private static decimal? Number(PayrollExportRow row, string field, int decimals)
		{
			decimal? value = field switch
			{
				PayrollExportFields.Hours => row.Hours,
				PayrollExportFields.Units => row.Units,
				PayrollExportFields.Rate => row.Rate,
				PayrollExportFields.Amount => row.Amount,
				_ => null
			};
			return value.HasValue ? Math.Round(value.Value, decimals, MidpointRounding.AwayFromZero) : (decimal?)null;
		}

		/// <summary>The value with exactly <paramref name="decimals"/> places (12 and 12.00 serialize alike), or null.</summary>
		private static object Fixed(decimal? value, int decimals) =>
			value.HasValue ? decimal.Parse(FormatNumber(value, decimals), NumberStyles.Number, CultureInfo.InvariantCulture) : (object)null;

		private static string FormatNumber(decimal? value, int decimals) =>
			value.HasValue ? value.Value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : string.Empty;

		private static string Text(PayrollExportRow row, PayrollExportColumn column, PayrollExportLayout layout) => column.Field switch
		{
			PayrollExportFields.EmployeeId => row.EmployeeId,
			PayrollExportFields.FirstName => row.FirstName,
			PayrollExportFields.LastName => row.LastName,
			PayrollExportFields.FullName => string.Join(" ", new[] { row.FirstName, row.LastName }.Where(v => !string.IsNullOrWhiteSpace(v))),
			PayrollExportFields.Email => row.Email,
			PayrollExportFields.PeriodStart => row.PeriodStart.ToString(layout.DateFormat, CultureInfo.InvariantCulture),
			PayrollExportFields.PeriodEnd => row.PeriodEnd.ToString(layout.DateFormat, CultureInfo.InvariantCulture),
			PayrollExportFields.WorkDate => row.WorkDate?.ToString(layout.DateFormat, CultureInfo.InvariantCulture),
			PayrollExportFields.PayCode => row.PayCode,
			PayrollExportFields.PayCodeName => row.PayCodeName,
			PayrollExportFields.CostCenter => row.CostCenter,
			PayrollExportFields.Group => row.Group,
			PayrollExportFields.TimecardId => row.TimecardId,
			PayrollExportFields.Constant => column.Constant,
			_ => null
		} ?? string.Empty;

		/// <summary>Spreadsheet formula injection: a text cell starting with = + - @ (or a tab / carriage return) gets a leading apostrophe.</summary>
		private static string Guard(string value) =>
			!string.IsNullOrEmpty(value) && "=+-@\t\r".IndexOf(value[0]) >= 0 ? "'" + value : value ?? string.Empty;

		private static string Quote(string value, string delimiter)
		{
			value ??= string.Empty;
			if (value.Contains('"') || value.Contains(delimiter) || value.Contains('\n') || value.Contains('\r'))
				return "\"" + value.Replace("\"", "\"\"") + "\"";
			return value;
		}

		private static string Pad(string value, PayrollExportColumn column, bool header)
		{
			var width = column.Width ?? (value?.Length ?? 0);
			value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
			if (value.Length > width) return value.Substring(0, width);
			var pad = !header && !string.IsNullOrEmpty(column.PadChar) ? column.PadChar[0] : ' ';
			return column.AlignRight && !header ? value.PadLeft(width, pad) : value.PadRight(width, header ? ' ' : pad);
		}
	}

	/// <summary>
	/// Starter export layouts. Generic only (decision D15): each is a column template to confirm with the department's payroll provider, never
	/// a named vendor format until a customer confirms one.
	/// </summary>
	public static class PayrollExportPresets
	{
		public const string CsvPerDay = "csv-per-day";
		public const string CsvPerPeriod = "csv-per-period";
		public const string FixedWidthPerPeriod = "fixed-width-per-period";
		public const string JsonPerLine = "json-per-line";

		public static readonly IReadOnlyList<string> All = new[] { CsvPerDay, CsvPerPeriod, FixedWidthPerPeriod, JsonPerLine };

		public static WorkforcePayrollExportProfile Create(string key, string name)
		{
			var profile = new WorkforcePayrollExportProfile { Name = name, PresetKey = key, IncludeHeader = true, DateFormat = "yyyy-MM-dd", DecimalPlaces = 2, IncludeAmounts = false };
			List<PayrollExportColumn> columns;
			switch (key)
			{
				case CsvPerPeriod:
					profile.Format = (int)PayrollExportFormats.Csv; profile.Grouping = (int)PayrollExportGroupings.PerPeriod;
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "Employee ID", Field = PayrollExportFields.EmployeeId },
						new PayrollExportColumn { Header = "Last Name", Field = PayrollExportFields.LastName },
						new PayrollExportColumn { Header = "First Name", Field = PayrollExportFields.FirstName },
						new PayrollExportColumn { Header = "Period Start", Field = PayrollExportFields.PeriodStart },
						new PayrollExportColumn { Header = "Period End", Field = PayrollExportFields.PeriodEnd },
						new PayrollExportColumn { Header = "Pay Code", Field = PayrollExportFields.PayCode },
						new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours },
						new PayrollExportColumn { Header = "Units", Field = PayrollExportFields.Units },
						new PayrollExportColumn { Header = "Cost Center", Field = PayrollExportFields.CostCenter }
					};
					break;
				case FixedWidthPerPeriod:
					profile.Format = (int)PayrollExportFormats.FixedWidth; profile.Grouping = (int)PayrollExportGroupings.PerPeriod; profile.IncludeHeader = false;
					profile.DateFormat = "yyyyMMdd";
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "EMPID", Field = PayrollExportFields.EmployeeId, Width = 10 },
						new PayrollExportColumn { Header = "PEREND", Field = PayrollExportFields.PeriodEnd, Width = 8 },
						new PayrollExportColumn { Header = "CODE", Field = PayrollExportFields.PayCode, Width = 6 },
						new PayrollExportColumn { Header = "HOURS", Field = PayrollExportFields.Hours, Width = 9, AlignRight = true, PadChar = "0" },
						new PayrollExportColumn { Header = "CC", Field = PayrollExportFields.CostCenter, Width = 10 }
					};
					break;
				case JsonPerLine:
					profile.Format = (int)PayrollExportFormats.Json; profile.Grouping = (int)PayrollExportGroupings.PerLine;
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "employeeId", Field = PayrollExportFields.EmployeeId },
						new PayrollExportColumn { Header = "lastName", Field = PayrollExportFields.LastName },
						new PayrollExportColumn { Header = "firstName", Field = PayrollExportFields.FirstName },
						new PayrollExportColumn { Header = "workDate", Field = PayrollExportFields.WorkDate },
						new PayrollExportColumn { Header = "payCode", Field = PayrollExportFields.PayCode },
						new PayrollExportColumn { Header = "hours", Field = PayrollExportFields.Hours },
						new PayrollExportColumn { Header = "units", Field = PayrollExportFields.Units },
						new PayrollExportColumn { Header = "costCenter", Field = PayrollExportFields.CostCenter },
						new PayrollExportColumn { Header = "timecardId", Field = PayrollExportFields.TimecardId }
					};
					break;
				default:
					profile.Format = (int)PayrollExportFormats.Csv; profile.Grouping = (int)PayrollExportGroupings.PerDay; profile.PresetKey = CsvPerDay;
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "Employee ID", Field = PayrollExportFields.EmployeeId },
						new PayrollExportColumn { Header = "Last Name", Field = PayrollExportFields.LastName },
						new PayrollExportColumn { Header = "First Name", Field = PayrollExportFields.FirstName },
						new PayrollExportColumn { Header = "Date", Field = PayrollExportFields.WorkDate },
						new PayrollExportColumn { Header = "Pay Code", Field = PayrollExportFields.PayCode },
						new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours },
						new PayrollExportColumn { Header = "Units", Field = PayrollExportFields.Units },
						new PayrollExportColumn { Header = "Cost Center", Field = PayrollExportFields.CostCenter }
					};
					break;
			}
			profile.ColumnsJson = PayrollExportFormatter.WriteColumns(columns);
			return profile;
		}
	}
}
