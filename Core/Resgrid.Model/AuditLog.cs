using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("AuditLogs")]
	public class AuditLog : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int AuditLogId { get; set; }

		[ProtoMember(2)]
		public int LogType { get; set; }

		[ProtoMember(3)]
		public int DepartmentId { get; set; }

		[ProtoMember(4)]
		public string UserId { get; set; }

		[ProtoMember(5)]
		//[NotMapped]
		public string Message { get; set; }

		[ProtoMember(6)]
		public string Data { get; set; }

		[ProtoMember(7)]
		//[NotMapped]
		public DateTime? LoggedOn { get; set; }

		[ProtoMember(8)]
		public string IpAddress { get; set; }

		[ProtoMember(9)]
		public bool Successful { get; set; }

		[ProtoMember(10)]
		public string ServerName { get; set; }

		[ProtoMember(11)]
		public string ObjectId { get; set; }

		[ProtoMember(12)]
		public int ObjectDepartmentId { get; set; }

		[ProtoMember(13)]
		public string UserAgent { get; set; }

		// Widths of the bounded nvarchar columns on SQL Server (M0017; UserAgent widened from nvarchar(255) by M0505). PostgreSQL
		// stores these as citext, so the limits only bind on SQL Server, but every row is clipped alike so both stores agree.
		public const int UserAgentMaxLength = 1024;
		public const int IpAddressMaxLength = 512;
		public const int ObjectIdMaxLength = 128;
		public const int ServerNameMaxLength = 512;

		/// <summary>
		/// Clips the bounded columns to their widths so an over-long value cannot make SQL Server reject the whole row
		/// (error 2628) and lose the audit entry. Writers fill UserAgent with the User-Agent and Accept-Language request
		/// headers, which the client controls; a long Accept-Language list once pushed it past the old 255. The value keeps
		/// its start, so the browser string survives and only the tail of the language list is lost.
		/// </summary>
		public void ClipToColumnWidths()
		{
			UserAgent = Clip(UserAgent, UserAgentMaxLength);
			IpAddress = Clip(IpAddress, IpAddressMaxLength);
			ObjectId = Clip(ObjectId, ObjectIdMaxLength);
			ServerName = Clip(ServerName, ServerNameMaxLength);
		}

		private static string Clip(string value, int maxLength)
		{
			if (value == null || value.Length <= maxLength)
				return value;

			// Never end on the first half of a surrogate pair.
			return value.Substring(0, char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength);
		}

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return AuditLogId; }
			set { AuditLogId = (int)value; }
		}

		[NotMapped]
		public string TableName => "AuditLogs";

		[NotMapped]
		public string IdName => "AuditLogId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
