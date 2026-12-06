using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using ProtoBuf;
using Resgrid.Framework;

namespace Resgrid.Model
{
	/// <remarks>
	/// A protobuf contract because <see cref="Model.Call.VideoFeeds"/> is a member of the cached and queued Call: without
	/// one, a Call carrying its feeds fails to serialize ("No serializer for type Resgrid.Model.CallVideoFeed").
	/// </remarks>
	[Table("CallVideoFeeds")]
	[ProtoContract]
	public class CallVideoFeed : IEntity
	{
		[ProtoMember(1)]
		public string CallVideoFeedId { get; set; }

		[ProtoMember(2)]
		public int CallId { get; set; }

		[ProtoMember(3)]
		public int DepartmentId { get; set; }

		[Required]
		[ProtoMember(4)]
		public string Name { get; set; }

		[Required]
		[ProtoMember(5)]
		public string Url { get; set; }

		[ProtoMember(6)]
		public int? FeedType { get; set; }

		[ProtoMember(7)]
		public int? FeedFormat { get; set; }

		[ProtoMember(8)]
		public string Description { get; set; }

		[ProtoMember(9)]
		public int Status { get; set; }

		[DecimalPrecision(10, 7)]
		[ProtoMember(10)]
		public decimal? Latitude { get; set; }

		[DecimalPrecision(10, 7)]
		[ProtoMember(11)]
		public decimal? Longitude { get; set; }

		[ProtoMember(12)]
		public string AddedByUserId { get; set; }

		[ProtoMember(13)]
		public DateTime AddedOn { get; set; }

		[ProtoMember(14)]
		public DateTime? UpdatedOn { get; set; }

		[ProtoMember(15)]
		public int SortOrder { get; set; }

		[ProtoMember(16)]
		public bool IsDeleted { get; set; }

		[ProtoMember(17)]
		public string DeletedByUserId { get; set; }

		[ProtoMember(18)]
		public DateTime? DeletedOn { get; set; }

		[ProtoMember(19)]
		public bool IsFlagged { get; set; }

		[ProtoMember(20)]
		public string FlaggedReason { get; set; }

		[ProtoMember(21)]
		public string FlaggedByUserId { get; set; }

		[ProtoMember(22)]
		public DateTime? FlaggedOn { get; set; }

		[ForeignKey("CallId")]
		public virtual Call Call { get; set; }

		[NotMapped]
		public string TableName => "CallVideoFeeds";

		[NotMapped]
		public string IdName => "CallVideoFeedId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallVideoFeedId; }
			set { CallVideoFeedId = (string)value; }
		}

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Call" };
	}
}
