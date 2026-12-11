using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum HostedDispatchSmsStagingResult { Failed, Staged, Duplicate, PendingRecovery }
public enum HostedDispatchSmsRecoveryResult { Rejected, Received, Retry }
public sealed record HostedDispatchRecoveredSms(string Original, string ProviderMessageId, DateTimeOffset ReceivedOnUtc);
public sealed record HostedDispatchSmsRecoveryCode(string Code, DateTime ReceivedOnUtc, DateTime ExpiresOnUtc);

public interface IHostedDispatchAmbiguousSmsService
{
	Task<HostedDispatchSmsStagingResult> StageAsync(string accountSid, string messageSid, string sender, string destination, string body, CancellationToken token);
	Task<HostedDispatchSmsStagingResult?> ReadStagingAsync(string accountSid, string messageSid, string destination, CancellationToken token);
	Task<HostedDispatchSmsRecoveryResult> RecoverAsync(DepartmentPhoneNumber number, string accountSid, string sender, string reference, CancellationToken token);
	Task<HostedDispatchSmsRecoveryResult> SubmitSeparateReportAsync(DepartmentPhoneNumber number, string accountSid, string sender,
		string messageSid, string original, CancellationToken token);
	Task<HostedDispatchSmsRecoveryResult> SubmitUnthreadedReportAsync(DepartmentPhoneNumber number, string accountSid, string sender,
		string messageSid, string original, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchRecoveredSms>> ReadRecoveredCallAsync(int departmentId, int callId, CancellationToken token);
	bool CanReviewRegionalRecovery(string userId);
	Task<IReadOnlyList<HostedDispatchSmsRecoveryCode>> FindRecoveryCodesAsync(string userId, string sender, CancellationToken token);
	Task<int> ExpireAsync(DateTime nowUtc, CancellationToken token);
}
