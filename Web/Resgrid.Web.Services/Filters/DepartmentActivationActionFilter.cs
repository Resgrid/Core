using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Filters
{
	/// <summary>
	/// Marks an API controller or action a department that is not active yet may still use: signing in, and verifying the email
	/// address that activates it (<see cref="DepartmentActivationActionFilter"/>).
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
	public sealed class AllowBeforeDepartmentActivationAttribute : Attribute
	{
	}

	/// <summary>
	/// Global gate for departments made through sign up that are not active yet (<see cref="IDepartmentActivationService"/>): until the
	/// member who registered the department verifies their email address, every authenticated request for it is refused with 403 and
	/// problem type "department_pending_activation", apart from endpoints marked <see cref="AllowBeforeDepartmentActivationAttribute"/>.
	/// The department comes from the signed authentication state (ClaimTypes.PrimaryGroupSid). Anonymous endpoints ([AllowAnonymous])
	/// always pass, even when the caller sends a bearer token: the default scheme authenticates every request that carries one.
	/// Fails open when the check itself fails: an outage must not lock out every department.
	/// </summary>
	public sealed class DepartmentActivationActionFilter(IDepartmentActivationService activation) : IAsyncActionFilter
	{
		public const string ProblemType = "department_pending_activation";

		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var departmentClaim = context.HttpContext.User?.FindFirst(ClaimTypes.PrimaryGroupSid)?.Value;
			if (!int.TryParse(departmentClaim, out var departmentId) || departmentId <= 0 ||
			    context.ActionDescriptor.EndpointMetadata?.OfType<IAllowAnonymous>().Any() == true ||
			    context.ActionDescriptor.EndpointMetadata?.OfType<AllowBeforeDepartmentActivationAttribute>().Any() == true)
			{
				await next();
				return;
			}

			bool pending;
			try
			{
				pending = await activation.IsPendingAsync(departmentId, context.HttpContext.RequestAborted);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DepartmentActivationActionFilter could not check department {departmentId}; failing open.");
				pending = false;
			}

			if (!pending)
			{
				await next();
				return;
			}

			context.Result = new ObjectResult(new ProblemDetails
			{
				Type = ProblemType,
				Title = "Department not active yet",
				Detail = "This department becomes active once the person who registered it verifies their email address. Sign in to the Resgrid website and enter the code from the verification email on your profile.",
				Status = StatusCodes.Status403Forbidden
			})
			{
				StatusCode = StatusCodes.Status403Forbidden
			};
		}
	}
}
