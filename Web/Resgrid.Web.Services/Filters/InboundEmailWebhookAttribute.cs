using System;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Filters
{
	/// <summary>
	/// Guards the inbound email webhook: only the mail provider may post (<see cref="InboundEmailConfig.WebhookSecret"/>, once set),
	/// and no answer carries a body, because the action answers with the call or message it made.
	/// </summary>
	[AttributeUsage(AttributeTargets.Method)]
	public sealed class InboundEmailWebhookAttribute : TypeFilterAttribute
	{
		public InboundEmailWebhookAttribute() : base(typeof(InboundEmailWebhookFilter))
		{
		}
	}

	/// <summary>
	/// The secret is checked before the body is read. A wrong one answers 401, which the provider retries, so mail that arrives while
	/// an administrator corrects the setting is not lost (a 403 would stop the retries).
	/// </summary>
	public sealed class InboundEmailWebhookFilter : IAsyncResourceFilter, IAsyncAlwaysRunResultFilter
	{
		public const string SecretHeader = "X-Resgrid-Webhook-Secret";

		private static int _blankReported;
		private static long _nextRefusalReport;

		private readonly IPublicFormRateLimiter _limits;

		public InboundEmailWebhookFilter(IPublicFormRateLimiter limits)
		{
			_limits = limits;
		}

		public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
		{
			if (string.IsNullOrWhiteSpace(InboundEmailConfig.WebhookSecret))
			{
				if (Interlocked.Exchange(ref _blankReported, 1) == 0)
					Logging.LogError("InboundEmailConfig.WebhookSecret is blank: anyone can post inbound email to api/Email/Receive. Set it, and send it from the mail provider as the password of the webhook URL.");
			}
			else if (!HasSecret(context.HttpContext.Request))
			{
				ReportRefusal();
				context.Result = new StatusCodeResult(StatusCodes.Status401Unauthorized);
				return;
			}

			await next();
		}

		public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
		{
			var status = context.Result switch
			{
				ObjectResult body => body.StatusCode ?? StatusCodes.Status200OK,
				StatusCodeResult code => code.StatusCode,
				_ => (int?)null
			};

			if (status.HasValue)
			{
				// 403 tells the caller an address does not exist. An unauthenticated caller who keeps trying addresses gets the 200 an
				// existing one gives instead. Nothing is refused: the provider's own servers may be that caller, and both answers end
				// its retries.
				if (status == StatusCodes.Status403Forbidden && string.IsNullOrWhiteSpace(InboundEmailConfig.WebhookSecret) &&
					!await _limits.TryAcquireAsync(PublicFormLimit.InboundEmailRefused, context.HttpContext.Connection.RemoteIpAddress?.ToString(), context.HttpContext.RequestAborted))
					status = StatusCodes.Status200OK;

				context.Result = new StatusCodeResult(status.Value);
			}

			await next();
		}

		/// <summary>The secret as the password of HTTP basic authentication (any user name), or in its own header.</summary>
		public static bool HasSecret(HttpRequest request)
		{
			if (string.IsNullOrWhiteSpace(InboundEmailConfig.WebhookSecret))
				return false;

			if (Matches(request.Headers[SecretHeader].ToString()))
				return true;

			if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var authorization) ||
				!string.Equals(authorization.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(authorization.Parameter))
				return false;

			var decoded = new byte[authorization.Parameter.Length];
			if (!Convert.TryFromBase64String(authorization.Parameter, decoded, out var length))
				return false;

			var credentials = Encoding.UTF8.GetString(decoded, 0, length);
			var separator = credentials.IndexOf(':');
			return separator >= 0 && Matches(credentials.Substring(separator + 1));
		}

		private static bool Matches(string supplied) =>
			!string.IsNullOrEmpty(supplied) && CryptographicOperations.FixedTimeEquals(
				SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), SHA256.HashData(Encoding.UTF8.GetBytes(InboundEmailConfig.WebhookSecret.Trim())));

		/// <summary>At most one log entry a minute: a caller without the secret must not be able to fill the log.</summary>
		private static void ReportRefusal()
		{
			var now = DateTime.UtcNow.Ticks;
			var next = Interlocked.Read(ref _nextRefusalReport);
			if (now >= next && Interlocked.CompareExchange(ref _nextRefusalReport, now + TimeSpan.TicksPerMinute, next) == next)
				Logging.LogError("An inbound email post without the right InboundEmailConfig.WebhookSecret was refused. If mail stopped arriving, check the mail provider's webhook URL.");
		}
	}
}
