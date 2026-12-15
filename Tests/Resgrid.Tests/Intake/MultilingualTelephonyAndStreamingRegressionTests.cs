using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Intake;
using Resgrid.Web.Services.Twilio;
using Twilio.TwiML;
using Twilio.TwiML.Voice;
using Task = System.Threading.Tasks.Task;

namespace Resgrid.Tests.Intake;

[TestFixture]
public class MultilingualTelephonyAndStreamingRegressionTests
{
	private bool _savedSayFallback;
	private string _savedDeepgramModel;
	private bool _savedMultiLang;
	private string _savedVoiceEs;
	private bool _savedSeparateThreads;
	private bool _savedAmbiguousRecovery;
	private string _savedAccountSid;

	[SetUp]
	public void SetUp()
	{
		_savedSayFallback = TtsConfig.TwilioSayFallbackEnabled;
		_savedDeepgramModel = HostedDispatchLanguageConfig.DeepgramModel;
		_savedMultiLang = HostedDispatchLanguageConfig.DeepgramMultiLanguageEnabled;
		_savedVoiceEs = HostedDispatchLanguageConfig.AzureSpeechVoiceEs;
		_savedSeparateThreads = IntakeConfig.SeparateSmsThreadsEnabled;
		_savedAmbiguousRecovery = IntakeConfig.AmbiguousSmsRecoveryEnabled;
		_savedAccountSid = NumberProviderConfig.TwilioAccountSid;
	}

	[TearDown]
	public void TearDown()
	{
		TtsConfig.TwilioSayFallbackEnabled = _savedSayFallback;
		HostedDispatchLanguageConfig.DeepgramModel = _savedDeepgramModel;
		HostedDispatchLanguageConfig.DeepgramMultiLanguageEnabled = _savedMultiLang;
		HostedDispatchLanguageConfig.AzureSpeechVoiceEs = _savedVoiceEs;
		IntakeConfig.SeparateSmsThreadsEnabled = _savedSeparateThreads;
		IntakeConfig.AmbiguousSmsRecoveryEnabled = _savedAmbiguousRecovery;
		NumberProviderConfig.TwilioAccountSid = _savedAccountSid;
	}

	[Test]
	public void PrivateDeskTwimlGuard_blocks_Say_speech_Gather_and_native_Record_transcribe_recursively()
	{
		var ok = new VoiceResponse();
		var dtmfGather = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, numDigits: 1);
		dtmfGather.Play(new Uri("https://audio.example/prompt.wav"));
		ok.Append(dtmfGather);
		ok.Hangup();
		PrivateDeskTwimlGuard.IsCompliant(ok).Should().BeTrue();

