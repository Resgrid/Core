using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Web.Services.Twilio;

public sealed class AzureDispatchSmsTranslator(HttpClient client)
{
	public async Task<string> TranslateAsync(HostedSmsTranslationRequest input, CancellationToken cancellationToken)
	{
		if (!HostedDispatchLanguageConfig.WrittenAssistanceEnabled)
			return null;
		return await TranslateRegionalAsync(input, cancellationToken);
	}

	internal async Task<string> TranslateRegionalAsync(HostedSmsTranslationRequest input, CancellationToken cancellationToken)
	{
		var region = Code(HostedDispatchLanguageConfig.AzureTranslatorRegion);
		var host = region switch
		{
			"eastus2" or "westus2" => "api-nam.cognitive.microsofttranslator.com",
			"westeurope" or "francecentral" => "api-eur.cognitive.microsofttranslator.com",
			_ => null
		};
		var key = HostedDispatchLanguageConfig.AzureTranslatorKey;
		if (!HostedDispatchLanguageConfig.Enabled ||
			host == null || region != Code(input.Region) || string.IsNullOrWhiteSpace(key) ||
			!HostedDispatchAiLanguages.AllowsTranslation(input.From, input.To))
			return null;

		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/translate?api-version=3.0&from={input.From}&to={input.To}")
			{
				Content = JsonContent.Create(new[] { new { Text = input.Text } })
			};
			request.Headers.Add("Ocp-Apim-Subscription-Key", key);
			request.Headers.Add("Ocp-Apim-Subscription-Region", region);
			request.Headers.Add("X-ClientTraceId", input.RequestId);
			using var response = await client.SendAsync(request, cancellationToken);
			if (!response.IsSuccessStatusCode)
				return null;

			await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
			using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
			var result = json.RootElement[0].GetProperty("translations")[0];
			return result.GetProperty("to").GetString() == input.To ? result.GetProperty("text").GetString() : null;
		}
		catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException or IndexOutOfRangeException
			or System.Collections.Generic.KeyNotFoundException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
		{
			return null;
		}
	}

	private static string Code(string region) => region == null ? null : new string(region.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
}
