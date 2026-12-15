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
	LiveAssistanceReady,
	RetryQuestion,
	ReadbackPending,
	PreparingReadback,
	ConfirmingAnswer,
	AwaitingLiveOverflow,
	CarrierRecordingNotice
}

public sealed record HostedVoiceNotice(string Text, string AudioUrl);
public sealed record HostedVoiceKeypadChoice(string Digit, string Label, string Destination,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Value = null);

public sealed record HostedVoiceQuestion(string Key, string Label, string AudioUrl,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Destination = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostedVoiceKeypadChoice[] Choices = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? KeypadRetries = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostedVoiceQuestionSettings Settings = null)
{
	[JsonIgnore]
	public bool UsesKeypad => Choices is { Length: > 0 };
	[JsonIgnore]
	public int ResponseSeconds => Settings?.TimeoutSeconds ?? (UsesKeypad ? 7 : 16);
	[JsonIgnore]
	public int ResponseRetries => Settings?.Retries ?? (Settings?.ConfirmAnswer == true ? 1 : 0);
}

public static class HostedVoiceConsentCopy
{
	public static string Processing(string language) => language switch
	{
		"en" => "If life or property is in immediate danger, follow your site emergency procedure now. Press 0 for a dispatcher. Automated questions use Deepgram to recognize speech and Microsoft Azure to translate text. These services can make mistakes or stop working. Press 1 to review the separate recording choice, or 0 to continue without automated assistance.",
		"es" => "Si hay un peligro inmediato para la vida o los bienes, sigue ahora el procedimiento de emergencia del sitio. Marca 0 para hablar con un operador. Las preguntas automáticas usan Deepgram para reconocer la voz y Microsoft Azure para traducir el texto. Estos servicios pueden equivocarse o dejar de funcionar. Marca 1 para escuchar la opción de grabación por separado, o 0 para continuar sin asistencia automática.",
		_ => null
	};

	public static string Processing(string language, bool readback) => (language, readback) switch
	{
		("en", true) => "If life or property is in immediate danger, follow your site emergency procedure now. Press 0 for a dispatcher. Automated questions use Deepgram to recognize speech and Microsoft Azure to translate text and read back proposed answers. These services can make mistakes or stop working. Press 1 to review the separate recording choice, or 0 to continue without automated assistance.",
		("es", true) => "Si hay un peligro inmediato para la vida o los bienes, sigue ahora el procedimiento de emergencia del sitio. Marca 0 para hablar con un operador. Las preguntas automáticas usan Deepgram para reconocer la voz y Microsoft Azure para traducir el texto y leer las respuestas propuestas. Estos servicios pueden equivocarse o dejar de funcionar. Marca 1 para escuchar la opción de grabación por separado, o 0 para hablar con un operador sin asistencia automatizada.",
		_ => Processing(language)
	};

	public static string Recording(string language) => language switch
	{
		"en" => "Resgrid will keep the audio of your answers and the resulting text with your report. Press 1 if you agree to recording and want the automated questions. Press 0 to reach a dispatcher without this recording. You can press 0 during an answer to stop assistance.",
		"es" => "Resgrid conservará el audio de tus respuestas y el texto resultante con tu aviso. Marca 1 si aceptas la grabación y quieres las preguntas automáticas. Marca 0 para hablar con un operador sin esta grabación. Durante una respuesta puedes marcar 0 para detener la asistencia.",
		_ => null
	};

