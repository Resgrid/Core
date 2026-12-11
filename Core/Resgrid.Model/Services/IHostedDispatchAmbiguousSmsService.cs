using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum HostedDispatchSmsStagingResult { Failed, Staged, Duplicate, PendingRecovery }
public enum HostedDispatchSmsRecoveryResult { Rejected, Received, Retry }
public sealed record HostedDispatchRecoveredSms(string Original, string ProviderMessageId, DateTimeOffset ReceivedOnUtc);

public interface IHostedDispatchAmbiguousSmsService
{
	Task<HostedDispatchSmsStagingResult> StageAsync(string accountSid, string messageSid, string sender, string destination, string body, CancellationToken token);
	Task<HostedDispatchSmsStagingResult?> ReadStagingAsync(string accountSid, string messageSid, string destination, CancellationToken token);
	Task<HostedDispatchSmsRecoveryResult> RecoverAsync(DepartmentPhoneNumber number, string accountSid, string sender, string reference, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchRecoveredSms>> ReadRecoveredCallAsync(int departmentId, int callId, CancellationToken token);
	Task<int> ExpireAsync(DateTime nowUtc, CancellationToken token);
}
