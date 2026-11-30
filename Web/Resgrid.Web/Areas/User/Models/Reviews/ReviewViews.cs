using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Web.Areas.User.Models.Reviews
{
	/// <summary>The heading and banners of the Reviews pages (Reviews/_Shell): the add-on state and the flashed messages.</summary>
	public sealed class ReviewShellView
	{
		/// <summary>Workforce Pro is offered but not licensed (lapsed, read-only).</summary>
		public bool ReadOnly { get; set; }
		/// <summary>Licensed, but the acting member holds no seat: the Workforce Pro lanes are hidden (§11.5).</summary>
		public bool SeatMissing { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>My reviews: the lanes the actor may see; <see cref="Lane"/> set when one lane is shown in full.</summary>
	public sealed class ReviewIndexView
	{
		public ReviewInbox Inbox { get; set; } = new ReviewInbox();
		public ReviewInboxLanes? Lane { get; set; }
		public bool CanWrite { get; set; }
	}

	public sealed class ReviewUnavailableView
	{
		public string Message { get; set; }
		public int StatusCode { get; set; }
	}

	/// <summary>The review panel on a checklist completion page (state, reviewer, times, signature level, timeline, the actions the actor has).</summary>
	public sealed class ChecklistReviewPanelModel
	{
		public ChecklistReviewView View { get; set; }
		public string ReviewerLabel { get; set; }
		public string SubmitterName { get; set; }
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		/// <summary>The submitter of a returned run may start (or reopen) its correction run while the add-on is licensed.</summary>
		public bool CanStartCorrection { get; set; }
		/// <summary>The actor is a reviewer but cannot act because they submitted the run (separation of duties).</summary>
		public bool OwnRun { get; set; }
		public bool SeatMissing { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>The review policy section of a checklist's edit page.</summary>
	public sealed class ChecklistReviewPolicyModel
	{
		public ReviewPolicyFormInput Input { get; set; } = new ReviewPolicyFormInput();
		public List<SelectListItem> Reviewers { get; set; } = new List<SelectListItem>();
		/// <summary>The approval signature choice is offered only while the signing layer has the review subject.</summary>
		public bool SignatureAvailable { get; set; }
		/// <summary>Licensed and the actor's own seat: the form can be saved.</summary>
		public bool CanSave { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>The policy form: the reviewer travels as "kind:id" (1 role, 2 group admins, 3 person).</summary>
	public sealed class ReviewPolicyFormInput
	{
		public string DefinitionId { get; set; }
		public int Policy { get; set; }
		public string Reviewer { get; set; }
		public int DueMinutes { get; set; }
		public bool AllowSubmitterReview { get; set; }
		public int? ApprovalSignatureLevel { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>"kind:id" values of the reviewer select.</summary>
	public static class ReviewerValue
	{
		public static string Format(int kind, string id) => kind.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (id ?? string.Empty);

		public static bool TryParse(string value, out int kind, out string id)
		{
			kind = 0; id = null;
			if (string.IsNullOrWhiteSpace(value)) return false;
			var colon = value.IndexOf(':');
			if (colon <= 0 || !int.TryParse(value.Substring(0, colon), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out kind)) return false;
			id = value.Substring(colon + 1).Trim();
			return id.Length > 0 && id.Length <= 128;
		}
	}
}
