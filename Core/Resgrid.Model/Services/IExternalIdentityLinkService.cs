using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Security;

namespace Resgrid.Model.Services
{
	public interface IExternalIdentityLinkService
	{
		Task<UserExternalIdentityLink> GetBySubjectAsync(string departmentSsoConfigId, string externalSubject, CancellationToken cancellationToken = default);
		Task<UserExternalIdentityLink> SaveAsync(UserExternalIdentityLink link, CancellationToken cancellationToken = default);
		Task<SsoManagementState> GetSsoManagementStateAsync(string userId, CancellationToken cancellationToken = default);

		/// <summary>The department's members whose <see cref="GetSsoManagementStateAsync"/> says IsSsoManaged, in one read. Ids compare without case.</summary>
		Task<System.Collections.Generic.HashSet<string>> GetSsoManagedUserIdsAsync(int departmentId);

		/// <summary>The user's active links to department identity providers (plan section 6.5, read-only).</summary>
		Task<System.Collections.Generic.IReadOnlyList<UserExternalIdentityLink>> GetActiveLinksAsync(string userId, CancellationToken cancellationToken = default);
		Task<bool> IsLocalLoginAllowedAsync(string userId, CancellationToken cancellationToken = default);
		Task<bool> IsLocalLoginAllowedAsync(string userId, int departmentId, CancellationToken cancellationToken = default);
	}
}
