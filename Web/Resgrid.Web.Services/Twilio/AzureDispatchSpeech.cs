using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Resgrid.Model;

namespace Resgrid.Web.Services.Twilio;

/// <summary>Synthesizes a reviewed reply for the authorized reporter leg. Playback is a separate operation.</summary>
public sealed class AzureDispatchSpeech(HttpClient client, Resgrid.Model.Services.IHostedDispatchUsage usage = null,
	HostedDispatchProviderCapacity capacity = null)
{
	private const int MaximumAudioBytes = 30 * 8000;

	public async Task<byte[]> SynthesizeAsync(string region, string apiKey, string language, string approvedText, CancellationToken cancellationToken, int departmentId = 0)
	{
		region = region == null ? null : new string(region.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
		var (locale, voice) = language switch
		{
			"en" => ("en-US", "en-US-JennyNeural"),
			"es" => ("es-ES", "es-ES-ElviraNeural"),
			_ => (null, null)
		};
		if (!HostedDispatchAiLanguages.Allows(language) || voice == null || region is not ("eastus2" or "westus2" or "westeurope" or "francecentral") ||
			string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(approvedText) || approvedText.Length > 300)
			return null;
		using var work = capacity?.TryStart(HostedDispatchProvider.Speech, region);
		if (capacity != null && work == null)
			return null;

		try
		{
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(TimeSpan.FromSeconds(5));
			var token = deadline.Token;
			XNamespace ssml = "http://www.w3.org/2001/10/synthesis";
			var script = new XElement(ssml + "speak", new XAttribute("version", "1.0"), new XAttribute(XNamespace.Xml + "lang", locale),
				new XElement(ssml + "voice", new XAttribute("name", voice), XmlConvert.VerifyXmlChars(approvedText)));
			using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{region}.tts.speech.microsoft.com/cognitiveservices/v1");
			request.Headers.Add("Ocp-Apim-Subscription-Key", apiKey);
			request.Headers.Add("X-Microsoft-OutputFormat", "raw-8khz-8bit-mono-mulaw");
			request.Headers.UserAgent.ParseAdd("ResgridDispatch/1.0");
			request.Content = new StringContent(script.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/ssml+xml");
			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
			if (response.IsSuccessStatusCode && usage != null && departmentId > 0)
				await usage.RecordAsync(departmentId, Resgrid.Model.Services.HostedDispatchUsageKind.SynthesisCharacters, Guid.NewGuid().ToString("N"), approvedText.Length);
			if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumAudioBytes)
			{
				work?.Fail();
				return null;
			}

			await using var body = await response.Content.ReadAsStreamAsync(token);
			using var audio = new MemoryStream();
			var chunk = new byte[4096];
			while (await body.ReadAsync(chunk.AsMemory(), token) is > 0 and var count)
			{
				if (audio.Length + count > MaximumAudioBytes)
					return null;

				audio.Write(chunk, 0, count);
			}
			if (audio.Length == 0 || audio.GetBuffer().AsSpan(0, (int)audio.Length).StartsWith("RIFF"u8))
			{
				work?.Fail();
				return null;
			}
			work?.Succeed();
			return audio.ToArray();
		}
		catch (Exception error) when (error is HttpRequestException or IOException or XmlException or FormatException ||
			error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
		{
			if (error is not XmlException and not FormatException)
				work?.Fail();
			return null;
		}
	}
}
