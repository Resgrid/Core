using System;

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
	CaptionsNotice
}

public sealed record HostedVoiceNotice(string Text, string AudioUrl);
public sealed record HostedVoiceQuestion(string Key, string Label, string AudioUrl);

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

	public static string SpokenReplies(string language) => language switch
	{
		"en" => "The dispatcher can use Microsoft Azure to translate their typed replies and turn them into spoken audio for you. Press 1 to allow this, 2 to continue the questions without spoken replies, or 0 for a dispatcher without assistance.",
		"es" => "El operador puede usar Microsoft Azure para traducir las respuestas que escriba y reproducirlas en voz para ti. Marca 1 para permitirlo, 2 para seguir con las preguntas sin respuestas habladas, o 0 para hablar con un operador sin asistencia.",
		_ => null
	};

	public static string Captions(string language) => language switch
	{
		"en" => "If the dispatcher turns on captions, Deepgram receives your side of the call and Microsoft Azure translates the captions. Resgrid keeps that audio and the captions with the report. Press 1 to allow captions, 2 to continue without them, or 0 for a dispatcher without assistance.",
		"es" => "Si el operador activa los subtítulos, Deepgram recibe tu voz de la llamada y Microsoft Azure traduce los subtítulos. Resgrid conserva ese audio y los subtítulos con el aviso. Marca 1 para permitir los subtítulos, 2 para continuar sin ellos, o 0 para hablar con un operador sin asistencia.",
		_ => null
	};
}

/// <summary>An immutable set of reviewed prompts and recognition terms for a selected number and language.</summary>
public sealed record HostedVoiceProfile(int DepartmentId, string NumberId, string Language, string DispatcherLanguage,
	HostedVoiceNotice ProcessingNotice, HostedVoiceNotice RecordingNotice, HostedVoiceQuestion[] Questions, string[] Keyterms,
	HostedVoiceNotice SpokenReplyNotice = null, HostedVoiceNotice CaptionsNotice = null);

public sealed record HostedVoiceLeg(int DepartmentId, string NumberId, string AccountSid, string CallSid, string From, string To);

public sealed record HostedVoiceAnswer(string Key, string Label, string Original, string Translation);

/// <summary>Stored in the protected language ledger. Receipts containing audio are never exposed directly by the API.</summary>
public sealed record HostedVoiceIntakeReceipt(HostedVoiceLeg Leg, int Revision, int ApprovalRevision, string ProfileDigest,
	HostedVoiceProfile Profile, HostedVoiceStep Step, string Challenge, int Turn, DateTimeOffset ExpiresOnUtc,
	DateTimeOffset RecordedOnUtc, string StreamSid = null, string Original = null, byte[] Audio = null,
	HostedVoiceAnswer[] Answers = null, string Choice = null, bool SpokenRepliesAllowed = false, bool LiveCaptionsAllowed = false)
{
	public HostedVoiceQuestion Question => Turn >= 0 && Turn < Profile.Questions.Length ? Profile.Questions[Turn] : null;
}

public sealed record HostedVoiceStreamGrant(HostedVoiceIntakeReceipt Receipt, string DeepgramRegion, string AzureTranslatorRegion,
	bool SendKeyterms);

public sealed record HostedVoiceProfileEditor(int Revision, HostedVoiceProfile[] Profiles, string ReviewDigest, string PublishedDigest);
