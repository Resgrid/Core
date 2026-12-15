using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Config;
using Resgrid.Providers.NumberProvider;
using Twilio.Security;

namespace Resgrid.Web.Services.Filters
{
	/// <summary>
	/// Validates Twilio POST signatures strictly against the independent secondary fallback origin
	/// (<see cref="DedicatedNumberCarrierSettings.VoiceFallbackUrl"/>) rather than the primary
	/// <see cref="SystemBehaviorConfig.ResgridApiBaseUrl"/> override configured for ordinary webhooks.
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
	public sealed class ValidatePrivateVoiceFallbackRequestAttribute : Attribute, IAsyncActionFilter
	{
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var request = context.HttpContext.Request;
			var fallbackUrl = DedicatedNumberCarrierSettings.VoiceFallbackUrl();
			var authToken = NumberProviderConfig.TwilioAuthToken;
			if (fallbackUrl == null || string.IsNullOrWhiteSpace(authToken) ||
				!HttpMethods.IsPost(request.Method) || request.QueryString.HasValue || !request.HasFormContentType)
			{
				context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
				return;
			}

			var signature = request.Headers["X-Twilio-Signature"].FirstOrDefault();
			if (string.IsNullOrWhiteSpace(signature))
			{
				context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
				return;
			}

			var form = await request.ReadFormAsync(context.HttpContext.RequestAborted);
			var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var pair in form)
				parameters[pair.Key] = pair.Value.ToString();

			var validator = new RequestValidator(authToken);
			if (!validator.Validate(fallbackUrl.AbsoluteUri, parameters, signature))
			{
				context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
				return;
			}

			await next();
		}
	}
}
