using ProtoBuf;

namespace Resgrid.Model
{
	public sealed class UnitTrackingGeneratedCredential
	{
		public string Token { get; set; }
		public string KeyPrefix { get; set; }
		public string SecretHash { get; set; }
	}

	public sealed class UnitTrackingCredentialProvisionResult
	{
		public UnitTrackingCredential Credential { get; set; }
		public string Token { get; set; }
		public string EndpointUrl { get; set; }
		public string HeaderName { get; set; }
		public string HeaderValue { get; set; }
		public string BasicUsername { get; set; }
	}

	/// <remarks>Cached through ICacheProvider (UnitTrackingCacheKeys.Credential), so it must be a protobuf contract.</remarks>
	[ProtoContract]
	public sealed class UnitTrackingAuthenticationResult
	{
		[ProtoMember(1)]
		public UnitTrackingDevice Device { get; set; }

		[ProtoMember(2)]
		public UnitTrackingCredential Credential { get; set; }
	}

	public sealed class ResolvedUnitLocation
	{
		public UnitsLocation Location { get; set; }
		public bool IsStale { get; set; }
	}
}
