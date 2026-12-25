using System;
using System.Globalization;
using System.Net;
using System.Text;

namespace Resgrid.Model
{
	/// <summary>
	/// The PDF document of a protocol version (P1 "the published version is L3-sealed"). One builder for both callers: the publish hook
	/// seals the version when it goes into force, and the download (<c>SealedDocumentsController.ProtocolVersion</c>) asks for the same
	/// subject revision, so it reuses the copy sealed at publish instead of sealing a second, different rendering.
	/// </summary>
	public static class ProtocolVersionDocument
	{
		/// <summary>The version label ("4.1").</summary>
		public static string Label(ProtocolVersion version) =>
			version == null ? string.Empty : version.Major.ToString(CultureInfo.InvariantCulture) + "." + version.Minor.ToString(CultureInfo.InvariantCulture);

		/// <summary>The hash the seal binds to: the version's stored content hash, or the hash of its HTML when none was stored.</summary>
		public static string RevisionSha256(ProtocolVersion version) =>
			version == null ? null : SignaturePolicy.IsSha256(version.ContentHash) ? version.ContentHash.ToLowerInvariant() : ProtocolContentHash.Compute(version.ContentHtml);

		/// <summary>"Letter" for English, otherwise "A4".</summary>
		public static string PageSizeFor(CultureInfo culture) =>
			string.Equals(culture?.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase) ? "Letter" : "A4";

		/// <summary>The seal request for a version (the department's retention for the protocol's kind decides the PAdES level).</summary>
		public static SealHtmlRequest SealRequest(DispatchProtocol protocol, ProtocolVersion version, string departmentName, int? keepDays, CultureInfo culture, string requestedByUserId,
			string changeSummaryHeading = null)
		{
			if (protocol == null)
				throw new ArgumentNullException(nameof(protocol));
			if (version == null)
				throw new ArgumentNullException(nameof(version));

			var label = Label(version);
			return new SealHtmlRequest
			{
				DepartmentId = version.DepartmentId,
				SubjectKind = SignatureSubjectKinds.ProtocolVersion,
				SubjectId = version.ProtocolVersionId.ToString(CultureInfo.InvariantCulture),
				RevisionId = label,
				RevisionSha256 = RevisionSha256(version),
				Title = ((protocol.Code + " " + protocol.Name).Trim() + " v" + label).Trim(),
				FileName = "protocol-" + protocol.DispatchProtocolId.ToString(CultureInfo.InvariantCulture) + "-v" + label + ".pdf",
				Html = Html(protocol, version, departmentName, changeSummaryHeading),
				PageSize = PageSizeFor(culture),
				RetentionYears = keepDays.HasValue && keepDays.Value > 0 ? (int)Math.Ceiling(keepDays.Value / 365.0) : null,
				DepartmentName = departmentName,
				Culture = culture?.Name,
				RequestedByUserId = requestedByUserId
			};
		}

		/// <summary>The version rendered for the PDF: heading, department, label, effective date, content code, content and change summary.</summary>
		public static string Html(DispatchProtocol protocol, ProtocolVersion version, string departmentName, string changeSummaryHeading = null)
		{
			string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
			var sb = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#222;margin:24px}" +
				"h1{font-size:18px;margin:0 0 4px}.muted{color:#666}table{border-collapse:collapse}td,th{border:1px solid #bbb;padding:4px 6px}</style></head><body>");
			sb.Append("<h1>").Append(E(protocol?.Code)).Append(' ').Append(E(protocol?.Name)).Append("</h1>");
			sb.Append("<p class=\"muted\">").Append(E(departmentName)).Append(" · v").Append(E(Label(version)));
			if (version?.EffectiveOn != null)
				sb.Append(" · ").Append(version.EffectiveOn.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
			sb.Append(" · <span style=\"font-family:monospace\">").Append(E(SignaturePolicy.ShortCode(version?.ContentHash))).Append("</span></p>");
			// Stored protocol HTML is sanitized on save; it is sanitized again for output (stored-html-rendering), and the PDF
			// renderer runs with JavaScript and local file access disabled.
			// P3: a block version keeps its tables and block anchors (the structured allow-list), so a medication table is never dropped.
			sb.Append("<div>").Append(ProtocolContentDocument.DisplayHtml(version?.ContentHtml ?? string.Empty)).Append("</div>");
			if (!string.IsNullOrWhiteSpace(version?.ChangeSummary))
				sb.Append("<h2>").Append(E(changeSummaryHeading ?? "Change summary")).Append("</h2><p>").Append(E(version.ChangeSummary)).Append("</p>");
			sb.Append("</body></html>");
			return sb.ToString();
		}
	}
}
