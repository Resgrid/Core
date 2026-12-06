using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <remarks>
	/// Cached through ICacheProvider (UnitTrackingAuthenticationService endpoint/identifier keys, and inside
	/// <see cref="UnitTrackingAuthenticationResult"/>), so it must be a protobuf contract. The [DefaultValue]s match the
	/// initializers: without them protobuf-net never writes false/0 and a hit reads back the initializer, so a disabled
	/// device would come back enabled.
	/// </remarks>
	[ProtoContract]
	public class UnitTrackingDevice : IEntity
	{
		[Key]
		[Required]
		[MaxLength(128)]
		[ProtoMember(1)]
		public string UnitTrackingDeviceId { get; set; }

		[Required]
		[ProtoMember(2)]
		public int DepartmentId { get; set; }

		[ForeignKey(nameof(DepartmentId))]
		public virtual Department Department { get; set; }

		[Required]
		[ProtoMember(3)]
		public int UnitId { get; set; }

		[ForeignKey(nameof(UnitId))]
		public virtual Unit Unit { get; set; }

		[MaxLength(200)]
		[ProtoMember(4)]
		public string DisplayName { get; set; }

		[MaxLength(64)]
		[ProtoMember(5)]
		public string ManufacturerKey { get; set; }

		[MaxLength(64)]
		[ProtoMember(6)]
		public string ModelKey { get; set; }

		[Required]
		[ProtoMember(7)]
		public int TransportType { get; set; }

		[MaxLength(64)]
		[ProtoMember(8)]
		public string ProtocolKey { get; set; }

		[MaxLength(64)]
		[ProtoMember(9)]
		public string PayloadAdapterKey { get; set; }

		[MaxLength(128)]
		[ProtoMember(10)]
		public string DeviceIdentifier { get; set; }

		[MaxLength(128)]
		[ProtoMember(11)]
		public string SecondaryIdentifier { get; set; }

		[ProtoMember(12)]
		[DefaultValue(true)]
		public bool IsEnabled { get; set; } = true;

		[ProtoMember(13)]
		public bool IsDeleted { get; set; }

		[ProtoMember(14)]
		[DefaultValue(100)]
		public int SourcePriority { get; set; } = 100;

		[ProtoMember(15)]
		public string AllowedSourceCidrs { get; set; }

		[ProtoMember(16)]
		public DateTime? LastSeenOn { get; set; }

		[ProtoMember(17)]
		public DateTime? LastPositionOn { get; set; }

		[ProtoMember(18)]
		public DateTime? LastReceivedOn { get; set; }

		[ProtoMember(19)]
		public int LastStatus { get; set; } = (int)UnitTrackingDeviceStatus.NeverSeen;

		[MaxLength(64)]
		[ProtoMember(20)]
		public string LastErrorCode { get; set; }

		[MaxLength(128)]
		[ProtoMember(21)]
		public string FirmwareVersion { get; set; }

		[Required]
		[ProtoMember(22)]
		public string CreatedByUserId { get; set; }

		[ProtoMember(23)]
		public DateTime CreatedOn { get; set; }

		[ProtoMember(24)]
		public string UpdatedByUserId { get; set; }

		[ProtoMember(25)]
		public DateTime? UpdatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get => UnitTrackingDeviceId;
			set => UnitTrackingDeviceId = (string)value;
		}

		[NotMapped]
		public string TableName => "UnitTrackingDevices";

		[NotMapped]
		public string IdName => "UnitTrackingDeviceId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties =>
			new[] { "IdValue", "IdType", "TableName", "IdName", "Department", "Unit" };
	}
}
