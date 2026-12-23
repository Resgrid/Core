using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Config;

namespace Resgrid.Web.Tts.Configuration
{
	/// <summary>
	/// Refuses a caller without <see cref="TtsConfig.ServiceKey"/> once one is configured. Blank keeps the old behaviour (open), so a
	/// deployment can set the key on the callers first; Program.cs warns while it is blank.
	/// </summary>
	[AttributeUsage(AttributeTargets.Method)]
	public sealed class RequireTtsServiceKeyAttribute : Attribute, IAuthorizationFilter
	{
		public const string HeaderName = "X-Resgrid-Tts-Key";

		public void OnAuthorization(AuthorizationFilterContext context)
		{
			if (string.IsNullOrWhiteSpace(TtsConfig.ServiceKey))
			{
				return;
			}

			var supplied = context.HttpContext.Request.Headers[HeaderName].ToString();
			if (CryptographicOperations.FixedTimeEquals(
				SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
				SHA256.HashData(Encoding.UTF8.GetBytes(TtsConfig.ServiceKey))))
			{
				return;
			}

			context.Result = new UnauthorizedObjectResult(new ProblemDetails
			{
				Status = StatusCodes.Status401Unauthorized,
				Title = "Unauthorized",
				Detail = "A valid service key is required to generate speech."
			});
		}
	}
}
