using System;
using System.Text.Json.Serialization;

namespace Resgrid.Model;

public enum HostedVoiceStep
{
	ProcessingNotice,
	RecordingNotice,
	Ready,
	Streaming,
	Captured,
	Answered,
	OriginalOnly,
	SpokenReplyNotice,
	GuidedCompleted,
	CaptionsNotice,
	LiveAssistanceReady
}

public sealed record HostedVoiceNotice(string Text, string AudioUrl);
public sealed record HostedVoiceKeypadChoice(string Digit, string Label, string Destination);

public sealed record HostedVoiceQuestion(string Key, string Label, string AudioUrl,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Destination = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostedVoiceKeypadChoice[] Choices = null)
{
	[JsonIgnore]
	public bool UsesKeypad => Choices is { Length: > 0 };
}

public static class HostedVoiceConsentCopy
{
	public static string Processing(string language) => language switch
	{
		"en" => "If life or property is in immediate danger, follow your site emergency procedure now. Press 0 for a dispatcher. Automated questions use Deepgram to recognize speech and Microsoft Azure to translate text. These services can make mistakes or stop working. Press 1 to review the separate recording choice, or 0 to continue without automated assistance.",
		"es" => "Si hay un peligro inmediato para la vida o los bienes, sigue ahora el procedimiento de emergencia del sitio. Marca 0 para hablar con un operador. Las preguntas automáticas usan Deepgram para reconocer la voz y Microsoft Azure para traducir el texto. Estos servicios pueden equivocarse o dejar de funcionar. Marca 1 para escuchar la opción de grabación por separado, o 0 para continuar sin asistencia automática.",
		_ => null
	};

	public static string Recording(string language) => language switch
	{
		"en" => "Resgrid will keep the audio of your answers and the resulting text with your report. Press 1 if you agree to recording and want the automated questions. Press 0 to reach a dispatcher without this recording. You can press 0 during an answer to stop assistance.",
		"es" => "Resgrid conservará el audio de tus respuestas y el texto resultante con tu aviso. Marca 1 si aceptas la grabación y quieres las preguntas automáticas. Marca 0 para hablar con un operador sin esta grabación. Durante una respuesta puedes marcar 0 para detener la asistencia.",
		_ => null
	};

	public static string SpokenReplies(string language, bool guided = true) => (language, guided) switch
	{
		("en", true) => "The dispatcher can use Microsoft Azure to translate their typed replies and turn them into spoken audio for you. Press 1 to allow this, 2 to continue the questions without spoken replies, or 0 for a dispatcher without assistance.",
		("es", true) => "El operador puede usar Microsoft Azure para traducir las respuestas que escriba y reproducirlas en voz para ti. Marca 1 para permitirlo, 2 para seguir con las preguntas sin respuestas habladas, o 0 para hablar con un operador sin asistencia.",
		("en", false) => "If life or property is in immediate danger, follow your site emergency procedure now. Press 0 for a dispatcher without assistance. The dispatcher can use Microsoft Azure to translate typed replies and play them as speech. Resgrid keeps the replies and audio with the report. The service can be wrong or unavailable. Press 1 to allow spoken replies, or 2 to decline and continue to dispatch.",
		("es", false) => "Si hay un peligro inmediato para la vida o los bienes, sigue ahora el procedimiento de emergencia del sitio. Marca 0 para hablar con un operador sin asistencia. El operador puede usar Microsoft Azure para traducir sus respuestas escritas y reproducirlas en voz. Resgrid conserva las respuestas y el audio con el aviso. El servicio puede fallar o equivocarse. Marca 1 para permitir las respuestas habladas, o 2 para rechazarlas y continuar con el operador.",
		_ => null
	};

