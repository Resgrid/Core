using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>
	/// A minimal, deterministic Office Open XML workbook with one worksheet (payroll export, shifts plan §4.14): the parts in a fixed order with a
	/// fixed timestamp, text as inline strings (never formulas, so a cell starting with "=" stays text) and numbers as numbers. No styles beyond
	/// the default, no shared strings table. The same cells always give the same bytes.
	/// </summary>
	public static class XlsxSheetWriter
	{
		private static readonly DateTimeOffset EntryTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

		/// <summary>Writes <paramref name="rows"/> (each cell text, or a number when Number has a value) to a workbook.</summary>
		public static byte[] Write(string sheetName, IReadOnlyList<List<(string Text, decimal? Number)>> rows)
		{
			using var stream = new MemoryStream();
			using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
			{
				Add(zip, "[Content_Types].xml",
					"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
					"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
					"<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
					"<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
					"<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
					"<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
					"</Types>");
				Add(zip, "_rels/.rels",
					"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
					"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
					"<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
					"</Relationships>");
				Add(zip, "xl/workbook.xml",
					"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
					"<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
					"<sheets><sheet name=\"" + Escape(SheetName(sheetName)) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
				Add(zip, "xl/_rels/workbook.xml.rels",
					"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
					"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
					"<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
					"</Relationships>");
				Add(zip, "xl/worksheets/sheet1.xml", Sheet(rows));
			}
			return stream.ToArray();
		}

		private static string Sheet(IReadOnlyList<List<(string Text, decimal? Number)>> rows)
		{
			var sb = new StringBuilder();
			sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
			sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
			for (var r = 0; r < (rows?.Count ?? 0); r++)
			{
				var row = rows[r] ?? new List<(string, decimal?)>();
				var number = (r + 1).ToString(CultureInfo.InvariantCulture);
				sb.Append("<row r=\"").Append(number).Append("\">");
				for (var c = 0; c < row.Count; c++)
				{
					var reference = Column(c) + number;
					var (text, value) = row[c];
					if (value.HasValue)
						sb.Append("<c r=\"").Append(reference).Append("\"><v>").Append(value.Value.ToString(CultureInfo.InvariantCulture)).Append("</v></c>");
					else if (!string.IsNullOrEmpty(text))
						sb.Append("<c r=\"").Append(reference).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(Escape(text)).Append("</t></is></c>");
				}
				sb.Append("</row>");
			}
			sb.Append("</sheetData></worksheet>");
			return sb.ToString();
		}

		/// <summary>A, B, ... Z, AA, AB ...</summary>
		public static string Column(int index)
		{
			var name = string.Empty;
			for (var n = index + 1; n > 0; n = (n - 1) / 26)
				name = (char)('A' + (n - 1) % 26) + name;
			return name;
		}

		private static string SheetName(string name)
		{
			var clean = new StringBuilder();
			foreach (var ch in string.IsNullOrWhiteSpace(name) ? "Sheet1" : name)
				if ("[]:*?/\\".IndexOf(ch) < 0) clean.Append(ch);
			var result = clean.ToString().Trim();
			return result.Length == 0 ? "Sheet1" : result.Length > 31 ? result.Substring(0, 31) : result;
		}

		/// <summary>XML text: the five entities escaped and characters XML 1.0 does not allow dropped.</summary>
		private static string Escape(string value)
		{
			var sb = new StringBuilder(value?.Length ?? 0);
			foreach (var ch in value ?? string.Empty)
			{
				switch (ch)
				{
					case '&': sb.Append("&amp;"); break;
					case '<': sb.Append("&lt;"); break;
					case '>': sb.Append("&gt;"); break;
					case '"': sb.Append("&quot;"); break;
					case '\'': sb.Append("&apos;"); break;
					default:
						if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20 && ch <= 0xD7FF || ch >= 0xE000 && ch <= 0xFFFD || char.IsSurrogate(ch)) sb.Append(ch);
						break;
				}
			}
			return sb.ToString();
		}

		private static void Add(ZipArchive zip, string name, string content)
		{
			var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
			entry.LastWriteTime = EntryTime;
			using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
			writer.Write(content);
		}
	}
}
