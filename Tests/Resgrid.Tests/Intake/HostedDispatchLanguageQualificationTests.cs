using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

/// <summary>Exercises the pilot providers with a fixed synthetic phrase and dedicated test credentials.</summary>
[TestFixture]
public sealed class HostedDispatchLanguageQualificationTests
{
	private const string Sample = "This is a synthetic test. The blue box is on level fifteen.";
	private const int SampleRate = 8000;
	private const int FrameBytes = 320;
	private const int MaxPayloadBytes = 128 * 1024;

	[TestCase("api-nam.cognitive.microsofttranslator.com", "eastus2", "us")]
	[TestCase("api-eur.cognitive.microsofttranslator.com", "westeurope", "eu")]
	[Explicit("Requires approved synthetic test accounts for Azure Translator, Azure Speech and Deepgram.")]
	public async Task Azure_translation_and_speech_round_trip_through_Deepgram_Nova3_at_telephony_sample_rate(
		string translatorHost, string azureRegion, string deepgramRegion)
	{
		var translatorKey = TestKey("RESGRID_LANGUAGE_TEST_TRANSLATOR_KEY");
		var speechKey = TestKey("RESGRID_LANGUAGE_TEST_SPEECH_KEY");
		var deepgramKey = TestKey("RESGRID_LANGUAGE_TEST_DEEPGRAM_KEY");

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
		using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
		{
			MaxResponseContentBufferSize = MaxPayloadBytes
		};
		var cancellationToken = timeout.Token;
		var translated = await TranslateAsync(http, translatorHost, azureRegion, translatorKey, Sample, "en", "es", cancellationToken);
		Assert.That(translated, Does.Contain("azul").IgnoreCase, "Azure Translator must retain the test box color.");
		var rawAudio = await new AzureDispatchSpeech(http).SynthesizeAsync(azureRegion, speechKey, "es", translated, cancellationToken);
		Assert.That(rawAudio, Is.Not.Null);
		Assert.That(rawAudio.Length, Is.GreaterThan(SampleRate), "Azure Speech must return raw 8 kHz telephony audio.");

		var finals = new List<string>();
		await new DeepgramDispatchRecognizer().RecognizeAsync(deepgramRegion, "es", ["caja azul", "nivel quince"], deepgramKey,
			FramesAsync(rawAudio, cancellationToken), (segment, _) =>
			{
				if (segment.IsFinal)
					finals.Add(segment.Text);
				return ValueTask.CompletedTask;
			}, cancellationToken);
		var transcript = string.Join(' ', finals);
		Assert.That(transcript, Does.Contain("azul").IgnoreCase, "Deepgram must recognize the test box color.");
		var english = await TranslateAsync(http, translatorHost, azureRegion, translatorKey, transcript, "es", "en", cancellationToken);
		Assert.That(english, Does.Contain("blue").IgnoreCase);
		Assert.That(english, Does.Match(@"(?i)\b(?:15|fifteen)\b"), "The return translation must retain the synthetic level number.");
	}

	private static string TestKey(string name)
	{
		var value = Environment.GetEnvironmentVariable(name);
		if (string.IsNullOrWhiteSpace(value))
			Assert.Ignore($"Set {name} to the approved test account credential for this geography.");

		return value;
	}

	private static async Task<string> TranslateAsync(HttpClient http, string host, string region, string key, string text, string from, string to,
		CancellationToken cancellationToken)
	{
		using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/translate?api-version=3.0&from={from}&to={to}");
		request.Headers.Add("Ocp-Apim-Subscription-Key", key);
		request.Headers.Add("Ocp-Apim-Subscription-Region", region);
		request.Content = JsonContent.Create(new[] { new { Text = text } });
		using var response = await http.SendAsync(request, cancellationToken);
		response.EnsureSuccessStatusCode();
		await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
		using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
		var translation = json.RootElement[0].GetProperty("translations")[0];
		Assert.That(translation.GetProperty("to").GetString(), Is.EqualTo(to));
		return translation.GetProperty("text").GetString();
	}

	private static async IAsyncEnumerable<ReadOnlyMemory<byte>> FramesAsync(byte[] audio,
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		for (var offset = 0; offset < audio.Length; offset += FrameBytes)
		{
			var count = Math.Min(FrameBytes, audio.Length - offset);
			yield return audio.AsMemory(offset, count);
			await Task.Delay(TimeSpan.FromSeconds(count / (double)SampleRate), cancellationToken);
		}
	}
}
