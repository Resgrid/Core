using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Mocks
{
	/// <summary>
	/// A department abuse limiter that allows every use, for tests of code that checks one but is not about the caps (an
	/// unconfigured Moq mock answers false, which reads as "refused"). Tests about a cap mock <see cref="IDepartmentAbuseLimiter"/>
	/// themselves, or use the real <c>DepartmentAbuseLimiter</c>.
	/// </summary>
	public sealed class AllowingAbuseLimiter : IDepartmentAbuseLimiter
	{
		public static readonly AllowingAbuseLimiter Instance = new AllowingAbuseLimiter();

		public Task<bool> TryAcquireMessageSendAsync(Department department, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireEmergencyRecallAsync(int departmentId, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireInteractiveLookupAsync(int departmentId, bool isFreePlan, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireStaticMapAsync(int departmentId, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireInboundMessageAsync(Department department, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireExternalEmailAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireExternalTextAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireVerificationSendAsync(Department department, string destination, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireLearnerAccountEmailAsync(Department department, string destination, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireIntakeAcknowledgementAsync(int departmentId, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<bool> TryAcquireEmailChangeAsync(int departmentId, CancellationToken cancellationToken = default) => Task.FromResult(true);
		public Task<FreePlanWorkflowCapResult> AcquireFreePlanWorkflowRunsAsync(int departmentId, int runs, CancellationToken cancellationToken = default) => Task.FromResult(FreePlanWorkflowCapResult.Allowed);

		public Task<int> AcquireGeocodeLookupsAsync(int departmentId, bool isFreePlan, int requested, CancellationToken cancellationToken = default) => Task.FromResult(System.Math.Max(0, requested));
	}
}
