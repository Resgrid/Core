using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.Identity;
using System.Linq;
using ProtoBuf;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("Messages")]
	public class Message : IEntity
	{
		public const int MaximumSubjectLength = 150;
		public const int MaximumBodyLength = 4000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int MessageId { get; set; }

		[Required]
		[MaxLength(MaximumSubjectLength)]
		[ProtoMember(2)]
		public string Subject { get; set; }

		[ProtoMember(3)]
		public bool IsBroadcast { get; set; }

		[ProtoMember(4)]
		public string SendingUserId { get; set; }

		[ForeignKey("SendingUserId")]
		public virtual IdentityUser SendingUser { get; set; }

		[ProtoMember(5)]
		public string ReceivingUserId { get; set; }

		[ForeignKey("ReceivingUserId")]
		[ProtoMember(6)]
		public virtual IdentityUser ReceivingUser { get; set; }

		public bool SystemGenerated { get; set; }

		[Required]
		[MaxLength(MaximumBodyLength)]
		[ProtoMember(7)]
		public string Body { get; set; }

		[ProtoMember(8)]
		public string Recipients { get; set; }

		[ProtoMember(9)]
		public DateTime SentOn { get; set; }

		[ProtoMember(10)]
		public bool IsDeleted { get; set; }

		[ProtoMember(11)]
		public DateTime? ReadOn { get; set; }

		[ProtoMember(12)]
		public int Type { get; set; }

		[ProtoMember(13)]
		public DateTime? ExpireOn { get; set; }

		[ProtoMember(14)]
		public virtual ICollection<MessageRecipient> MessageRecipients { get; set; }

		/// <summary>
		/// The department that owns this row (M0137). Messages are addressed to users, and a user
		/// can belong to several departments and move between them, so ownership is resolved ONCE
		/// at send time and frozen here rather than derived through a join: the ADP envelope AAD
		/// binds the department, and a derived value that later moves would orphan every envelope
		/// written under it. Null on historic rows the M0137 backfill could not attribute, which
		/// keeps them out of encryption instead of encrypting them under a guess.
		/// </summary>
		[ProtoMember(15)]
		public int? DepartmentId { get; set; }

		/// <summary>
		/// Optional subtitle for push/inbox notifications; not persisted. When set, delivery
		/// uses this instead of the generic "Msg from ..." subtitle.
		/// </summary>
		[NotMapped]
		[JsonIgnore]
		public string PushSubTitle { get; set; }

		/// <summary>
		/// Optional event code for push/inbox notifications; not persisted. Set by notices that have no saved message row to
		/// open (weather alerts, "W:{weatherAlertId}"); without it delivery uses "M{MessageId}".
		/// </summary>
		[NotMapped]
		[JsonIgnore]
		public string PushEventCode { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MessageId; }
			set { MessageId = (int)value; }
		}

		[NotMapped]
		public string TableName => "Messages";

		[NotMapped]
		public string IdName => "MessageId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "SendingUser", "ReceivingUser", "MessageRecipients", "PushSubTitle", "PushEventCode" };

		public List<string> GetRecipients()
		{
			List<string> recipients = new List<string>();

			if (MessageRecipients != null && MessageRecipients.Any())
			{
				foreach (var recipient in MessageRecipients)
				{
					recipients.Add(recipient.UserId);
				}
			}
			else if (!string.IsNullOrEmpty(Recipients))
			{
				var users = Recipients.Split(char.Parse("|"));

				foreach (var u in users)
				{
					recipients.Add(u);
				}
			}

			return recipients;
		}

		public void AddRecipient(string userId)
		{
			if (MessageRecipients == null)
				MessageRecipients = new List<MessageRecipient>();

			var recipient = new MessageRecipient();
			recipient.UserId = userId;

			MessageRecipients.Add(recipient);
		}

		public bool HasUserRead(string userId)
		{
			if (MessageRecipients == null || MessageRecipients.Count <= 0)
				return false;

			return MessageRecipients.Count(x => x.UserId == userId && x.ReadOn != null) > 0;
		}
	}
}
