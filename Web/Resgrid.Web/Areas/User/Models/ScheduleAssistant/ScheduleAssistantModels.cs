using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ScheduleAssistant
{
	// Shifts SM9 AI (Enhanced AI, VS29): the "Ask the assistant" panel on the vacancy detail and coverage look-ahead pages.

	public sealed class ScheduleAssistantPanelModel
	{
		public const string CallbackKind = "callback";
		public const string ScheduleKind = "schedule";

		/// <summary><see cref="CallbackKind"/> or <see cref="ScheduleKind"/>.</summary>
		public string Kind { get; set; }

		public bool IsCallback => Kind == CallbackKind;

		/// <summary>The vacancy (callback panel).</summary>
		public int Id { get; set; }

		/// <summary>The days the assistant drafts for (schedule panel): the page's own filter, capped at ScheduleAssistantRules.MaxDays.</summary>
		public int Days { get; set; }

		/// <summary>The days the page itself shows (0 when it did not say); more than <see cref="Days"/> when the assistant's cap cut the span.</summary>
		public int PageDays { get; set; }

		/// <summary>The assistant looks fewer days ahead than the page shows.</summary>
		public bool SpanCapped => PageDays > Days;

		public int? GroupId { get; set; }

		/// <summary>The fill-by-hand reasons (value, text) for the callback panel's fill form, as the Fill page offers them.</summary>
		public List<KeyValuePair<string, string>> FillReasons { get; set; } = new List<KeyValuePair<string, string>>();
	}
}