		var withNestedSay = new VoiceResponse();
		var g = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, numDigits: 1);
		g.Say("Hello");
		withNestedSay.Append(g);
		PrivateDeskTwimlGuard.IsCompliant(withNestedSay).Should().BeFalse();
		PrivateDeskTwimlGuard.Enforce(withNestedSay).ToString().Should().NotContain("<Say").And.Contain("<Hangup");

		var withSpeech = new VoiceResponse();
		withSpeech.Append(new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf, Gather.InputEnum.Speech }));
		PrivateDeskTwimlGuard.IsCompliant(withSpeech).Should().BeFalse();
		PrivateDeskTwimlGuard.Enforce(withSpeech).ToString().Should().NotContain("speech").And.Contain("<Hangup");

		var withTranscribe = new VoiceResponse();
		withTranscribe.Record(new Record(transcribe: true, transcribeCallback: new Uri("https://api.example/cb")));
		PrivateDeskTwimlGuard.IsCompliant(withTranscribe).Should().BeFalse();
		PrivateDeskTwimlGuard.Enforce(withTranscribe).ToString().Should().NotContain("transcribe").And.Contain("<Hangup");
	}

	[Test]
	public async Task TwilioVoiceResponseService_AppendPromptWithoutSayFallbackAsync_never_emits_Say_even_when_global_fallback_enabled()
	{
		TtsConfig.TwilioSayFallbackEnabled = true;
		var tts = new Mock<ITtsAudioService>();
		tts.Setup(x => x.GenerateSpeechUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new HttpRequestException("TTS offline"));

		var service = new TwilioVoiceResponseService(tts.Object);
		var response = new VoiceResponse();
		await service.AppendPromptWithoutSayFallbackAsync(response, "Dispatch test prompt", CancellationToken.None, "en");

		response.ToString().Should().NotContain("<Say");
	}

	[Test]
	public void Deepgram_and_Azure_honor_configurable_model_multilang_and_regional_Spanish_voice()
	{
		HostedDispatchLanguageConfig.DeepgramModel = "nova-3-2026-10";
		HostedDispatchLanguageConfig.DeepgramMultiLanguageEnabled = true;
		var uri = DeepgramDispatchRecognizer.Endpoint("us", "es", ["Gate 4"], guidedTurn: false, multiLanguage: true);
		uri.Query.Should().Contain("model=nova-3-2026-10");
		uri.Query.Should().Contain("language=multi");

		HostedDispatchLanguageConfig.AzureSpeechVoiceEs = "es-US-PalomaNeural";
		XElement capturedVoice = null;
		string capturedLang = null;
		using var http = new HttpClient(new StubHandler((lang, voice) => { capturedLang = lang; capturedVoice = voice; }));
		var speech = new AzureDispatchSpeech(http);
		var audio = speech.SynthesizeAsync("eastus2", "key", "es", "Hola desde planta", CancellationToken.None).GetAwaiter().GetResult();
		audio.Should().NotBeNull();
		capturedLang.Should().Be("es-US");
		capturedVoice?.Attribute("name")?.Value.Should().Be("es-US-PalomaNeural");
	}

	[Test]
	public async Task Separate_SMS_thread_accepts_MM_sid_and_works_when_AmbiguousSmsRecovery_is_disabled()
	{
		const string account = "AC00000000000000000000000000000099";
		const string mmsSid = "MM00000000000000000000000000000099";
		NumberProviderConfig.TwilioAccountSid = account;
		IntakeConfig.SeparateSmsThreadsEnabled = true;
		IntakeConfig.AmbiguousSmsRecoveryEnabled = false;

		var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
		ledger.Setup(x => x.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(true);
		var intake = new Mock<IIntakeService>();
		intake.Setup(x => x.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync(new IntakeResult { DepartmentId = 7, CallId = 321, State = IntakeMessageStates.CallCreated });

		var service = new HostedDispatchAmbiguousSmsService(ledger.Object, new EncryptionService(), intake.Object, TimeProvider.System);
		var number = new DepartmentPhoneNumber
		{
			DepartmentId = 7, PhoneNumber = "+15550000007", Status = (int)DepartmentPhoneNumberStatuses.Active,
			SmsIntakeEnabled = true, SmsCapable = true
		};

		var result = await service.SubmitSeparateReportAsync(number, account, "+15551112222", mmsSid, "NUEVO: Fuga en bomba 3", CancellationToken.None);
		result.Should().Be(HostedDispatchSmsRecoveryResult.Received);
	}

	[Test]
	public void IntakeConversationTexts_localizes_Connected_AssistantFinished_and_Closed_to_Spanish()
	{
		IntakeConversationTexts.Connected("Elena", "es").Should().Contain("Ahora está conectado con Elena");
		IntakeConversationTexts.AssistantFinished("Planta Norte", "es").Should().Contain("Gracias");
		IntakeConversationTexts.Closed("Planta Norte", "es").Should().Contain("Esta conversación de texto ha finalizado");
	}

	private sealed class StubHandler(Action<string, XElement> capture) : HttpMessageHandler
	{
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var root = XElement.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
			capture(root.Attribute(XNamespace.Xml + "lang")?.Value, root.Element(root.Name.Namespace + "voice"));
			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xFE, 0x7F, 0x7E]) };
		}
	}
}
