using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Departments made through sign up wait for the member who registered them to verify their email address before they are active
	/// (Config.VerificationConfig.RequireVerifiedEmailToActivateNewDepartments, setting <see cref="DepartmentSettingTypes.PendingEmailActivation"/>).
	/// The web app and the API ask <see cref="IsPendingAsync"/> on each request and refuse a pending department everything but
	/// verifying, so a department registered with someone else's address can send nothing. Departments made before this existed are
	/// never pending.
	/// </summary>
	public interface IDepartmentActivationService
	{
		/// <summary>Marks a department just made through sign up as waiting for its registering member's email; nothing when the rule is off.</summary>
		Task MarkPendingAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>
		/// True while the department waits for the member who registered it (its managing member) to verify their email address. Once
		/// they have, the department is activated here (the pending mark removed and the welcome email sent, once) and this is false.
		/// Always false when the rule is off.
		/// </summary>
		Task<bool> IsPendingAsync(int departmentId, CancellationToken cancellationToken = default);
	}
}
