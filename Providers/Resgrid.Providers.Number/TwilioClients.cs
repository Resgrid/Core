using System.Net.Http;
using Resgrid.Config;
using Twilio.Clients;
using Twilio.Http;

namespace Resgrid.Providers.NumberProvider
{
	/// <summary>The Twilio client for texts and calls that page people: Twilio's own default waits 100 seconds for an answer.</summary>
	internal static class TwilioClients
	{
		private static readonly System.Net.Http.HttpClient Http = new System.Net.Http.HttpClient(new SocketsHttpHandler
		{
			PooledConnectionLifetime = System.TimeSpan.FromMinutes(5),
			AllowAutoRedirect = false
		})
		{
			Timeout = DispatchDeliveryConfig.ProviderTimeout
		};

		internal static ITwilioRestClient Paging() => new TwilioRestClient(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioAuthToken,
			httpClient: new SystemNetHttpClient(Http));
	}
}
