using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Options;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.Home;
using Resgrid.Web.Helpers;
using RestSharp;
using Resgrid.Framework;
using Resgrid.Model.Events;
using Resgrid.Providers.Bus;
using Resgrid.Web.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model.Helpers;
using Resgrid.Web.Areas.User.Models.BigBoardX;
using Resgrid.Model.Identity;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;
using Microsoft.Extensions.Localization;
using System.Reflection;
using Resgrid.Localization;
using Microsoft.AspNetCore.Localization;
using System.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Resgrid.Model.Security;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]

	[ClaimsResource(ResgridClaimTypes.Resources.Department)]
	public class HomeController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IStringLocalizer _localizer;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Home.HomeDashboard> _dashboardLocalizer;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Home.DashboardWidgets> _dashboardWidgetsLocalizer;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUserStateService _userStateService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly Resgrid.Model.Services.IAuthorizationService _authorizationService;
		private readonly IUserProfileService _userProfileService;
		private readonly ICallsService _callsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IUnitsService _unitsService;
		private readonly IAddressService _addressService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IPushService _pushService;
		private readonly ILimitsService _limitsService;
		private readonly ICustomStateService _customStateService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IOptions<AppOptions> _appOptionsAccessor;
		private readonly UserManager<IdentityUser> _userManager;
		private readonly ISubscriptionsService _subscriptionsService;
		private readonly IContactVerificationService _contactVerificationService;
		private readonly IUserDefinedFieldsService _userDefinedFieldsService;
		private readonly IUdfRenderingService _udfRenderingService;
		private readonly IDepartmentSsoService _departmentSsoService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Security.Security> _secLocalizer;
		private readonly IGdprDataExportService _gdprDataExportService;
		private readonly ISystemAuditsService _systemAuditsService;
		private readonly IPhoneNumberProcesserProvider _phoneNumberProcesser;
		private readonly ISecurityPinService _securityPinService;
		private readonly IEncryptionService _encryptionService;
		private readonly IExternalIdentityLinkService _externalIdentityLinkService;
		private readonly IUserSessionService _userSessionService;
		private readonly IDepartmentMemberEmergencyContactService _emergencyContactService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IDepartmentMemberSensitiveDataService _memberSensitiveDataService;
		private readonly IDepartmentDataProtectionService _dataProtectionService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Home.EditProfile> _editProfileLocalizer;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly IEmailMarketingService _emailMarketingService;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly IDashboardService _dashboardService;
		private readonly IPersonnelStatusBoardService _personnelStatusBoardService;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public HomeController(IDepartmentsService departmentsService, IUsersService usersService, IActionLogsService actionLogsService,
			IUserStateService userStateService, IDepartmentGroupsService departmentGroupsService, Resgrid.Model.Services.IAuthorizationService authorizationService,
			IUserProfileService userProfileService, ICallsService callsService, IGeoLocationProvider geoLocationProvider, IDepartmentSettingsService departmentSettingsService,
			IUnitsService unitsService, IAddressService addressService, IPersonnelRolesService personnelRolesService, IPushService pushService, ILimitsService limitsService,
			ICustomStateService customStateService, IEventAggregator eventAggregator, IOptions<AppOptions> appOptionsAccessor, UserManager<IdentityUser> userManager,
			IStringLocalizerFactory factory, ISubscriptionsService subscriptionsService, IContactVerificationService contactVerificationService,
			IUserDefinedFieldsService userDefinedFieldsService, IUdfRenderingService udfRenderingService, IDepartmentSsoService departmentSsoService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Security.Security> secLocalizer, IGdprDataExportService gdprDataExportService,
			ISystemAuditsService systemAuditsService, IPhoneNumberProcesserProvider phoneNumberProcesser,
			ISecurityPinService securityPinService, IEncryptionService encryptionService,
			IExternalIdentityLinkService externalIdentityLinkService, IUserSessionService userSessionService,
			IDepartmentMemberEmergencyContactService emergencyContactService, IProtectedReadService protectedReadService,
			IDepartmentMemberSensitiveDataService memberSensitiveDataService,
			IDepartmentDataProtectionService dataProtectionService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Home.EditProfile> editProfileLocalizer,
			IDispatchScopeService dispatchScopeService, IEmailMarketingService emailMarketingService,
			IFeatureToggleService featureToggleService, IDashboardService dashboardService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Home.HomeDashboard> dashboardLocalizer,
			IStringLocalizer<Resgrid.Localization.Areas.User.Home.DashboardWidgets> dashboardWidgetsLocalizer,
			IDepartmentAbuseLimiter departmentAbuseLimiter,
			IPersonnelStatusBoardService personnelStatusBoardService = null)
		{
			_personnelStatusBoardService = personnelStatusBoardService;
			_departmentAbuseLimiter = departmentAbuseLimiter;
			_dispatchScopeService = dispatchScopeService;
			_emailMarketingService = emailMarketingService;
			_featureToggleService = featureToggleService;
			_dashboardService = dashboardService;
			_dashboardLocalizer = dashboardLocalizer;
			_dashboardWidgetsLocalizer = dashboardWidgetsLocalizer;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_actionLogsService = actionLogsService;
			_userStateService = userStateService;
			_departmentGroupsService = departmentGroupsService;
			_authorizationService = authorizationService;
			_userProfileService = userProfileService;
			_callsService = callsService;
			_geoLocationProvider = geoLocationProvider;
			_departmentSettingsService = departmentSettingsService;
			_unitsService = unitsService;
			_addressService = addressService;
			_personnelRolesService = personnelRolesService;
			_pushService = pushService;
			_limitsService = limitsService;
			_customStateService = customStateService;
			_eventAggregator = eventAggregator;
			_appOptionsAccessor = appOptionsAccessor;
			_userManager = userManager;
			_subscriptionsService = subscriptionsService;
			_contactVerificationService = contactVerificationService;
			_userDefinedFieldsService = userDefinedFieldsService;
			_udfRenderingService = udfRenderingService;
			_departmentSsoService = departmentSsoService;
			_secLocalizer = secLocalizer;
			_gdprDataExportService = gdprDataExportService;
			_systemAuditsService = systemAuditsService;
			_phoneNumberProcesser = phoneNumberProcesser;
			_securityPinService = securityPinService;
			_encryptionService = encryptionService;
			_externalIdentityLinkService = externalIdentityLinkService;
			_userSessionService = userSessionService;
			_emergencyContactService = emergencyContactService;
			_protectedReadService = protectedReadService;
			_memberSensitiveDataService = memberSensitiveDataService;
			_dataProtectionService = dataProtectionService;
			_editProfileLocalizer = editProfileLocalizer;

			_localizer = factory.Create("Home.Dashboard", new AssemblyName(typeof(SupportedLocales).GetTypeInfo().Assembly.FullName).Name);
		}
		#endregion Private Members and Constructors

		/// <summary>Resolves a password-error key returned by ValidatePasswordAgainstPolicyAsync into a localised message.</summary>
		private string ResolvePwdError(string key)
		{
			if (string.IsNullOrEmpty(key)) return key;
			if (key.StartsWith("PwdErrorTooShort:", StringComparison.Ordinal))
			{
				var minLen = key.Substring("PwdErrorTooShort:".Length);
				return string.Format(_secLocalizer["PwdErrorTooShort"], minLen);
			}
			return _secLocalizer[key];
		}

		[Authorize(Policy = ResgridResources.Department_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> Dashboard(bool firstRun = false, bool classic = false)
		{
			// The widget-based dashboard (home-dashboard-redesign-plan.md D10): behind Dashboard.Modern, unless the member chose
			// the classic page (or asked for it once with ?classic=true).
			var modernEnabled = await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DashboardModern, DepartmentId);
			if (modernEnabled && !classic && !await _dashboardService.GetUseClassicAsync(DepartmentId, UserId))
			{
				return View("DashboardModern", new Resgrid.Web.Areas.User.Models.Dashboard.DashboardModernView
				{
					FirstRun = firstRun,
					Strings = DashboardStrings.Collect(_dashboardLocalizer, _dashboardWidgetsLocalizer),
					ShowAdpReveal = await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId),
					Culture = System.Globalization.CultureInfo.CurrentUICulture.Name
				});
			}

			var model = new DashboardModel();
			model.ModernAvailable = modernEnabled;

			var staffingLevel = await _userStateService.GetLastUserStateByUserIdAsync(UserId);
			model.UserState = staffingLevel.State;
			//model.StateNote = staffingLevel.Note;

			var staffingLevels = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			if (staffingLevels == null)
			{
				model.UserStateTypes = model.UserStateEnum.ToSelectList();
				ViewBag.UserStateTypes = model.UserStateEnum.ToSelectList();
			}
			else
			{
				model.CustomStaffingActive = true;
				var selected = staffingLevels.Details.FirstOrDefault(x => x.CustomStateDetailId == staffingLevel.State);
				model.UserStateTypes = new SelectList(staffingLevels.GetActiveDetails(), "CustomStateDetailId", "ButtonText", selected);
				ViewBag.UserStateTypes = new SelectList(staffingLevels.GetActiveDetails(), "CustomStateDetailId", "ButtonText", selected);
			}

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.FirstRun = firstRun;
			model.Number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
			model.States = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);

			return View(model);
		}

		#region Partials
		[Authorize(Policy = ResgridResources.Department_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> GetUserStatusTable()
		{
			// The grouping, visibility and sort rules live in IPersonnelStatusBoardService, shared with the home dashboard's
			// personnel.board widget; this partial renders the same board it always did.
			var board = await _personnelStatusBoardService.GetBoardAsync(DepartmentId, UserId);

			var model = new UserStatusTableModel();
			model.Department = board.Department;
			model.LastUserActionlogs = board.LastUserActionlogs;
			model.UserStates = new List<UserState>();
			model.DepartmentGroups = board.DepartmentGroups;
			model.Stations = board.Stations;
			model.UsersGroup = board.UsersGroup;
			model.States = board.States;
			model.StaffingLevels = board.StaffingLevels;
			model.DefaultStatus = board.DefaultStatus;
			model.ExcludedUsers = board.ExcludedUsers;
			model.DepartmentUserStates = board.DepartmentUserStates;
			model.UnGroupedUsers = board.UnGroupedUsers;
			model.UserStatusGroups = board.Groups.Select(g => new UserStatusGroup
			{
				Group = g.Group,
				UserStatuses = g.Entries.Select(e => new UserStatus
				{
					Weight = e.Weight,
					UserInfo = e.UserInfo,
					CurrentStatus = e.CurrentStatus,
					CurrentStaffing = e.CurrentStaffing
				}).ToList()
			}).ToList();

			return PartialView("_UserStatusTablePartial", model);
		}

		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> UserActionsPartial()
		{
			var model = new UserActionsPartialView();
			model.States = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);

			return View("_UserActionsPartial", model);
		}

		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> PersonnelActionButtonsPartial()
		{
			var model = new PersonnelActionButtonsPartialView();
			model.States = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);
			model.StaffingLevels = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);

			return View("_PersonnelActionButtonsPartial", model);
		}
		#endregion Partials

		#region Edit User Profile
		/// <summary>
		/// Whether the profile page shows (and its save takes) the member's email and phone numbers: always on one's own
		/// profile and for department admins, otherwise only with View Personal Info -- the rule the person's page applies.
		/// EditUserProfile.cshtml makes the same test, so what is posted always matches what was shown.
		/// </summary>
		private static bool CanSeeProfileContactDetails(bool isOwnProfile)
		{
			return isOwnProfile || ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || ClaimsAuthorizationHelper.CanViewPII();
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_View)]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> EditUserProfile(string userId)
		{
			// No userId means "my profile" -- links that come back here from a sub-page (Active
			// Sessions, Change Password) have no user to name. Without this the authorization
			// check below is handed a null target and answers 401 for the user's own profile.
			if (string.IsNullOrWhiteSpace(userId))
				userId = UserId;

			var model = new EditProfileModel();
			model.ApiUrl = Config.SystemBehaviorConfig.ResgridApiBaseUrl;
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var departmentMember = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, userId))
				return Unauthorized();

			var groups = new List<DepartmentGroup>();
			var defaultGroup = new DepartmentGroup();
			defaultGroup.Name = "No Group";
			groups.Add(defaultGroup);
			groups.AddRange(await _departmentGroupsService.GetAllGroupsForDepartmentAsync(model.Department.DepartmentId));

			ViewBag.Carriers = model.Carrier.ToSelectList().OrderBy(x => x.Text);
			ViewBag.Countries = new SelectList(Countries.CountryNames);
			ViewBag.TimeZones = new SelectList(TimeZones.Zones, "Key", "Value");
			ViewBag.Languages = new SelectList(SupportedLocales.SupportedLanguagesMap, "Key", "Value");

			model.Groups = new SelectList(groups, "DepartmentGroupId", "Name");
			var group = await _departmentGroupsService.GetGroupForUserAsync(userId, DepartmentId);

			if (group != null)
			{
				model.UserGroup = group.DepartmentGroupId;
				model.IsUserGroupAdmin = group.IsUserGroupAdmin(userId);
			}

			//model.UsersRoles = await _personnelRolesService.GetRolesForUser(userId);
			model.IsDisabled = departmentMember.IsDisabled.HasValue != false && departmentMember.IsDisabled.Value;
			model.IsHidden = departmentMember.IsHidden.HasValue != false && departmentMember.IsHidden.Value;
			model.IsDepartmentAdmin = departmentMember.IsAdmin.HasValue != false && departmentMember.IsAdmin.Value;
			model.CanEnableVoice = await _limitsService.CanDepartmentUseVoiceAsync(DepartmentId);

			if (userId == UserId)
				model.IsOwnProfile = true;

			model.User = _usersService.GetUserById(userId, true);
			model.UserId = userId;
			model.Email = model.User.Email;

			model.Profile = await _userProfileService.GetProfileByUserIdAsync(userId, true);
			var protectionEnforced = await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId);

			if (model.Profile == null)
				model.Profile = new UserProfile();

			// View Personal Info: a group admin editing a member sees their email and phone numbers only with it, as on
			// the person's page. The view leaves the fields out; this keeps the values out of the model too.
			if (!CanSeeProfileContactDetails(model.IsOwnProfile))
			{
				model.Email = null;
				model.Profile.MobileNumber = null;
				model.Profile.HomeNumber = null;
			}

			await HydrateMemberIdentificationNumberAsync(model, userId, protectionEnforced);

			// Security PIN is only shown to the profile's owner (never to admins editing another user).
			model.DepartmentForcesSecurityPin = await _departmentSettingsService.GetForceChatbotSecurityPinAsync(DepartmentId);
			if (model.IsOwnProfile)
			{
				model.SecurityPinEnabled = model.Profile.SecurityPinEnabled;
				model.SecurityPin = await _securityPinService.GetPinAsync(userId);
			}

			if (model.Profile.Image == null)
				model.HasCustomIamge = false;
			else
				model.HasCustomIamge = true;

			// The department-scoped address is authoritative once the member has one (plan 5.1) —
			// an address can differ per department, and only this copy is protected. The legacy
			// shared-Addresses link is read only until the contract migration clears it.
			var memberAddresses = await _memberSensitiveDataService.GetByDepartmentAndUserAsync(DepartmentId, userId);
			if (memberAddresses != null)
				await _protectedReadService.ResolveMemberSensitiveDataForReadAsync(DepartmentId, new[] { memberAddresses },
					Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			// During the expand/relocate window, an unprotected member whose target row has not been
			// stamped may still need the legacy address as a read-only fallback. Never fall back after
			// relocation (a blank target can be an intentional clear), and never bypass ADP for a
			// protected department by rendering the plaintext legacy copy.
			var legacyAddressFallbackAllowed = !protectionEnforced &&
				(memberAddresses == null || !memberAddresses.LegacyProfileRelocatedOn.HasValue);

			// When protection is enforced, this page is showing placeholders for the identification
			// number, the addresses, the emergency contacts and the custom fields, and a step-up can
			// open them.
			model.IsProtectedProfile = protectionEnforced;

			if (memberAddresses != null && !string.IsNullOrWhiteSpace(memberAddresses.HomeAddress1))
			{
				model.PhysicalAddress1 = memberAddresses.HomeAddress1;
				model.PhysicalCity = memberAddresses.HomeCity;
				model.PhysicalCountry = memberAddresses.HomeCountry;
				model.PhysicalPostalCode = memberAddresses.HomePostalCode;
				model.PhysicalState = memberAddresses.HomeState;
			}
			else if (legacyAddressFallbackAllowed && model.Profile != null && model.Profile.HomeAddressId.HasValue)
			{
				var homeAddress = await _addressService.GetAddressByIdAsync(model.Profile.HomeAddressId.Value);
				if (homeAddress != null)
				{
					model.PhysicalAddress1 = homeAddress.Address1;
					model.PhysicalCity = homeAddress.City;
					model.PhysicalCountry = homeAddress.Country;
					model.PhysicalPostalCode = homeAddress.PostalCode;
					model.PhysicalState = homeAddress.State;
				}
			}

			if (memberAddresses != null && !string.IsNullOrWhiteSpace(memberAddresses.MailingAddress1))
			{
				model.MailingAddress1 = memberAddresses.MailingAddress1;
				model.MailingCity = memberAddresses.MailingCity;
				model.MailingCountry = memberAddresses.MailingCountry;
				model.MailingPostalCode = memberAddresses.MailingPostalCode;
				model.MailingState = memberAddresses.MailingState;

				// The department-scoped copies are independent rows, so "same as physical" is a value
				// comparison rather than the legacy shared-address-id check.
				//
				// It can only be computed from values that were actually revealed. Without a grant
				// every protected component reads as the SAME placeholder, so two different
				// addresses compare equal, the checkbox comes back ticked, and a later save copies
				// the physical address over the member's real mailing address — losing a value the
				// editor was never allowed to see. Two placeholders prove nothing about equality.
				bool Revealed(string value) =>
					!string.IsNullOrEmpty(value) && value != ProtectedDataEnvelope.RedactionValue;

				bool SameComponent(string mailing, string home) =>
					string.Equals(mailing ?? string.Empty, home ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
					(Revealed(mailing) || string.IsNullOrEmpty(mailing));

				model.MailingAddressSameAsPhysical =
					Revealed(memberAddresses.MailingAddress1) &&
					string.Equals(memberAddresses.MailingAddress1, memberAddresses.HomeAddress1, StringComparison.OrdinalIgnoreCase) &&
					SameComponent(memberAddresses.MailingCity, memberAddresses.HomeCity) &&
					SameComponent(memberAddresses.MailingState, memberAddresses.HomeState) &&
					SameComponent(memberAddresses.MailingPostalCode, memberAddresses.HomePostalCode) &&
					SameComponent(memberAddresses.MailingCountry, memberAddresses.HomeCountry);
			}
			else if (legacyAddressFallbackAllowed && model.Profile != null && model.Profile.MailingAddressId.HasValue)
			{
				if (model.Profile.HomeAddressId.HasValue &&
					model.Profile.MailingAddressId.Value == model.Profile.HomeAddressId.Value)
				{
					model.MailingAddressSameAsPhysical = true;
				}
				else
				{
					var mailingAddress = await _addressService.GetAddressByIdAsync(model.Profile.MailingAddressId.Value);
					if (mailingAddress != null)
					{
						model.MailingAddress1 = mailingAddress.Address1;
						model.MailingCity = mailingAddress.City;
						model.MailingCountry = mailingAddress.Country;
						model.MailingPostalCode = mailingAddress.PostalCode;
						model.MailingState = mailingAddress.State;
					}
				}
			}

			if (model.Profile != null)
				model.Carrier = (MobileCarriers)model.Profile.MobileCarrier;

			if (!String.IsNullOrEmpty(model.Profile.FirstName) && !String.IsNullOrEmpty(model.Profile.LastName))
			{
				model.FirstName = model.Profile.FirstName;
				model.LastName = model.Profile.LastName;
			}
			else
			{
				//MembershipUser currentUser = Membership.GetUser(model.User.UserName, userIsOnline: true);
				//var pfile = ProfileBase.Create(model.User.UserName, true);

				var userProfile = await _userProfileService.GetProfileByUserIdAsync(userId);

				if (userProfile != null)
				{
					model.FirstName = userProfile.FirstName;
					model.LastName = userProfile.LastName;
				}
				else
				{
					model.FirstName = "";
					model.LastName = "";
				}
			}

			model.EnableSms = model.Profile.SendSms;
			var payment = await _subscriptionsService.GetCurrentPaymentForDepartmentAsync(DepartmentId);

			// Free and restricted plans alike have no texting (IsPlanRestrictedOrFree, as PersonnelController.AddPerson decides it).
			if (payment != null)
				model.IsFreePlan = _subscriptionsService.IsPlanRestrictedOrFree(payment.PlanId);

			if (String.IsNullOrWhiteSpace(model.Profile.Language))
				model.Profile.Language = "en";

			var udfDefinition = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel);
			if (udfDefinition != null)
			{
				bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
				bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);
				var udfFields = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel, isDeptAdmin, isGroupAdmin);
				var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Personnel, userId);
				var visibleFieldIds = udfFields.Select(f => f.UdfFieldId).ToHashSet();
				var filteredValues = (udfValues ?? new List<UdfFieldValue>()).Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinition, udfFields, filteredValues);
			}

			var externalIdentityState = await _externalIdentityLinkService.GetSsoManagementStateAsync(userId);
			var isLegacySsoLinked = departmentMember != null &&
				(!string.IsNullOrWhiteSpace(departmentMember.ExternalSsoId) || departmentMember.SsoLinkedOn.HasValue);
			model.CanManageLocalCredentials = model.IsOwnProfile && !externalIdentityState.IsSsoManaged && !isLegacySsoLinked;
			model.IsSsoManaged = externalIdentityState.IsSsoManaged || isLegacySsoLinked;
			model.IsEmailExternallyManaged = externalIdentityState.IsEmailExternallyManaged || isLegacySsoLinked;
			model.CanResetPassword = !model.IsOwnProfile && userId != model.Department.ManagingUserId &&
				(model.Department.IsUserAnAdmin(UserId) ||
				 (group != null && group.IsUserGroupAdmin(UserId) && !model.Department.IsUserAnAdmin(userId)));
			model.IsSharedAccount = !model.IsOwnProfile && await _departmentsService.IsAccountSharedOutsideDepartmentAsync(DepartmentId, userId);
			model.RequirePasswordResetViaEmail = model.IsSharedAccount ||
				await _departmentSettingsService.GetRequirePasswordResetViaEmailAsync(DepartmentId);

			if (model.IsOwnProfile)
				model.ActiveDataExportRequest = await _gdprDataExportService.GetActiveRequestByUserIdAsync(userId);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> EditUserProfile(EditProfileModel model, IFormCollection form, CancellationToken cancellationToken)
		{
			// Re-derive the target user identity server-side; never trust the model-bound UserId
			// if it was not explicitly provided (e.g. editing own profile via direct navigation).
			if (string.IsNullOrWhiteSpace(model.UserId))
				model.UserId = UserId;

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, model.UserId))
				return Unauthorized();

			// SECURITY: Derive IsOwnProfile server-side — never trust the form-posted value.
			// An attacker could submit IsOwnProfile=true to gain access to the password/username
			// change code paths while targeting another user's profile.
			model.IsOwnProfile = model.UserId == UserId;
			model.Profile ??= new UserProfile();

			// SECURITY: the free-plan rule (no texts) is decided from the department's plan, never the posted hidden field:
			// posting IsFreePlan=false would otherwise switch texting back on for a free department.
			var currentPayment = await _subscriptionsService.GetCurrentPaymentForDepartmentAsync(DepartmentId);
			model.IsFreePlan = currentPayment != null && _subscriptionsService.IsPlanRestrictedOrFree(currentPayment.PlanId);

			// Determine the caller's privilege level server-side for use throughout this action.
			bool callerIsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool callerIsGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);

			model.User = _usersService.GetUserById(model.UserId);
			if (model.User == null)
				return NotFound();

			// Email and phone numbers the caller was not shown (View Personal Info, see the GET) are kept as stored,
			// whatever the form carries: absent fields would otherwise read as an email change and cleared numbers.
			var contactDetailsHidden = !CanSeeProfileContactDetails(model.IsOwnProfile);
			if (contactDetailsHidden)
			{
				var storedContactProfile = await _userProfileService.GetProfileByUserIdAsync(model.UserId, true);

				model.Email = model.User.Email;
				model.Profile.MobileNumber = storedContactProfile?.MobileNumber;
				model.Profile.HomeNumber = storedContactProfile?.HomeNumber;
			}

			// SECURITY: the profile (name, email, phones, notification choices) belongs to the account, not to one department. When other
			// departments use the account too, an administrator here changes only what this department keeps about the member.
			model.IsSharedAccount = !model.IsOwnProfile && await _departmentsService.IsAccountSharedOutsideDepartmentAsync(DepartmentId, model.UserId);
			if (model.IsSharedAccount)
			{
				var storedProfile = await _userProfileService.GetProfileByUserIdAsync(model.UserId, true) ?? new UserProfile { UserId = model.UserId };
				storedProfile.IdentificationNumber = model.Profile.IdentificationNumber; // department-scoped, see SaveMemberSensitiveProfileAsync

				model.Profile = storedProfile;
				model.Email = model.User.Email;
				model.FirstName = storedProfile.FirstName;
				model.LastName = storedProfile.LastName;
				model.Carrier = (MobileCarriers)storedProfile.MobileCarrier;

				foreach (var key in ModelState.Keys.Where(k => k.StartsWith("Profile.", StringComparison.OrdinalIgnoreCase) ||
					k is "Email" or "FirstName" or "LastName" or "Carrier").ToList())
					ModelState.Remove(key);
			}

			var targetDepartmentMember = await _departmentsService.GetDepartmentMemberAsync(model.UserId, DepartmentId);
			var targetExternalIdentityState = await _externalIdentityLinkService.GetSsoManagementStateAsync(model.UserId, cancellationToken);
			var isLegacySsoLinkedOnPost = targetDepartmentMember != null &&
				(!string.IsNullOrWhiteSpace(targetDepartmentMember.ExternalSsoId) || targetDepartmentMember.SsoLinkedOn.HasValue);
			model.CanManageLocalCredentials = model.IsOwnProfile && !targetExternalIdentityState.IsSsoManaged && !isLegacySsoLinkedOnPost;
			model.IsSsoManaged = targetExternalIdentityState.IsSsoManaged || isLegacySsoLinkedOnPost;
			model.IsEmailExternallyManaged = targetExternalIdentityState.IsEmailExternallyManaged || isLegacySsoLinkedOnPost;
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var targetGroupForPasswordReset = await _departmentGroupsService.GetGroupForUserAsync(model.UserId, DepartmentId);
			model.CanResetPassword = !model.IsOwnProfile && model.UserId != model.Department?.ManagingUserId &&
				(model.Department?.IsUserAnAdmin(UserId) == true ||
				 (targetGroupForPasswordReset != null && targetGroupForPasswordReset.IsUserGroupAdmin(UserId) &&
				  model.Department?.IsUserAnAdmin(model.UserId) != true));
			model.RequirePasswordResetViaEmail = model.IsSharedAccount ||
				await _departmentSettingsService.GetRequirePasswordResetViaEmailAsync(DepartmentId);
			var emailChanged = !model.IsSharedAccount && !string.Equals(model.User.Email, model.Email, StringComparison.OrdinalIgnoreCase);
			//model.PushUris = await _pushUriService.GetPushUrisByUserId(model.UserId);
			model.CanEnableVoice = await _limitsService.CanDepartmentUseVoiceAsync(DepartmentId);

			var groups = new List<DepartmentGroup>();
			var defaultGroup = new DepartmentGroup();
			defaultGroup.Name = "No Group";
			groups.Add(defaultGroup);
			groups.AddRange(await _departmentGroupsService.GetAllGroupsForDepartmentAsync(model.Department.DepartmentId));
			model.Groups = new SelectList(groups, "DepartmentGroupId", "Name");

			ViewBag.Carriers = model.Carrier.ToSelectList();
			ViewBag.Countries = new SelectList(Countries.CountryNames);
			ViewBag.TimeZones = new SelectList(TimeZones.Zones, "Key", "Value");
			ViewBag.Languages = new SelectList(SupportedLocales.SupportedLanguagesMap, "Key", "Value");

			// A stored number the caller cannot see is not theirs to correct, so it is not re-validated either.
			var contactDetailsKept = contactDetailsHidden || model.IsSharedAccount;
			if (!contactDetailsKept && !String.IsNullOrEmpty(model.Profile.MobileNumber))
			{
				if (model.Carrier == MobileCarriers.None)
					ModelState.AddModelError("Carrier", "If you entered a mobile phone, you need to select your mobile carrier. If you carrier is not listed select one and contact us to have your carrier added.");
				else
				{
					if (model.Carrier == MobileCarriers.VirginMobileUk && !model.Profile.MobileNumber.StartsWith("0"))
						ModelState.AddModelError("Profile.MobileNumber", "Virgin Mobile Uk requires your phone number to start with 0.");

					if (model.Carrier == MobileCarriers.O2 && !model.Profile.MobileNumber.StartsWith("44"))
						ModelState.AddModelError("Profile.MobileNumber", "O2 requires your phone number to start with 44.");

					if (model.Carrier == MobileCarriers.Orange && !model.Profile.MobileNumber.StartsWith("0"))
						ModelState.AddModelError("Profile.MobileNumber", "Orange requires your phone number to start with 0.");

					if (model.Carrier == MobileCarriers.TMobileUk && !model.Profile.MobileNumber.StartsWith("0"))
						ModelState.AddModelError("Profile.MobileNumber", "T-Mobile Uk requires your phone number to start with 0.");

					if (model.Carrier == MobileCarriers.Vodafone && !model.Profile.MobileNumber.StartsWith("0"))
						ModelState.AddModelError("Profile.MobileNumber", "Vodafone requires your phone number to start with 0.");
				}
			}

			if (!model.IsSharedAccount && (model.Profile.SendSms || model.Profile.SendMessageSms || model.Profile.SendMessageSms) && String.IsNullOrEmpty(model.Profile.MobileNumber))
			{
				ModelState.AddModelError("Profile.MobileNumber", "You have selected you want SMS/Text notifications but have not supplied a mobile number.");
			}

			// Validate phone numbers to a sendable E.164 form (Twilio rejects non-E.164 'To' numbers). Use the user's
			// country as the region hint so a national-format number (e.g. "082446...") can be recognized & normalized.
			var phoneRegion = PhoneRegionHelper.ToIso(model.PhysicalCountry) ?? PhoneRegionHelper.ToIso(model.MailingCountry);
			PhoneNumberResult mobileResult = null;
			PhoneNumberResult homeResult = null;

			if (!contactDetailsKept && !String.IsNullOrWhiteSpace(model.Profile.MobileNumber))
			{
				mobileResult = _phoneNumberProcesser.Process(model.Profile.MobileNumber, phoneRegion);
				if (mobileResult == null || !mobileResult.IsValid)
					ModelState.AddModelError("Profile.MobileNumber", "This mobile number doesn't look valid for sending texts. Enter it in full international format, starting with your country code (for example +27 82 446 1783).");
			}

			if (!contactDetailsKept && !String.IsNullOrWhiteSpace(model.Profile.HomeNumber))
			{
				homeResult = _phoneNumberProcesser.Process(model.Profile.HomeNumber, phoneRegion);
				if (homeResult == null || !homeResult.IsValid)
					ModelState.AddModelError("Profile.HomeNumber", "This home/phone number doesn't look valid for calls. Enter it in full international format, starting with your country code.");
			}

			// They specified a street address for physical
			if (!String.IsNullOrWhiteSpace(model.PhysicalAddress1))
			{
				if (String.IsNullOrEmpty(model.PhysicalCity))
					ModelState.AddModelError("City", string.Format("The Physical City field is required"));

				if (String.IsNullOrEmpty(model.PhysicalCountry))
					ModelState.AddModelError("Country", string.Format("The Physical Country field is required"));

				if (String.IsNullOrEmpty(model.PhysicalPostalCode))
					ModelState.AddModelError("PostalCode", string.Format("The Physical Postal Code field is required"));

				if (String.IsNullOrEmpty(model.PhysicalState))
					ModelState.AddModelError("State", string.Format("The Physical State/Provence field is required"));
			}

			if (!String.IsNullOrWhiteSpace(model.MailingAddress1) && !model.MailingAddressSameAsPhysical)
			{
				if (String.IsNullOrEmpty(model.MailingCity))
					ModelState.AddModelError("City", string.Format("The Mailing City field is required"));

				if (String.IsNullOrEmpty(model.MailingCountry))
					ModelState.AddModelError("Country", string.Format("The Mailing Country field is required"));

				if (String.IsNullOrEmpty(model.MailingPostalCode))
					ModelState.AddModelError("PostalCode", string.Format("The Mailing Postal Code field is required"));

				if (String.IsNullOrEmpty(model.MailingState))
					ModelState.AddModelError("State", string.Format("The Mailing State/Provence field is required"));
			}

			if (emailChanged)
			{
				if (model.IsEmailExternallyManaged)
				{
					ModelState.AddModelError("Email", "This email address is managed by the linked SSO provider and cannot be changed in Resgrid.");
				}
				// SECURITY: Email changes are high-privilege — only the account owner or a department
				// admin may change an email address.  A group admin must NOT be able to change a
				// member's email because that enables account-takeover via the password-reset flow.
				else if (!model.IsOwnProfile && !callerIsDepartmentAdmin)
				{
					ModelState.AddModelError("Email", "You do not have permission to change this user's email address.");
				}
				else if (!StringHelpers.IsPlainEmailAddress(model.Email))
				{
					ModelState.AddModelError("Email", _editProfileLocalizer["InvalidEmailAddress"]);
				}
				else
				{
					var currentEmail = _usersService.GetUserByEmail(model.Email);

					if (currentEmail != null && currentEmail.Id != model.User.UserId.ToString())
						ModelState.AddModelError("Email", "Email Address Already in Use. Please use another one.");
				}
			}

			if (!model.IsSharedAccount && model.Profile.VoiceForCall)
			{
				if (model.Profile.VoiceCallHome && String.IsNullOrWhiteSpace(model.Profile.HomeNumber))
					ModelState.AddModelError("VoiceForCall", "You selected to Enable Telephone alerting for your home phone number but have not supplied a home phone number. Please supply one.");

				if (model.Profile.VoiceCallMobile && String.IsNullOrWhiteSpace(model.Profile.MobileNumber))
					ModelState.AddModelError("VoiceForCall", "You selected to Enable Telephone alerting for your mobile phone number but have not supplied a mobile phone number. Please supply one.");

				if (!model.Profile.VoiceCallHome && !model.Profile.VoiceCallMobile)
					ModelState.AddModelError("VoiceForCall", "You selected to Enable Telephone alerting, but you didn't select a number to call you at. Please select either/both home phone or mobile phone.");
			}

			if (model.IsOwnProfile)
			{
				if (!String.IsNullOrWhiteSpace(model.SecurityPin))
				{
					// Normalize once so validation sees the same value that gets encrypted on save.
					model.SecurityPin = model.SecurityPin.Trim();

					if (!SecurityPinUtility.IsValidFormat(model.SecurityPin))
						ModelState.AddModelError("SecurityPin", "The security PIN must be exactly 4 digits.");
					else if (SecurityPinUtility.IsWeak(model.SecurityPin))
						ModelState.AddModelError("SecurityPin", "That security PIN is too easy to guess. Avoid repeated digits (like 0000) and sequences (like 1234 or 4321).");
				}
			}

			// Disabled members do not count against the plan's personnel limit, so enabling one takes a seat. Checked
			// before anything is saved, with fresh counts (the cached limits live 14 days). Only a department admin's
			// change to the flag is applied (see the member save below), so only that is checked.
			// The managing user's flags are never changed here (see the member save), so an old "disabled" on them is not enabled either.
			var targetIsManagingUser = model.UserId == model.Department.ManagingUserId;
			if (callerIsDepartmentAdmin && !targetIsManagingUser && !model.IsDisabled && targetDepartmentMember is { IsDisabled: true, IsDeleted: false } &&
				!await _limitsService.CanDepartmentAddNewUserAsync(DepartmentId, true))
			{
				ModelState.AddModelError(nameof(model.IsDisabled), _editProfileLocalizer["EnableUserPersonnelLimitReached"]);
			}

			// An email change is counted against the department's daily cap (AbuseProtectionConfig) only when it would be made:
			// checked last, so a form refused for another reason does not spend it. Pointing member accounts at outside addresses
			// one after another is how a department turned its messages into a mail relay.
			if (ModelState.IsValid && emailChanged && !model.IsEmailExternallyManaged && (model.IsOwnProfile || callerIsDepartmentAdmin) &&
				!await _departmentAbuseLimiter.TryAcquireEmailChangeAsync(DepartmentId, cancellationToken))
			{
				ModelState.AddModelError("Email", _editProfileLocalizer["EmailChangeLimitReached"]);
			}

			if (ModelState.IsValid)
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.ProfileUpdated;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";

				var savedProfile = await _userProfileService.GetProfileByUserIdAsync(model.UserId, true);

				if (savedProfile == null)
					savedProfile = new UserProfile();

				auditEvent.Before = savedProfile.CloneJsonToString();

				savedProfile.UserId = model.UserId;
				savedProfile.MobileCarrier = (int)model.Carrier;
				savedProfile.FirstName = model.FirstName;
				savedProfile.LastName = model.LastName;
				savedProfile.MobileNumber = (mobileResult != null && mobileResult.IsValid && !string.IsNullOrWhiteSpace(mobileResult.InternationalNumber))
					? mobileResult.InternationalNumber
					: model.Profile.MobileNumber;
				savedProfile.SendEmail = model.Profile.SendEmail;
				savedProfile.SendPush = model.Profile.SendPush;
				savedProfile.SendSms = model.Profile.SendSms;
				savedProfile.SendMessageEmail = model.Profile.SendMessageEmail;
				savedProfile.SendMessagePush = model.Profile.SendMessagePush;
				savedProfile.SendMessageSms = model.Profile.SendMessageSms;
				savedProfile.SendNotificationEmail = model.Profile.SendNotificationEmail;
				savedProfile.SendNotificationPush = model.Profile.SendNotificationPush;
				savedProfile.SendNotificationSms = model.Profile.SendNotificationSms;
				var newsletterChoiceChanged = savedProfile.DoNotRecieveNewsletters != model.Profile.DoNotRecieveNewsletters;
				savedProfile.DoNotRecieveNewsletters = model.Profile.DoNotRecieveNewsletters;
				savedProfile.HomeNumber = (homeResult != null && homeResult.IsValid && !string.IsNullOrWhiteSpace(homeResult.InternationalNumber))
					? homeResult.InternationalNumber
					: model.Profile.HomeNumber;
				// Identification number and addresses are department-scoped. The legacy profile
				// fields remain read-only migration sources throughout the expand/relocate window.
				await SaveMemberSensitiveProfileAsync(model, savedProfile, cancellationToken);
				savedProfile.TimeZone = model.Profile.TimeZone;
				if (String.IsNullOrWhiteSpace(model.Profile.Language) || SupportedLocales.SupportedLanguagesMap.ContainsKey(model.Profile.Language))
					savedProfile.Language = model.Profile.Language;

				// Security PIN: only the profile owner can manage it. A blank input keeps the current
				// PIN; enabling the option with no PIN on file generates a random one.
				if (model.IsOwnProfile)
				{
					savedProfile.SecurityPinEnabled = model.SecurityPinEnabled;

					if (!String.IsNullOrWhiteSpace(model.SecurityPin))
						savedProfile.SecurityPin = _encryptionService.Encrypt(model.SecurityPin.Trim());
					else if (model.SecurityPinEnabled && String.IsNullOrWhiteSpace(savedProfile.SecurityPin))
						savedProfile.SecurityPin = _encryptionService.Encrypt(SecurityPinUtility.Generate());
				}

				if (model.CanEnableVoice)
				{
					savedProfile.VoiceForCall = model.Profile.VoiceForCall;

					if (savedProfile.VoiceForCall)
					{
						savedProfile.VoiceCallHome = model.Profile.VoiceCallHome;
						savedProfile.VoiceCallMobile = model.Profile.VoiceCallMobile;
					}
					else
					{
						savedProfile.VoiceCallHome = false;
						savedProfile.VoiceCallMobile = false;
					}
				}
				else
				{
					savedProfile.VoiceForCall = false;
					savedProfile.VoiceCallHome = false;
					savedProfile.VoiceCallMobile = false;
				}

				if (callerIsDepartmentAdmin)
				{
					var currentGroup = await _departmentGroupsService.GetGroupForUserAsync(model.UserId, DepartmentId);
					if (model.UserGroup != 0 && (currentGroup == null || currentGroup.DepartmentGroupId != model.UserGroup))
						await _departmentGroupsService.MoveUserIntoGroupAsync(model.UserId, model.UserGroup, model.IsUserGroupAdmin, DepartmentId, cancellationToken);
					else if (currentGroup != null && currentGroup.DepartmentGroupId == model.UserGroup)
					{
						var member = await _departmentGroupsService.GetGroupMemberForUserAsync(model.UserId, DepartmentId);

						if (member != null)
						{
							member.IsAdmin = model.IsUserGroupAdmin;
							await _departmentGroupsService.SaveGroupMember(member, cancellationToken);
						}
					}
					else if (model.UserGroup <= 0)
						await _departmentGroupsService.DeleteUserFromGroupsAsync(model.UserId, DepartmentId, cancellationToken);
				}

				// Roles are applied only for a caller the page offers the roles field to (the GET view's own test): a department
				// admin, or an admin of the member's group, read before any group move above. A member posting "roles" for
				// their own profile would otherwise hand themselves every role-based permission.
				var callerCanManageRoles = callerIsDepartmentAdmin ||
					(targetGroupForPasswordReset != null && ClaimsAuthorizationHelper.IsUserGroupAdmin(targetGroupForPasswordReset.DepartmentGroupId));

				if (callerCanManageRoles && form.ContainsKey("roles"))
				{
					var roles = form["roles"].ToString().Split(char.Parse(","));

					if (roles.Any())
					{
						try { await _personnelRolesService.SetRolesForUserAsync(DepartmentId, model.UserId, roles, cancellationToken, UserId); }
						catch (InvalidOperationException ex) when (ex.Message == "certifications_role_requirements_unmet")
						{
							// Phase D4 Enforce: the profile saved; the roles the member is not certified for were not applied.
							TempData["RoleMembersWarning"] = "One or more roles were not assigned: the member does not hold the certifications those roles require.";
						}
					}
				}

				// Addresses are NOT written back to the shared Addresses table or relinked on the
				// profile. SaveMemberSensitiveProfileAsync above is the only writer now (plan 5.1): the
				// department-scoped copy is the one that can be encrypted, and keeping a second
				// plaintext copy in sync would recreate exactly the leak this move exists to close.
				// The legacy link is left as it stands for members relocation has not reached yet;
				// the contract migration clears it.

				if (model.IsFreePlan)
				{
					savedProfile.SendSms = false;
					savedProfile.SendMessageSms = false;
					savedProfile.SendNotificationSms = false;
				}

				// A shared account's own profile stays as its owner left it, including what this department's plan would switch off.
				if (!model.IsSharedAccount)
				{
					savedProfile.LastUpdated = DateTime.UtcNow;
					await _userProfileService.SaveProfileAsync(DepartmentId, savedProfile, cancellationToken);
				}

				auditEvent.After = model.IsSharedAccount ? auditEvent.Before : savedProfile.CloneJsonToString();
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				var depMember = await _departmentsService.GetDepartmentMemberAsync(model.UserId, DepartmentId);
				if (depMember != null)
				{
					// SECURITY: Only department admins may change administrative flags on a member.
					// Group admins can edit profile data but must not be able to promote/demote
					// department admins, disable users, or hide them from the roster.
					// The managing user's flags are not offered on the page and stay as they are: a post without them would otherwise
					// demote the owner, and another administrator could disable them.
					if (callerIsDepartmentAdmin && !targetIsManagingUser)
					{
						// Users Department Admin status changes, invalid the department object in cache.
						if (model.IsDepartmentAdmin != depMember.IsAdmin)
							_departmentsService.InvalidateDepartmentInCache(depMember.DepartmentId);

						depMember.IsAdmin = model.IsDepartmentAdmin;
						depMember.IsDisabled = model.IsDisabled;
						depMember.IsHidden = model.IsHidden;
					}

					await _departmentsService.SaveDepartmentMemberAsync(depMember, cancellationToken);
				}

				// After the member save, so an admin promoted in this same post is already treated as one.
				if (newsletterChoiceChanged)
					await _emailMarketingService.SyncNewsletterPreferenceAsync(model.UserId, savedProfile.DoNotRecieveNewsletters, cancellationToken);

				// Save UDF field values for personnel.
				// Detect whether the UDF section was included in this POST via the hidden "_exists" sentinel
				// keys emitted by UdfRenderingService (one per rendered field). Using the sentinel rather
				// than value-keys alone ensures we still call SaveFieldValuesForEntityAsync even when every
				// visible field was cleared to an empty string (so the service can delete existing values).
				bool udfSectionWasPosted = form.Keys.Any(k => k.StartsWith("udf_") && k.EndsWith("_exists"));

				if (udfSectionWasPosted)
				{
					var udfValues = form.Keys
						.Where(k => k.StartsWith("udf_") && !k.EndsWith("_exists"))
						.Select(k => new UdfFieldValue
						{
							UdfFieldId = k.Substring(4),
							Value = form[k]
						}).ToList();

					bool isDeptAdmin = callerIsDepartmentAdmin;
					bool isGroupAdmin = callerIsGroupAdmin;
					var udfValidationErrors = await _userDefinedFieldsService.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Personnel, model.UserId, udfValues, UserId, isDeptAdmin, isGroupAdmin, cancellationToken);

					if (udfValidationErrors != null && udfValidationErrors.Count > 0)
					{
						foreach (var kvp in udfValidationErrors)
						{
							foreach (var errorMessage in kvp.Value)
								ModelState.AddModelError(kvp.Key, errorMessage);
						}
					}
				}

				// Re-displays the form with the late-validation errors already in ModelState.
				async Task<IActionResult> RedisplayWithLateErrorsAsync()
				{
					var udfDefinitionOnUdfError = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel);
					if (udfDefinitionOnUdfError != null)
					{
						bool isDeptAdminOnUdfError = callerIsDepartmentAdmin;
						bool isGroupAdminOnUdfError = callerIsGroupAdmin;
						var udfFieldsOnUdfError = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel, isDeptAdminOnUdfError, isGroupAdminOnUdfError);
						var udfValuesOnUdfError = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Personnel, model.UserId);
						var visibleFieldIdsOnUdfError = udfFieldsOnUdfError.Select(f => f.UdfFieldId).ToHashSet();
						var filteredValuesOnUdfError = (udfValuesOnUdfError ?? new List<UdfFieldValue>()).Where(v => visibleFieldIdsOnUdfError.Contains(v.UdfFieldId)).ToList();
						model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinitionOnUdfError, udfFieldsOnUdfError, filteredValuesOnUdfError);
					}

					return View(model);
				}

				// The email change must not run until every late validation has passed: it revokes all
				// sessions and cannot be undone by returning the form with errors.
				if (!ModelState.IsValid)
					return await RedisplayWithLateErrorsAsync();

				var signedOutByEmailChange = false;
				// Email is a login/recovery identifier. Persist it through UserManager and revoke every
				// credential immediately; SSO-managed email was rejected before entering this block.
				if (emailChanged && !model.IsEmailExternallyManaged && (model.IsOwnProfile || callerIsDepartmentAdmin))
				{
					var identityUser = await _userManager.FindByIdAsync(model.User.Id);
					if (identityUser != null)
					{
						// Before the address changes, so the old "verified" state and any code sent to the old address never count for the
						// new one, not even while the change is being made.
						await _userProfileService.ResetEmailVerificationAsync(DepartmentId, model.UserId, cancellationToken);

						var now = DateTime.UtcNow;
						identityUser.AuthenticationGeneration++;
						identityUser.CredentialsValidAfterUtc = now;
						identityUser.AuthenticationStateChangedOn = now;
						var changeEmailResult = await _userManager.SetEmailAsync(identityUser, model.Email);
						if (changeEmailResult.Succeeded)
						{
							// Nothing is sent to the new address until its owner verifies it, whoever made the change. The profile
							// was saved above with the old address, so its own contact-change check never saw this one.
							// Again after the change: a verification that finished in between was for the old address.
							await _userProfileService.ResetEmailVerificationAsync(DepartmentId, model.UserId, cancellationToken);

							await _userSessionService.RevokeAllAfterCredentialChangeAsync(UserId, model.UserId,
								UserSessionRevocationReason.EmailChanged, now, cancellationToken);
							await _systemAuditsService.SaveSystemAuditAsync(new SystemAudit
							{
								System = (int)SystemAuditSystems.Website,
								Type = (int)SystemAuditTypes.EmailChanged,
								UserId = UserId,
								TargetUserId = model.UserId,
								Successful = true,
								IpAddress = IpAddressHelper.GetRequestIP(Request, true),
								ServerName = Environment.MachineName,
								CorrelationId = HttpContext.TraceIdentifier,
								Data = "Account email changed; all sessions and tokens revoked.",
								LoggedOn = now
							}, cancellationToken);
							signedOutByEmailChange = model.IsOwnProfile;
						}
						else
						{
							foreach (var error in changeEmailResult.Errors)
								ModelState.AddModelError("Email", error.Description);
						}
					}
				}

				if (!ModelState.IsValid)
					return await RedisplayWithLateErrorsAsync();


				_userProfileService.ClearUserProfileFromCache(model.UserId);
				_userProfileService.ClearAllUserProfilesFromCache(model.Department.DepartmentId);
				_departmentsService.InvalidateDepartmentUsersInCache(model.Department.DepartmentId);
				_departmentsService.InvalidatePersonnelNamesInCache(DepartmentId);
				_departmentsService.InvalidateDepartmentMembers();
				_usersService.ClearCacheForDepartment(DepartmentId);

				// The language of the person saving their own profile, never of an administrator editing someone else's.
				if (model.IsOwnProfile && !String.IsNullOrWhiteSpace(savedProfile.Language) && SupportedLocales.SupportedLanguagesMap.ContainsKey(savedProfile.Language))
				{
					Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName, CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(savedProfile.Language)), new CookieOptions { Expires = DateTime.UtcNow.AddYears(1) });
					// This guy I think is causing issues with like DateTime rendering mm/dd/yy vs dd/mm/yy, so need to look into that more. -SJ
					//Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(savedProfile.Language);
					Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(savedProfile.Language);
				}

				if (signedOutByEmailChange)
				{
					await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
					return RedirectToAction("LogOn", "Account", new { area = "", reason = "email-changed" });
				}

				return RedirectToAction("Index", "Personnel", new { area = "User" });
			}

			// If we got this far, something failed, redisplay form
			// Repopulate fields that are not round-tripped via the form
			var udfDefinitionOnFailure = await _userDefinedFieldsService.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel);
			if (udfDefinitionOnFailure != null)
			{
				bool isDeptAdminOnFailure = callerIsDepartmentAdmin;
				bool isGroupAdminOnFailure = callerIsGroupAdmin;
				var udfFieldsOnFailure = await _userDefinedFieldsService.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Personnel, isDeptAdminOnFailure, isGroupAdminOnFailure);
				var udfValuesOnFailure = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Personnel, model.UserId);
				var visibleFieldIdsOnFailure = udfFieldsOnFailure.Select(f => f.UdfFieldId).ToHashSet();
				var filteredValuesOnFailure = (udfValuesOnFailure ?? new List<UdfFieldValue>()).Where(v => visibleFieldIdsOnFailure.Contains(v.UdfFieldId)).ToList();
				model.UdfFormHtml = _udfRenderingService.GenerateHtmlFormFields(udfDefinitionOnFailure, udfFieldsOnFailure, filteredValuesOnFailure);
			}

			return View(model);
		}
		#endregion Edit User Profile


		#region User Actions
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetCustomAction(int actionType, string note)
		{
			if (!String.IsNullOrWhiteSpace(note))
				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId, actionType, null, note);
			else
				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId, actionType);

			return new StatusCodeResult((int)HttpStatusCode.NoContent);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetCustomUserAction(string userId, int actionType)
		{
			var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

			if (member == null || member.IsDeleted)
				return Unauthorized();

			if (userId != UserId && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			await _actionLogsService.SetUserActionAsync(userId, DepartmentId, actionType);

			return new StatusCodeResult((int)HttpStatusCode.OK);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetCustomStaffing(string userId, int staffingLevel)
		{
			var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

			if (member == null || member.IsDeleted)
				return Unauthorized();

			if (userId != UserId && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			await _userStateService.CreateUserState(userId, DepartmentId, staffingLevel);

			return new StatusCodeResult((int)HttpStatusCode.NoContent);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> ResetAllToStandingBy()
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			var departmentId = DepartmentId;
			// The department's own Available status when it has one (StatusTargetResolver), else the built-in Standing By.
			await _actionLogsService.SetActionForEntireDepartmentAsync(departmentId,
				await _customStateService.ResolvePersonnelStatusAsync(departmentId, ActionBaseTypes.Available) ?? (int)ActionTypes.StandingBy, String.Empty);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> ResetGroupToStandingBy(int groupId)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && !ClaimsAuthorizationHelper.IsUserGroupAdmin(groupId))
				return Unauthorized();

			var group = await _departmentGroupsService.GetGroupByIdAsync(groupId);

			if (group == null || group.DepartmentId != DepartmentId)
				return Unauthorized();

			await _actionLogsService.SetActionForDepartmentGroupAsync(groupId,
				await _customStateService.ResolvePersonnelStatusAsync(DepartmentId, ActionBaseTypes.Available) ?? (int)ActionTypes.StandingBy, String.Empty);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetUserState(DashboardModel model)
		{
			int state = 0;
			if (model.CustomStaffingActive)
				state = model.UserState;
			else
				state = (int)model.UserStateEnum;

			if (String.IsNullOrWhiteSpace(model.StateNote))
				await _userStateService.CreateUserState(UserId, DepartmentId, state);
			else
				await _userStateService.CreateUserState(UserId, DepartmentId, state, model.StateNote);

			return RedirectToAction("Dashboard");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> UserRespondingToStation(int stationId)
		{
			if (stationId > 0)
			{
				// Only a station group of this department is recorded as the destination, typed so it can never be read as a
				// call. A named station that doesn't resolve is refused rather than saved without one, which would let call
				// attribution link the status to a call the member never picked.
				var station = await _departmentGroupsService.GetGroupByIdAsync(stationId);

				if (station == null || station.DepartmentId != DepartmentId || station.Type != (int)DepartmentGroupTypes.Station)
					return Unauthorized();

				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId,
					await _customStateService.ResolvePersonnelStatusAsync(DepartmentId, ActionBaseTypes.Responding, DestinationEntityTypes.Station) ?? (int)ActionTypes.RespondingToStation, null,
											 station.DepartmentGroupId, (int)DestinationEntityTypes.Station);
			}
			else
				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId,
					await _customStateService.ResolvePersonnelStatusAsync(DepartmentId, ActionBaseTypes.Responding, DestinationEntityTypes.Station) ?? (int)ActionTypes.RespondingToStation, null);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> UserRespondingToCall(int callId)
		{
			if (callId > 0)
			{
				// Only a call of this department is recorded as the destination. A named call that doesn't resolve is refused
				// rather than saved without one, which would let call attribution link the status to a different call.
				var call = await _callsService.GetCallByIdAsync(callId);

				if (call == null || call.DepartmentId != DepartmentId)
					return Unauthorized();

				// Group-scoped dispatch (off by default): responding to a call outside your area is refused like any other bad call id.
				if (!await _dispatchScopeService.CanUserAccessCallAsync(DepartmentId, UserId, call))
					return Unauthorized();

				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId,
					await _customStateService.ResolvePersonnelStatusAsync(DepartmentId, ActionBaseTypes.Responding, DestinationEntityTypes.Call) ?? (int)ActionTypes.RespondingToScene, null,
											 call.CallId, (int)DestinationEntityTypes.Call);
			}
			else
				await _actionLogsService.SetUserActionAsync(UserId, DepartmentId,
					await _customStateService.ResolvePersonnelStatusAsync(DepartmentId, ActionBaseTypes.Responding, DestinationEntityTypes.Call) ?? (int)ActionTypes.RespondingToScene, null);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetStateForUser(string userId, UserStateTypes stateType)
		{
			// Members of this department only, and someone else's staffing only for the admins the status table offers the
			// menu to: a department admin, or an admin of that member's group.
			var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

			if (member == null || member.IsDeleted)
				return Unauthorized();

			if (userId != UserId && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
			{
				var targetGroup = await _departmentGroupsService.GetGroupForUserAsync(userId, DepartmentId);

				if (targetGroup == null || !ClaimsAuthorizationHelper.IsUserGroupAdmin(targetGroup.DepartmentGroupId))
					return Unauthorized();
			}

			await _userStateService.CreateUserState(userId, DepartmentId, (int)stateType);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> SetActionForUser(string userId, int actionType)
		{
			// Same rule as SetCustomUserAction: members of this department only, and only an admin sets someone else's status.
			var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

			if (member == null || member.IsDeleted)
				return Unauthorized();

			if (userId != UserId && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			await _actionLogsService.SetUserActionAsync(userId, DepartmentId, actionType);

			return RedirectToAction("Dashboard", "Home", new { area = "User" });
		}
		#endregion User Actions

		#region Contact Verification (AJAX)
		[HttpPost]
		[Authorize(Policy = ResgridResources.Department_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SendContactVerificationCode([FromBody] SendContactVerificationCodeRequest request, CancellationToken cancellationToken)
		{
			if (request == null || !Enum.IsDefined(typeof(ContactVerificationType), request.Type))
				return BadRequest();

			ContactVerificationSendStatus sendStatus;
			string departmentNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);

			switch (request.Type)
			{
				case ContactVerificationType.Email:
					sendStatus = await _contactVerificationService.SendEmailVerificationCodeAsync(UserId, DepartmentId, cancellationToken);
					break;
				case ContactVerificationType.MobileNumber:
					sendStatus = await _contactVerificationService.SendMobileVerificationCodeAsync(UserId, DepartmentId, departmentNumber, cancellationToken);
					break;
				case ContactVerificationType.HomeNumber:
					sendStatus = await _contactVerificationService.SendHomeVerificationCodeAsync(UserId, DepartmentId, departmentNumber, cancellationToken);
					break;
				default:
					return BadRequest();
			}

			return Json(new
			{
				success = sendStatus == ContactVerificationSendStatus.Sent,
				errorCode = sendStatus == ContactVerificationSendStatus.Sent ? null : sendStatus.ToString()
			});
		}

		[HttpPost]
		[Authorize(Policy = ResgridResources.Department_View)]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ConfirmContactVerificationCode([FromBody] ConfirmContactVerificationCodeRequest request, CancellationToken cancellationToken)
		{
			if (request == null || string.IsNullOrWhiteSpace(request.Code))
				return BadRequest();

			// Use the X-Forwarded-For aware helper so the audit log records the real client IP
			// rather than the reverse-proxy / load-balancer address.
			string ipAddress = IpAddressHelper.GetRequestIP(Request, true);
			bool confirmed = await _contactVerificationService.ConfirmVerificationCodeAsync(UserId, DepartmentId, request.Type, request.Code, ipAddress, cancellationToken);

			return Json(new { success = confirmed });
		}

		/// <summary>
		/// AJAX: validates a phone number the user is entering on the profile page and returns its canonical E.164
		/// form. Read-only (no state change), so it intentionally skips antiforgery. The profile form calls this on
		/// blur to warn about — and offer a one-click fix for — numbers Twilio would reject.
		/// </summary>
		[HttpPost]
		[Authorize(Policy = ResgridResources.Department_View)]
		public IActionResult ValidatePhoneNumber([FromBody] ValidatePhoneNumberRequest request)
		{
			if (request == null || string.IsNullOrWhiteSpace(request.Number))
				return Json(new { isValid = false, formatted = (string)null, message = "Please enter a phone number." });

			var iso = PhoneRegionHelper.ToIso(request.Country);
			var result = _phoneNumberProcesser.Process(request.Number, iso);

			if (result != null && result.IsValid && !string.IsNullOrWhiteSpace(result.InternationalNumber))
				return Json(new { isValid = true, formatted = result.InternationalNumber, message = (string)null });

			return Json(new
			{
				isValid = false,
				formatted = (result != null && !string.IsNullOrWhiteSpace(result.InternationalNumber)) ? result.InternationalNumber : null,
				message = "This number doesn't look valid for sending. Enter it in full international format, starting with your country code (for example +27 82 446 1783)."
			});
		}

		public sealed class ValidatePhoneNumberRequest
		{
			public string Number { get; set; }
			public string Country { get; set; }
		}
		#endregion Contact Verification (AJAX)

		#region GDPR Data Export

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> RequestMyData(CancellationToken cancellationToken)
		{
			var existing = await _gdprDataExportService.GetActiveRequestByUserIdAsync(UserId);
			if (existing != null)
			{
				TempData["GdprError"] = "You already have a pending or in-progress data export request. Please wait for it to complete.";
				return RedirectToAction("EditUserProfile", new { userId = UserId });
			}

			await _gdprDataExportService.CreateExportRequestAsync(UserId, DepartmentId, cancellationToken);

			var user = _usersService.GetUserById(UserId);
			await _systemAuditsService.SaveSystemAuditAsync(new SystemAudit
			{
				System = (int)SystemAuditSystems.Website,
				Type = (int)SystemAuditTypes.GdprDataExportRequested,
				DepartmentId = DepartmentId,
				UserId = UserId,
				Username = user?.UserName,
				Successful = true,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				Data = $"GDPR data export requested. {Request.Headers["User-Agent"]}"
			}, cancellationToken);

			TempData["GdprSuccess"] = "Your data export request has been submitted. You will receive an email when it is ready.";

			return RedirectToAction("EditUserProfile", new { userId = UserId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> DownloadMyData(string token, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(token))
				return NotFound();

			var request = await _gdprDataExportService.GetRequestByTokenAsync(token);
			if (request == null)
				return NotFound();

			if (request.UserId != UserId)
				return Forbid();

			if (request.TokenExpiresAt.HasValue && request.TokenExpiresAt.Value < DateTime.UtcNow)
			{
				TempData["GdprError"] = "This download link has expired. Please submit a new data export request.";
				return RedirectToAction("EditUserProfile", new { userId = UserId });
			}

			if (request.ExportData == null || request.ExportData.Length == 0)
				return NotFound();

			// Hold a reference to the data before invalidating the record
			var fileData = request.ExportData;
			var fileName = $"resgrid_data_export_{DateTime.UtcNow:yyyyMMdd}.zip";

			// Invalidate the token so this is a one-time download
			await _gdprDataExportService.MarkDownloadedAsync(request, cancellationToken);

			var user = _usersService.GetUserById(UserId);
			await _systemAuditsService.SaveSystemAuditAsync(new SystemAudit
			{
				System = (int)SystemAuditSystems.Website,
				Type = (int)SystemAuditTypes.GdprDataExportDownloaded,
				DepartmentId = DepartmentId,
				UserId = UserId,
				Username = user?.UserName,
				Successful = true,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				Data = $"GDPR data export downloaded (file: {fileName}). {Request.Headers["User-Agent"]}"
			}, cancellationToken);

			return File(fileData, "application/zip", fileName);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> GetDataExportStatus()
		{
			var request = await _gdprDataExportService.GetActiveRequestByUserIdAsync(UserId);
			if (request == null)
				return Json(new { status = "none" });

			return Json(new { status = request.Status, statusName = ((GdprExportStatus)request.Status).ToString() });
		}

		#endregion GDPR Data Export

		/// <summary>
		/// ADP client-side reveal (plan 7.2) for the profile page: the member's department-scoped
		/// sensitive data (identification number, home and mailing address) and their custom field
		/// values. Emergency contacts are NOT included — they are rendered by their own module from
		/// GetEmergencyContacts, which already reads this same grant header, so the page re-fetches
		/// that list when a reveal succeeds.
		///
		/// A grant proves the CALLER stepped up; it says nothing about whose profile they may open,
		/// so the subject is authorized with the same rule the page itself runs on.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> RevealUserProfile([FromForm] string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				userId = UserId;

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, userId))
				return Unauthorized();

			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];
			var fields = new Dictionary<string, string>();

			var sensitive = await _memberSensitiveDataService.GetByDepartmentAndUserAsync(DepartmentId, userId);
			if (sensitive != null)
			{
				var resolvedSensitive = await _protectedReadService.ResolveMemberSensitiveDataForReadAsync(
					DepartmentId, new[] { sensitive }, grantToken, UserId);

				if (resolvedSensitive.IsProtected && resolvedSensitive.ProtectedReason != null)
					return Json(new { success = false, error = resolvedSensitive.ProtectedReason });

				foreach (var accessor in Resgrid.Services.ProtectedReadService.MemberSensitiveDataAccessors)
					fields[accessor.Key] = accessor.Value.Get(sensitive);
			}

			// The reveal must hide exactly what the hosting page hides: a grant is step-up proof,
			// never a field-visibility decision.
			bool isDeptAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			bool isGroupAdmin = await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId);

			var resolvedUdf = await ProtectedUdfRevealHelper.AddUdfValuesAsync(fields, _userDefinedFieldsService,
				_protectedReadService, DepartmentId, UdfEntityType.Personnel, userId, grantToken, UserId,
				isDeptAdmin, isGroupAdmin);

			if (resolvedUdf != null && resolvedUdf.IsProtected && resolvedUdf.ProtectedReason != null)
				return Json(new { success = false, error = resolvedUdf.ProtectedReason });

			return Json(new { success = true, fields });
		}

		#region Emergency contacts

		/// <summary>
		/// A member's department-scoped emergency contacts. Authorization reuses
		/// CanUserEditProfileAsync — the same rule the rest of this page runs on: a member manages
		/// their own, a department admin (or a group admin over that member) manages anyone's.
		/// Protected departments resolve through the read pipeline, so values arrive as plaintext
		/// with a valid grant and as the REDACTED placeholder without one — never as ciphertext.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> GetEmergencyContacts(string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				userId = UserId;

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, userId))
				return Unauthorized();

			var contacts = await _emergencyContactService.GetAllForMemberAsync(DepartmentId, userId);

			await _protectedReadService.ResolveMemberEmergencyContactsForReadAsync(DepartmentId, contacts,
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			return Json(contacts.Select(c => new
			{
				id = c.DepartmentMemberEmergencyContactId,
				name = c.Name,
				relationship = c.Relationship,
				phoneNumber = c.PhoneNumber,
				alternatePhoneNumber = c.AlternatePhoneNumber,
				email = c.Email,
				notes = c.Notes,
				isPrimary = c.IsPrimary,
				sortOrder = c.SortOrder
			}));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveEmergencyContact([FromForm] EmergencyContactInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var targetUserId = string.IsNullOrWhiteSpace(input.UserId) ? UserId : input.UserId;

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, targetUserId))
				return Unauthorized();

			if (string.IsNullOrWhiteSpace(input.Name))
				return Json(new { success = false, error = "name_required" });

			DepartmentMemberEmergencyContact contact;
			if (input.Id > 0)
			{
				// Load through the member-scoped accessor so an id from another member (or another
				// department) can never be edited by guessing it.
				var existing = await _emergencyContactService.GetAllForMemberAsync(DepartmentId, targetUserId);
				contact = existing.FirstOrDefault(x => x.DepartmentMemberEmergencyContactId == input.Id);

				if (contact == null)
					return Json(new { success = false, error = "not_found" });
			}
			else
			{
				contact = new DepartmentMemberEmergencyContact
				{
					DepartmentId = DepartmentId,
					UserId = targetUserId,
					CreatedByUserId = UserId
				};
			}

			// A field the caller never had revealed comes back as the sentinel. Keep whatever is
			// stored (already an envelope for a protected department) rather than overwriting a
			// third party's next-of-kin details with a placeholder or a blank.
			void Apply(string submitted, Action<string> set)
			{
				if (submitted != ProtectedDataEnvelope.RedactionValue)
					set(submitted);
			}

			Apply(input.Name, v => contact.Name = v);
			Apply(input.Relationship, v => contact.Relationship = v);
			Apply(input.PhoneNumber, v => contact.PhoneNumber = v);
			Apply(input.AlternatePhoneNumber, v => contact.AlternatePhoneNumber = v);
			Apply(input.Email, v => contact.Email = v);
			Apply(input.Notes, v => contact.Notes = v);
			contact.IsPrimary = input.IsPrimary;
			contact.SortOrder = input.SortOrder;
			contact.UpdatedByUserId = UserId;

			var saved = await _emergencyContactService.SaveAsync(contact, cancellationToken);

			return Json(new { success = true, id = saved.DepartmentMemberEmergencyContactId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteEmergencyContact([FromForm] int id, [FromForm] string userId,
			CancellationToken cancellationToken)
		{
			var targetUserId = string.IsNullOrWhiteSpace(userId) ? UserId : userId;

			if (!await _authorizationService.CanUserEditProfileAsync(UserId, DepartmentId, targetUserId))
				return Unauthorized();

			// The service scopes the delete by department AND user, so a stray id cannot reach
			// another member's row even past the check above.
			var deleted = await _emergencyContactService.DeleteAsync(id, DepartmentId, targetUserId, UserId, cancellationToken);

			return Json(new { success = deleted });
		}

		public class EmergencyContactInput
		{
			public int Id { get; set; }
			public string UserId { get; set; }
			public string Name { get; set; }
			public string Relationship { get; set; }
			public string PhoneNumber { get; set; }
			public string AlternatePhoneNumber { get; set; }
			public string Email { get; set; }
			public string Notes { get; set; }
			public bool IsPrimary { get; set; }
			public int SortOrder { get; set; }
		}

		#endregion Emergency contacts


		/// <summary>
		/// Loads the member's department-scoped identification number onto the profile view model.
		/// Protected departments resolve it through the read pipeline, so it arrives as plaintext
		/// with a valid grant and as the REDACTED placeholder without one — never as ciphertext.
		/// </summary>
		private async Task HydrateMemberIdentificationNumberAsync(EditProfileModel model, string userId,
			bool protectionEnforced)
		{
			if (model?.Profile == null)
				return;

			var sensitive = await _memberSensitiveDataService.GetByDepartmentAndUserAsync(DepartmentId, userId);
			if (sensitive == null)
			{
				// Dapper still hydrates the ignored legacy column during the relocation window. It is
				// safe as a read-only fallback only for an unprotected department; a protected
				// department must wait for the worker to move it through the encrypted write path.
				if (protectionEnforced)
					model.Profile.IdentificationNumber = null;
				return;
			}

			await _protectedReadService.ResolveMemberSensitiveDataForReadAsync(DepartmentId, new[] { sensitive },
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			// Once stamped, an empty target is authoritative (the member may have cleared it). Before
			// the stamp, an unprotected row with an empty target can still read the legacy source so
			// this edit itself completes the move instead of presenting a surprising blank.
			if (protectionEnforced || sensitive.LegacyProfileRelocatedOn.HasValue ||
				!string.IsNullOrWhiteSpace(sensitive.IdentificationNumber))
			{
				model.Profile.IdentificationNumber = sensitive.IdentificationNumber;
			}
		}

		/// <summary>
		/// Persists all fields moved by the member-profile relocation as one department-scoped row.
		/// Values still showing the REDACTED placeholder were never revealed to this user and are
		/// skipped rather than written back over the stored value.
		///
		/// An unprotected edit also completes the relocation marker. The GET action either loaded the
		/// department value or supplied the guarded legacy fallback for every field, so the submitted
		/// row is authoritative even when the user deliberately cleared a value. Protected departments
		/// are left unstamped for MemberProfileRelocationService, which is the only path allowed to move
		/// a plaintext legacy value into an enrolled row.
		/// </summary>
		private async Task SaveMemberSensitiveProfileAsync(EditProfileModel model, UserProfile legacyProfile,
			CancellationToken cancellationToken)
		{
			if (model?.Profile == null)
				return;

			var sensitive = await _memberSensitiveDataService.GetByDepartmentAndUserAsync(DepartmentId, model.UserId);
			var isNewRow = sensitive == null;

			// The sentinel means "this value was never revealed to me", NOT "clear it". Assigning it
			// as null would wipe the member's stored (encrypted) address whenever anyone edited an
			// unrelated profile field without a grant. An empty string is different — that is a
			// deliberate clear and is honoured.
			bool Unchanged(string value) => value == ProtectedDataEnvelope.RedactionValue;

			void Apply(string submitted, Action<string> set)
			{
				if (!Unchanged(submitted))
					set(submitted);
			}

			var home1 = model.PhysicalAddress1;
			var mailing1 = model.MailingAddressSameAsPhysical ? model.PhysicalAddress1 : model.MailingAddress1;
			var mailingCity = model.MailingAddressSameAsPhysical ? model.PhysicalCity : model.MailingCity;
			var mailingState = model.MailingAddressSameAsPhysical ? model.PhysicalState : model.MailingState;
			var mailingPostalCode = model.MailingAddressSameAsPhysical ? model.PhysicalPostalCode : model.MailingPostalCode;
			var mailingCountry = model.MailingAddressSameAsPhysical ? model.PhysicalCountry : model.MailingCountry;

			var submittedValues = new[]
			{
				model.Profile.IdentificationNumber,
				home1, model.PhysicalCity, model.PhysicalState, model.PhysicalPostalCode, model.PhysicalCountry,
				mailing1, mailingCity, mailingState, mailingPostalCode, mailingCountry
			};

			var protectionEnforced = await _dataProtectionService.IsProtectionEnforcedAsync(DepartmentId);
			var canCompleteRelocation = !protectionEnforced && submittedValues.All(value => !Unchanged(value));
			var hasSubmittedData = submittedValues.Any(value => !Unchanged(value) && !string.IsNullOrWhiteSpace(value));
			var hasLegacyData = legacyProfile != null &&
				(!string.IsNullOrWhiteSpace(legacyProfile.IdentificationNumber) || legacyProfile.HomeAddressId.HasValue ||
				 legacyProfile.MailingAddressId.HasValue);

			if (isNewRow)
			{
				// Usually an all-empty form needs no row. The exception is an unprotected profile
				// that still has legacy data: an all-empty submission there is an intentional clear,
				// so persist an empty, stamped target rather than letting the worker resurrect it.
				if (!hasSubmittedData && !(canCompleteRelocation && hasLegacyData))
					return;

				sensitive = new DepartmentMemberSensitiveData { DepartmentId = DepartmentId, UserId = model.UserId };
			}

			Apply(model.Profile.IdentificationNumber, v => sensitive.IdentificationNumber = v);
			Apply(home1, v => sensitive.HomeAddress1 = v);
			Apply(model.PhysicalCity, v => sensitive.HomeCity = v);
			Apply(model.PhysicalState, v => sensitive.HomeState = v);
			Apply(model.PhysicalPostalCode, v => sensitive.HomePostalCode = v);
			Apply(model.PhysicalCountry, v => sensitive.HomeCountry = v);

			// "Same as physical" stores a copy rather than a shared reference: these columns are
			// encrypted per row, so there is nothing to share and a later edit to one must not
			// silently rewrite the other.
			Apply(mailing1, v => sensitive.MailingAddress1 = v);
			Apply(mailingCity, v => sensitive.MailingCity = v);
			Apply(mailingState, v => sensitive.MailingState = v);
			Apply(mailingPostalCode, v => sensitive.MailingPostalCode = v);
			Apply(mailingCountry, v => sensitive.MailingCountry = v);

			if (canCompleteRelocation && !sensitive.LegacyProfileRelocatedOn.HasValue)
				sensitive.LegacyProfileRelocatedOn = DateTime.UtcNow;

			await _memberSensitiveDataService.SaveAsync(sensitive, cancellationToken);
		}

	}

	/// <summary>Request body for sending a contact verification code.</summary>
	public sealed class SendContactVerificationCodeRequest
	{
		public ContactVerificationType Type { get; set; }
	}

	/// <summary>Request body for confirming a contact verification code.</summary>
	public sealed class ConfirmContactVerificationCodeRequest
	{
		public ContactVerificationType Type { get; set; }
		public string Code { get; set; }
	}
}
