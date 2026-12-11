using System;
using System.Security.Cryptography;
using System.Text.Json;
using ProtoBuf;

namespace Resgrid.Model;

/// <summary>The team policy selected by the caller before language assistance or a live offer.</summary>
[ProtoContract]
public sealed record PrivateDispatchSiteRoute
{
	private const string ReportPrefix = "PrivateSiteVoice:";
	[ProtoMember(1)]
	public int Digit { get; init; }

	[ProtoMember(2)]
	public string Name { get; init; }

	[ProtoMember(3)]
	public int PrimaryGroupId { get; init; }

	[ProtoMember(4)]
	public int? BackupGroupId { get; init; }

	[ProtoMember(5)]
	public string StaffedNumber { get; init; }

	public bool IsValid() => Digit is >= 1 and <= 9 && Name is { Length: > 0 and <= 100 } &&
		!string.IsNullOrWhiteSpace(Name) && !Name.AsSpan().ContainsAny('\r', '\n', '\0') && PrimaryGroupId > 0 &&
		(BackupGroupId == null || BackupGroupId > 0 && BackupGroupId != PrimaryGroupId) &&
		(StaffedNumber == null || IntakeChannelAddresses.PhoneNumber(StaffedNumber) == StaffedNumber);

	public static int TeamPriority(PrivateDispatchSiteRoute site, DispatcherDeskMember member)
	{
		if (site == null)
			return 1;
		if (member.DispatchTeamIds.Contains(site.PrimaryGroupId))
			return 2;
		return site.BackupGroupId.HasValue && member.DispatchTeamIds.Contains(site.BackupGroupId.Value) ? 1 : 0;
	}

	public static string MenuVersion(string prompt, PrivateDispatchSiteRoute[] routes) =>
		Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { prompt, routes })));

	public static string ReportReference(string callSid) => ReportPrefix + callSid;

	public static string CallLegFromReport(string sourceIdentifier) =>
		sourceIdentifier?.StartsWith(ReportPrefix, StringComparison.Ordinal) == true ? sourceIdentifier[ReportPrefix.Length..] : null;
}