	public static string CarrierRecording(string language) => language switch
	{
		"en" => "With your permission, Twilio will record your side of this call, including after a dispatcher joins or changes. Resgrid saves it with your report. Press 1 to allow this recording, 2 to continue without it, or 0 for a dispatcher. To stop recording later, press 0 during the questions or tell the dispatcher.",
		"es" => "Con tu permiso, Twilio grabará tu parte de esta llamada, incluso después de que se una o cambie el operador. Resgrid guardará la grabación con tu aviso. Marca 1 para permitir esta grabación, 2 para continuar sin ella o 0 para hablar con un operador. Para detener la grabación, marca 0 durante las preguntas o avisa al operador.",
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
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string Id { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public HostedVoiceProfileRouting Routing { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public HostedVoiceKeytermSet[] ScopedKeyterms { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public HostedVoiceGlossaryTerm[] Glossary { get; init; }

	[JsonIgnore]
	public bool HasGuidedQuestions => Questions is { Length: > 0 };
	[JsonIgnore]
	public bool UsesReadback => Array.Exists(Questions ?? [], question => question?.Settings?.ConfirmAnswer == true);
}

public sealed record HostedVoiceLeg(int DepartmentId, string NumberId, string AccountSid, string CallSid, string From, string To);

public sealed record HostedVoiceAnswer(string Key, string Label, string Original, string Translation,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string SelectedLabel = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Field = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Value = null,
	[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Outcome = null);

public static class HostedVoiceBranches
{
	public const int MaximumQuestions = 8;
	public const int MaximumChoices = 4;
	public const int MaximumKeypadRetries = 2;
	public const int MaximumRules = 5;
	public const string Finish = "finish";
	public const string Dispatcher = "dispatcher";

	// The profile validator permits only forward edges. Every turn is reached at most once per call.
	public static string Next(HostedVoiceProfile profile, int turn, string answer) =>
		(profile.Questions[turn].UsesKeypad
			? Array.Find(profile.Questions[turn].Choices, choice => choice.Digit == answer)?.Destination : null)
		?? profile.Questions[turn].Destination
		?? (turn + 1 < profile.Questions.Length ? profile.Questions[turn + 1].Key : Finish);

	public static int Find(HostedVoiceProfile profile, string key) =>
		Array.FindIndex(profile.Questions, question => string.Equals(question.Key, key, StringComparison.OrdinalIgnoreCase));

	public static string Destination(HostedVoiceProfile profile, int turn, HostedVoiceAnswer answer)
	{
		if (answer == null)
			return Dispatcher;

		var rules = profile.Questions[turn].Settings?.Branches ?? [];
		var matched = answer.Outcome is HostedVoiceOutcomes.Answered or HostedVoiceOutcomes.Confirmed && answer.Value != null
			? Array.Find(rules, rule => rule?.Value != null && string.Equals(rule.Value, answer.Value, StringComparison.OrdinalIgnoreCase)) : null;
		return matched?.Destination ?? Array.Find(rules, rule => rule?.Outcome != null && rule.Outcome == answer.Outcome)?.Destination ??
			(answer.Outcome is HostedVoiceOutcomes.TimedOut or HostedVoiceOutcomes.Invalid or HostedVoiceOutcomes.RecognitionFailed or HostedVoiceOutcomes.Unconfirmed
				? Dispatcher : Next(profile, turn, answer.Original));
	}
}

/// <summary>Stored in the protected language ledger. Receipts containing audio are never exposed directly by the API.</summary>
public sealed record HostedVoiceIntakeReceipt(HostedVoiceLeg Leg, int Revision, int ApprovalRevision, string ProfileDigest,
	HostedVoiceProfile Profile, HostedVoiceStep Step, string Challenge, int Turn, DateTimeOffset ExpiresOnUtc,
	DateTimeOffset RecordedOnUtc, string StreamSid = null, string Original = null, byte[] Audio = null,
	HostedVoiceAnswer[] Answers = null, string Choice = null, bool SpokenRepliesAllowed = false, bool LiveCaptionsAllowed = false, bool HasCapturedAudio = false)
{
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int KeypadRetriesUsed { get; init; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public PrivateDispatchSiteRoute Site { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string OverflowItemId { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[] RequestedKeyterms { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int QuestionRetriesUsed { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public HostedVoiceAnswer Candidate { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public byte[] ReadbackAudio { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool HasReadbackCandidate { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool ReadbackFetched { get; init; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public HostedVoiceNotice CarrierRecordingNotice { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public int? CarrierRecordingConsentRevision { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public DateTimeOffset? CarrierWithdrawalRequestedOnUtc { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool HasCarrierAudio { get; init; }

	public HostedVoiceQuestion Question => Turn >= 0 && Profile?.Questions is { } questions && Turn < questions.Length ? questions[Turn] : null;
	[JsonIgnore]
	public bool IsLiveAssistanceReady => Step is HostedVoiceStep.GuidedCompleted or HostedVoiceStep.LiveAssistanceReady;
	[JsonIgnore]
	public bool HasGuidedReport => HasCarrierAudio || Profile?.HasGuidedQuestions == true && (HasCapturedAudio || HasReadbackCandidate ||
		Array.Exists(Answers ?? [], answer => answer.Original != null || answer.Outcome == HostedVoiceOutcomes.Unknown));
}

public sealed record HostedVoiceReadbackPreparation(HostedVoiceIntakeReceipt Receipt, string Region, string Text);

public sealed record HostedGuidedReportRoute(HostedVoiceLeg Leg, string Language, PrivateDispatchSiteRoute Site);
public sealed record HostedGuidedReportRecovery(int DepartmentId, string SubjectKey);

public sealed record HostedDeskVoiceReport(int CallId, string Language, string DispatcherLanguage, HostedVoiceAnswer[] Answers, bool Incomplete);

public sealed record HostedVoiceStreamGrant(HostedVoiceIntakeReceipt Receipt, string DeepgramRegion, string AzureTranslatorRegion,
	bool SendKeyterms, int? CurrentApprovalRevision = null);

public sealed record HostedVoiceProfileEditor(int Revision, HostedVoiceProfile[] Profiles, string ReviewDigest, string PublishedDigest, bool CanRestore = false)
{
	public PrivateDispatchSiteRoute[] Sites { get; init; } = [];
}
