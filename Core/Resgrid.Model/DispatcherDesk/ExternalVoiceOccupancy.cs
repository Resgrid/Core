using System;
using System.Linq;
using ProtoBuf;

namespace Resgrid.Model;

[ProtoContract]
public sealed record ExternalVoiceMapping
{
	public const int MaxMappings = 64;

	[ProtoMember(1)]
	public string Extension { get; init; }

	[ProtoMember(2)]
	public string DispatcherUserId { get; init; }

	[ProtoMember(3)]
	public string BindingId { get; init; }

	[ProtoMember(4)]
	public long BoundAtUnixMilliseconds { get; init; }

	public bool HasBinding => Guid.TryParseExact(BindingId, "N", out _) && BoundAtUnixMilliseconds > 0;

	public static string NormalizeIdentifier(string text)
	{
		var value = text?.Trim();
		return value is { Length: > 0 and <= 64 } &&
			value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+' or '@')
				? value.ToLowerInvariant() : null;
	}
}

/// <summary>A bounded, content-free lease. BindingId changes when a department remaps the extension.</summary>
public sealed record ExternalVoiceLeg(int DepartmentId, string BindingId, string LegKey, long Sequence,
	DateTime OccurredOnUtc, DateTime? BusyUntilUtc, DateTime RetainUntilUtc);