	public static string Captions(string language, bool guided = true) => (language, guided) switch
	{
		("en", true) => "If the dispatcher turns on captions, Deepgram receives your side of the call and Microsoft Azure translates the captions. Resgrid keeps that audio and the captions with the report. Press 1 to allow captions, 2 to continue without them, or 0 for a dispatcher without assistance.",
		("es", true) => "Si el operador activa los subtítulos, Deepgram recibe tu voz de la llamada y Microsoft Azure traduce los subtítulos. Resgrid conserva ese audio y los subtítulos con el aviso. Marca 1 para permitir los subtítulos, 2 para continuar sin ellos, o 0 para hablar con un operador sin asistencia.",
		("en", false) => "If life or property is in immediate danger, follow your site emergency procedure now. Press 0 for a dispatcher without assistance. If the dispatcher turns on captions, Deepgram receives your voice and Microsoft Azure translates the captions. Resgrid keeps that audio and the captions with the report. These services can be wrong or unavailable. Press 1 to allow captions and recording, or 2 to decline and continue.",
		("es", false) => "Si hay un peligro inmediato para la vida o los bienes, sigue ahora el procedimiento de emergencia del sitio. Marca 0 para hablar con un operador sin asistencia. Si el operador activa los subtítulos, Deepgram recibe tu voz y Microsoft Azure traduce los subtítulos. Resgrid conserva ese audio y los subtítulos con el aviso. Estos servicios pueden fallar o equivocarse. Marca 1 para permitir los subtítulos y la grabación, o 2 para rechazarlos y continuar.",
		_ => null
	};
}

/// <summary>An immutable set of reviewed prompts and recognition terms for a selected number and language.</summary>
public sealed record HostedVoiceProfile(int DepartmentId, string NumberId, string Language, string DispatcherLanguage,
	HostedVoiceNotice ProcessingNotice, HostedVoiceNotice RecordingNotice, HostedVoiceQuestion[] Questions, string[] Keyterms,
	HostedVoiceNotice SpokenReplyNotice = null, HostedVoiceNotice CaptionsNotice = null)
{
	[JsonIgnore]
	public bool HasGuidedQuestions => Questions is { Length: > 0 };
}

public sealed record HostedVoiceLeg(int DepartmentId, string NumberId, string AccountSid, string CallSid, string From, string To);

public sealed record HostedVoiceAnswer(string Key, string Label, string Original, string Translation,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string SelectedLabel = null);

public static class HostedVoiceBranches
{
	public const int MaximumQuestions = 8;
	public const int MaximumChoices = 4;
	public const string Finish = "finish";
	public const string Dispatcher = "dispatcher";

	// The profile validator permits only forward edges. Every turn is reached at most once per call.
	public static string Next(HostedVoiceProfile profile, int turn, string answer) =>
		(profile.Questions[turn].UsesKeypad
			? Array.Find(profile.Questions[turn].Choices, choice => choice.Digit == answer)?.Destination
			: profile.Questions[turn].Destination)
		?? (turn + 1 < profile.Questions.Length ? profile.Questions[turn + 1].Key : Finish);

	public static int Find(HostedVoiceProfile profile, string key) =>
		Array.FindIndex(profile.Questions, question => string.Equals(question.Key, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Stored in the protected language ledger. Receipts containing audio are never exposed directly by the API.</summary>
public sealed record HostedVoiceIntakeReceipt(HostedVoiceLeg Leg, int Revision, int ApprovalRevision, string ProfileDigest,
	HostedVoiceProfile Profile, HostedVoiceStep Step, string Challenge, int Turn, DateTimeOffset ExpiresOnUtc,
	DateTimeOffset RecordedOnUtc, string StreamSid = null, string Original = null, byte[] Audio = null,
	HostedVoiceAnswer[] Answers = null, string Choice = null, bool SpokenRepliesAllowed = false, bool LiveCaptionsAllowed = false, bool HasCapturedAudio = false)
{
	public HostedVoiceQuestion Question => Turn >= 0 && Profile?.Questions is { } questions && Turn < questions.Length ? questions[Turn] : null;
	[JsonIgnore]
	public bool IsLiveAssistanceReady => Step is HostedVoiceStep.GuidedCompleted or HostedVoiceStep.LiveAssistanceReady;
}

public sealed record HostedDeskVoiceReport(int CallId, string Language, string DispatcherLanguage, HostedVoiceAnswer[] Answers, bool Incomplete);

public sealed record HostedVoiceStreamGrant(HostedVoiceIntakeReceipt Receipt, string DeepgramRegion, string AzureTranslatorRegion,
	bool SendKeyterms);

public sealed record HostedVoiceProfileEditor(int Revision, HostedVoiceProfile[] Profiles, string ReviewDigest, string PublishedDigest, bool CanRestore = false);
