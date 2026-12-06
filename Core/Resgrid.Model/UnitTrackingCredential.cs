using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <remarks>
	/// Cached through ICacheProvider (UnitTrackingAuthenticationService credential keys, and inside
	/// <see cref="UnitTrackingAuthenticationResult"/>), so it must be a protobuf contract.
	/// </remarks>
	[ProtoContract]
	public class UnitTrackingCredential : IEntity
	{
		[Key]
		[Required]
		[MaxLength(128)]
		[ProtoMember(1)]
		public string UnitTrackingCredentialId { get; set; }

		[Required]
		[MaxLength(128)]
		[ProtoMember(2)]
		public string UnitTrackingDeviceId { get; set; }

		[ForeignKey(nameof(UnitTrackingDeviceId))]
		public virtual UnitTrackingDevice UnitTrackingDevice { get; set; }

		[Required]
		[ProtoMember(3)]
		public int AuthMode { get; set; }

		[MaxLength(128)]
		[ProtoMember(4)]
		public string HeaderName { get; set; }

		[MaxLength(128)]
		[ProtoMember(5)]
		public string BasicUsername { get; set; }

		[Required]
		[MaxLength(20)]
		[ProtoMember(6)]
		public string KeyPrefix { get; set; }

		[Required]
		[MaxLength(64)]
		[JsonIgnore]
		[ProtoMember(7)]
		public string SecretHash { get; set; }

		[ProtoMember(8)]
		public DateTime ValidFrom { get; set; }

		[ProtoMember(9)]
		public DateTime? ExpiresOn { get; set; }

		[ProtoMember(10)]
		public DateTime? RevokedOn { get; set; }

		[ProtoMember(11)]
		public DateTime? LastUsedOn { get; set; }

		[Required]
		[ProtoMember(12)]
		public string CreatedByUserId { get; set; }

		[ProtoMember(13)]
		public DateTime CreatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get => UnitTrackingCredentialId;
			set => UnitTrackingCredentialId = (string)value;
		}

		[NotMapped]
		public string TableName => "UnitTrackingCredentials";

		[NotMapped]
		public string IdName => "UnitTrackingCredentialId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties =>
			new[] { "IdValue", "IdType", "TableName", "IdName", "UnitTrackingDevice" };
	}
}
