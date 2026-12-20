using System;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Models;
using RestSharp;

namespace Resgrid.Web.Services.Controllers
{
	[Produces("application/json")]
	[ApiController]
	[Route("[controller]")]
	[ApiExplorerSettings(IgnoreApi = true)]
	public class DepartmentRegistrationController : ControllerBase
	{
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly IEmailService _emailService;
		private readonly IInvitesService _invitesService;
		private readonly IUserProfileService _userProfileService;
		private readonly ISubscriptionsService _subscriptionsService;
		private readonly IAffiliateService _affiliateService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IPublicFormRateLimiter _formLimits;

		public DepartmentRegistrationController(IDepartmentsService departmentsService, IUsersService usersService, IEmailService emailService,
			IInvitesService invitesService, IUserProfileService userProfileService,	ISubscriptionsService subscriptionsService, IAffiliateService affiliateService, 
			IEventAggregator eventAggregator, IPublicFormRateLimiter formLimits)
		{
			_formLimits = formLimits;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_emailService = emailService;
			_invitesService = invitesService;
			_userProfileService = userProfileService;
			_subscriptionsService = subscriptionsService;
			_affiliateService = affiliateService;
			_eventAggregator = eventAggregator;
		}

		/// <summary>
		/// Whether an email address is registered. Signed out, so every lookup here (all three) counts against one per-address hourly
		/// cap (<see cref="PublicFormLimit.RegistrationLookup"/>, shared across servers): enough for someone filling in the form, too few
		/// to walk a list of addresses.
		/// </summary>
		[HttpGet("CheckIfEmailInUse")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		public async Task<ActionResult<EmailCheckResult>> CheckIfEmailInUse(string emailAddress, CancellationToken cancellationToken)
		{
			if (!await AcquireLookupAsync(cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var result = new EmailCheckResult();
			if (!String.IsNullOrWhiteSpace(emailAddress))
			{
				var email = HttpUtility.UrlDecode(emailAddress);
				var user = _usersService.GetUserByEmail(email);

				if (user != null)
					result.EmailInUse = true;

				return result;
			}

			return BadRequest();
		}

		[HttpGet("CheckIfDepartmentNameUsed")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		public async Task<ActionResult<DepartmentCheckResult>> CheckIfDepartmentNameUsed(string departmentName, CancellationToken cancellationToken)
		{
			if (!await AcquireLookupAsync(cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var result = new DepartmentCheckResult();
			if (!String.IsNullOrWhiteSpace(departmentName))
			{
				var name = HttpUtility.UrlDecode(departmentName);
				result.DepartmentNameInUse = await _departmentsService.DoesDepartmentExistAsync(name);

				return result;
			}

			return BadRequest();
		}

		[HttpGet("CheckIfUserNameUsed")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		public async Task<ActionResult<UsernameCheckResult>> CheckIfUserNameUsed(string userName, CancellationToken cancellationToken)
		{
			if (!await AcquireLookupAsync(cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var result = new UsernameCheckResult();
			if (!String.IsNullOrWhiteSpace(userName))
			{
				var name = HttpUtility.UrlDecode(userName);
				var user = await _usersService.GetUserByNameAsync(name);

				if (user != null)
					result.UserNameInUse = true;
				else
					result.UserNameInUse = false;

				return result;
			}

			return BadRequest();
		}

		/// <summary>Counts one lookup for the caller's address; false once the address is over the hourly cap.</summary>
		private Task<bool> AcquireLookupAsync(CancellationToken cancellationToken) =>
			_formLimits.TryAcquireAsync(PublicFormLimit.RegistrationLookup, IpAddressHelper.GetRequestIP(Request, true), cancellationToken);

		/// <summary>
		/// Counts against the registration form's per-address cap (<see cref="PublicFormLimit.Register"/>, shared across servers), so
		/// the cap holds even where the IpRateLimiting rule for this route is not configured.
		/// </summary>
		[HttpPost("Register")]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		public async Task<ActionResult<DepartmentCreationResult>> Register(DepartmentCreationInput model, CancellationToken cancellationToken)
		{
			if (!await _formLimits.TryAcquireAsync(PublicFormLimit.Register, IpAddressHelper.GetRequestIP(Request, true), cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var result = new DepartmentCreationResult();

			if (ModelState.IsValid)
			{

				//TODO: No more CoreBridge, so fix yo.
				var client = new RestClient(Config.SystemBehaviorConfig.ResgridBaseUrl);
				var request = new RestRequest($"/CoreBridge/RegisterDepartment", Method.Post);
				request.AddJsonBody(model);
				var response = await client.ExecuteAsync<DepartmentCreationResult>(request);

				if (response.Data != null && !response.Data.Successful)
					return BadRequest();

				result.Successful = true;
				return result;
			}

			return BadRequest();
		}
	}
}
