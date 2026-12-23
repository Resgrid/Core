using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Service for managing department SSO/SAML/OIDC configuration, security policies,
	/// and the provisioning/linking of external identity provider users.
	/// </summary>
	public interface IDepartmentSsoService
	{
		// ── SSO Config CRUD ───────────────────────────────────────────────────

		/// <summary>Returns all SSO configurations for a department.</summary>
		Task<IEnumerable<DepartmentSsoConfig>> GetSsoConfigsForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Returns the SSO configuration for a specific provider type, or null if none exists.</summary>
		Task<DepartmentSsoConfig> GetSsoConfigForDepartmentAsync(int departmentId, SsoProviderType providerType, CancellationToken cancellationToken = default);

		/// <summary>Returns the SSO configuration matching a SAML EntityId, or null if not found.</summary>
		Task<DepartmentSsoConfig> GetSsoConfigByEntityIdAsync(string entityId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Saves (creates or updates) an SSO configuration.
		/// Sensitive fields are encrypted using <see cref="IEncryptionService.EncryptForDepartment"/>
		/// before persisting.
		/// </summary>
		Task<DepartmentSsoConfig> SaveSsoConfigAsync(DepartmentSsoConfig config, string departmentCode, CancellationToken cancellationToken = default);

		/// <summary>Deletes the SSO configuration for a specific provider type.</summary>
		Task<bool> DeleteSsoConfigAsync(int departmentId, SsoProviderType providerType, CancellationToken cancellationToken = default);

		// ── Security Policy CRUD ──────────────────────────────────────────────

		/// <summary>Returns the security policy for a department, or null if none is configured.</summary>
		Task<DepartmentSecurityPolicy> GetSecurityPolicyForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Saves (creates or updates) the security policy for a department.</summary>
		Task<DepartmentSecurityPolicy> SaveSecurityPolicyAsync(DepartmentSecurityPolicy policy, CancellationToken cancellationToken = default);

		/// <summary>
		/// Saves the policy and, atomically with it, advances MfaPolicyVersion when the sign-in MFA rules change and the ADP
		/// PolicyEpoch when the rules for Protected Data Grants change (passkey plan section 10.1). <paramref name="changedByUserId"/>
		/// is recorded on the ADP policy when its epoch advances.
		/// </summary>
		Task<DepartmentSecurityPolicy> SaveSecurityPolicyAsync(DepartmentSecurityPolicy policy, string changedByUserId, CancellationToken cancellationToken = default);

		// ── Token Validation & User Provisioning ──────────────────────────────

		/// <summary>
		/// Validates the external token/assertion against the department's SSO configuration.
		/// Returns a <see cref="ClaimsPrincipal"/> on success, or null on failure.
		/// For OIDC, <paramref name="externalToken"/> is a raw id_token JWT.
		/// For SAML 2.0, <paramref name="externalToken"/> is the base64-encoded SAMLResponse.
		/// </summary>
		Task<ClaimsPrincipal> ValidateExternalTokenAsync(int departmentId, SsoProviderType providerType, string externalToken, string departmentCode, CancellationToken cancellationToken = default);

		/// <summary>
		/// Validates a SAML response to a brokered AuthnRequest (passkey plan section 7.7.2): every legacy check plus the
		/// signed <c>InResponseTo</c> binding to <paramref name="expectedRequestId"/>, so an unsolicited or another request's
		/// response is refused. Returns the identity and the IdP's <c>AuthnInstant</c>, or null.
		/// </summary>
		Task<Security.SsoIdentityAssertion> ValidateBrokeredSamlResponseAsync(int departmentId, string base64SamlResponse, string departmentCode,
			string expectedRequestId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The department's enabled SSO configuration whose provider step-up mapping has passed its test at the current
		/// version (plan section 7.8); null when there is none, which means provider step-up is unavailable there.
		/// </summary>
		Task<DepartmentSsoConfig> GetTestedFederatedMfaConfigAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Whether the user can use provider step-up in the department: a tested mapping and an SSO-linked membership.</summary>
		Task<bool> IsFederatedMfaAvailableAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Records a passed mapping test for exactly the version tested; false when the mapping changed meanwhile.</summary>
		Task<bool> RecordFederatedMfaTestAsync(string departmentSsoConfigId, long version, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The Resgrid user already linked to this external identity in the department, without linking, provisioning or
		/// writing anything; null when there is none. Used where the account must not change, such as reauthentication.
		/// </summary>
		Task<string> FindLinkedUserIdAsync(int departmentId, ClaimsPrincipal externalClaims, DepartmentSsoConfig config,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Provisions a new user or links an existing user from the supplied <paramref name="externalClaims"/>.
		/// <list type="bullet">
		///   <item>When <see cref="DepartmentSsoConfig.AutoProvisionUsers"/> is true and no match is found by email,
		///         a new <c>IdentityUser</c>, <c>UserProfile</c>, and <c>DepartmentMember</c> are created.</item>
		///   <item>When the user already exists (matched by email or <see cref="DepartmentMember.ExternalSsoId"/>),
		///         the <c>ExternalSsoId</c> and <c>LastSsoLoginOn</c> are updated.</item>
		/// </list>
		/// Returns the resolved (or newly created) <c>IdentityUser</c>, or null if provisioning is disabled
		/// and no existing user matches.
		/// </summary>
		Task<Identity.IdentityUser> ProvisionOrLinkUserAsync(int departmentId, ClaimsPrincipal externalClaims, DepartmentSsoConfig config, string departmentCode, CancellationToken cancellationToken = default);

		// ── Policy Enforcement ────────────────────────────────────────────────

		/// <summary>
		/// Enforces the department's <see cref="DepartmentSecurityPolicy"/> at login time.
		/// Checks allowed IP ranges, MFA requirement, and SSO-only enforcement.
		/// Returns null on success, or a human-readable failure reason string.
		/// </summary>
		Task<string> EnforceSecurityPolicyAsync(int departmentId, string userId, string clientIpAddress, bool mfaCompleted, bool loginViaSso, CancellationToken cancellationToken = default);

		// ── SCIM helpers ──────────────────────────────────────────────────────

		/// <summary>
		/// Validates the inbound SCIM bearer token for a department.
		/// Returns true if the token matches the stored (encrypted) SCIM token.
		/// </summary>
		Task<bool> ValidateScimBearerTokenAsync(int departmentId, string bearerToken, string departmentCode, CancellationToken cancellationToken = default);

		/// <summary>
		/// Validates the inbound SCIM bearer token and returns the department ID that
		/// owns the token. This allows callers to verify that the token actually belongs
		/// to the department ID supplied in the request header (preventing token reuse
		/// across departments). Returns null when validation fails.
		/// </summary>
		/// <summary>
		/// Returns the SCIM-enabled configuration whose bearer token matches, or null when no token in the
		/// claimed department matches. Callers that record which configuration authorized a request must
		/// use the returned instance rather than re-selecting a configuration for themselves.
		/// </summary>
		Task<DepartmentSsoConfig> ValidateScimBearerTokenAndGetConfigAsync(string bearerToken, int claimedDepartmentId, string departmentCode, CancellationToken cancellationToken = default);

		// ── Optional-feature guards ────────────────────────────────────────────

		/// <summary>
		/// Returns true only if the department has at least one <em>enabled</em> SSO configuration.
		/// Use this to fast-path the common case: departments without SSO skip all SSO overhead
		/// and are completely unaffected by the SSO/SCIM feature.
		/// </summary>
		Task<bool> IsSsoEnabledForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Returns true only if the department has a saved security policy with
		/// <see cref="DepartmentSecurityPolicy.RequireSso"/> set to true.
		/// Departments that have never saved a policy always return false.
		/// </summary>
		Task<bool> IsRequireSsoPolicyActiveAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Returns true only if the department has a saved security policy with
		/// <see cref="DepartmentSecurityPolicy.RequireMfa"/> set to true.
		/// Departments that have never saved a policy always return false.
		/// </summary>
		Task<bool> IsRequireMfaPolicyActiveAsync(int departmentId, CancellationToken cancellationToken = default);

		// ── Password Policy helpers ────────────────────────────────────────────

		/// <summary>
		/// Returns the effective minimum password length for a department.
		/// The system-wide default is 8. Department policies may only increase this value.
		/// </summary>
		Task<int> GetEffectiveMinPasswordLengthAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Validates <paramref name="newPassword"/> against the system-enforced complexity
		/// standard (≥8 chars, at least one digit, one uppercase, one lowercase) and the
		/// department's configured <see cref="DepartmentSecurityPolicy.MinPasswordLength"/>.
		/// Returns null on success, or a human-readable failure reason.
		/// </summary>
		Task<string> ValidatePasswordAgainstPolicyAsync(int departmentId, string newPassword, CancellationToken cancellationToken = default);

		/// <summary>
		/// Returns true when the user's password has expired according to the department's
		/// <see cref="DepartmentSecurityPolicy.PasswordExpirationDays"/> setting.
		/// Always returns false when: the policy is 0 (disabled), no policy exists, or
		/// <paramref name="passwordLastSetOn"/> is null (password pre-dates tracking).
		/// </summary>
		bool IsPasswordExpired(DepartmentSecurityPolicy policy, DateTime? passwordLastSetOn);

		/// <summary>
		/// Records the current UTC time as the <c>PasswordLastSetOn</c> for a department member,
		/// identified by department ID and user ID.
		/// Should be called whenever a user's password is successfully changed or reset.
		/// </summary>
		Task RecordPasswordChangedAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The signed-in owner of an account other departments use too lets this department's provider link to it at the next
		/// sign-in, within 30 minutes. False when it could not be stored; without it such an account is never linked by email.
		/// </summary>
		Task<bool> AllowSharedAccountLinkAsync(int departmentId, string userId, CancellationToken cancellationToken = default);
	}
}

