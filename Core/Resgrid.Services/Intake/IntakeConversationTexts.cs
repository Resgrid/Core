using System;
using System.Linq;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Services.Intake
{
	/// <summary>
	/// The fixed texts Resgrid sends on an intake SMS conversation (plan §8 D15/D16) and the call note prefixes that make each message
	/// read well on any call screen. An explicit Spanish preference can select the reviewed Spanish welcome. Em dashes are kept here and in the notes; the SMS path normalizes them to GSM.
	/// </summary>
	public static class IntakeConversationTexts
	{
		public const string CallerNotePrefix = "Text from caller: ";
		public const string ResgridNotePrefix = "Text to caller (Resgrid): ";
		public const string AssistantNotePrefix = "Text to caller (Enhanced AI): ";
		public const string DispatcherNoteFormat = "Text to caller ({0}): ";
		public const string OptedOutNote = "The caller texted STOP: no more texts will be sent to them and the text conversation was closed.";
		public const string FallbackFirstName = "a dispatcher";

		/// <summary>D15 hand-off welcome, from the master number; Unassisted adds that a dispatcher will reply.</summary>
		public static string Welcome(string departmentName, bool unassisted, string language = null)
		{
			var name = Department(departmentName);
			if (language == "es" || language?.StartsWith("es-", StringComparison.Ordinal) == true)
				return $"{name}: Recibimos su mensaje. Para continuar, responda a este número. " +
					$"Si hay peligro inmediato, llame al {EmergencyNumber()}. Un operador responderá aquí.";
			var text = $"{name}: You texted the dispatch number for {name}. We'll continue on this number — reply here. " +
				$"If this is a life-threatening emergency, call {EmergencyNumber()}.";
			return unassisted ? text + " A dispatcher will reply here." : text;
		}

		private static bool IsSpanish(string language) =>
			string.Equals(language, "es", StringComparison.OrdinalIgnoreCase) ||
			language?.StartsWith("es-", StringComparison.OrdinalIgnoreCase) == true;

		/// <summary>D16: a dispatcher connected (desk accept, "Take conversation", v4).</summary>
		public static string Connected(string firstName, string language = null)
		{
			if (IsSpanish(language))
			{
				var name = string.IsNullOrWhiteSpace(firstName) ? "un operador" : firstName.Trim();
				return $"Ahora está conectado con {name}. Por favor describa la situación que tiene y su ubicación.";
			}
			return $"You are now connected with {(string.IsNullOrWhiteSpace(firstName) ? FallbackFirstName : firstName.Trim())}. " +
				"Please describe the situation you are having and your location.";
		}

		public static string SeparateWelcome(string language) => IsSpanish(language)
			? $"Recibimos su nuevo reporte. Si hay peligro inmediato, llame al {EmergencyNumber()}."
			: $"We received your new report. If there is immediate danger, call {EmergencyNumber()}.";

		/// <summary>
		/// D16: Enhanced AI finished (done, turn limit, wants a dispatcher, or the model is unavailable). It always repeats the emergency number:
		/// the model may hand over because the texter is in danger without saying so itself.
		/// </summary>
		public static string AssistantFinished(string departmentName, string language = null) => IsSpanish(language)
			? $"Gracias — el despacho de {(string.IsNullOrWhiteSpace(departmentName) ? "su departamento" : departmentName.Trim())} tiene su información. Un operador puede escribirle aquí. " +
				$"Si hay una emergencia con peligro para la vida, llame al {EmergencyNumber()}."
			: $"Thanks — {(string.IsNullOrWhiteSpace(departmentName) ? "the department's" : departmentName.Trim())} dispatch has your information. A dispatcher may text you here. " +
				$"If this is a life-threatening emergency, call {EmergencyNumber()}.";

		/// <summary>A dispatcher closed the conversation and chose to tell the texter.</summary>
		public static string Closed(string departmentName, string language = null) => IsSpanish(language)
			? $"{Department(departmentName)}: Esta conversación de texto ha finalizado. Si hay una emergencia con peligro para la vida, llame al {EmergencyNumber()}."
			: $"{Department(departmentName)}: This text conversation has ended. If this is a life-threatening emergency, call {EmergencyNumber()}.";

		/// <summary>
		/// "Text to caller ({name}): ". A name holding the "): " that ends the label would make <see cref="StripPrefix"/> stop inside it and show
		/// the rest of the name as part of the text, so that sequence is broken up in the name.
		/// </summary>
		public static string DispatcherNotePrefix(string firstName) =>
			string.Format(DispatcherNoteFormat, string.IsNullOrWhiteSpace(firstName) ? "Dispatcher" : firstName.Trim().Replace("): ", ") ", StringComparison.Ordinal));

		/// <summary>
		/// The SMS opt-out words: STOP and UNSUBSCRIBE only, whole message, any case (as TextCommandService). END, QUIT and CANCEL carry
		/// other meanings in a conversation ("cancel, it was a false alarm") and never opt out.
		/// </summary>
		public static bool IsOptOut(string text)
		{
			var word = text?.Trim();
			return string.Equals(word, "stop", StringComparison.OrdinalIgnoreCase) || string.Equals(word, "unsubscribe", StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>The message text of a conversation note (prefix removed), or the note unchanged when it has none of ours.</summary>
		public static string StripPrefix(string note)
		{
			if (string.IsNullOrEmpty(note))
				return note;

			foreach (var prefix in new[] { CallerNotePrefix, ResgridNotePrefix, AssistantNotePrefix })
				if (note.StartsWith(prefix, StringComparison.Ordinal))
					return note.Substring(prefix.Length);

			// "Text to caller ({name}): "
			const string start = "Text to caller (";
			if (note.StartsWith(start, StringComparison.Ordinal))
			{
				var end = note.IndexOf("): ", start.Length, StringComparison.Ordinal);
				if (end > 0 && end - start.Length <= 120)
					return note.Substring(end + 3);
			}

			return note;
		}

		/// <summary>A profile first name fit for a text: control characters removed, at most 40 characters; null when unusable.</summary>
		public static string SafeFirstName(string firstName)
		{
			if (string.IsNullOrWhiteSpace(firstName) || ProtectedDataEnvelope.IsEnveloped(firstName) ||
				string.Equals(firstName.Trim(), ProtectedDataEnvelope.RedactionValue, StringComparison.Ordinal))
				return null;

			var clean = new string(firstName.Where(c => !char.IsControl(c)).ToArray()).Trim();
			if (clean.Length == 0)
				return null;
			return clean.Length <= 40 ? clean : clean.Substring(0, 40).Trim();
		}

		private static string Department(string departmentName) => string.IsNullOrWhiteSpace(departmentName) ? "Dispatch" : departmentName.Trim();

		private static string EmergencyNumber() => Resgrid.Model.EmergencyNumber.Current;
	}
}
