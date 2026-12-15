using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

[TestFixture]
public sealed class HostedDispatchVoiceProviderTests
{
	[TestCase("US", "api.us.deepgram.com")]
	[TestCase("EU", "api.eu.deepgram.com")]
	public void Deepgram_pins_the_region_and_language_and_applies_privacy_flags_to_site_terms(string region, string host)
	{
		var endpoint = DeepgramDispatchRecognizer.Endpoint(region, "es", ["área 15", "entrada & salida"]);

		Assert.That(endpoint.Host, Is.EqualTo(host));
		Assert.That(endpoint.Scheme, Is.EqualTo("wss"));
		Assert.That(endpoint.AbsolutePath, Is.EqualTo("/v1/listen"));
		Assert.That(endpoint.Query, Does.Contain("model=nova-3&language=es&encoding=mulaw&sample_rate=8000"));
		Assert.That(endpoint.Query, Does.Contain("mip_opt_out=true&redact_usage=true"));
		Assert.That(endpoint.Query, Does.Contain("&keyterm=%C3%A1rea%2015&keyterm=entrada%20%26%20salida"));
	}

	[Test]
	public void Deepgram_never_substitutes_an_unapproved_locale_or_silently_drops_terms()
	{
		Assert.Throws<ArgumentException>(() => DeepgramDispatchRecognizer.Endpoint("global", "es", []));
		Assert.Throws<ArgumentException>(() => DeepgramDispatchRecognizer.Endpoint("eu", "multi", []));
		Assert.Throws<ArgumentException>(() => DeepgramDispatchRecognizer.Endpoint("eu", "es", ["nivel 2", "Nivel 2"]));
		var oversized = Enumerable.Range(0, 20).Select(index => new string('ñ', 40) + index).ToArray();
		Assert.Throws<ArgumentException>(() => DeepgramDispatchRecognizer.Endpoint("eu", "es", oversized));
	}

	[TestCase("{not json")]
	[TestCase("""{"type":42}""")]
	public void Deepgram_malformed_frames_surface_as_IOException_so_the_regional_breaker_trips(string frame)
	{
		// PR 606 review: RecognizeAsync only counts WebSocket/IO/HTTP/timeout failures against the regional breaker, so a malformed
		// frame (JsonException) or a non-string "type" (InvalidOperationException) must be reported as IOException.
		var socket = new OneFrameSocket(frame);
		Assert.ThrowsAsync<IOException>(() => DeepgramDispatchRecognizer.ReadSegmentsAsync(socket,
			(_, _) => ValueTask.CompletedTask, _ => { }, CancellationToken.None));
	}

	private sealed class OneFrameSocket(string frame) : WebSocket
	{
		private readonly byte[] _frame = Encoding.UTF8.GetBytes(frame);
		public override WebSocketCloseStatus? CloseStatus => null;
		public override string CloseStatusDescription => null;
		public override WebSocketState State => WebSocketState.Open;
		public override string SubProtocol => null;
		public override void Abort() { }
		public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
		public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
		public override void Dispose() { }
		public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
			Task.CompletedTask;
		public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
		{
			_frame.CopyTo(buffer.Array!, buffer.Offset);
			return Task.FromResult(new WebSocketReceiveResult(_frame.Length, WebSocketMessageType.Text, endOfMessage: true));
		}
	}

	[Test]
	public void Deepgram_distinguishes_provisional_results_final_segments_and_errors()
	{
		var provisional = DeepgramDispatchRecognizer.ParseSegment("""
			{"type":"Results","start":1.25,"duration":0.5,"is_final":false,"speech_final":false,
			 "channel":{"alternatives":[{"transcript":" Nivel quince ","confidence":0.7}]}}
			"""u8.ToArray());
		var final = DeepgramDispatchRecognizer.ParseSegment("""
			{"type":"Results","start":1.25,"duration":0.95,"is_final":true,"speech_final":true,
			 "channel":{"alternatives":[{"transcript":"Nivel quince, entrada sur.","confidence":0.96}]}}
			"""u8.ToArray());

		Assert.That(provisional, Is.EqualTo(new DispatchSpeechSegment(" Nivel quince ", 1.25, 0.5, 0.7, false, false)));
		Assert.That(final, Is.EqualTo(new DispatchSpeechSegment("Nivel quince, entrada sur.", 1.25, 0.95, 0.96, true, true)));
		Assert.That(DeepgramDispatchRecognizer.ParseSegment("""{"type":"Metadata"}"""u8.ToArray()), Is.Null);
		Assert.Throws<InvalidDataException>(() => DeepgramDispatchRecognizer.ParseSegment("""{"type":"Error"}"""u8.ToArray()));
	}

	[Test]
	public async Task Azure_sends_the_exact_approved_reply_as_plain_ssml_text_and_returns_raw_telephony_audio()
	{
		var raw = new byte[] { 255, 255, 127, 127 };
		using var handler = new SpeechHandler(raw);
		using var http = new HttpClient(handler);
		var speech = new AzureDispatchSpeech(http);
		const string text = "Nivel <15> & entrada sur";

		Assert.That(await speech.SynthesizeAsync("West Europe", "synthetic-key", "es", text, CancellationToken.None), Is.EqualTo(raw));
		Assert.That(handler.Address?.Host, Is.EqualTo("westeurope.tts.speech.microsoft.com"));
		Assert.That(handler.Address?.AbsolutePath, Is.EqualTo("/cognitiveservices/v1"));
		Assert.That(handler.Format, Is.EqualTo("raw-8khz-8bit-mono-mulaw"));
		Assert.That(handler.Voice?.Attribute("name")?.Value, Is.EqualTo("es-ES-ElviraNeural"));
		Assert.That(handler.Voice?.Value, Is.EqualTo(text));
		Assert.That(handler.Voice?.HasElements, Is.False);
	}

	[Test]
	public async Task Azure_skips_unsupported_requests_and_refuses_oversized_or_container_audio()
	{
		using var handler = new SpeechHandler("RIFFsynthetic"u8.ToArray());
		using var http = new HttpClient(handler);
		var speech = new AzureDispatchSpeech(http);
		Assert.That(await speech.SynthesizeAsync("global", "synthetic-key", "es", "Hola", CancellationToken.None), Is.Null);
		Assert.That(await speech.SynthesizeAsync("East US 2", "synthetic-key", "es", new string('a', 301), CancellationToken.None), Is.Null);
		Assert.That(handler.Address, Is.Null);
		Assert.That(await speech.SynthesizeAsync("East US 2", "synthetic-key", "es", "Hola", CancellationToken.None), Is.Null);
		using var oversized = new HttpClient(new SpeechHandler(new byte[241000]));
		Assert.That(await new AzureDispatchSpeech(oversized).SynthesizeAsync("East US 2", "synthetic-key", "es", "Hola", CancellationToken.None), Is.Null);
	}

	private sealed class SpeechHandler(byte[] audio) : HttpMessageHandler
	{
		public Uri Address { get; private set; }
		public string Format { get; private set; }
		public XElement Voice { get; private set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Address = request.RequestUri;
			Format = request.Headers.GetValues("X-Microsoft-OutputFormat").Single();
			var script = XElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
			Voice = script.Element(script.Name.Namespace + "voice");
			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) };
		}
	}
}
