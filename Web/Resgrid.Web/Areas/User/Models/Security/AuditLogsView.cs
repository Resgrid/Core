using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Resgrid.Web.Areas.User.Models.Security
{
	/// <summary>The Audits page: the type filter lists every AuditLogTypes value by its name in the viewer's language.</summary>
	public class AuditLogsView
	{
		public List<SelectListItem> Types { get; set; } = new List<SelectListItem>();
	}

	/// <summary>
	/// One page of the Audits table in the shape DataTables' server-side mode reads (draw, recordsTotal, recordsFiltered, data). The
	/// server filters by type and date and always orders newest first, so both totals are the filtered count.
	/// </summary>
	public class AuditLogsPageJson
	{
		[JsonPropertyName("draw"), Newtonsoft.Json.JsonProperty("draw")]
		public int Draw { get; set; }

		[JsonPropertyName("recordsTotal"), Newtonsoft.Json.JsonProperty("recordsTotal")]
		public int RecordsTotal { get; set; }

		[JsonPropertyName("recordsFiltered"), Newtonsoft.Json.JsonProperty("recordsFiltered")]
		public int RecordsFiltered { get; set; }

		[JsonPropertyName("data"), Newtonsoft.Json.JsonProperty("data")]
		public List<AuditLogJson> Data { get; set; } = new List<AuditLogJson>();
	}
}
