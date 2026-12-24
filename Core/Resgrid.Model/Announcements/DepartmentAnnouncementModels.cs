using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model.Announcements
{
	/// <summary>Limits shared by the service, the API and the web form.</summary>
	public static class DepartmentAnnouncementFormat
	{
		public const int TitleMaxLength = 150;
		public const int BodyMaxLength = 4000;

		/// <summary>Announcements a department may have scheduled or active at once: each one is a full screen every member must close.</summary>
		public const int MaxOpen = 20;

		/// <summary>
		/// Push event code of an announcement: "NDA:{id}". The leading "N" keeps it an ordinary notification in every app, including
		/// store builds that do not know the code.
		/// </summary>
		public const string PushCodePrefix = "NDA:";
	}

	/// <summary>Where an announcement is in its life at one moment (worked out from its times, never stored).</summary>
	public enum DepartmentAnnouncementStates
	{
		Scheduled = 0,
		Active = 1,
		Ended = 2,
		Withdrawn = 3
	}

	/// <summary>
	/// A message a department publishes to its members (M0511). The apps show it full screen the next time they are opened, until the
	/// member taps to continue; that acknowledgement is per member and <see cref="Revision"/>, so it holds on all of their devices.
	/// </summary>
	public class DepartmentAnnouncement : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int DepartmentAnnouncementId { get; set; }

		public int DepartmentId { get; set; }

		[MaxLength(DepartmentAnnouncementFormat.TitleMaxLength)]
		public string Title { get; set; }

		/// <summary>Plain text; line breaks are kept, markup is shown as typed.</summary>
		[MaxLength(DepartmentAnnouncementFormat.BodyMaxLength)]
		public string Body { get; set; }

		/// <summary>UTC time it starts to show.</summary>
		public DateTime StartsOn { get; set; }

		/// <summary>UTC time it stops showing; null = until it is withdrawn.</summary>
		public DateTime? EndsOn { get; set; }

		/// <summary>Raised when an edit is to be shown again to members who already closed it (1 when published).</summary>
		public int Revision { get; set; }

		/// <summary>A push notification was asked for.</summary>
		public bool SendPush { get; set; }

		/// <summary>UTC time the worker claimed the push; null while it is still to be sent.</summary>
		public DateTime? PushedOn { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		public DateTime? WithdrawnOn { get; set; }

		public string WithdrawnByUserId { get; set; }

		/// <summary>Who it is for; loaded by the repository.</summary>
		[NotMapped]
		public List<DepartmentAnnouncementAudience> Audience { get; set; } = new List<DepartmentAnnouncementAudience>();

		public DepartmentAnnouncementStates StateAt(DateTime utcNow)
		{
			if (WithdrawnOn.HasValue) return DepartmentAnnouncementStates.Withdrawn;
			if (EndsOn.HasValue && EndsOn.Value <= utcNow) return DepartmentAnnouncementStates.Ended;
			return StartsOn > utcNow ? DepartmentAnnouncementStates.Scheduled : DepartmentAnnouncementStates.Active;
		}

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return DepartmentAnnouncementId; }
			set { DepartmentAnnouncementId = (int)value; }
		}

		[NotMapped]
		public string TableName => "DepartmentAnnouncements";

		[NotMapped]
		public string IdName => "DepartmentAnnouncementId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new[] { "IdValue", "IdType", "TableName", "IdName", "Audience" };
	}

	/// <summary>One audience rule of an announcement.</summary>
	public class DepartmentAnnouncementAudience : IContentAudienceRule
	{
		public int DepartmentAnnouncementId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary><see cref="ContentAudienceKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The group, role, shift, unit type or certification type id; empty for everyone.</summary>
		public string RefId { get; set; }
	}

	/// <summary>One member closed one revision of an announcement.</summary>
	public class DepartmentAnnouncementAck
	{
		public int DepartmentAnnouncementId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public int Revision { get; set; }

		/// <summary>UTC time the member tapped to continue (the device's time when it was offline).</summary>
		public DateTime AcknowledgedOn { get; set; }

		public DateTime ReceivedOn { get; set; }
	}

	/// <summary>What a publisher enters. Times are UTC.</summary>
	public class DepartmentAnnouncementInput
	{
		/// <summary>0 = publish a new one.</summary>
		public int DepartmentAnnouncementId { get; set; }

		public string Title { get; set; }

		public string Body { get; set; }

		/// <summary>Null = now (a new one) or unchanged (an edit).</summary>
		public DateTime? StartsOn { get; set; }

		public DateTime? EndsOn { get; set; }

		public List<ContentAudienceRule> Audience { get; set; } = new List<ContentAudienceRule>();

		/// <summary>
		/// Send a push when it starts. On an edit of one whose push already went out, true sends another to the members who have not
		/// closed it.
		/// </summary>
		public bool SendPush { get; set; }

		/// <summary>Edits only: show it again to members who already closed it.</summary>
		public bool ShowAgain { get; set; }
	}

	/// <summary>Who is acting, with the request details the audit row keeps.</summary>
	public class DepartmentAnnouncementActor
	{
		public string UserId { get; set; }

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }
	}

	/// <summary>Refusals; each has an "Error.{name}" string on the web page.</summary>
	public enum DepartmentAnnouncementErrors
	{
		None = 0,
		NotFound = 1,
		NotAllowed = 2,
		TitleRequired = 3,
		TitleTooLong = 4,
		BodyRequired = 5,
		BodyTooLong = 6,
		EndBeforeStart = 7,
		EndInPast = 8,
		AudienceRequired = 9,
		AudienceUnknown = 10,
		TooManyOpen = 11,

		/// <summary>Withdrawn or ended, so it can no longer be changed.</summary>
		Closed = 12,
		PushLimit = 13
	}

	public class DepartmentAnnouncementResult
	{
		public DepartmentAnnouncementErrors Error { get; set; }

		public bool Success => Error == DepartmentAnnouncementErrors.None;

		public DepartmentAnnouncement Announcement { get; set; }

		public static DepartmentAnnouncementResult Fail(DepartmentAnnouncementErrors error) => new DepartmentAnnouncementResult { Error = error };

		public static DepartmentAnnouncementResult Ok(DepartmentAnnouncement announcement) => new DepartmentAnnouncementResult { Announcement = announcement };
	}

	/// <summary>Who has and has not closed the current revision.</summary>
	public class DepartmentAnnouncementReceipts
	{
		public DepartmentAnnouncement Announcement { get; set; }

		/// <summary>Closed the current revision, newest first (members who have since left the audience included).</summary>
		public List<DepartmentAnnouncementReceipt> Acknowledged { get; set; } = new List<DepartmentAnnouncementReceipt>();

		/// <summary>In the audience now and not closed yet, by name.</summary>
		public List<DepartmentAnnouncementReceipt> Waiting { get; set; } = new List<DepartmentAnnouncementReceipt>();
	}

	public class DepartmentAnnouncementReceipt
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public DateTime? AcknowledgedOn { get; set; }
	}
}
