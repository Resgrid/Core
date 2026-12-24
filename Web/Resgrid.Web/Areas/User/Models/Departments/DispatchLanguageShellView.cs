using System;
using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Departments
{
	/// <summary>
	/// The heading shared by the private dispatch number pages and the language and intake pages (HostedDispatchLanguage/_Shell).
	/// Department pages name their <see cref="Section"/> and get the section strip; pages about one call set <see cref="CallId"/>
	/// and get a breadcrumb back to that call instead.
	/// </summary>
	public sealed class DispatchLanguageShellView
	{
		/// <summary>The number page's section; every other section is named after its HostedDispatchLanguage action.</summary>
		public const string NumberSection = "Number";

		public string Title { get; set; }
		public string Intro { get; set; }
		public string Section { get; set; }
		/// <summary>A page under a section (e.g. the voice profile preview): the breadcrumb links back to the section.</summary>
		public bool IsSubPage { get; set; }
		public int? CallId { get; set; }
		/// <summary>A call page's own views (intake history channels). Department pages leave this null: the shell builds their sections.</summary>
		public List<ModuleTab> Tabs { get; set; }
		/// <summary>The outcome of the last action; its text is the resource <see cref="FeedbackPrefix"/> + this name.</summary>
		public string Feedback { get; set; }
		public string FeedbackPrefix { get; set; } = "Feedback.";

		public bool FeedbackFailed => Feedback is "Rejected" or "LinkRefused" || Enum.TryParse<HostedDispatchLanguageApprovalError>(Feedback, out _);
	}
}
