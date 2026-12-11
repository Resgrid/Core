using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum HostedDispatchUsageKind { InboundSms = 1, OutboundSms, TranslatorCharacters, SynthesisCharacters, RecognitionMilliseconds }
public sealed record HostedDispatchUsageTotal(HostedDispatchUsageKind Kind, long Requests, long KnownUnits, long PendingUnits);
public sealed record HostedDispatchUsageCheck(int DepartmentId, string AccountSid, string MessageSid);

public interface IHostedDispatchUsage
{
	Task RecordAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units);
	Task<IReadOnlyList<HostedDispatchUsageTotal>> ReadMonthAsync(int departmentId, DateTime monthUtc, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchUsageCheck>> ClaimCarrierChecksAsync(DateTime nowUtc, CancellationToken token);
}
