using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed class AzureDispatchSmsTranslator(HttpClient client, IHostedDispatchUsage usage = null, HostedDispatchProviderCapacity capacity = null)
{
	public async Task<string> TranslateAsync(HostedSmsTranslationRequest input, CancellationToken cancellationToken)
	{
		if (!HostedDispatchLanguageConfig.WrittenAssistanceEnabled)
			return null;
		return await TranslateRegionalAsync(input, cancellationToken);
	}

	internal async Task<string> TranslateRegionalAsync(HostedSmsTranslationRequest input, CancellationToken cancellationToken)
	{
		var region = HostedDispatchLanguageConfig.NormalizeAzureTranslatorRegion(input.Region);
		var host = HostedDispatchLanguageConfig.GetAzureTranslatorHost(input.Region);
		var key = HostedDispatchLanguageConfig.AzureTranslatorKey;
		if (!HostedDispatchLanguageConfig.Enabled ||
			host == null || string.IsNullOrWhiteSpace(key) ||
			!HostedDispatchAiLanguages.AllowsTranslation(input.From, input.To))
			return null;
		using var work = capacity?.TryStart(HostedDispatchProvider.Translator, region);
		if (capacity != null && work == null)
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
			{
				work?.Fail();
				return null;
			}
			if (usage != null && input.Text is { Length: > 0 })
				await usage.RecordAsync(input.DepartmentId, HostedDispatchUsageKind.TranslatorCharacters, input.RequestId, input.Text.Length);

			await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
			using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
			var result = json.RootElement[0].GetProperty("translations")[0];
			if (result.GetProperty("to").GetString() != input.To)
			{
				work?.Fail();
				return null;
			}
			work?.Succeed();
			return result.GetProperty("text").GetString();
		}
		catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException or IndexOutOfRangeException
			or System.Collections.Generic.KeyNotFoundException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
		{
			work?.Fail();
			return null;
		}
	}

}
