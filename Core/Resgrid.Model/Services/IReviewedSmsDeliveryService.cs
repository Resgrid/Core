using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum ReviewedSmsDeliveryState { Pending, CarrierAccepted, Delivered, Failed, Unconfirmed }

public interface IReviewedSmsDeliveryService
{
	Task<string> PrepareAsync(int departmentId, string recipient, int? callId, CancellationToken token);
	Task<ReviewedSmsDeliveryState> ReadAsync(int departmentId, string id, string carrierId, CancellationToken token);
	Task ObserveAsync(int departmentId, string id, string account, string from, string to, string carrierId, string status, CancellationToken token);
	Task<bool> IsBoundCarrierMessageAsync(int departmentId, string id, string account, string from, string to, string carrierId, CancellationToken token);
}
