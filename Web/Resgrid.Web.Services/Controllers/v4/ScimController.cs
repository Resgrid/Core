using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// SCIM 2.0 provisioning endpoint for automated user lifecycle management
	/// from external identity providers. Authenticate requests with the per-department
	/// SCIM bearer token configured in DepartmentSsoConfig.
	/// The bearer token must belong to the same department as the X-Resgrid-Department-Id header;
	/// mismatches are rejected and audited as <see cref="AuditLogTypes.ScimAuthFailed"/>.
	/// </summary>
	[Route("scim/v2")]
	[ApiExplorerSettings(GroupName = "v4")]
	[ApiController]
	[AllowAnonymous] // Auth is handled manually via SCIM bearer token
	public class ScimController : ControllerBase
	{
		private readonly IDepartmentSsoService _ssoService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly ISystemAuditsService _systemAuditsService;
		private readonly UserManager<Model.Identity.IdentityUser> _userManager;
		private readonly IExternalIdentityLinkService _externalIdentityLinkService;
		private readonly IUserSessionService _userSessionService;
		private readonly ILimitsService _limitsService;
		private readonly IMemberProvisioningService _memberProvisioning;

		public ScimController(
			IDepartmentSsoService ssoService,
			IDepartmentsService departmentsService,
			IUserProfileService userProfileService,
			ISystemAuditsService systemAuditsService,
			UserManager<Model.Identity.IdentityUser> userManager,
			IExternalIdentityLinkService externalIdentityLinkService,
			IUserSessionService userSessionService,
			ILimitsService limitsService,
			IMemberProvisioningService memberProvisioning)
		{
			_memberProvisioning = memberProvisioning;
			_ssoService = ssoService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_systemAuditsService = systemAuditsService;
			_userManager = userManager;
			_externalIdentityLinkService = externalIdentityLinkService;
			_userSessionService = userSessionService;
			_limitsService = limitsService;
		}

		// -- GET /scim/v2/Users ------------------------------------------------

		/// <summary>Lists users for the department associated with the SCIM bearer token.</summary>
		[HttpGet("Users")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<IActionResult> GetUsers(
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			[FromQuery] int startIndex = 1,
			[FromQuery] int count = 100,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, null, cancellationToken) == null)
				return ScimUnauthorized();

			var users = await _departmentsService.GetAllUsersForDepartment(departmentId, false, true);
			// A stable order, or a page could repeat or skip people. Only the page's profiles are read.
			var ordered = (users ?? new List<Model.Identity.IdentityUser>()).OrderBy(u => u.Id, StringComparer.Ordinal).ToList();
			var page = ordered.Skip(Math.Max(startIndex, 1) - 1).Take(Math.Clamp(count, 0, 1000)).ToList();
			var profiles = page.Count == 0
				? new Dictionary<string, UserProfile>()
				: (await _userProfileService.GetSelectedUserProfilesAsync(page.Select(u => u.Id).ToList()) ?? new List<UserProfile>())
					.GroupBy(p => p.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

			// The list holds enabled members only, so every entry is active.
			var paged = page.Select(u => BuildScimUser(u, profiles.GetValueOrDefault(u.Id), true)).ToList();

			await SaveScimAuditAsync(departmentId, null, AuditLogTypes.ScimUserListed,
				successful: true,
				data: $"startIndex={startIndex} count={count} totalResults={ordered.Count}");

			return Ok(new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
				totalResults = ordered.Count,
				startIndex,
				itemsPerPage = paged.Count,
				Resources = paged
			});
		}

		// -- GET /scim/v2/Users/{id} -------------------------------------------

		/// <summary>Returns a single SCIM User resource by Resgrid user ID.</summary>
		[HttpGet("Users/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<IActionResult> GetUser(
			string id,
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, id, cancellationToken) == null)
				return ScimUnauthorized();

			var user = await _userManager.FindByIdAsync(id);
			if (user == null)
			{
				await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserRetrieved,
					successful: false, data: $"User {id} not found");
				return ScimNotFound(id);
			}

			var profile = await _userProfileService.GetProfileByUserIdAsync(id);
			await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserRetrieved,
				successful: true, data: $"userName={user.UserName}");

			return Ok(BuildScimUser(user, profile, await IsActiveMemberAsync(id, departmentId)));
		}

		// -- POST /scim/v2/Users -----------------------------------------------

		/// <summary>Creates a new user via SCIM provisioning.</summary>
		[HttpPost("Users")]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		public async Task<IActionResult> CreateUser(
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			[FromBody] ScimUserResource resource,
			CancellationToken cancellationToken = default)
		{
			var authorizingConfig = await AuthorizeScimRequestAsync(departmentId, null, cancellationToken);
			if (authorizingConfig == null)
				return ScimUnauthorized();

			if (resource == null || string.IsNullOrWhiteSpace(resource.UserName))
			{
				await SaveScimAuditAsync(departmentId, null, AuditLogTypes.ScimUserCreated,
					successful: false, data: "Rejected: userName is required");
				return ScimBadRequest("userName is required.");
			}

			// A new member takes a personnel seat: refuse before any account is created.
			if (!await _limitsService.CanDepartmentAddNewUserAsync(departmentId, true))
			{
				await SaveScimAuditAsync(departmentId, null, AuditLogTypes.ScimUserCreated,
					successful: false, data: $"Rejected: personnel limit reached userName={resource.UserName}");
				return ScimPersonnelLimitReached();
			}

			var email = resource.Emails?.FirstOrDefault()?.Value ?? resource.UserName;
			var existing = await _userManager.FindByEmailAsync(email);
			if (existing != null)
			{
				await SaveScimAuditAsync(departmentId, existing.Id, AuditLogTypes.ScimUserCreated,
					successful: false, data: $"Rejected: duplicate email={email}");
				return Conflict(ScimError("uniqueness", "A user with this email already exists."));
			}

			// Account, membership and profile through the shared member provisioning (Department Import plan section 11.2),
			// with today's interactive effects. SCIM keeps not creating the user-role and extension rows.
			var profile = new UserProfile
			{
				FirstName = resource.Name?.GivenName ?? string.Empty,
				LastName = resource.Name?.FamilyName ?? string.Empty,
				MobileCarrier = 0
			};
			var provisioned = await _memberProvisioning.ProvisionAsync(new MemberProvisioningRequest
			{
				DepartmentId = departmentId,
				UserId = Guid.NewGuid().ToString().ToUpper(),
				UserName = resource.UserName,
				Email = email,
				Password = Guid.NewGuid().ToString("N") + "Aa1!",
				EmailConfirmed = true,
				InitializeAccountExtras = false,
				Profile = profile
			}, ImportEffectPolicy.Interactive, cancellationToken);

			if (!provisioned.Succeeded)
			{
				await SaveScimAuditAsync(departmentId, null, AuditLogTypes.ScimUserCreated,
					successful: false, data: $"IdentityUser creation failed: {provisioned.ErrorCode}");
				return provisioned.ErrorCode == "account_exists"
					? Conflict(ScimError("uniqueness", "A user with this email already exists."))
					: ScimBadRequest(provisioned.ErrorCode);
			}

			var newUser = await _userManager.FindByIdAsync(provisioned.UserId);

			var member = await _departmentsService.GetDepartmentMemberAsync(newUser.Id, departmentId);

			// Without an externalId there is no subject a later assertion could match. Substituting the
			// Resgrid user id would mark the account externally managed behind a subject that can never
			// be presented, permanently blocking local email and credential management.
			if (member != null && !string.IsNullOrWhiteSpace(resource.ExternalId))
			{
				await _externalIdentityLinkService.SaveAsync(new UserExternalIdentityLink
				{
					UserId = newUser.Id,
					DepartmentId = departmentId,
					DepartmentMemberId = member.DepartmentMemberId,
					DepartmentSsoConfigId = authorizingConfig.DepartmentSsoConfigId,
					ProviderType = authorizingConfig.SsoProviderType,
					Issuer = $"scim:{authorizingConfig.DepartmentSsoConfigId}",
					ExternalSubject = resource.ExternalId,
					EmailAtLink = email,
					LinkMethod = (int)ExternalIdentityLinkMethod.Scim,
					IsEmailExternallyManaged = true,
					LinkedOn = DateTime.UtcNow
				}, cancellationToken);
			}

			await SaveScimAuditAsync(departmentId, newUser.Id, AuditLogTypes.ScimUserCreated,
				successful: true,
				data: $"userName={resource.UserName} email={email} externalId={resource.ExternalId}");

			return CreatedAtAction(nameof(GetUser), new { id = newUser.Id, departmentId }, BuildScimUser(newUser, profile, true));
		}

		// -- PUT /scim/v2/Users/{id} -------------------------------------------

		/// <summary>Replaces a user resource (full update).</summary>
		[HttpPut("Users/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		public async Task<IActionResult> ReplaceUser(
			string id,
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			[FromBody] ScimUserResource resource,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, id, cancellationToken) == null)
				return ScimUnauthorized();

			var user = await _userManager.FindByIdAsync(id);
			if (user == null)
			{
				await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserUpdated,
					successful: false, data: $"User {id} not found");
				return ScimNotFound(id);
			}

			if (resource.Active == false && await IsManagingUserAsync(id, departmentId))
				return await RefuseManagingUserAsync(id, departmentId, AuditLogTypes.ScimUserDeactivated);

			// Update active/disabled state and emit a targeted audit entry for the state change
			if (resource.Active == false)
			{
				var member = await _departmentsService.GetDepartmentMemberAsync(id, departmentId);
				if (member != null)
				{
					member.IsDisabled = true;
					await _departmentsService.SaveDepartmentMemberAsync(member, cancellationToken);
					await _userSessionService.RevokeDepartmentSessionsAsync(id, departmentId,
						UserSessionRevocationReason.MembershipDisabled, cancellationToken);
					await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserDeactivated,
						successful: true, data: "active=false via PUT");
				}
			}
			else if (resource.Active == true)
			{
				var member = await _departmentsService.GetDepartmentMemberAsync(id, departmentId);
				if (member is { IsDisabled: true })
				{
					// Disabled members do not count against the plan; enabling one takes a seat. Refuse the whole PUT.
					if (!member.IsDeleted && !await _limitsService.CanDepartmentAddNewUserAsync(departmentId, true))
					{
						await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserReactivated,
							successful: false, data: "Rejected: personnel limit reached (active=true via PUT)");
						return ScimPersonnelLimitReached();
					}

					member.IsDisabled = false;
					await _departmentsService.SaveDepartmentMemberAsync(member, cancellationToken);
					await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserReactivated,
						successful: true, data: "active=true via PUT");
				}
			}

			var profile = await _userProfileService.GetProfileByUserIdAsync(id);
			if (profile == null) profile = new UserProfile { UserId = id };

			// The name is one per account: a directory sets it only for an account that is this department's alone.
			var isShared = await _departmentsService.IsAccountSharedOutsideDepartmentAsync(departmentId, id);
			if (!isShared)
			{
				profile.FirstName = resource.Name?.GivenName ?? profile.FirstName;
				profile.LastName = resource.Name?.FamilyName ?? profile.LastName;
				await _userProfileService.SaveProfileAsync(departmentId, profile, cancellationToken);
			}

			await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserUpdated,
				successful: true,
				data: $"firstName={resource.Name?.GivenName} lastName={resource.Name?.FamilyName} active={resource.Active}{(isShared ? " (name kept: account shared with another department)" : "")}");

			return Ok(BuildScimUser(user, profile, await IsActiveMemberAsync(id, departmentId)));
		}

		// -- PATCH /scim/v2/Users/{id} -----------------------------------------

		/// <summary>Applies a partial update to a user (supports active/displayName operations).</summary>
		[HttpPatch("Users/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		public async Task<IActionResult> PatchUser(
			string id,
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			[FromBody] ScimPatchRequest patchRequest,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, id, cancellationToken) == null)
				return ScimUnauthorized();

			var user = await _userManager.FindByIdAsync(id);
			if (user == null)
			{
				await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserUpdated,
					successful: false, data: $"User {id} not found");
				return ScimNotFound(id);
			}

			var appliedOps = new List<string>();

			foreach (var op in patchRequest?.Operations ?? Enumerable.Empty<ScimPatchOperation>())
			{
				if (TryReadActive(op, out var active))
				{
					if (!active && await IsManagingUserAsync(id, departmentId))
						return await RefuseManagingUserAsync(id, departmentId, AuditLogTypes.ScimUserDeactivated);

					var member = await _departmentsService.GetDepartmentMemberAsync(id, departmentId);
					if (member != null)
					{
						// Disabled members do not count against the plan; enabling one takes a seat.
						if (active && member.IsDisabled == true && !member.IsDeleted &&
							!await _limitsService.CanDepartmentAddNewUserAsync(departmentId, true))
						{
							await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserReactivated,
								successful: false, data: $"Rejected: personnel limit reached (active=true op={op.Op})");
							return ScimPersonnelLimitReached();
						}

						member.IsDisabled = !active;
						if (!active) member.IsDeleted = false; // deactivate without hard-delete
						await _departmentsService.SaveDepartmentMemberAsync(member, cancellationToken);
						if (!active)
							await _userSessionService.RevokeDepartmentSessionsAsync(id, departmentId,
								UserSessionRevocationReason.MembershipDisabled, cancellationToken);

						var activeAuditType = active ? AuditLogTypes.ScimUserReactivated : AuditLogTypes.ScimUserDeactivated;
						await SaveScimAuditAsync(departmentId, id, activeAuditType,
							successful: true, data: $"active={active} op={op.Op}");

						appliedOps.Add($"active={active}");
					}
				}
			}

			var profile = await _userProfileService.GetProfileByUserIdAsync(id);
			await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserUpdated,
				successful: true,
				data: $"PATCH ops applied: [{string.Join(", ", appliedOps)}]");

			return Ok(BuildScimUser(user, profile, await IsActiveMemberAsync(id, departmentId)));
		}

		/// <summary>
		/// The active state an operation sets: with path "active", or without a path and the attribute inside the value
		/// ({"active": false}). Directories use both forms, and a missed deactivation would leave the person signed in.
		/// </summary>
		private static bool TryReadActive(ScimPatchOperation op, out bool active)
		{
			active = true;
			// Removing the attribute names no state; read as one, it would enable a disabled person.
			if (string.Equals(op?.Op, "remove", StringComparison.OrdinalIgnoreCase))
				return false;

			var value = op?.Value;

			if (string.IsNullOrWhiteSpace(op?.Path))
			{
				if (value is not JObject attributes || !attributes.TryGetValue("active", StringComparison.OrdinalIgnoreCase, out var inner))
					return false;
				value = inner;
			}
			else if (!string.Equals(op.Path, "active", StringComparison.OrdinalIgnoreCase))
				return false;

			active = value?.ToString()?.Equals("true", StringComparison.OrdinalIgnoreCase) ?? true;
			return true;
		}

		// -- DELETE /scim/v2/Users/{id} ----------------------------------------

		/// <summary>Soft-deletes (disables and marks deleted) a user via SCIM.</summary>
		[HttpDelete("Users/{id}")]
		[ProducesResponseType(StatusCodes.Status204NoContent)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<IActionResult> DeleteUser(
			string id,
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, id, cancellationToken) == null)
				return ScimUnauthorized();

			var user = await _userManager.FindByIdAsync(id);
			if (user == null)
			{
				await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserDeleted,
					successful: false, data: $"User {id} not found");
				return ScimNotFound(id);
			}

			if (await IsManagingUserAsync(id, departmentId))
				return await RefuseManagingUserAsync(id, departmentId, AuditLogTypes.ScimUserDeleted);

			var member = await _departmentsService.GetDepartmentMemberAsync(id, departmentId);
			if (member != null)
			{
				member.IsDisabled = true;
				member.IsDeleted = true;
				await _departmentsService.SaveDepartmentMemberAsync(member, cancellationToken);
				await _userSessionService.RevokeDepartmentSessionsAsync(id, departmentId,
					UserSessionRevocationReason.MembershipDisabled, cancellationToken);
			}

			await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserDeactivated,
				successful: true, data: "IsDisabled=true IsDeleted=true via DELETE");
			await SaveScimAuditAsync(departmentId, id, AuditLogTypes.ScimUserDeleted,
				successful: true, data: $"userName={user.UserName}");

			return NoContent();
		}

		// -- GET /scim/v2/Groups -----------------------------------------------

		/// <summary>Returns department groups as SCIM Group resources.</summary>
		[HttpGet("Groups")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<IActionResult> GetGroups(
			[FromHeader(Name = SsoConfig.ScimDepartmentIdHeader)] int departmentId,
			CancellationToken cancellationToken = default)
		{
			if (await AuthorizeScimRequestAsync(departmentId, null, cancellationToken) == null)
				return ScimUnauthorized();

			await SaveScimAuditAsync(departmentId, null, AuditLogTypes.ScimGroupListed, successful: true);

			// Groups map to DepartmentGroups — return empty list with proper schema for now
			return Ok(new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
				totalResults = 0,
				startIndex = 1,
				itemsPerPage = 0,
				Resources = Array.Empty<object>()
			});
		}

		// -- Private helpers ---------------------------------------------------

		/// <summary>
		/// Validates the SCIM bearer token and confirms it is bound to the department supplied in the
		/// request header. Returns the configuration that authorized the request, or null when the request
		/// is rejected; every rejection is recorded as <see cref="AuditLogTypes.ScimAuthFailed"/> first.
		/// </summary>
		private async Task<DepartmentSsoConfig> AuthorizeScimRequestAsync(int departmentId, string targetUserId, CancellationToken cancellationToken)
		{
			var authHeader = Request.Headers["Authorization"].FirstOrDefault();

			// Missing or malformed Authorization header
			if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
			{
				await SaveScimAuditAsync(departmentId, targetUserId, AuditLogTypes.ScimAuthFailed,
					successful: false, data: "Missing or malformed Authorization header");
				return null;
			}

			var token = authHeader.Substring("Bearer ".Length).Trim();

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			if (department == null)
			{
				// Do not reveal whether the department exists to the caller.
				await SaveScimAuditAsync(departmentId, targetUserId, AuditLogTypes.ScimAuthFailed,
					successful: false, data: $"Department {departmentId} not found");
				return null;
			}

			// Validate the token AND confirm it belongs to the claimed department.
			// Returns null on any failure (invalid token, wrong department, decryption error).
			var authorizingConfig = await _ssoService.ValidateScimBearerTokenAndGetConfigAsync(
				token, departmentId, department.Code, cancellationToken);

			if (authorizingConfig == null)
			{
				await SaveScimAuditAsync(departmentId, targetUserId, AuditLogTypes.ScimAuthFailed,
					successful: false, data: "Bearer token invalid or not configured for this department");
				return null;
			}

			// Explicit defence-in-depth check: the token's owning department must equal the header value.
			if (authorizingConfig.DepartmentId != departmentId)
			{
				await SaveScimAuditAsync(departmentId, targetUserId, AuditLogTypes.ScimAuthFailed,
					successful: false,
					data: $"Token department mismatch: token belongs to dept={authorizingConfig.DepartmentId}, header claims dept={departmentId}");
				return null;
			}

			// If the request targets a specific user, confirm that user is a member of the department.
			if (!string.IsNullOrEmpty(targetUserId))
			{
				var isMember = await _departmentsService.IsMemberOfDepartmentAsync(departmentId, targetUserId);
				if (!isMember)
				{
					await SaveScimAuditAsync(departmentId, targetUserId, AuditLogTypes.ScimAuthFailed,
						successful: false,
						data: $"targetUserId={targetUserId} is not a member of dept={departmentId} or does not exist");
					return null;
				}
			}

			return authorizingConfig;
		}

		private async Task<bool> IsActiveMemberAsync(string userId, int departmentId)
		{
			var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId);
			return member != null && !member.IsDeleted && !member.IsDisabled.GetValueOrDefault();
		}

		private async Task<bool> IsManagingUserAsync(string userId, int departmentId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			return string.Equals(department?.ManagingUserId, userId, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>The department's managing member can never be disabled or removed, as in the web app: nobody could run the department.</summary>
		private async Task<IActionResult> RefuseManagingUserAsync(string userId, int departmentId, AuditLogTypes auditType)
		{
			await SaveScimAuditAsync(departmentId, userId, auditType, successful: false, data: "Rejected: the department's managing member");
			return StatusCode(StatusCodes.Status403Forbidden, new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				status = "403",
				detail = "This is the department's managing member and cannot be deactivated or removed. Change the managing member in Resgrid first."
			});
		}

		private static object BuildScimUser(Model.Identity.IdentityUser user, UserProfile profile, bool active)
		{
			return new
			{
				schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
				id = user.Id,
				userName = user.UserName,
				active,
				name = new
				{
					formatted = $"{profile?.FirstName} {profile?.LastName}".Trim(),
					givenName = profile?.FirstName ?? string.Empty,
					familyName = profile?.LastName ?? string.Empty
				},
				emails = new[]
				{
					new { value = user.Email, primary = true, type = "work" }
				},
				meta = new
				{
					resourceType = "User",
					location = $"/scim/v2/Users/{user.Id}"
				}
			};
		}

		/// <summary>
		/// Persists a SCIM system audit record. The <paramref name="data"/> field carries
		/// structured contextual information about the operation to support forensic review.
		/// </summary>
		private async Task SaveScimAuditAsync(
			int departmentId,
			string userId,
			AuditLogTypes auditType,
			bool successful = true,
			string data = null)
		{
			var audit = new SystemAudit
			{
				System = (int)SystemAuditSystems.Api,
				Type = (int)SystemAuditTypes.ScimOperation,
				DepartmentId = departmentId,
				UserId = userId,
				Successful = successful,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				Data = string.IsNullOrWhiteSpace(data)
					? $"SCIM {auditType} dept={departmentId}"
					: $"SCIM {auditType} dept={departmentId} | {data}"
			};
			await _systemAuditsService.SaveSystemAuditAsync(audit);
		}

		private IActionResult ScimUnauthorized() =>
			Unauthorized(new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				status = "401",
				detail = "Bearer token is missing or invalid."
			});

		private IActionResult ScimNotFound(string id) =>
			NotFound(new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				status = "404",
				detail = $"User {id} not found."
			});

		// 403: the department's plan has no personnel seat left (or the plan could not be checked).
		private IActionResult ScimPersonnelLimitReached() =>
			StatusCode(StatusCodes.Status403Forbidden, new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				status = "403",
				detail = "The department has reached the personnel limit of its plan, or the plan could not be checked. Remove or disable a member, or upgrade the plan, then retry."
			});

		private IActionResult ScimBadRequest(string detail) =>
			BadRequest(new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				status = "400",
				detail
			});

		private static object ScimError(string scimType, string detail) =>
			new
			{
				schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
				scimType,
				status = "409",
				detail
			};
	}

	// -- SCIM resource models --------------------------------------------------

	/// <summary>Minimal SCIM 2.0 User resource for inbound provisioning requests.</summary>
	public sealed class ScimUserResource
	{
		[JsonProperty("schemas")]
		public List<string> Schemas { get; set; }

		[JsonProperty("userName")]
		public string UserName { get; set; }

		[JsonProperty("name")]
		public ScimName Name { get; set; }

		[JsonProperty("emails")]
		public List<ScimEmail> Emails { get; set; }

		[JsonProperty("active")]
		public bool? Active { get; set; }

		[JsonProperty("externalId")]
		public string ExternalId { get; set; }
	}

	public sealed class ScimName
	{
		[JsonProperty("givenName")]
		public string GivenName { get; set; }

		[JsonProperty("familyName")]
		public string FamilyName { get; set; }

		[JsonProperty("formatted")]
		public string Formatted { get; set; }
	}

	public sealed class ScimEmail
	{
		[JsonProperty("value")]
		public string Value { get; set; }

		[JsonProperty("primary")]
		public bool Primary { get; set; }

		[JsonProperty("type")]
		public string Type { get; set; }
	}

	public sealed class ScimPatchRequest
	{
		[JsonProperty("schemas")]
		public List<string> Schemas { get; set; }

		[JsonProperty("Operations")]
		public List<ScimPatchOperation> Operations { get; set; }
	}

	public sealed class ScimPatchOperation
	{
		[JsonProperty("op")]
		public string Op { get; set; }

		[JsonProperty("path")]
		public string Path { get; set; }

		[JsonProperty("value")]
		public object Value { get; set; }
	}
}

