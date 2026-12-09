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

		/// <summary>
		/// Only rows whose payroll code (after the profile's pay code map) is one of these fill the cell; other rows leave it blank. Case-insensitive.
		/// For a provider that takes regular and overtime hours in their own columns ("Reg Hours", "O/T Hours"). With per-member grouping the cell
		/// totals the member's rows of these codes.
		/// </summary>
		public List<string> PayCodes { get; set; }

		/// <summary>Rows whose payroll code is one of these leave the cell blank: the "any other earning" code and hours columns.</summary>
		public List<string> ExceptPayCodes { get; set; }

		/// <summary>Date columns: this column's date format instead of the layout's.</summary>
		public string DateFormat { get; set; }

		/// <summary>Number columns: this column's decimal places (0–6) instead of the layout's.</summary>
		public int? Decimals { get; set; }

		/// <summary>Number columns in delimited and fixed width files: "," writes a decimal comma (continental European imports); default ".".</summary>
		public string DecimalSeparator { get; set; }

		/// <summary>Delimited files: always wrap this column (header and values) in double quotes, not only when the value needs it.</summary>
		[JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
		public bool Quote { get; set; }

		/// <summary>
		/// The file's rows are ordered by the columns that carry a Sort (lowest first, numbers as numbers), for a provider that wants the file in
		/// employee code order. Without one, rows sort by name, employee id, date and pay code.
		/// </summary>
		public int? Sort { get; set; }

		internal bool Filtered => (PayCodes != null && PayCodes.Count > 0) || (ExceptPayCodes != null && ExceptPayCodes.Count > 0);

		internal bool Matches(string payCode)
		{
			var code = (payCode ?? string.Empty).Trim();
			if (PayCodes != null && PayCodes.Count > 0 && !PayCodes.Any(c => string.Equals((c ?? string.Empty).Trim(), code, StringComparison.OrdinalIgnoreCase))) return false;
			return ExceptPayCodes == null || !ExceptPayCodes.Any(c => string.Equals((c ?? string.Empty).Trim(), code, StringComparison.OrdinalIgnoreCase));
		}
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
		public const string CostCenter = "costCenter";
		public const string Group = "group";
		public const string TimecardId = "timecardId";
		public const string Constant = "constant";

		/// <summary>
		/// Not a column: the Constant is written as a line of its own at the top of the file, before the header row (a provider's version line or
		/// file header block). Several are written in their order.
		/// </summary>
		public const string FileLine = "fileLine";

		/// <summary>
		/// Not a field a layout may use: export files carry hours, units, pay codes and rates, never an amount (the payroll system calculates pay
		/// from them; owner rule 2026-12-08). A profile saved before then may still hold an "amount" column: it is written empty and the preview
		/// warns, and validation refuses it, so a saved layout loses it the next time it is edited.
		/// </summary>
		public const string LegacyAmount = "amount";

		/// <summary>The fields a layout may use (no amount).</summary>
		public static readonly IReadOnlyList<string> All = new[]
		{
			EmployeeId, FirstName, LastName, FullName, Email, PeriodStart, PeriodEnd, WorkDate, PayCode, PayCodeName, Hours, Units, Rate, CostCenter, Group,
			TimecardId, Constant, FileLine
		};

		/// <summary>The protected pay values a layout carries only with Include rates on (the profile's IncludeAmounts).</summary>
		public static readonly IReadOnlyCollection<string> Money = new HashSet<string>(StringComparer.Ordinal) { Rate };
		private static readonly HashSet<string> Numbers = new HashSet<string>(StringComparer.Ordinal) { Hours, Units, Rate };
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
		/// <summary>Base rate × the pay code's multiplier, or the unit rate (with Include rates on). There is no amount: the payroll system
		/// calculates pay.</summary>
		public decimal? Rate { get; set; }
	}

	public sealed class PayrollExportLayout
	{
		public PayrollExportFormats Format { get; set; }
		public PayrollExportGroupings Grouping { get; set; }
		public bool IncludeHeader { get; set; } = true;
		public string DateFormat { get; set; } = "yyyy-MM-dd";
		public int DecimalPlaces { get; set; } = 2;
		/// <summary>Include rates: the file may carry the line rates (<see cref="PayrollExportFields.Money"/>). The name is the stored profile
		/// column's; it never adds an amount.</summary>
		public bool IncludeAmounts { get; set; }
		public List<PayrollExportColumn> Columns { get; set; } = new List<PayrollExportColumn>();

		/// <param name="format">Another format for the same columns (a workbook's CSV preview); the profile's own when null.</param>
		public static PayrollExportLayout From(WorkforcePayrollExportProfile profile, PayrollExportFormats? format = null) => new PayrollExportLayout
		{
			Format = format ?? (PayrollExportFormats)profile.Format, Grouping = (PayrollExportGroupings)profile.Grouping, IncludeHeader = profile.IncludeHeader,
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
			if ((layout.Columns ?? new List<PayrollExportColumn>()).Count > 0 && layout.Columns.All(c => c.Field == PayrollExportFields.FileLine)) errors.Add("export_columns_required");
			foreach (var column in layout.Columns ?? new List<PayrollExportColumn>())
			{
				// An amount column (a layout saved before amounts left the export) is refused, never kept: the payroll system calculates amounts.
				if (column.Field == PayrollExportFields.LegacyAmount) { errors.Add("export_amount_removed"); continue; }
				if (!PayrollExportFields.All.Contains(column.Field)) errors.Add("export_field_invalid");
				if (column.Field == PayrollExportFields.FileLine)
				{
					if (layout.Format == PayrollExportFormats.Json) errors.Add("export_line_json");
					continue;
				}
				if (layout.Format == PayrollExportFormats.FixedWidth && (!column.Width.HasValue || column.Width < 1 || column.Width > 200)) errors.Add("export_width_required");
				if (!layout.IncludeAmounts && PayrollExportFields.Money.Contains(column.Field)) errors.Add("export_amounts_off");
				if (layout.Grouping == PayrollExportGroupings.PerPeriod && column.Field == PayrollExportFields.WorkDate) errors.Add("export_date_per_period");
				// One row per member carries every pay code: a single code, its name or a work date has no one value there.
				if (layout.Grouping == PayrollExportGroupings.PerMember && (column.Field == PayrollExportFields.WorkDate || column.Field == PayrollExportFields.PayCode
					|| column.Field == PayrollExportFields.PayCodeName)) errors.Add("export_code_per_member");
				if (column.Decimals.HasValue && (column.Decimals < 0 || column.Decimals > 6)) errors.Add("export_decimals_invalid");
				if (!string.IsNullOrEmpty(column.DecimalSeparator) && column.DecimalSeparator != "." && column.DecimalSeparator != ",") errors.Add("export_separator_invalid");
				if (!string.IsNullOrWhiteSpace(column.DateFormat) && !DateFormatValid(column.DateFormat)) errors.Add("export_date_format_invalid");
			}
			if (!DateFormatValid(layout.DateFormat ?? "yyyy-MM-dd")) errors.Add("export_date_format_invalid");
			return errors.Distinct().ToList();
		}

		/// <summary>The layout still has an amount column (saved before amounts left the export): it is written empty.</summary>
		public static bool HasAmountColumn(PayrollExportLayout layout) =>
			(layout?.Columns ?? new List<PayrollExportColumn>()).Any(c => c.Field == PayrollExportFields.LegacyAmount);

		private static bool DateFormatValid(string format)
		{
			try { _ = DateTime.MinValue.ToString(format, CultureInfo.InvariantCulture); return true; }
			catch (FormatException) { return false; }
		}

		/// <summary>
		/// Groups rows per line (as given), per day or per period (employee and pay code), summing hours and units. Per member totals each
		/// member's period across its pay codes (the file's own rows then come from <see cref="Render"/>, which splits the codes into their columns).
		/// </summary>
		public static List<PayrollExportRow> Group(IEnumerable<PayrollExportRow> rows, PayrollExportGroupings grouping) => Group(rows, grouping, false);

		/// <summary>
		/// The rows grouped as <paramref name="layout"/> writes them (the file's rows, so the preview's and the batch's counts follow the file): by
		/// its grouping and, when it writes a rate (<see cref="WritesRates"/>), apart by rate, so lines at different rates are never added into one
		/// row whose rate would be blank. Lines at the same rate still combine.
		/// </summary>
		public static List<PayrollExportRow> Group(IEnumerable<PayrollExportRow> rows, PayrollExportLayout layout) => Group(rows, layout.Grouping, WritesRates(layout));

		private static List<PayrollExportRow> Group(IEnumerable<PayrollExportRow> rows, PayrollExportGroupings grouping, bool byRate)
		{
			var list = (rows ?? Enumerable.Empty<PayrollExportRow>()).ToList();
			IEnumerable<PayrollExportRow> grouped = grouping switch
			{
				PayrollExportGroupings.PerDay => list.GroupBy(r => (r.TimecardId, r.EmployeeId, Date: r.WorkDate?.Date, r.PayCode, Rate: byRate ? r.Rate : null))
					.Select(g => Sum(g, g.First().WorkDate?.Date)),
				PayrollExportGroupings.PerPeriod => list.GroupBy(r => (r.TimecardId, r.EmployeeId, r.PayCode, Rate: byRate ? r.Rate : null)).Select(g => Sum(g, null)),
				PayrollExportGroupings.PerMember => list.GroupBy(r => (r.TimecardId, r.EmployeeId)).Select(g => Sum(g, null, keepCode: false)),
				_ => list
			};
			return Sort(grouped);
		}

		/// <summary>The layout writes a rate: Include rates on and a rate column.</summary>
		public static bool WritesRates(PayrollExportLayout layout) =>
			layout != null && layout.IncludeAmounts && (layout.Columns ?? new List<PayrollExportColumn>()).Any(c => c.Field == PayrollExportFields.Rate);

		/// <summary>
		/// A rate cell of the file would take lines at different rates (and so be written blank): one row per member, or a rate column that takes
		/// several pay codes. Rows of the other groupings keep each rate apart, so this is only those layouts; the preview warns.
		/// </summary>
		public static bool MergesRates(PayrollExportLayout layout, IEnumerable<PayrollExportRow> rows)
		{
			if (!WritesRates(layout)) return false;
			var columns = layout.Columns.Where(c => c.Field == PayrollExportFields.Rate).ToList();
			foreach (var record in Records(rows, layout))
				foreach (var column in columns)
				{
					var feeding = column.Filtered ? record.Lines.Where(l => column.Matches(l.PayCode)) : record.Lines;
					if (feeding.Where(l => l.Rate.HasValue).Select(l => l.Rate.Value).Distinct().Skip(1).Any()) return true;
				}
			return false;
		}

		private static List<PayrollExportRow> Sort(IEnumerable<PayrollExportRow> rows) =>
			rows.OrderBy(r => r.LastName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.FirstName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
				.ThenBy(r => r.EmployeeId ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.TimecardId ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.WorkDate ?? DateTime.MinValue)
				.ThenBy(r => r.PayCode ?? string.Empty, StringComparer.Ordinal).ThenBy(r => r.Hours).ThenBy(r => r.Rate ?? 0m).ToList();

		/// <summary>One record per file row: the row itself, or (per member) the member's per-code rows that the pay code columns pick from.</summary>
		private sealed class Record
		{
			public PayrollExportRow Head { get; set; }
			public List<PayrollExportRow> Lines { get; set; }
		}

		private static List<Record> Records(IEnumerable<PayrollExportRow> rows, PayrollExportLayout layout)
		{
			var byRate = WritesRates(layout);
			if (layout.Grouping == PayrollExportGroupings.PerMember)
				return Group(rows, PayrollExportGroupings.PerPeriod, byRate).GroupBy(r => (r.TimecardId, r.EmployeeId))
					.Select(g => new Record { Head = Sum(g, null, keepCode: false), Lines = g.ToList() }).ToList();
			return Group(rows, layout.Grouping, byRate).Select(r => new Record { Head = r, Lines = new List<PayrollExportRow> { r } }).ToList();
		}

		/// <summary>The row a column reads: the record's own row, or the total of its rows that match the column's pay codes (null: none match).</summary>
		private static PayrollExportRow Source(Record record, PayrollExportColumn column)
		{
			if (!column.Filtered) return record.Head;
			var matches = record.Lines.Where(l => column.Matches(l.PayCode)).ToList();
			return matches.Count == 0 ? null : matches.Count == 1 ? matches[0] : Sum(matches, null, keepCode: false);
		}

		private static PayrollExportRow Sum(IEnumerable<PayrollExportRow> group, DateTime? date, bool keepCode = true)
		{
			var rows = group.ToList();
			var first = rows[0];
			var hours = rows.Sum(r => r.Hours);
			var units = rows.Any(r => r.Units.HasValue) ? rows.Sum(r => r.Units ?? 0m) : (decimal?)null;
			var rates = rows.Where(r => r.Rate.HasValue).Select(r => r.Rate.Value).Distinct().ToList();
			return new PayrollExportRow
			{
				EmployeeId = first.EmployeeId, FirstName = first.FirstName, LastName = first.LastName, Email = first.Email, CostCenter = first.CostCenter, Group = first.Group,
				TimecardId = first.TimecardId, PeriodStart = first.PeriodStart, PeriodEnd = first.PeriodEnd, WorkDate = date, PayCode = keepCode ? first.PayCode : null,
				PayCodeName = keepCode ? first.PayCodeName : null, Hours = hours, Units = units, Rate = rates.Count == 1 ? rates[0] : (decimal?)null
			};
		}

		/// <summary>The delimiter of a delimited format (null for fixed width and JSON).</summary>
		public static string Delimiter(PayrollExportFormats format) => format switch
		{
			PayrollExportFormats.Csv => ",",
			PayrollExportFormats.Tsv => "\t",
			PayrollExportFormats.Semicolon => ";",
			PayrollExportFormats.Pipe => "|",
			_ => null
		};

		/// <summary>
		/// The payroll codes of rows with a value no column of its kind takes: hours no hours column takes, units no units column takes. Those
		/// values would not reach the file (a "time and a half" column without a column for leave, say). A value kind the layout has no column for
		/// is checked against every value column instead. Empty when the columns take every value.
		/// </summary>
		public static List<string> UncoveredPayCodes(PayrollExportLayout layout, IEnumerable<PayrollExportRow> rows)
		{
			var values = (layout.Columns ?? new List<PayrollExportColumn>()).Where(c => c.Field == PayrollExportFields.Hours || c.Field == PayrollExportFields.Units).ToList();
			if (values.Count == 0) return new List<string>();
			// An unfiltered column matches every code.
			bool Takes(string field, string code)
			{
				var kind = values.Where(c => c.Field == field).ToList();
				return (kind.Count == 0 ? values : kind).Any(c => c.Matches(code));
			}
			bool Covered(PayrollExportRow r)
			{
				var code = r.PayCode ?? string.Empty;
				return (r.Hours == 0 || Takes(PayrollExportFields.Hours, code)) && ((r.Units ?? 0m) == 0 || Takes(PayrollExportFields.Units, code));
			}
			return (rows ?? Enumerable.Empty<PayrollExportRow>()).Where(r => !Covered(r)).Select(r => r.PayCode ?? string.Empty)
				.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(code => code, StringComparer.Ordinal).ToList();
		}

		/// <summary>Renders grouped rows to the file text.</summary>
		public static string Render(PayrollExportLayout layout, IEnumerable<PayrollExportRow> rows)
		{
			var records = Records(rows, layout);
			var all = layout.Columns ?? new List<PayrollExportColumn>();
			var lines = all.Where(c => c.Field == PayrollExportFields.FileLine).Select(c => (c.Constant ?? string.Empty).Replace("\r", " ").Replace("\n", " ")).ToList();
			var columns = all.Where(c => c.Field != PayrollExportFields.FileLine && (layout.IncludeAmounts || !PayrollExportFields.Money.Contains(c.Field))).ToList();
			records = Order(records, columns, layout);
			switch (layout.Format)
			{
				case PayrollExportFormats.Json:
				{
					var items = records.Select(record =>
					{
						var item = new Dictionary<string, object>(StringComparer.Ordinal);
						foreach (var column in columns)
						{
							var key = string.IsNullOrWhiteSpace(column.Header) ? column.Field : column.Header;
							var source = Source(record, column);
							var decimals = DecimalsFor(column, layout);
							item[key] = source == null ? null
								: PayrollExportFields.IsNumber(column.Field) ? Fixed(Number(source, column.Field, decimals), decimals) : Text(source, column, layout);
						}
						return item;
					}).ToList();
					return JsonConvert.SerializeObject(items, Formatting.Indented);
				}
				case PayrollExportFormats.FixedWidth:
				{
					var sb = new StringBuilder();
					foreach (var line in lines) sb.Append(line).Append(LineBreak);
					if (layout.IncludeHeader)
						sb.Append(string.Concat(columns.Select(c => Pad(c.Header ?? c.Field, c, header: true)))).Append(LineBreak);
					foreach (var record in records)
						sb.Append(string.Concat(columns.Select(c => Pad(Cell(record, c, layout), c, header: false)))).Append(LineBreak);
					return sb.ToString();
				}
				default:
				{
					var delimiter = Delimiter(layout.Format) ?? ",";
					var sb = new StringBuilder();
					foreach (var line in lines) sb.Append(line).Append(LineBreak);
					if (layout.IncludeHeader)
						sb.Append(string.Join(delimiter, columns.Select(c => Quote(Guard(c.Header ?? c.Field), delimiter, c.Quote)))).Append(LineBreak);
					foreach (var record in records)
						sb.Append(string.Join(delimiter, columns.Select(c => Quote(Cell(record, c, layout), delimiter, c.Quote)))).Append(LineBreak);
					return sb.ToString();
				}
			}
		}

		/// <summary>
		/// The file's bytes: the rendered text as UTF-8 (no byte order mark), or for <see cref="PayrollExportFormats.Xlsx"/> a workbook with one sheet.
		/// Deterministic like the text formats (fixed entry order and timestamps), so the same timecards give the same checksum.
		/// </summary>
		public static byte[] RenderFile(PayrollExportLayout layout, IEnumerable<PayrollExportRow> rows)
		{
			if (layout.Format != PayrollExportFormats.Xlsx) return new UTF8Encoding(false).GetBytes(Render(layout, rows));
			var records = Records(rows, layout);
			var all = layout.Columns ?? new List<PayrollExportColumn>();
			var columns = all.Where(c => c.Field != PayrollExportFields.FileLine && (layout.IncludeAmounts || !PayrollExportFields.Money.Contains(c.Field))).ToList();
			records = Order(records, columns, layout);
			var sheet = new List<List<(string Text, decimal? Number)>>();
			foreach (var line in all.Where(c => c.Field == PayrollExportFields.FileLine))
				sheet.Add(new List<(string, decimal?)> { ((line.Constant ?? string.Empty).Replace("\r", " ").Replace("\n", " "), null) });
			if (layout.IncludeHeader)
				sheet.Add(columns.Select(c => (c.Header ?? c.Field, (decimal?)null)).ToList());
			foreach (var record in records)
				sheet.Add(columns.Select(c =>
				{
					var source = Source(record, c);
					if (source == null) return (string.Empty, (decimal?)null);
					return PayrollExportFields.IsNumber(c.Field) ? ((string)null, Number(source, c.Field, DecimalsFor(c, layout))) : (Text(source, c, layout), (decimal?)null);
				}).ToList());
			return XlsxSheetWriter.Write("Payroll", sheet);
		}

		/// <summary>The bytes a batch stores as text: Xlsx base64, everything else the text itself.</summary>
		public static string StoredContent(PayrollExportFormats format, byte[] file) =>
			format == PayrollExportFormats.Xlsx ? Convert.ToBase64String(file) : new UTF8Encoding(false).GetString(file);

		/// <summary>A batch's stored content back to its file bytes (by its content type: Xlsx is stored base64).</summary>
		public static byte[] FileBytes(string contentType, string storedContent) =>
			string.Equals(contentType, XlsxContentType, StringComparison.OrdinalIgnoreCase)
				? Convert.FromBase64String(storedContent ?? string.Empty) : new UTF8Encoding(false).GetBytes(storedContent ?? string.Empty);

		public const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

		public static string ContentType(PayrollExportFormats format) => format switch
		{
			PayrollExportFormats.Xlsx => XlsxContentType,
			PayrollExportFormats.Json => "application/json",
			PayrollExportFormats.Tsv => "text/tab-separated-values",
			PayrollExportFormats.FixedWidth => "text/plain",
			PayrollExportFormats.Pipe => "text/plain",
			_ => "text/csv"
		};

		public static string Extension(PayrollExportFormats format) => format switch
		{
			PayrollExportFormats.Xlsx => "xlsx",
			PayrollExportFormats.Json => "json",
			PayrollExportFormats.Tsv => "tsv",
			PayrollExportFormats.FixedWidth => "txt",
			PayrollExportFormats.Pipe => "txt",
			_ => "csv"
		};

		/// <summary>SHA-256 of the UTF-8 bytes, lowercase hex.</summary>
		public static string Checksum(string text) => Checksum(Encoding.UTF8.GetBytes(text ?? string.Empty));

		/// <summary>SHA-256 of the file bytes, lowercase hex (for text formats the same as <see cref="Checksum(string)"/>).</summary>
		public static string Checksum(byte[] file)
		{
			using var sha = SHA256.Create();
			var hash = sha.ComputeHash(file ?? Array.Empty<byte>());
			return string.Concat(hash.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
		}

		private static string Cell(Record record, PayrollExportColumn column, PayrollExportLayout layout)
		{
			var source = Source(record, column);
			if (source == null) return string.Empty;
			if (!PayrollExportFields.IsNumber(column.Field)) return Guard(Text(source, column, layout));
			var decimals = DecimalsFor(column, layout);
			var text = FormatNumber(Number(source, column.Field, decimals), decimals);
			return column.DecimalSeparator == "," ? text.Replace('.', ',') : text;
		}

		/// <summary>The columns with a Sort order the records (stable: ties keep the default name, id, date and code order).</summary>
		private static List<Record> Order(List<Record> records, List<PayrollExportColumn> columns, PayrollExportLayout layout)
		{
			var keys = columns.Where(c => c.Sort.HasValue).OrderBy(c => c.Sort.Value).ToList();
			if (keys.Count == 0) return records;
			IOrderedEnumerable<Record> ordered = null;
			foreach (var key in keys)
			{
				var column = key;
				ordered = ordered == null ? records.OrderBy(r => Cell(r, column, layout), NaturalComparer.Instance) : ordered.ThenBy(r => Cell(r, column, layout), NaturalComparer.Instance);
			}
			return ordered.ToList();
		}

		/// <summary>Numbers compare as numbers ("47" before "100") and before anything else, which compares ordinally (a total order).</summary>
		private sealed class NaturalComparer : IComparer<string>
		{
			public static readonly NaturalComparer Instance = new NaturalComparer();

			public int Compare(string x, string y)
			{
				var xNumber = decimal.TryParse(x, NumberStyles.Number, CultureInfo.InvariantCulture, out var a);
				var yNumber = decimal.TryParse(y, NumberStyles.Number, CultureInfo.InvariantCulture, out var b);
				if (xNumber && yNumber) return a.CompareTo(b);
				if (xNumber != yNumber) return xNumber ? -1 : 1;
				return string.CompareOrdinal(x, y);
			}
		}

		private static int DecimalsFor(PayrollExportColumn column, PayrollExportLayout layout) =>
			column.Decimals.HasValue ? Math.Max(0, Math.Min(6, column.Decimals.Value)) : layout.DecimalPlaces;

		private static string DateFormatFor(PayrollExportColumn column, PayrollExportLayout layout) =>
			string.IsNullOrWhiteSpace(column.DateFormat) ? layout.DateFormat : column.DateFormat;

		private static decimal? Number(PayrollExportRow row, string field, int decimals)
		{
			decimal? value = field switch
			{
				PayrollExportFields.Hours => row.Hours,
				PayrollExportFields.Units => row.Units,
				PayrollExportFields.Rate => row.Rate,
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
			PayrollExportFields.PeriodStart => row.PeriodStart.ToString(DateFormatFor(column, layout), CultureInfo.InvariantCulture),
			PayrollExportFields.PeriodEnd => row.PeriodEnd.ToString(DateFormatFor(column, layout), CultureInfo.InvariantCulture),
			PayrollExportFields.WorkDate => row.WorkDate?.ToString(DateFormatFor(column, layout), CultureInfo.InvariantCulture),
			PayrollExportFields.PayCode => row.PayCode,
			PayrollExportFields.PayCodeName => row.PayCodeName,
			PayrollExportFields.CostCenter => row.CostCenter,
			PayrollExportFields.Group => row.Group,
			PayrollExportFields.TimecardId => row.TimecardId,
			PayrollExportFields.Constant => column.Constant,
			// A saved layout's amount column is written empty: the file never carries an amount.
			PayrollExportFields.LegacyAmount => null,
			_ => null
		} ?? string.Empty;

		/// <summary>Spreadsheet formula injection: a text cell starting with = + - @ (or a tab / carriage return) gets a leading apostrophe.</summary>
		private static string Guard(string value) =>
			!string.IsNullOrEmpty(value) && "=+-@\t\r".IndexOf(value[0]) >= 0 ? "'" + value : value ?? string.Empty;

		private static string Quote(string value, string delimiter, bool always = false)
		{
			value ??= string.Empty;
			if (always || value.Contains('"') || value.Contains(delimiter) || value.Contains('\n') || value.Contains('\r'))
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
	/// Starter export layouts: column templates the department confirms against its payroll provider before relying on them.
	/// <para>
	/// The generic layouts fit the many payroll packages whose import maps columns by hand. The provider layouts (decision D15, revised
	/// 2026-12-07) follow an import format the provider publishes, cited in <see cref="SourceUrl"/>, the docs and the comment above each one;
	/// a provider without a public specification gets no named layout. Values only the provider knows (company, client, consultant and
	/// employer numbers) are left as SET-ME so the provider's import refuses the file until they are set, and the pay code map turns
	/// Resgrid pay codes into the provider's earning codes. Resgrid exports hours to payroll; it does not run payroll.
	/// </para>
	/// </summary>
	public static class PayrollExportPresets
	{
		public const string CsvPerDay = "csv-per-day";
		public const string CsvPerPeriod = "csv-per-period";
		public const string FixedWidthPerPeriod = "fixed-width-per-period";
		public const string JsonPerLine = "json-per-line";

		// Generic layouts that payroll imports with mapped columns commonly accept (2026-12-07).
		public const string EarningsPerPeriodCsv = "earnings-per-period-csv";
		public const string TimesheetPerDayTsv = "timesheet-per-day-tsv";
		public const string HoursByCodePerMemberCsv = "hours-by-code-per-member-csv";
		public const string SemicolonPerPeriod = "semicolon-per-period";

		// Provider layouts from published import specifications (2026-12-07).
		public const string AdpRunTimeSheet = "adp-run-time-sheet";
		public const string AdpWorkforceNowPaydata = "adp-wfn-paydata";
		public const string PaychexFlexSpi = "paychex-flex-spi";
		public const string BrightPayUkHourly = "brightpay-uk-hourly";
		public const string StaffologyPayments = "staffology-payments";
		public const string IrisClockIn = "iris-clockin-csv";
		public const string DatevLodas = "datev-lodas";
		public const string LexwareLohnGehalt = "lexware-lohn-gehalt";
		public const string LoketVariabeleGegevens = "loket-variabele-gegevens";

		/// <summary>A value the department must set (a provider account number); the provider's import refuses the file while it is there.</summary>
		public const string SetMe = "SET-ME";

		public static readonly IReadOnlyList<string> All = new[]
		{
			CsvPerDay, CsvPerPeriod, FixedWidthPerPeriod, JsonPerLine, EarningsPerPeriodCsv, TimesheetPerDayTsv, HoursByCodePerMemberCsv, SemicolonPerPeriod,
			AdpRunTimeSheet, AdpWorkforceNowPaydata, PaychexFlexSpi, BrightPayUkHourly, StaffologyPayments, IrisClockIn, DatevLodas, LexwareLohnGehalt, LoketVariabeleGegevens
		};

		private static readonly Dictionary<string, string> Sources = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			[AdpRunTimeSheet] = "https://support.adp.com/adp_payroll/content/hybrid/@runcomplete/doc/pdf/GTS_payroll_guide.pdf",
			[AdpWorkforceNowPaydata] = "https://apps.adp.com/en-US/apps/372723/automated-paydata-integration-for-adp-workforce-now/features",
			[PaychexFlexSpi] = "https://help.deltek.com/PRODUCT/COSTPOINT/8.2/GA/ldx_AOPPCXTS_Export_File_Specifications.html",
			[BrightPayUkHourly] = "https://www.brightpay.co.uk/docs/25-26/importing-pay-data-using-csv-file/importing-hourly-payments-using-csv-file/",
			[StaffologyPayments] = "https://help.staffology.co.uk/payroll/administration/import-export/payments/import-payments-felds.htm",
			[IrisClockIn] = "https://www.iris.co.uk/support/knowledgebase/kb/11674/",
			[DatevLodas] = "https://apps.datev.de/help-center/documents/1080789",
			[LexwareLohnGehalt] = "https://www.lexware.de/support/faq/produkt/lohn-gehalt/faq-beitrag/000006512-lohndaten-importieren/",
			[LoketVariabeleGegevens] = "https://helpdesk.loket.nl/hc/nl/articles/41142441900434-Variabele-gegevens-importeren-het-bestand-maken"
		};

		/// <summary>The published import specification a provider layout follows; null for the generic layouts.</summary>
		public static string SourceUrl(string key) => key != null && Sources.TryGetValue(key, out var url) ? url : null;

		/// <summary>True for a layout named after a payroll provider.</summary>
		public static bool IsProviderLayout(string key) => SourceUrl(key) != null;

		private static PayrollExportColumn Column(string header, string field, int? width = null) => new PayrollExportColumn { Header = header, Field = field, Width = width };
		private static PayrollExportColumn Fixed(string header, string value) => new PayrollExportColumn { Header = header, Field = PayrollExportFields.Constant, Constant = value };
		private static PayrollExportColumn Line(string text) => new PayrollExportColumn { Field = PayrollExportFields.FileLine, Constant = text };

		private static PayrollExportColumn Codes(string header, string field, params string[] payCodes) =>
			new PayrollExportColumn { Header = header, Field = field, PayCodes = payCodes.ToList() };

		private static PayrollExportColumn Except(string header, string field, params string[] payCodes) =>
			new PayrollExportColumn { Header = header, Field = field, ExceptPayCodes = payCodes.ToList() };

		public static WorkforcePayrollExportProfile Create(string key, string name)
		{
			var profile = new WorkforcePayrollExportProfile { Name = name, PresetKey = key, IncludeHeader = true, DateFormat = "yyyy-MM-dd", DecimalPlaces = 2, IncludeAmounts = false };
			List<PayrollExportColumn> columns;
			void Shape(PayrollExportFormats format, PayrollExportGroupings grouping) { profile.Format = (int)format; profile.Grouping = (int)grouping; }
			switch (key)
			{
				case CsvPerPeriod:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Last Name", PayrollExportFields.LastName), Column("First Name", PayrollExportFields.FirstName),
						Column("Period Start", PayrollExportFields.PeriodStart), Column("Period End", PayrollExportFields.PeriodEnd), Column("Pay Code", PayrollExportFields.PayCode),
						Column("Hours", PayrollExportFields.Hours), Column("Units", PayrollExportFields.Units), Column("Cost Center", PayrollExportFields.CostCenter)
					};
					break;
				case FixedWidthPerPeriod:
					Shape(PayrollExportFormats.FixedWidth, PayrollExportGroupings.PerPeriod);
					profile.IncludeHeader = false;
					profile.DateFormat = "yyyyMMdd";
					columns = new List<PayrollExportColumn>
					{
						Column("EMPID", PayrollExportFields.EmployeeId, 10), Column("PEREND", PayrollExportFields.PeriodEnd, 8), Column("CODE", PayrollExportFields.PayCode, 6),
						new PayrollExportColumn { Header = "HOURS", Field = PayrollExportFields.Hours, Width = 9, AlignRight = true, PadChar = "0" },
						Column("CC", PayrollExportFields.CostCenter, 10)
					};
					break;
				case JsonPerLine:
					Shape(PayrollExportFormats.Json, PayrollExportGroupings.PerLine);
					columns = new List<PayrollExportColumn>
					{
						Column("employeeId", PayrollExportFields.EmployeeId), Column("lastName", PayrollExportFields.LastName), Column("firstName", PayrollExportFields.FirstName),
						Column("workDate", PayrollExportFields.WorkDate), Column("payCode", PayrollExportFields.PayCode), Column("hours", PayrollExportFields.Hours),
						Column("units", PayrollExportFields.Units), Column("costCenter", PayrollExportFields.CostCenter), Column("timecardId", PayrollExportFields.TimecardId)
					};
					break;

				// ------------------------------------------------------------ generic layouts for mapped imports

				// Hours by earning code with each code's rate (Include rates on: base rate × the code's multiplier). Never an amount: the payroll
				// system calculates pay. Drop Rate and turn Include rates off when the provider applies its own rates.
				case EarningsPerPeriodCsv:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					profile.IncludeAmounts = true;
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Last Name", PayrollExportFields.LastName), Column("First Name", PayrollExportFields.FirstName),
						Column("Period Start", PayrollExportFields.PeriodStart), Column("Period End", PayrollExportFields.PeriodEnd), Column("Earning Code", PayrollExportFields.PayCode),
						Column("Earning Name", PayrollExportFields.PayCodeName), Column("Hours", PayrollExportFields.Hours), Column("Rate", PayrollExportFields.Rate)
					};
					break;
				case TimesheetPerDayTsv:
					Shape(PayrollExportFormats.Tsv, PayrollExportGroupings.PerDay);
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Employee Name", PayrollExportFields.FullName), Column("Work Date", PayrollExportFields.WorkDate),
						Column("Earning Code", PayrollExportFields.PayCode), Column("Hours", PayrollExportFields.Hours), Column("Cost Center", PayrollExportFields.CostCenter),
						Column("Group", PayrollExportFields.Group)
					};
					break;
				// One row per member with the standard pay codes in their own columns (the shape of many "hours import" templates); Other Hours takes
				// every code the named columns do not.
				case HoursByCodePerMemberCsv:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerMember);
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Last Name", PayrollExportFields.LastName), Column("First Name", PayrollExportFields.FirstName),
						Column("Period Start", PayrollExportFields.PeriodStart), Column("Period End", PayrollExportFields.PeriodEnd),
						Codes("Regular Hours", PayrollExportFields.Hours, "REG"), Codes("Overtime Hours", PayrollExportFields.Hours, "OT"),
						Codes("Double Time Hours", PayrollExportFields.Hours, "DT"), Except("Other Hours", PayrollExportFields.Hours, "REG", "OT", "DT"),
						Column("Total Hours", PayrollExportFields.Hours)
					};
					break;
				// Semicolon separated with a decimal comma and day.month.year dates: what spreadsheet imports in most of continental Europe expect.
				case SemicolonPerPeriod:
					Shape(PayrollExportFormats.Semicolon, PayrollExportGroupings.PerPeriod);
					profile.DateFormat = "dd.MM.yyyy";
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Last Name", PayrollExportFields.LastName), Column("First Name", PayrollExportFields.FirstName),
						Column("Period Start", PayrollExportFields.PeriodStart), Column("Period End", PayrollExportFields.PeriodEnd), Column("Pay Code", PayrollExportFields.PayCode),
						new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours, DecimalSeparator = "," },
						Column("Cost Center", PayrollExportFields.CostCenter)
					};
					break;

				// ------------------------------------------------------------ provider layouts

				// ADP RUN Time Sheet Import ("Time Sheet Import and RUN Powered by ADP", GTSG V0418A):
				// https://support.adp.com/adp_payroll/content/hybrid/@runcomplete/doc/pdf/GTS_payroll_guide.pdf
				// .csv, row 1 the version "##GENERIC## V1.0", row 2 the column titles, then one row per employee and earnings code for the pay period;
				// company code, pay frequency (B/W/S/M/Q) and period dates the same on every row; rate codes (BASE, RATE_2..), never rate values.
				// Dollars and Worked In Dept are optional and left blank; Employee ID can be the Employee Time Clock ID (rename the title).
				case AdpRunTimeSheet:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					profile.DateFormat = "MM/dd/yyyy";
					columns = new List<PayrollExportColumn>
					{
						Line("##GENERIC## V1.0"),
						Fixed("Company Code", SetMe), Fixed("Pay Frequency", SetMe), Column("Pay Period Start Date", PayrollExportFields.PeriodStart),
						Column("Pay Period End Date", PayrollExportFields.PeriodEnd), Column("Employee ID", PayrollExportFields.EmployeeId),
						Column("Earnings Code", PayrollExportFields.PayCode), Column("Pay Hours", PayrollExportFields.Hours), Fixed("Dollars", string.Empty),
						Fixed("Separate Check", "0"), Fixed("Worked In Dept", string.Empty), Fixed("Rate Code", "BASE")
					};
					break;

				// ADP Workforce Now pay data import (EPI file, header-based .csv): ADP's listing names "Co Code (required in 1st position of file)",
				// "Batch ID (required 2nd position of file)", "File # (required in 3rd position of file)", Regular Hours, O/T Hours, "Hours 3 Code and
				// Amount": https://apps.adp.com/en-US/apps/372723/automated-paydata-integration-for-adp-workforce-now/features
				// Column titles as integration partners document them: https://help.deltek.com/PRODUCT/COSTPOINT/8.1/GA/aopadpts_Processing_Details.html
				// and https://help.connecteam.com/en/articles/9296467-how-to-use-adp-workforce-now-export-template. ADP names the file EPI<co code><nn>.csv.
				case AdpWorkforceNowPaydata:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					columns = new List<PayrollExportColumn>
					{
						Fixed("Co Code", SetMe), Fixed("Batch ID", "RESGRID"), Column("File #", PayrollExportFields.EmployeeId),
						Codes("Reg Hours", PayrollExportFields.Hours, "REG"), Codes("O/T Hours", PayrollExportFields.Hours, "OT"),
						Except("Hours 3 Code", PayrollExportFields.PayCode, "REG", "OT"), Except("Hours 3 Amount", PayrollExportFields.Hours, "REG", "OT")
					};
					break;

				// Paychex Flex Standard Payroll Import (SPI). Paychex's own specification page is no longer public; the sixteen fields in their fixed
				// order as integration partners document them: https://help.deltek.com/PRODUCT/COSTPOINT/8.2/GA/ldx_AOPPCXTS_Export_File_Specifications.html
				// and https://sundialtimesystems.freshdesk.com/support/solutions/articles/1000329791-paychex-flex-importing-time. Hours or units, not both;
				// Amount empty when Hours is set; Line Date mm/dd/yyyy (left empty for period totals).
				case PaychexFlexSpi:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					profile.DateFormat = "MM/dd/yyyy";
					columns = new List<PayrollExportColumn>
					{
						Fixed("CLIENT ID", SetMe), Column("WORKER ID", PayrollExportFields.EmployeeId), Fixed("ORG", string.Empty), Fixed("JOB NUMBER", string.Empty),
						Column("PAY COMPONENT", PayrollExportFields.PayCode), Fixed("RATE", string.Empty), Fixed("RATE NUMBER", string.Empty), Column("HOURS", PayrollExportFields.Hours),
						Fixed("UNITS", string.Empty), Fixed("LINE DATE", string.Empty), Fixed("AMOUNT", string.Empty), Fixed("CHECK SEQ NUMBER", string.Empty),
						Fixed("OVERRIDE STATE", string.Empty), Fixed("OVERRIDE LOCAL", string.Empty), Fixed("OVERRIDE LOCAL JURISDICTION", string.Empty),
						Fixed("LABOR ASSIGNMENT", string.Empty)
					};
					break;

				// BrightPay (UK) "Import Hourly Payments" CSV: BrightPay's template headings (https://downloads.thesaurussoftware.com/csv/HourlyPaymentsCSV.csv),
				// which "Match Header Row" maps; one row per employee, matched on works number and name; hours at the employee's standard rate.
				// https://www.brightpay.co.uk/docs/25-26/importing-pay-data-using-csv-file/importing-hourly-payments-using-csv-file/
				case BrightPayUkHourly:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerMember);
					columns = new List<PayrollExportColumn>
					{
						Column("Employee first name", PayrollExportFields.FirstName), Column("Employee surname", PayrollExportFields.LastName),
						Column("Employee works number", PayrollExportFields.EmployeeId),
						Codes("Payment 1 - Number of normal hours", PayrollExportFields.Hours, "REG", "CB", "HO", "TRN"),
						Codes("Payment 1 - Number of time and a half hours", PayrollExportFields.Hours, "OT"),
						Codes("Payment 1 - Number of double time hours", PayrollExportFields.Hours, "DT")
					};
					break;

				// Staffology Payroll "Import payments" CSV: one payment per row; "The headings in the import file, must exactly match the payment field
				// names" (Payroll Code, Pay Code, Hours; Employee Name is for reference only).
				// https://help.staffology.co.uk/payroll/administration/import-export/payments/import-payments-felds.htm
				case StaffologyPayments:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					columns = new List<PayrollExportColumn>
					{
						Column("Payroll Code", PayrollExportFields.EmployeeId), Column("Employee Name", PayrollExportFields.FullName), Column("Pay Code", PayrollExportFields.PayCode),
						Column("Hours", PayrollExportFields.Hours)
					};
					break;

				// IRIS Payroll Business, Bureau Payroll, Payroll Professional and Earnie clock-in file, comma separated: employee code, payment type
				// identifier (01-12 hours at factors 1-12), value; no header; "The file should be in employee code order". A value with a decimal point
				// needs two digits after it (the point is ignored: 16.00 is 1600, sixteen hours). Save it as CLOCKIN.<company number>.
				// https://www.iris.co.uk/support/knowledgebase/kb/11674/
				case IrisClockIn:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerPeriod);
					profile.IncludeHeader = false;
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "Employee code", Field = PayrollExportFields.EmployeeId, Sort = 1 },
						Column("Identifier", PayrollExportFields.PayCode), Column("Hours", PayrollExportFields.Hours)
					};
					break;

				// DATEV LODAS ASCII import, movement data table u_lod_bwd_buchung_standard (Schnittstellen in den DATEV-Programmen, document 1080789
				// section 6.1, and its Mustersatzbeschreibung): [Allgemein] with Ziel=LODAS, BeraterNr, MandantenNr; [Satzbeschreibung] record 21
				// pnr;abrechnung_zeitraum;bs_wert_butab;bs_nr;la_eigene; then [Bewegungsdaten]. Semicolons, decimal comma; one Abrechnungszeitraum (month,
				// day 01) per file; Bearbeitungsschluessel 1 = Stunden; la_eigene is the Lohnart.
				// https://apps.datev.de/help-center/documents/1080789
				case DatevLodas:
					Shape(PayrollExportFormats.Semicolon, PayrollExportGroupings.PerPeriod);
					profile.IncludeHeader = false;
					profile.DateFormat = "dd.MM.yyyy";
					columns = new List<PayrollExportColumn>
					{
						Line("[Allgemein]"), Line("Ziel=LODAS"), Line("Version_SST=1.0"), Line("BeraterNr=" + SetMe), Line("MandantenNr=" + SetMe), Line("Datumsformat=TT.MM.JJJJ"),
						Line(string.Empty), Line("[Satzbeschreibung]"), Line("21;u_lod_bwd_buchung_standard;pnr#bwd;abrechnung_zeitraum#bwd;bs_wert_butab#bwd;bs_nr#bwd;la_eigene#bwd;"),
						Line(string.Empty), Line("[Bewegungsdaten]"),
						Fixed("Satzart", "21"), Column("pnr", PayrollExportFields.EmployeeId),
						new PayrollExportColumn { Header = "abrechnung_zeitraum", Field = PayrollExportFields.PeriodStart, DateFormat = "'01'.MM.yyyy" },
						new PayrollExportColumn { Header = "bs_wert_butab", Field = PayrollExportFields.Hours, DecimalSeparator = "," },
						Fixed("bs_nr", "1"), Column("la_eigene", PayrollExportFields.PayCode), Fixed("Ende", string.Empty)
					};
					break;

				// Lexware lohn+gehalt "Lohndaten importieren": semicolon, decimal comma; at least Jahr, Monat, Personalnummer, Lohnartnummer, Wert; the
				// import maps fields on its own "Wenn die Feldbezeichnungen beider Dateien identisch sind"; without Stundensatz the Lohnart's rate is used.
				// https://www.lexware.de/support/faq/produkt/lohn-gehalt/faq-beitrag/000006512-lohndaten-importieren/
				// https://tsp.haufe-lexware.com/tsp_wm_get_attachment.php?att=8ad4fb7cdf_Lohndaten_importieren.pdf
				case LexwareLohnGehalt:
					Shape(PayrollExportFormats.Semicolon, PayrollExportGroupings.PerPeriod);
					profile.DateFormat = "dd.MM.yyyy";
					columns = new List<PayrollExportColumn>
					{
						new PayrollExportColumn { Header = "Jahr", Field = PayrollExportFields.PeriodStart, DateFormat = "yyyy" },
						new PayrollExportColumn { Header = "Monat", Field = PayrollExportFields.PeriodStart, DateFormat = "%M" },
						Column("Personalnummer", PayrollExportFields.EmployeeId), Column("Lohnartnummer", PayrollExportFields.PayCode),
						new PayrollExportColumn { Header = "Wert", Field = PayrollExportFields.Hours, DecimalSeparator = "," }
					};
					break;

				// Loket.nl "Import variabele gegevens": semicolon CSV, decimal comma; header aanslnr;persnr;ploeg then the wage component numbers, one
				// row per employee. Replace each SET-ME-... heading with the component number and keep its pay codes; ploeg must exist for the employer.
				// https://helpdesk.loket.nl/hc/nl/articles/41142441900434-Variabele-gegevens-importeren-het-bestand-maken
				case LoketVariabeleGegevens:
					Shape(PayrollExportFormats.Semicolon, PayrollExportGroupings.PerMember);
					columns = new List<PayrollExportColumn>
					{
						Fixed("aanslnr", SetMe), Column("persnr", PayrollExportFields.EmployeeId), Fixed("ploeg", "1"),
						new PayrollExportColumn { Header = SetMe + "-REG", Field = PayrollExportFields.Hours, PayCodes = new List<string> { "REG" }, DecimalSeparator = "," },
						new PayrollExportColumn { Header = SetMe + "-OT", Field = PayrollExportFields.Hours, PayCodes = new List<string> { "OT" }, DecimalSeparator = "," }
					};
					break;

				default:
					Shape(PayrollExportFormats.Csv, PayrollExportGroupings.PerDay);
					profile.PresetKey = CsvPerDay;
					columns = new List<PayrollExportColumn>
					{
						Column("Employee ID", PayrollExportFields.EmployeeId), Column("Last Name", PayrollExportFields.LastName), Column("First Name", PayrollExportFields.FirstName),
						Column("Date", PayrollExportFields.WorkDate), Column("Pay Code", PayrollExportFields.PayCode), Column("Hours", PayrollExportFields.Hours),
						Column("Units", PayrollExportFields.Units), Column("Cost Center", PayrollExportFields.CostCenter)
					};
					break;
			}
			profile.ColumnsJson = PayrollExportFormatter.WriteColumns(columns);
			return profile;
		}
	}
}
