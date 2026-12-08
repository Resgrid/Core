using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM5 emergency recall, deployment availability poll and home-station backfill (shifts plan §4.10, SM5, VS26, VS28, VS45; free,
	// SMS and voice metered by count). Not a vacancy fill. Answers are codes and an ETA only: no free text is stored.

	public enum RecallKinds
	{
		/// <summary>Critical push (and SMS/voice by policy) to off-duty, qualified members; headcount Coming (ETA) or Can't. Ignores quiet hours.</summary>
		Emergency = 0,
		/// <summary>Asks who can go on a deployment (VS28); "Coming" reads "Available". Honours quiet hours.</summary>
		DeploymentPoll = 1
	}

	public enum RecallStatuses
	{
		Open = 0,
		Closed = 1
	}

	public enum RecallAnswers
	{
		Pending = 0,
		Coming = 1,
		Cant = 2,
		NoAnswer = 3,
		/// <summary>Nothing could be delivered.</summary>
		Bounced = 4
	}

	/// <summary>
	/// One emergency recall or deployment poll (shifts plan §4.10 <c>RecallEvent</c>). <see cref="Message"/> is the operational text the
	/// sender wrote for the page (like a dispatch nature), shown to recipients; never an answer.
	/// </summary>
	[Table("Recalls")]
	public class Recall : IEntity
	{
		public const int MaxMessageLength = 250;
		public const int MaxReportToLength = 200;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int RecallId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary><see cref="RecallKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="RecallStatuses"/>.</summary>
		public int Status { get; set; }

		public string Message { get; set; }

		/// <summary>Where to report (a station or staging area name).</summary>
		public string ReportTo { get; set; }

		/// <summary>Targeted group (null: the department).</summary>
		public int? DepartmentGroupId { get; set; }

		/// <summary>Comma-separated personnel role ids the recipients must hold (empty: any).</summary>
		public string RoleIds { get; set; }

		/// <summary>How many the sender needs (null: no target); the console shows Coming against it.</summary>
		public int? NeededCount { get; set; }

		/// <summary>A deployment poll's deployment.</summary>
		public string DeploymentId { get; set; }

		/// <summary>The call that prompted an emergency recall.</summary>
		public int? CallId { get; set; }

		/// <summary><see cref="OutreachChannels"/> flags.</summary>
		public int Channels { get; set; }

		/// <summary>Include members who are on duty now (default off: off-duty only).</summary>
		public bool IncludeOnDuty { get; set; }

		public int Recipients { get; set; }

		public int SmsSent { get; set; }

		public int VoiceCalls { get; set; }

		public DateTime StartedOn { get; set; }

		public string StartedByUserId { get; set; }

		/// <summary>Answers after this read too late (null: open until closed).</summary>
		public DateTime? ClosesOn { get; set; }

		public DateTime? ClosedOn { get; set; }

		public string ClosedByUserId { get; set; }

		[NotMapped]
		public bool IsOpen => Status == (int)RecallStatuses.Open;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return RecallId; }
			set { RecallId = (int)value; }
		}

		[NotMapped]
		public string TableName => "Recalls";

		[NotMapped]
		public string IdName => "RecallId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsOpen" };
	}

	/// <summary>One recipient of a recall: delivery state and answer. <see cref="Token"/> is the push code ("RC:{token}") and voice handle.</summary>
	[Table("RecallResponses")]
	public class RecallResponse : IEntity
	{
		public const int TokenLength = 32;
		public const string PushCodePrefix = "RC:";
		public const int MaxEtaMinutes = 720;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int RecallResponseId { get; set; }

		public int RecallId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary><see cref="RecallAnswers"/>.</summary>
		public int Answer { get; set; }

		public int? EtaMinutes { get; set; }

		/// <summary><see cref="OutreachChannels"/> delivered.</summary>
		public int ChannelsSent { get; set; }

		public string Token { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary><see cref="OutreachResponseChannels"/>.</summary>
		public int? ResponseChannel { get; set; }

		[NotMapped]
		public string PushCode => PushCodePrefix + Token;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return RecallResponseId; }
			set { RecallResponseId = (int)value; }
		}

		[NotMapped]
		public string TableName => "RecallResponses";

		[NotMapped]
		public string IdName => "RecallResponseId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "PushCode" };
	}

	/// <summary>
	/// A deployed member held off home rosters for a deployment window (VS45): owns the off-duty <see cref="MemberLeavePeriod"/>
	/// (Source Deployment, never pauses training) and is the source of the home-seat backfill vacancies. One row per deployment personnel row.
	/// </summary>
	[Table("ShiftDeploymentHolds")]
	public class ShiftDeploymentHold : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftDeploymentHoldId { get; set; }

		public int DepartmentId { get; set; }

		public string DeploymentId { get; set; }

		public string DeploymentPersonnelId { get; set; }

		public string UserId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		/// <summary>Null: open-ended (the deployment has no end yet); the sync extends the leave period a look-ahead at a time.</summary>
		public DateTime? EndsOnUtc { get; set; }

		public int? MemberLeavePeriodId { get; set; }

		public DateTime CreatedOn { get; set; }

		public DateTime? UpdatedOn { get; set; }

		/// <summary>The member came home (removed from the deployment, or it ended or was cancelled).</summary>
		public DateTime? ReleasedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftDeploymentHoldId; }
			set { ShiftDeploymentHoldId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftDeploymentHolds";

		[NotMapped]
		public string IdName => "ShiftDeploymentHoldId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
