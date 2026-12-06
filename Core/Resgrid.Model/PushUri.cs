using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.Identity;
using ProtoBuf;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("PushUris")]
	public class PushUri : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int PushUriId { get; set; }

		[Required]
		[ProtoMember(2)]
		public string UserId { get; set; }

		[ForeignKey("UserId")]
		public virtual IdentityUser User { get; set; }

		[Required]
		[ProtoMember(3)]
		public int PlatformType { get; set; }

		[MaxLength(500)]
		[ProtoMember(4)]
		public string DeviceId { get; set; }

		[Required]
		[ProtoMember(9)]
		public string PushLocation { get; set; }

		[ProtoMember(5)]
		public int? UnitId { get; set; }

		[NotMapped]
		public Uri ChannelUri { get; private set; }

		[NotMapped]
		[ProtoMember(8)]
		public string Uuid { get; set; }

		[NotMapped]
		[ProtoMember(7)]
		public int DepartmentId { get; set; }

		/// <summary>
		/// Source app of the registration ("IC" for the Incident Command app, "Dispatch" for the Dispatch app). Routes
		/// the Novu push credential update to the app-specific subscriber; null/empty means the Responder app.
		/// </summary>
		[NotMapped]
		[ProtoMember(10)]
		public string Source { get; set; }

		[Required]
		[ProtoMember(6)]
		public DateTime CreatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PushUriId; }
			set { PushUriId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PushUris";

		[NotMapped]
		public string IdName => "PushUriId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "User", "ChannelUri", "Uuid", "DepartmentId" };
	}
}
