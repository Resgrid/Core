using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum ExternalVoiceWebhookResult
{
	Accepted,
	InvalidEvent,
	Unauthorized,
	Disabled,
	Unavailable
}

public interface IExternalVoiceOccupancyService
{
	Task<ExternalVoiceWebhookResult> ReceiveAsync(int departmentId, string feedId, string timestamp,
		string signature, byte[] body, CancellationToken token);

	Task<IReadOnlySet<string>> GetBusyUsersAsync(int departmentId, DispatcherDeskConfig config, DateTime utcNow, string userId = null);
}
