using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Resgrid.Web.Areas.User.Models.ShiftRecall
{
	// Shifts → Recall (Shifts SM5, shifts plan §4.10, VS26, VS28, VS45): the page shapes. Text is composed by the controller in the reader's
	// culture; the views only lay it out.

	/// <summary>The banner, section strip and rights every recall page shares (ViewData["ShiftRecallShell"]).</summary>
	public sealed class RecallShellView
	{
		/// <summary>Holds Start Recall (151) or is a department admin.</summary>
		public bool CanStart { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	public sealed class RecallIndexView
	{
		public bool CanStart { get; set; }

		public List<RecallRowView> Open { get; set; } = new List<RecallRowView>();

		public List<RecallRowView> Recent { get; set; } = new List<RecallRowView>();

		public List<MyRecallRowView> Mine { get; set; } = new List<MyRecallRowView>();
	}

	public sealed class RecallRowView
	{
		public int Id { get; set; }

		public bool IsPoll { get; set; }

		public string KindText { get; set; }

		public string Message { get; set; }

		public string ReportTo { get; set; }

		public string Started { get; set; }

		public string Closes { get; set; }

		public bool IsOpen { get; set; }

		public int Recipients { get; set; }
	}

	public sealed class MyRecallRowView
	{
		public int RecallId { get; set; }

		public string KindText { get; set; }

		public string Message { get; set; }

		public string ReportTo { get; set; }

		public string Started { get; set; }

		public int Answer { get; set; }

		public string AnswerText { get; set; }
	}

	/// <summary>The start form of an emergency recall or a deployment poll.</summary>
	public sealed class RecallStartView
	{
		public bool IsPoll { get; set; }

		// ---- input
		public string Message { get; set; }

		public string ReportTo { get; set; }

		public int? GroupId { get; set; }

		public List<int> RoleIds { get; set; } = new List<int>();

		public int? Needed { get; set; }

		public bool Push { get; set; } = true;

		public bool Sms { get; set; }

		public bool Voice { get; set; }

		public bool Email { get; set; }

		public bool IncludeOnDuty { get; set; }

		/// <summary>Minutes until answers close; 0 or empty: open until closed.</summary>
		public int? ClosesIn { get; set; }

		public string DeploymentId { get; set; }

		// ---- options
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Roles { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Deployments { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> ClosesChoices { get; set; } = new List<SelectListItem>();

		public bool AllowSms { get; set; }

		public bool AllowVoice { get; set; }

		public int MonthlySmsUsed { get; set; }

		public int MonthlyVoiceUsed { get; set; }

		public bool QuietNow { get; set; }

		/// <summary>The preview's count (null until asked).</summary>
		public int? PreviewCount { get; set; }

		public List<string> Errors { get; set; } = new List<string>();
	}

	/// <summary>The console page and its JSON refresh (the same shape).</summary>
	public sealed class RecallConsoleView
	{
		public int Id { get; set; }

		public bool IsPoll { get; set; }

		public bool IsOpen { get; set; }

		public bool CanClose { get; set; }

		public string KindText { get; set; }

		public string Message { get; set; }

		public string ReportTo { get; set; }

		public string StatusText { get; set; }

		public string StartedText { get; set; }

		public string ClosesText { get; set; }

		public string SentTo { get; set; }

		public string ChannelsText { get; set; }

		public int? Needed { get; set; }

		public int Coming { get; set; }

		public int Cant { get; set; }

		public int Pending { get; set; }

		public int NoAnswer { get; set; }

		public int NotReached { get; set; }

		public int Unsent { get; set; }

		public int Recipients { get; set; }

		/// <summary>"{n} short of the target" / "Target met" / empty.</summary>
		public string TargetText { get; set; }

		public string UpdatedText { get; set; }

		public string DeploymentId { get; set; }

		public string DeploymentName { get; set; }

		public List<RecallConsoleRowView> Rows { get; set; } = new List<RecallConsoleRowView>();
	}

	public sealed class RecallConsoleRowView
	{
		public string Name { get; set; }

		public int Answer { get; set; }

		public string AnswerText { get; set; }

		/// <summary>A label class for the answer pill.</summary>
		public string AnswerClass { get; set; }

		public string Eta { get; set; }

		public string Delivered { get; set; }

		public string Answered { get; set; }

		/// <summary>A poll: already on the deployment's roster.</summary>
		public bool OnDeployment { get; set; }
	}

	/// <summary>The member's own answer page.</summary>
	public sealed class RecallRespondView
	{
		public int RecallId { get; set; }

		public bool IsPoll { get; set; }

		public string KindText { get; set; }

		public string Message { get; set; }

		public string ReportTo { get; set; }

		public string Started { get; set; }

		public string Closes { get; set; }

		public bool IsOpen { get; set; }

		public int Answer { get; set; }

		public string AnswerText { get; set; }

		public int? Eta { get; set; }

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class RecallHoldsView
	{
		public bool ShowReleased { get; set; }

		public bool BackfillOn { get; set; }

		public List<RecallHoldRowView> Rows { get; set; } = new List<RecallHoldRowView>();
	}

	public sealed class RecallHoldRowView
	{
		public string Member { get; set; }

		public string DeploymentId { get; set; }

		public string DeploymentName { get; set; }

		public string Window { get; set; }

		public bool IsReleased { get; set; }

		public string StateText { get; set; }

		public List<RecallHoldVacancyView> Vacancies { get; set; } = new List<RecallHoldVacancyView>();
	}

	public sealed class RecallHoldVacancyView
	{
		public string When { get; set; }

		public string StatusText { get; set; }

		public string StatusClass { get; set; }

		public string FilledBy { get; set; }
	}
}
