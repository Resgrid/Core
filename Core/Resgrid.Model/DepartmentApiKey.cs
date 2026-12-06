using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>
	/// A department API key (registry M0265): lets another system call a fixed set of department-level v4 endpoints
	/// without a user's credentials. Only a keyed HMAC of the key is stored; the key itself is shown once, when it is
	/// created. Every key expires, can be revoked, and carries the scopes (<see cref="DepartmentApiKeyScopes"/>) that
	/// decide which endpoints it may call.
	/// </summary>
	/// <remarks>
	/// Cached through ICacheProvider (DepartmentApiKey_{secretHash}), so it must be a protobuf contract. SecretHash is a
	/// member on purpose: AuthenticateAsync compares it after the cache read, so a hit without it would reject every key.
	/// </remarks>
	[ProtoContract]
	public class DepartmentApiKey : IEntity
	{
		[Key]
		[Required]
		[MaxLength(128)]
		[ProtoMember(1)]
		public string DepartmentApiKeyId { get; set; }

		[Required]
		[ProtoMember(2)]
		public int DepartmentId { get; set; }

		/// <summary>What the key is for, e.g. "Follow-up scheduling system".</summary>
		[Required]
		[MaxLength(100)]
		[ProtoMember(3)]
		public string Name { get; set; }

		/// <summary>The public part of the key ("rgk_{prefix}_..."), shown in lists so an admin can tell keys apart.</summary>
		[Required]
		[MaxLength(20)]
		[ProtoMember(4)]
		public string KeyPrefix { get; set; }

		/// <summary>Lower-case hex HMAC-SHA256 of the whole key under the server pepper.</summary>
		[Required]
		[MaxLength(64)]
		[JsonIgnore]
		[ProtoMember(5)]
		public string SecretHash { get; set; }

		/// <summary>Space-separated <see cref="DepartmentApiKeyScopes"/> values.</summary>
		[Required]
		[MaxLength(500)]
		[ProtoMember(6)]
		public string Scopes { get; set; }

		/// <summary>Optional: the addresses or CIDR ranges the key may be used from, one per line. Empty means any address.</summary>
		[MaxLength(1000)]
		[ProtoMember(7)]
		public string AllowedIpRanges { get; set; }

		[Required]
		[MaxLength(128)]
		[ProtoMember(8)]
		public string CreatedByUserId { get; set; }

		[ProtoMember(9)]
		public DateTime CreatedOn { get; set; }

		/// <summary>When the key stops working (UTC). Every key has one.</summary>
		[ProtoMember(10)]
		public DateTime ExpiresOn { get; set; }

		[ProtoMember(11)]
		public DateTime? LastUsedOn { get; set; }

		[MaxLength(64)]
		[ProtoMember(12)]
		public string LastUsedIp { get; set; }

		[ProtoMember(13)]
		public DateTime? RevokedOn { get; set; }

		[MaxLength(128)]
		[ProtoMember(14)]
		public string RevokedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get => DepartmentApiKeyId;
			set => DepartmentApiKeyId = (string)value;
		}

		[NotMapped]
		public string TableName => "DepartmentApiKeys";

		[NotMapped]
		public string IdName => "DepartmentApiKeyId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties =>
			new[] { "IdValue", "IdType", "TableName", "IdName" };

		/// <summary>Not revoked and not yet expired.</summary>
		public bool IsActiveAt(DateTime utcNow) => !RevokedOn.HasValue && ExpiresOn > utcNow;

		public List<string> GetScopes() => DepartmentApiKeyScopes.Parse(Scopes);
	}
}
