using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Announcements
{
	/// <summary>Announcements the calling member still has to close, oldest start first.</summary>
	public class GetActiveAnnouncementsResult : StandardApiResponseV4Base
	{
		public List<ActiveAnnouncementResultData> Data { get; set; }
	}

	/// <summary>What the apps show full screen.</summary>
	public class ActiveAnnouncementResultData
	{
		public string AnnouncementId { get; set; }

		/// <summary>Send this back when the member closes it. A higher revision of the same announcement is shown again.</summary>
		public int Revision { get; set; }

		public string Title { get; set; }

		/// <summary>Plain text with line breaks. Never markup: show it as typed.</summary>
		public string Body { get; set; }

		/// <summary>UTC.</summary>
		public DateTime StartsOn { get; set; }

		/// <summary>UTC time it stops showing; null = until it is withdrawn.</summary>
		public DateTime? EndsOn { get; set; }
	}

	public class AcknowledgeAnnouncementInput
	{
		public int AnnouncementId { get; set; }

		public int Revision { get; set; }

		/// <summary>When the member closed it, with Z or an offset, for a device that was offline. Left out = now.</summary>
		public DateTimeOffset? AcknowledgedOn { get; set; }
	}

	/// <summary>The outcome of an acknowledgement, a publish, an edit or a withdrawal.</summary>
	public class AnnouncementActionResult : StandardApiResponseV4Base
	{
		public AnnouncementActionResultData Data { get; set; }
	}

	public class AnnouncementActionResultData
	{
		public bool Success { get; set; }

		public string AnnouncementId { get; set; }

		/// <summary>
		/// Empty on success. not_found, title_required, title_too_long, body_required, body_too_long, end_before_start, end_in_past,
		/// audience_required, audience_unknown, too_many_open, closed or push_limit.
		/// </summary>
		public string ErrorCode { get; set; }
	}

	public class GetAnnouncementsResult : StandardApiResponseV4Base
	{
		public List<AnnouncementResultData> Data { get; set; }
	}

	/// <summary>One announcement as its publishers see it.</summary>
	public class AnnouncementResultData : ActiveAnnouncementResultData
	{
		/// <summary>Scheduled, Active, Ended or Withdrawn.</summary>
		public string State { get; set; }

		public List<AnnouncementAudienceData> Audience { get; set; }

		public bool SendPush { get; set; }

		/// <summary>UTC time the push went out; null while it has not.</summary>
		public DateTime? PushedOn { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime UpdatedOn { get; set; }

		public DateTime? WithdrawnOn { get; set; }

		/// <summary>Members who closed the current revision.</summary>
		public int AcknowledgedCount { get; set; }
	}

	public class AnnouncementAudienceData
	{
		/// <summary>0 everyone, 1 group, 2 role, 3 certification type, 4 unit type, 5 shift.</summary>
		public int Kind { get; set; }

		/// <summary>The id of the group, role, certification type, unit type or shift; empty for everyone.</summary>
		public string RefId { get; set; }
	}

	/// <summary>A new announcement, or the whole of an edited one (what is left out is cleared, except the start).</summary>
	public class SaveAnnouncementInput
	{
		/// <summary>Leave out (or 0) to publish a new one.</summary>
		public int AnnouncementId { get; set; }

		/// <summary>Up to 150 characters.</summary>
		public string Title { get; set; }

		/// <summary>Plain text with line breaks, up to 4000 characters.</summary>
		public string Body { get; set; }

		/// <summary>With Z or an offset. Left out = now, or unchanged on an edit.</summary>
		public DateTimeOffset? StartsOn { get; set; }

		/// <summary>With Z or an offset. Left out = until it is withdrawn.</summary>
		public DateTimeOffset? EndsOn { get; set; }

		public List<AnnouncementAudienceData> Audience { get; set; }

		/// <summary>Send an ordinary push notification when it starts. On an edit after the push went out, true sends another.</summary>
		public bool SendPush { get; set; }

		/// <summary>Edits: show it again to members who already closed it.</summary>
		public bool ShowAgain { get; set; }
	}

	public class WithdrawAnnouncementInput
	{
		public int AnnouncementId { get; set; }
	}

	public class GetAnnouncementReceiptsResult : StandardApiResponseV4Base
	{
		public AnnouncementReceiptsResultData Data { get; set; }
	}

	public class AnnouncementReceiptsResultData
	{
		public string AnnouncementId { get; set; }

		public int Revision { get; set; }

		/// <summary>Members who closed the current revision, newest first.</summary>
		public List<AnnouncementReceiptResultData> Acknowledged { get; set; }

		/// <summary>Members it is for who have not closed it, by name.</summary>
		public List<AnnouncementReceiptResultData> Waiting { get; set; }
	}

	public class AnnouncementReceiptResultData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public DateTime? AcknowledgedOn { get; set; }
	}
}
