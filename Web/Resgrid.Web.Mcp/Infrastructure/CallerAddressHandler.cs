using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Resgrid.Web.Mcp.Infrastructure
{
	/// <summary>
	/// Tells the API which address the MCP caller has. Without it every MCP sign-in reaches the API from this host, so its per-address
	/// limits and sign-in records would treat all MCP users as one. The API only believes it from its trusted proxy network.
	/// </summary>
	public sealed class CallerAddressHandler : DelegatingHandler
	{
		private readonly IHttpContextAccessor _httpContextAccessor;

		public CallerAddressHandler(IHttpContextAccessor httpContextAccessor)
		{
			_httpContextAccessor = httpContextAccessor;
		}

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			// UseResgridForwardedHeaders has already resolved this address; the caller's own header is never copied.
			var address = _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress;
			if (address != null)
			{
				request.Headers.Remove("X-Forwarded-For");
				request.Headers.TryAddWithoutValidation("X-Forwarded-For", (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString());
			}

			return base.SendAsync(request, cancellationToken);
		}
	}
}
