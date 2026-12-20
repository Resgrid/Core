using System;
using System.Collections.Generic;

namespace Resgrid.Chatbot.Localization
{
	/// <summary>
	/// Culture-explicit string resources for chatbot responses. Unlike the web app's
	/// <c>IStringLocalizer</c> (which keys off the request thread culture), the chatbot must render in the
	/// *target user's* preferred language (from <c>UserProfile.Language</c>, carried on
	/// <c>ChatbotSession.Culture</c>), so lookups take an explicit culture and fall back to English.
	///
	/// English values intentionally match the handlers' original literals so behavior (and tests) are
	/// unchanged for English. Add new keys here and translate them across the supported cultures; a
	/// missing culture for a key falls back to English, and a missing key surfaces the key name.
	/// </summary>
	public static class ChatbotResources
	{
		private static readonly HashSet<string> _supported =
			new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en", "es", "sv", "de", "fr", "it", "pl", "uk", "ar" };

		public static string NormalizeCulture(string language)
		{
			if (string.IsNullOrWhiteSpace(language))
				return "en";

			var lang = language.Trim();
			var sep = lang.IndexOfAny(new[] { '-', '_' });
			if (sep > 0)
				lang = lang.Substring(0, sep);
			lang = lang.ToLowerInvariant();

			return _supported.Contains(lang) ? lang : "en";
		}

		public static string Get(string key, string culture, params object[] args)
		{
			var c = NormalizeCulture(culture);

			string value = null;
			if (_table.TryGetValue(key, out var byCulture))
			{
				if (!byCulture.TryGetValue(c, out value))
					byCulture.TryGetValue("en", out value);
			}

			value ??= key;

			if (args != null && args.Length > 0)
			{
				try { value = string.Format(value, args); }
				catch { /* malformed format string — return the unformatted text rather than throw */ }
			}

			return value;
		}

		/// <summary>True if <paramref name="text"/> is an affirmative ("yes") confirmation in the given culture.</summary>
		public static bool IsAffirmative(string text, string culture) => MatchesConfirmationToken(text, culture, "Confirm_YesTokens");

		/// <summary>True if <paramref name="text"/> is a negative ("no"/"cancel") confirmation in the given culture.</summary>
		public static bool IsNegative(string text, string culture) => MatchesConfirmationToken(text, culture, "Confirm_NoTokens");

		// Matches the trimmed input against the comma-separated token list for the key. The English tokens
		// are always accepted (commands are English today, so "yes"/"no" must keep working in every locale)
		// alongside the locale's own words, letting non-English users confirm in their language too.
		private static bool MatchesConfirmationToken(string text, string culture, string key)
		{
			if (string.IsNullOrWhiteSpace(text))
				return false;

			var input = text.Trim();
			foreach (var token in (Get(key, "en") + "," + Get(key, culture)).Split(','))
			{
				var t = token.Trim();
				if (t.Length > 0 && string.Equals(t, input, StringComparison.OrdinalIgnoreCase))
					return true;
			}

			return false;
		}

		private static Dictionary<string, string> L(string en, string es, string sv, string de, string fr, string it, string pl, string uk, string ar)
			=> new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["en"] = en, ["es"] = es, ["sv"] = sv, ["de"] = de, ["fr"] = fr, ["it"] = it, ["pl"] = pl, ["uk"] = uk, ["ar"] = ar
			};

		private static Dictionary<string, string> EnOnly(string en)
			=> new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = en };

		// Command tokens inside examples (e.g. '#42', 'reply yes to #42', 'send message to [name]: [message]')
		// stay in English because the classifier only recognizes English commands today.
		private static readonly Dictionary<string, Dictionary<string, string>> _table =
			new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
		{
			// ---- ConversationEngine (multi-turn continuation, confirmation, parameter prompts) ----

			// Comma-separated confirmation tokens. Command words double as classifier tokens, so the
			// English set is always honored (see MatchesConfirmationToken); the locale entries add native words.
			["Confirm_YesTokens"] = L(
				"yes,y,confirm,ok",
				"sí,si,s,confirmar,vale,ok",
				"ja,j,bekräfta,ok",
				"ja,j,bestätigen,ok",
				"oui,o,confirmer,ok",
				"sì,si,s,conferma,ok",
				"tak,t,potwierdzam,ok",
				"так,т,підтвердити,ok",
				"نعم,تأكيد,موافق,حسنا"),

			["Confirm_NoTokens"] = L(
				"no,n,cancel",
				"no,n,cancelar",
				"nej,n,avbryt",
				"nein,n,abbrechen",
				"non,n,annuler",
				"no,n,annulla",
				"nie,n,anuluj",
				"ні,н,скасувати",
				"لا,إلغاء"),

			["Conv_Confirmed"] = L(
				"Confirmed.",
				"Confirmado.",
				"Bekräftat.",
				"Bestätigt.",
				"Confirmé.",
				"Confermato.",
				"Potwierdzono.",
				"Підтверджено.",
				"تم التأكيد."),

			["Conv_Cancelled"] = L(
				"Cancelled.",
				"Cancelado.",
				"Avbruten.",
				"Abgebrochen.",
				"Annulé.",
				"Annullato.",
				"Anulowano.",
				"Скасовано.",
				"تم الإلغاء."),

			["Conv_ConfirmPrompt"] = L(
				"Please reply YES to confirm or NO to cancel.",
				"Responde SÍ para confirmar o NO para cancelar.",
				"Svara JA för att bekräfta eller NEJ för att avbryta.",
				"Antworten Sie mit JA zum Bestätigen oder NEIN zum Abbrechen.",
				"Répondez OUI pour confirmer ou NON pour annuler.",
				"Rispondi SÌ per confermare o NO per annullare.",
				"Odpowiedz TAK, aby potwierdzić, lub NIE, aby anulować.",
				"Відповідайте ТАК, щоб підтвердити, або НІ, щоб скасувати.",
				"أرسل نعم للتأكيد أو لا للإلغاء."),

			["Conv_ProcessingLinkingCode"] = L(
				"Processing your linking code...",
				"Procesando tu código de vinculación...",
				"Bearbetar din länkningskod...",
				"Ihr Verknüpfungscode wird verarbeitet...",
				"Traitement de votre code de liaison...",
				"Elaborazione del codice di collegamento...",
				"Przetwarzanie kodu łączenia...",
				"Обробка вашого коду прив'язки...",
				"جارٍ معالجة رمز الربط الخاص بك..."),

			["Conv_ReceivedProcessing"] = L(
				"Received. Processing your request...",
				"Recibido. Procesando tu solicitud...",
				"Mottaget. Bearbetar din begäran...",
				"Empfangen. Ihre Anfrage wird verarbeitet...",
				"Reçu. Traitement de votre demande...",
				"Ricevuto. Elaborazione della tua richiesta...",
				"Odebrano. Przetwarzanie żądania...",
				"Отримано. Обробка вашого запиту...",
				"تم الاستلام. جارٍ معالجة طلبك..."),

			["Conv_PromptSendMessageTo"] = L(
				"What message should I send to {0}?",
				"¿Qué mensaje debo enviar a {0}?",
				"Vilket meddelande ska jag skicka till {0}?",
				"Welche Nachricht soll ich an {0} senden?",
				"Quel message dois-je envoyer à {0} ?",
				"Quale messaggio devo inviare a {0}?",
				"Jaką wiadomość mam wysłać do {0}?",
				"Яке повідомлення надіслати {0}?",
				"ما الرسالة التي يجب أن أرسلها إلى {0}؟"),

			["Conv_PromptSendMessage"] = L(
				"Who would you like to send a message to, and what should it say?",
				"¿A quién quieres enviar un mensaje y qué debe decir?",
				"Vem vill du skicka ett meddelande till och vad ska det stå?",
				"An wen möchten Sie eine Nachricht senden und was soll darin stehen?",
				"À qui souhaitez-vous envoyer un message et que doit-il dire ?",
				"A chi vuoi inviare un messaggio e cosa deve dire?",
				"Do kogo chcesz wysłać wiadomość i co ma zawierać?",
				"Кому ви хочете надіслати повідомлення і що в ньому написати?",
				"إلى من تريد إرسال رسالة، وماذا يجب أن تقول؟"),

			// Status/staffing option lines stay in English: the numbers and English names are the
			// command tokens the classifier/handlers match; only the leading question is translated.
			["Conv_PromptSetStatus"] = L(
				"Which status? Text a number or name:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"¿Qué estado? Escribe un número o nombre:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Vilken status? Skriv en siffra eller ett namn:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Welcher Status? Senden Sie eine Nummer oder einen Namen:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Quel statut ? Envoyez un numéro ou un nom :\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Quale stato? Scrivi un numero o un nome:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Jaki status? Wpisz numer lub nazwę:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"Який статус? Надішліть номер або назву:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By",
				"ما الحالة؟ أرسل رقمًا أو اسمًا:\n(1) Responding\n(2) Not Responding\n(3) On Scene\n(4) Standing By"),

			["Conv_PromptSetStaffing"] = L(
				"Which staffing level? Text a number or name:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"¿Qué nivel de personal? Escribe un número o nombre:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Vilken bemanningsnivå? Skriv en siffra eller ett namn:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Welche Personalstufe? Senden Sie eine Nummer oder einen Namen:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Quel niveau d'effectif ? Envoyez un numéro ou un nom :\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Quale livello di personale? Scrivi un numero o un nome:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Jaki poziom obsady? Wpisz numer lub nazwę:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"Який рівень укомплектування? Надішліть номер або назву:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift",
				"ما مستوى التوظيف؟ أرسل رقمًا أو اسمًا:\n(S1) Available\n(S2) Delayed\n(S3) Unavailable\n(S4) Committed\n(S5) On Shift"),

			["Conv_PromptDispatchCall"] = L(
				"Please provide the call details (e.g., 'Structure fire at 123 Main St')",
				"Proporciona los detalles de la llamada (p. ej., 'Structure fire at 123 Main St')",
				"Ange samtalsuppgifterna (t.ex. 'Structure fire at 123 Main St')",
				"Bitte geben Sie die Einsatzdetails an (z. B. 'Structure fire at 123 Main St')",
				"Veuillez fournir les détails de l'appel (p. ex. 'Structure fire at 123 Main St')",
				"Fornisci i dettagli della chiamata (es. 'Structure fire at 123 Main St')",
				"Podaj szczegóły zgłoszenia (np. 'Structure fire at 123 Main St')",
				"Вкажіть деталі виклику (напр., 'Structure fire at 123 Main St')",
				"يرجى تقديم تفاصيل النداء (مثال: 'Structure fire at 123 Main St')"),

			["Conv_PromptCloseCall"] = L(
				"Which call would you like to close? Reply with the call number (e.g., C1445)",
				"¿Qué llamada quieres cerrar? Responde con el número de llamada (p. ej., C1445)",
				"Vilket samtal vill du avsluta? Svara med samtalsnumret (t.ex. C1445)",
				"Welchen Einsatz möchten Sie schließen? Antworten Sie mit der Einsatznummer (z. B. C1445)",
				"Quel appel souhaitez-vous clôturer ? Répondez avec le numéro d'appel (p. ex. C1445)",
				"Quale chiamata vuoi chiudere? Rispondi con il numero della chiamata (es. C1445)",
				"Które zgłoszenie chcesz zamknąć? Odpowiedz numerem zgłoszenia (np. C1445)",
				"Який виклик ви хочете закрити? Відповідайте номером виклику (напр., C1445)",
				"أي نداء تريد إغلاقه؟ أرسل رقم النداء (مثال: C1445)"),

			["Conv_PromptDefault"] = L(
				"Please provide more details.",
				"Proporciona más detalles.",
				"Ange fler detaljer.",
				"Bitte geben Sie weitere Details an.",
				"Veuillez fournir plus de détails.",
				"Fornisci maggiori dettagli.",
				"Podaj więcej szczegółów.",
				"Надайте більше деталей.",
				"يرجى تقديم مزيد من التفاصيل."),

			["Msg_NoUnread"] = L(
				"You have no unread messages.",
				"No tienes mensajes sin leer.",
				"Du har inga olästa meddelanden.",
				"Sie haben keine ungelesenen Nachrichten.",
				"Vous n'avez aucun message non lu.",
				"Non hai messaggi non letti.",
				"Nie masz nieprzeczytanych wiadomości.",
				"У вас немає непрочитаних повідомлень.",
				"ليس لديك رسائل غير مقروءة."),

			["Msg_UnreadCount"] = L(
				"You have {0} unread message(s):",
				"Tienes {0} mensaje(s) sin leer:",
				"Du har {0} oläst(a) meddelande(n):",
				"Sie haben {0} ungelesene Nachricht(en):",
				"Vous avez {0} message(s) non lu(s) :",
				"Hai {0} messaggio/i non letto/i:",
				"Masz {0} nieprzeczytaną(-e) wiadomość(-ci):",
				"У вас {0} непрочитаних повідомлень:",
				"لديك {0} رسالة (رسائل) غير مقروءة:"),

			["Msg_AndMore"] = L(
				"...and {0} more.",
				"...y {0} más.",
				"...och {0} till.",
				"...und {0} weitere.",
				"...et {0} de plus.",
				"...e altri {0}.",
				"...i {0} więcej.",
				"...та ще {0}.",
				"...و{0} أخرى."),

			["Msg_ListReadHint"] = L(
				"Reply '#<number>' to read a message (e.g., '#42').",
				"Responde '#<number>' para leer un mensaje (p. ej., '#42').",
				"Svara '#<number>' för att läsa ett meddelande (t.ex. '#42').",
				"Antworten Sie mit '#<number>', um eine Nachricht zu lesen (z. B. '#42').",
				"Répondez '#<number>' pour lire un message (p. ex. '#42').",
				"Rispondi '#<number>' per leggere un messaggio (es. '#42').",
				"Odpowiedz '#<number>', aby przeczytać wiadomość (np. '#42').",
				"Відповідайте '#<number>', щоб прочитати повідомлення (напр., '#42').",
				"أرسل '#<number>' لقراءة رسالة (مثال: '#42')."),

			["Msg_ListItem"] = EnOnly("#{0} - {1} ({2})"),

			["Msg_NoSubject"] = L(
				"(no subject)",
				"(sin asunto)",
				"(inget ämne)",
				"(kein Betreff)",
				"(sans objet)",
				"(nessun oggetto)",
				"(brak tematu)",
				"(без теми)",
				"(بدون موضوع)"),

			["Msg_ErrorRetrieving"] = L(
				"Error retrieving messages.",
				"Error al recuperar los mensajes.",
				"Det gick inte att hämta meddelanden.",
				"Fehler beim Abrufen der Nachrichten.",
				"Erreur lors de la récupération des messages.",
				"Errore durante il recupero dei messaggi.",
				"Błąd podczas pobierania wiadomości.",
				"Помилка отримання повідомлень.",
				"حدث خطأ أثناء جلب الرسائل."),

			["Msg_SpecifyNumberRead"] = L(
				"Please specify a message number, e.g., '#42'.",
				"Indica un número de mensaje, p. ej., '#42'.",
				"Ange ett meddelandenummer, t.ex. '#42'.",
				"Bitte geben Sie eine Nachrichtennummer an, z. B. '#42'.",
				"Veuillez indiquer un numéro de message, p. ex. '#42'.",
				"Specifica un numero di messaggio, es. '#42'.",
				"Podaj numer wiadomości, np. '#42'.",
				"Вкажіть номер повідомлення, напр., '#42'.",
				"يرجى تحديد رقم الرسالة، مثال: '#42'."),

			["Msg_NotFound"] = L(
				"Message #{0} not found.",
				"Mensaje #{0} no encontrado.",
				"Meddelande #{0} hittades inte.",
				"Nachricht #{0} nicht gefunden.",
				"Message #{0} introuvable.",
				"Messaggio #{0} non trovato.",
				"Nie znaleziono wiadomości #{0}.",
				"Повідомлення #{0} не знайдено.",
				"لم يتم العثور على الرسالة #{0}."),

			["Msg_ReadHeader"] = L(
				"Message #{0}: {1}",
				"Mensaje #{0}: {1}",
				"Meddelande #{0}: {1}",
				"Nachricht #{0}: {1}",
				"Message #{0} : {1}",
				"Messaggio #{0}: {1}",
				"Wiadomość #{0}: {1}",
				"Повідомлення #{0}: {1}",
				"رسالة #{0}: {1}"),

			["Msg_Sent"] = L(
				"Sent: {0}",
				"Enviado: {0}",
				"Skickat: {0}",
				"Gesendet: {0}",
				"Envoyé : {0}",
				"Inviato: {0}",
				"Wysłano: {0}",
				"Надіслано: {0}",
				"أُرسلت: {0}"),

			["Msg_ReadFooter"] = L(
				"Reply 'reply yes to #{0}' to respond, or 'delete #{0}' to remove it.",
				"Responde 'reply yes to #{0}' para responder, o 'delete #{0}' para eliminarla.",
				"Svara 'reply yes to #{0}' för att svara, eller 'delete #{0}' för att ta bort den.",
				"Antworten Sie mit 'reply yes to #{0}', um zu antworten, oder 'delete #{0}', um sie zu entfernen.",
				"Répondez 'reply yes to #{0}' pour répondre, ou 'delete #{0}' pour la supprimer.",
				"Rispondi 'reply yes to #{0}' per rispondere, oppure 'delete #{0}' per eliminarla.",
				"Odpowiedz 'reply yes to #{0}', aby odpowiedzieć, lub 'delete #{0}', aby ją usunąć.",
				"Відповідайте 'reply yes to #{0}', щоб відповісти, або 'delete #{0}', щоб видалити.",
				"أرسل 'reply yes to #{0}' للرد، أو 'delete #{0}' لحذفها."),

			["Msg_ErrorRetrievingOne"] = L(
				"Error retrieving the message.",
				"Error al recuperar el mensaje.",
				"Det gick inte att hämta meddelandet.",
				"Fehler beim Abrufen der Nachricht.",
				"Erreur lors de la récupération du message.",
				"Errore durante il recupero del messaggio.",
				"Błąd podczas pobierania wiadomości.",
				"Помилка отримання повідомлення.",
				"حدث خطأ أثناء جلب الرسالة."),

			["Msg_SpecifyNumberDelete"] = L(
				"Please specify a message number, e.g., 'delete #42'.",
				"Indica un número de mensaje, p. ej., 'delete #42'.",
				"Ange ett meddelandenummer, t.ex. 'delete #42'.",
				"Bitte geben Sie eine Nachrichtennummer an, z. B. 'delete #42'.",
				"Veuillez indiquer un numéro de message, p. ex. 'delete #42'.",
				"Specifica un numero di messaggio, es. 'delete #42'.",
				"Podaj numer wiadomości, np. 'delete #42'.",
				"Вкажіть номер повідомлення, напр., 'delete #42'.",
				"يرجى تحديد رقم الرسالة، مثال: 'delete #42'."),

			["Msg_Deleted"] = L(
				"Message #{0} deleted.",
				"Mensaje #{0} eliminado.",
				"Meddelande #{0} borttaget.",
				"Nachricht #{0} gelöscht.",
				"Message #{0} supprimé.",
				"Messaggio #{0} eliminato.",
				"Wiadomość #{0} usunięta.",
				"Повідомлення #{0} видалено.",
				"تم حذف الرسالة #{0}."),

			["Msg_ErrorDeleting"] = L(
				"Error deleting the message.",
				"Error al eliminar el mensaje.",
				"Det gick inte att ta bort meddelandet.",
				"Fehler beim Löschen der Nachricht.",
				"Erreur lors de la suppression du message.",
				"Errore durante l'eliminazione del messaggio.",
				"Błąd podczas usuwania wiadomości.",
				"Помилка видалення повідомлення.",
				"حدث خطأ أثناء حذف الرسالة."),

			["Msg_RespondUsage"] = L(
				"Usage: 'reply yes to #42'.",
				"Uso: 'reply yes to #42'.",
				"Användning: 'reply yes to #42'.",
				"Verwendung: 'reply yes to #42'.",
				"Utilisation : 'reply yes to #42'.",
				"Uso: 'reply yes to #42'.",
				"Użycie: 'reply yes to #42'.",
				"Використання: 'reply yes to #42'.",
				"الاستخدام: 'reply yes to #42'."),

			["Msg_ResponseRecorded"] = L(
				"Response '{0}' recorded for message #{1}.",
				"Respuesta '{0}' registrada para el mensaje #{1}.",
				"Svaret '{0}' har registrerats för meddelande #{1}.",
				"Antwort '{0}' für Nachricht #{1} gespeichert.",
				"Réponse '{0}' enregistrée pour le message #{1}.",
				"Risposta '{0}' registrata per il messaggio #{1}.",
				"Odpowiedź '{0}' zapisana dla wiadomości #{1}.",
				"Відповідь '{0}' збережено для повідомлення #{1}.",
				"تم تسجيل الرد '{0}' للرسالة #{1}."),

			["Msg_ErrorResponding"] = L(
				"Error responding to the message.",
				"Error al responder al mensaje.",
				"Det gick inte att svara på meddelandet.",
				"Fehler beim Beantworten der Nachricht.",
				"Erreur lors de la réponse au message.",
				"Errore durante la risposta al messaggio.",
				"Błąd podczas odpowiadania na wiadomość.",
				"Помилка відповіді на повідомлення.",
				"حدث خطأ أثناء الرد على الرسالة."),

			["Msg_SendUsage"] = L(
				"Usage: 'send message to [name]: [message]' (e.g., 'send message to John Smith: running late').",
				"Uso: 'send message to [name]: [message]' (p. ej., 'send message to John Smith: running late').",
				"Användning: 'send message to [name]: [message]' (t.ex. 'send message to John Smith: running late').",
				"Verwendung: 'send message to [name]: [message]' (z. B. 'send message to John Smith: running late').",
				"Utilisation : 'send message to [name]: [message]' (p. ex. 'send message to John Smith: running late').",
				"Uso: 'send message to [name]: [message]' (es. 'send message to John Smith: running late').",
				"Użycie: 'send message to [name]: [message]' (np. 'send message to John Smith: running late').",
				"Використання: 'send message to [name]: [message]' (напр., 'send message to John Smith: running late').",
				"الاستخدام: 'send message to [name]: [message]' (مثال: 'send message to John Smith: running late')."),

			["Msg_NoSingleMatch"] = L(
				"I couldn't find a single match for '{0}'. Try their full name.",
				"No encontré una coincidencia única para '{0}'. Prueba con su nombre completo.",
				"Jag hittade ingen unik träff för '{0}'. Försök med deras fullständiga namn.",
				"Ich konnte keine eindeutige Übereinstimmung für '{0}' finden. Versuchen Sie den vollständigen Namen.",
				"Je n'ai pas trouvé de correspondance unique pour '{0}'. Essayez avec leur nom complet.",
				"Non ho trovato una corrispondenza univoca per '{0}'. Prova con il nome completo.",
				"Nie znalazłem jednoznacznego dopasowania dla '{0}'. Spróbuj podać pełne imię i nazwisko.",
				"Не вдалося знайти єдиний збіг для '{0}'. Спробуйте вказати повне ім'я.",
				"لم أتمكن من العثور على تطابق واحد لـ '{0}'. حاول استخدام الاسم الكامل."),

			["Msg_MessageSent"] = L(
				"Message sent to {0}.",
				"Mensaje enviado a {0}.",
				"Meddelandet skickades till {0}.",
				"Nachricht an {0} gesendet.",
				"Message envoyé à {0}.",
				"Messaggio inviato a {0}.",
				"Wiadomość wysłana do {0}.",
				"Повідомлення надіслано до {0}.",
				"تم إرسال الرسالة إلى {0}."),

			["Msg_SendLimitReached"] = L(
				"Your department has reached its message sending limit for now, so this message was not sent. Try again later.",
				"Su departamento ha alcanzado por ahora su límite de envío de mensajes, así que este mensaje no se envió. Inténtelo de nuevo más tarde.",
				"Din avdelning har nått sin gräns för att skicka meddelanden för tillfället, så meddelandet skickades inte. Försök igen senare.",
				"Ihre Abteilung hat ihr Limit für das Senden von Nachrichten vorerst erreicht, daher wurde diese Nachricht nicht gesendet. Versuchen Sie es später erneut.",
				"Votre service a atteint pour l'instant sa limite d'envoi de messages, ce message n'a donc pas été envoyé. Réessayez plus tard.",
				"Il tuo dipartimento ha raggiunto per ora il limite di invio dei messaggi, quindi questo messaggio non è stato inviato. Riprova più tardi.",
				"Twój departament osiągnął na razie limit wysyłania wiadomości, więc ta wiadomość nie została wysłana. Spróbuj ponownie później.",
				"Ваш підрозділ поки що досяг ліміту надсилання повідомлень, тому це повідомлення не надіслано. Спробуйте пізніше.",
				"وصل قسمك إلى حد إرسال الرسائل في الوقت الحالي، لذلك لم تُرسل هذه الرسالة. حاول مرة أخرى لاحقًا."),

			["Msg_ErrorSending"] = L(
				"Error sending the message.",
				"Error al enviar el mensaje.",
				"Det gick inte att skicka meddelandet.",
				"Fehler beim Senden der Nachricht.",
				"Erreur lors de l'envoi du message.",
				"Errore durante l'invio del messaggio.",
				"Błąd podczas wysyłania wiadomości.",
				"Помилка надсилання повідомлення.",
				"حدث خطأ أثناء إرسال الرسالة."),

			["Msg_NoSendPermission"] = L(
				"You don't have permission to send messages.",
				"No tienes permiso para enviar mensajes.",
				"Du har inte behörighet att skicka meddelanden.",
				"Sie haben keine Berechtigung, Nachrichten zu senden.",
				"Vous n'avez pas la permission d'envoyer des messages.",
				"Non hai il permesso di inviare messaggi.",
				"Nie masz uprawnień do wysyłania wiadomości.",
				"У вас немає дозволу надсилати повідомлення.",
				"ليس لديك إذن لإرسال الرسائل."),

			// === Call / dispatch handlers (YES/NO reply tokens and command examples stay English) ===
			["Call_NotFound"] = L(
				"Call #{0} not found.",
				"Llamada #{0} no encontrada.",
				"Larm #{0} hittades inte.",
				"Einsatz #{0} nicht gefunden.",
				"Appel #{0} introuvable.",
				"Chiamata #{0} non trovata.",
				"Nie znaleziono zgłoszenia #{0}.",
				"Виклик #{0} не знайдено.",
				"لم يتم العثور على البلاغ #{0}."),

			// Reference can be an id, a call number (26-1), or a shorthand term ("fire").
			["Call_NoMatch"] = L(
				"No active call found matching \"{0}\".",
				"No se encontró ninguna llamada activa que coincida con \"{0}\".",
				"Inget aktivt larm hittades som matchar \"{0}\".",
				"Kein aktiver Einsatz gefunden, der \"{0}\" entspricht.",
				"Aucun appel actif trouvé correspondant à \"{0}\".",
				"Nessuna chiamata attiva trovata corrispondente a \"{0}\".",
				"Nie znaleziono aktywnego zgłoszenia pasującego do \"{0}\".",
				"Не знайдено активного виклику, що відповідає \"{0}\".",
				"لم يتم العثور على بلاغ نشط يطابق \"{0}\"."),

			["Call_CloseWhich"] = L(
				"Which call would you like to close? Reply with the call number (e.g., C1445).",
				"¿Qué llamada quieres cerrar? Responde con el número de llamada (p. ej., C1445).",
				"Vilket larm vill du stänga? Svara med larmnumret (t.ex. C1445).",
				"Welchen Einsatz möchten Sie schließen? Antworten Sie mit der Einsatznummer (z. B. C1445).",
				"Quel appel souhaitez-vous clôturer ? Répondez avec le numéro d'appel (p. ex. C1445).",
				"Quale chiamata vuoi chiudere? Rispondi con il numero della chiamata (es. C1445).",
				"Które zgłoszenie chcesz zamknąć? Odpowiedz numerem zgłoszenia (np. C1445).",
				"Який виклик ви хочете закрити? Відповідайте номером виклику (напр., C1445).",
				"أي بلاغ تريد إغلاقه؟ أرسل رقم البلاغ (مثال: C1445)."),

			["Call_NoClosePermission"] = L(
				"You don't have permission to close this call.",
				"No tienes permiso para cerrar esta llamada.",
				"Du har inte behörighet att stänga detta larm.",
				"Sie haben keine Berechtigung, diesen Einsatz zu schließen.",
				"Vous n'avez pas la permission de clôturer cet appel.",
				"Non hai il permesso di chiudere questa chiamata.",
				"Nie masz uprawnień do zamknięcia tego zgłoszenia.",
				"У вас немає дозволу закрити цей виклик.",
				"ليس لديك إذن لإغلاق هذا البلاغ."),

			["Call_AlreadyClosed"] = L(
				"Call #{0} is already closed.",
				"La llamada #{0} ya está cerrada.",
				"Larm #{0} är redan stängt.",
				"Einsatz #{0} ist bereits geschlossen.",
				"L'appel #{0} est déjà clôturé.",
				"La chiamata #{0} è già chiusa.",
				"Zgłoszenie #{0} jest już zamknięte.",
				"Виклик #{0} вже закрито.",
				"البلاغ #{0} مغلق بالفعل."),

			["Call_CloseConfirm"] = L(
				"Close Call #{0} — {1}? Reply YES to confirm or NO to cancel.",
				"¿Cerrar la llamada #{0} — {1}? Responde YES para confirmar o NO para cancelar.",
				"Stänga larm #{0} — {1}? Svara YES för att bekräfta eller NO för att avbryta.",
				"Einsatz #{0} — {1} schließen? Antworten Sie YES zum Bestätigen oder NO zum Abbrechen.",
				"Clôturer l'appel #{0} — {1} ? Répondez YES pour confirmer ou NO pour annuler.",
				"Chiudere la chiamata #{0} — {1}? Rispondi YES per confermare o NO per annullare.",
				"Zamknąć zgłoszenie #{0} — {1}? Odpowiedz YES, aby potwierdzić, lub NO, aby anulować.",
				"Закрити виклик #{0} — {1}? Відповідайте YES для підтвердження або NO для скасування.",
				"إغلاق البلاغ #{0} — {1}؟ أرسل YES للتأكيد أو NO للإلغاء."),

			["Call_CloseBlockedByIncidentCommand"] = L(
				"Call #{0} has an active incident command. Close the incident command first, then close the call.",
				"La llamada #{0} tiene un mando de incidente activo. Cierra primero el mando de incidente y luego la llamada.",
				"Larm #{0} har en aktiv insatsledning. Avsluta insatsledningen först och stäng sedan larmet.",
				"Für Einsatz #{0} ist eine aktive Einsatzleitung eingerichtet. Beenden Sie zuerst die Einsatzleitung und schließen Sie dann den Einsatz.",
				"L'appel #{0} a un commandement d'incident actif. Fermez d'abord le commandement d'incident, puis l'appel.",
				"La chiamata #{0} ha un comando dell'incidente attivo. Chiudi prima il comando dell'incidente, poi la chiamata.",
				"Zgłoszenie #{0} ma aktywne dowodzenie akcją. Najpierw zakończ dowodzenie, a następnie zamknij zgłoszenie.",
				"Виклик #{0} має активне командування інцидентом. Спочатку завершіть командування, а потім закрийте виклик.",
				"البلاغ #{0} له قيادة حادث نشطة. أغلق قيادة الحادث أولاً، ثم أغلق البلاغ."),

			["Call_Closed"] = L(
				"Call #{0} — {1} has been closed.",
				"La llamada #{0} — {1} ha sido cerrada.",
				"Larm #{0} — {1} har stängts.",
				"Einsatz #{0} — {1} wurde geschlossen.",
				"L'appel #{0} — {1} a été clôturé.",
				"La chiamata #{0} — {1} è stata chiusa.",
				"Zgłoszenie #{0} — {1} zostało zamknięte.",
				"Виклик #{0} — {1} закрито.",
				"تم إغلاق البلاغ #{0} — {1}."),

			["Call_ErrorClosing"] = L(
				"Error closing the call.",
				"Error al cerrar la llamada.",
				"Det gick inte att stänga larmet.",
				"Fehler beim Schließen des Einsatzes.",
				"Erreur lors de la clôture de l'appel.",
				"Errore durante la chiusura della chiamata.",
				"Błąd podczas zamykania zgłoszenia.",
				"Помилка закриття виклику.",
				"حدث خطأ أثناء إغلاق البلاغ."),

			["Call_NoCreatePermission"] = L(
				"You don't have permission to create calls.",
				"No tienes permiso para crear llamadas.",
				"Du har inte behörighet att skapa larm.",
				"Sie haben keine Berechtigung, Einsätze zu erstellen.",
				"Vous n'avez pas la permission de créer des appels.",
				"Non hai il permesso di creare chiamate.",
				"Nie masz uprawnień do tworzenia zgłoszeń.",
				"У вас немає дозволу створювати виклики.",
				"ليس لديك إذن لإنشاء بلاغات."),

			["Call_DescribePrompt"] = L(
				"Please describe the call (e.g., 'Structure fire at 123 Main St').",
				"Describe la llamada (p. ej., 'Structure fire at 123 Main St').",
				"Beskriv larmet (t.ex. 'Structure fire at 123 Main St').",
				"Bitte beschreiben Sie den Einsatz (z. B. 'Structure fire at 123 Main St').",
				"Veuillez décrire l'appel (p. ex. 'Structure fire at 123 Main St').",
				"Descrivi la chiamata (es. 'Structure fire at 123 Main St').",
				"Opisz zgłoszenie (np. 'Structure fire at 123 Main St').",
				"Опишіть виклик (напр., 'Structure fire at 123 Main St').",
				"يرجى وصف البلاغ (مثال: 'Structure fire at 123 Main St')."),

			["Call_DispatchConfirm"] = L(
				"Create a new call: \"{0}\"? Reply YES to confirm or NO to cancel.",
				"¿Crear una nueva llamada: \"{0}\"? Responde YES para confirmar o NO para cancelar.",
				"Skapa ett nytt larm: \"{0}\"? Svara YES för att bekräfta eller NO för att avbryta.",
				"Neuen Einsatz erstellen: \"{0}\"? Antworten Sie YES zum Bestätigen oder NO zum Abbrechen.",
				"Créer un nouvel appel : \"{0}\" ? Répondez YES pour confirmer ou NO pour annuler.",
				"Creare una nuova chiamata: \"{0}\"? Rispondi YES per confermare o NO per annullare.",
				"Utworzyć nowe zgłoszenie: \"{0}\"? Odpowiedz YES, aby potwierdzić, lub NO, aby anulować.",
				"Створити новий виклик: \"{0}\"? Відповідайте YES для підтвердження або NO для скасування.",
				"إنشاء بلاغ جديد: \"{0}\"؟ أرسل YES للتأكيد أو NO للإلغاء."),

			["Call_Created"] = L(
				"Call #{0} created: {1}",
				"Llamada #{0} creada: {1}",
				"Larm #{0} skapat: {1}",
				"Einsatz #{0} erstellt: {1}",
				"Appel #{0} créé : {1}",
				"Chiamata #{0} creata: {1}",
				"Utworzono zgłoszenie #{0}: {1}",
				"Виклик #{0} створено: {1}",
				"تم إنشاء البلاغ #{0}: {1}"),

			["Call_ErrorCreating"] = L(
				"Error creating the call.",
				"Error al crear la llamada.",
				"Det gick inte att skapa larmet.",
				"Fehler beim Erstellen des Einsatzes.",
				"Erreur lors de la création de l'appel.",
				"Errore durante la creazione della chiamata.",
				"Błąd podczas tworzenia zgłoszenia.",
				"Помилка створення виклику.",
				"حدث خطأ أثناء إنشاء البلاغ."),

			["Call_RespondWhich"] = L(
				"Which call are you responding to? Reply with the call number (e.g., C1445).",
				"¿A qué llamada estás respondiendo? Responde con el número de llamada (p. ej., C1445).",
				"Vilket larm svarar du på? Svara med larmnumret (t.ex. C1445).",
				"Auf welchen Einsatz reagieren Sie? Antworten Sie mit der Einsatznummer (z. B. C1445).",
				"À quel appel répondez-vous ? Répondez avec le numéro d'appel (p. ex. C1445).",
				"A quale chiamata stai rispondendo? Rispondi con il numero della chiamata (es. C1445).",
				"Na które zgłoszenie odpowiadasz? Odpowiedz numerem zgłoszenia (np. C1445).",
				"На який виклик ви реагуєте? Відповідайте номером виклику (напр., C1445).",
				"على أي بلاغ تستجيب؟ أرسل رقم البلاغ (مثال: C1445)."),

			["Call_Responding"] = L(
				"You're now responding to Call #{0} — {1}.",
				"Ahora estás respondiendo a la llamada #{0} — {1}.",
				"Du svarar nu på larm #{0} — {1}.",
				"Sie reagieren jetzt auf Einsatz #{0} — {1}.",
				"Vous répondez maintenant à l'appel #{0} — {1}.",
				"Ora stai rispondendo alla chiamata #{0} — {1}.",
				"Teraz odpowiadasz na zgłoszenie #{0} — {1}.",
				"Тепер ви реагуєте на виклик #{0} — {1}.",
				"أنت الآن تستجيب للبلاغ #{0} — {1}."),

			["Call_ErrorResponding"] = L(
				"Error setting your response status.",
				"Error al establecer tu estado de respuesta.",
				"Det gick inte att ange din svarsstatus.",
				"Fehler beim Festlegen Ihres Antwortstatus.",
				"Erreur lors de la définition de votre statut de réponse.",
				"Errore durante l'impostazione del tuo stato di risposta.",
				"Błąd podczas ustawiania statusu odpowiedzi.",
				"Помилка встановлення статусу відповіді.",
				"حدث خطأ أثناء تعيين حالة استجابتك."),

			// === Calendar RSVP handler ===
			["Cal_RsvpUsage"] = L(
				"Usage: 'RSVP yes to [event name or number]'.",
				"Uso: 'RSVP yes to [event name or number]'.",
				"Användning: 'RSVP yes to [event name or number]'.",
				"Verwendung: 'RSVP yes to [event name or number]'.",
				"Utilisation : 'RSVP yes to [event name or number]'.",
				"Uso: 'RSVP yes to [event name or number]'.",
				"Użycie: 'RSVP yes to [event name or number]'.",
				"Використання: 'RSVP yes to [event name or number]'.",
				"الاستخدام: 'RSVP yes to [event name or number]'."),

			["Cal_MultipleMatch"] = L(
				"Multiple events match '{0}'. Reply with the event number instead.",
				"Varios eventos coinciden con '{0}'. Responde con el número del evento.",
				"Flera händelser matchar '{0}'. Svara med händelsens nummer i stället.",
				"Mehrere Veranstaltungen passen zu '{0}'. Antworten Sie stattdessen mit der Veranstaltungsnummer.",
				"Plusieurs événements correspondent à '{0}'. Répondez plutôt avec le numéro de l'événement.",
				"Più eventi corrispondono a '{0}'. Rispondi invece con il numero dell'evento.",
				"Wiele wydarzeń pasuje do '{0}'. Odpowiedz numerem wydarzenia.",
				"Кілька подій відповідають '{0}'. Відповідайте номером події.",
				"هناك عدة أحداث تطابق '{0}'. أرسل رقم الحدث بدلاً من ذلك."),

			["Cal_EventNotFound"] = L(
				"Event '{0}' not found.",
				"Evento '{0}' no encontrado.",
				"Händelsen '{0}' hittades inte.",
				"Veranstaltung '{0}' nicht gefunden.",
				"Événement '{0}' introuvable.",
				"Evento '{0}' non trovato.",
				"Nie znaleziono wydarzenia '{0}'.",
				"Подію '{0}' не знайдено.",
				"لم يتم العثور على الحدث '{0}'."),

			["Cal_NotAuthorized"] = L(
				"You're not able to RSVP to this event.",
				"No puedes confirmar asistencia a este evento.",
				"Du kan inte svara på denna händelse.",
				"Sie können für diese Veranstaltung nicht zusagen.",
				"Vous ne pouvez pas répondre à cet événement.",
				"Non puoi confermare la presenza a questo evento.",
				"Nie możesz potwierdzić udziału w tym wydarzeniu.",
				"Ви не можете відповісти на цю подію.",
				"لا يمكنك تأكيد الحضور لهذا الحدث."),

			["Cal_RsvpDone"] = L(
				"You've RSVP'd '{0}' to {1}.",
				"Has confirmado '{0}' para {1}.",
				"Du har svarat '{0}' på {1}.",
				"Sie haben '{0}' für {1} bestätigt.",
				"Vous avez répondu '{0}' à {1}.",
				"Hai risposto '{0}' a {1}.",
				"Odpowiedziałeś '{0}' na {1}.",
				"Ви відповіли '{0}' на {1}.",
				"لقد رددت '{0}' على {1}."),

			["Cal_ErrorRsvp"] = L(
				"Error processing your RSVP.",
				"Error al procesar tu confirmación.",
				"Det gick inte att behandla ditt svar.",
				"Fehler bei der Verarbeitung Ihrer Zusage.",
				"Erreur lors du traitement de votre réponse.",
				"Errore durante l'elaborazione della tua risposta.",
				"Błąd podczas przetwarzania odpowiedzi.",
				"Помилка обробки вашої відповіді.",
				"حدث خطأ أثناء معالجة ردك."),

			// === Shift signup / drop handlers ('shifts'/command examples stay English) ===
			["Shift_SpecifySignup"] = L(
				"Please specify a shift day by number. Use 'shifts' to see available shifts.",
				"Indica un día de turno por número. Usa 'shifts' para ver los turnos disponibles.",
				"Ange en skiftdag med nummer. Använd 'shifts' för att se tillgängliga skift.",
				"Bitte geben Sie einen Schichttag per Nummer an. Verwenden Sie 'shifts', um verfügbare Schichten zu sehen.",
				"Veuillez indiquer un jour de quart par numéro. Utilisez 'shifts' pour voir les quarts disponibles.",
				"Specifica un giorno di turno per numero. Usa 'shifts' per vedere i turni disponibili.",
				"Podaj dzień zmiany numerem. Użyj 'shifts', aby zobaczyć dostępne zmiany.",
				"Вкажіть день зміни за номером. Введіть 'shifts', щоб переглянути доступні зміни.",
				"حدد يوم المناوبة بالرقم. استخدم 'shifts' لعرض المناوبات المتاحة."),

			["Shift_NotFound"] = L(
				"Shift #{0} not found.",
				"Turno #{0} no encontrado.",
				"Skift #{0} hittades inte.",
				"Schicht #{0} nicht gefunden.",
				"Quart #{0} introuvable.",
				"Turno #{0} non trovato.",
				"Nie znaleziono zmiany #{0}.",
				"Зміну #{0} не знайдено.",
				"لم يتم العثور على المناوبة #{0}."),

			["Shift_AlreadySignedUp"] = L(
				"You're already signed up for this shift.",
				"Ya estás inscrito en este turno.",
				"Du är redan anmäld till detta skift.",
				"Sie sind bereits für diese Schicht eingetragen.",
				"Vous êtes déjà inscrit à ce quart.",
				"Sei già iscritto a questo turno.",
				"Jesteś już zapisany na tę zmianę.",
				"Ви вже записані на цю зміну.",
				"أنت مسجّل بالفعل في هذه المناوبة."),

			["Shift_Full"] = L(
				"This shift is already full.",
				"Este turno ya está completo.",
				"Detta skift är redan fullt.",
				"Diese Schicht ist bereits voll.",
				"Ce quart est déjà complet.",
				"Questo turno è già al completo.",
				"Ta zmiana jest już pełna.",
				"Ця зміна вже заповнена.",
				"هذه المناوبة ممتلئة بالفعل."),

			["Shift_GroupFull"] = L(
				"Every slot in your group on this shift is taken for the roles you hold.",
				"Todos los puestos de su grupo en este turno están ocupados para sus funciones.",
				"Alla platser i din grupp på detta skift är tagna för dina roller.",
				"Alle Plätze Ihrer Gruppe in dieser Schicht sind für Ihre Rollen belegt.",
				"Toutes les places de votre groupe sur ce quart sont prises pour vos rôles.",
				"Tutti i posti del tuo gruppo in questo turno sono occupati per i tuoi ruoli.",
				"Wszystkie miejsca Twojej grupy na tej zmianie są zajęte dla Twoich ról.",
				"Усі місця вашої групи на цій зміні для ваших ролей зайняті.",
				"جميع الأماكن في مجموعتك في هذه المناوبة مشغولة للأدوار التي تشغلها."),

			["Shift_RoleRequired"] = L(
				"You need one of the roles your group asks for on this shift to sign up.",
				"Necesita una de las funciones que su grupo pide en este turno para inscribirse.",
				"Du behöver en av de roller som din grupp kräver på detta skift för att anmäla dig.",
				"Sie benötigen eine der Rollen, die Ihre Gruppe in dieser Schicht verlangt, um sich anzumelden.",
				"Vous devez avoir l'un des rôles que votre groupe demande sur ce quart pour vous inscrire.",
				"Per iscriverti ti serve uno dei ruoli che il tuo gruppo richiede in questo turno.",
				"Aby się zapisać, potrzebujesz jednej z ról, których Twoja grupa wymaga na tej zmianie.",
				"Щоб записатися, вам потрібна одна з ролей, яких ваша група вимагає на цій зміні.",
				"تحتاج إلى أحد الأدوار التي تطلبها مجموعتك في هذه المناوبة للتسجيل."),

			["Shift_SignedUp"] = L(
				"Signed up for the shift on {0}.",
				"Te has inscrito en el turno del {0}.",
				"Du har anmält dig till skiftet den {0}.",
				"Für die Schicht am {0} eingetragen.",
				"Inscrit au quart du {0}.",
				"Iscritto al turno del {0}.",
				"Zapisano na zmianę w dniu {0}.",
				"Записано на зміну {0}.",
				"تم التسجيل في مناوبة يوم {0}."),

			["Shift_ErrorSignup"] = L(
				"Error signing up for the shift.",
				"Error al inscribirse en el turno.",
				"Det gick inte att anmäla sig till skiftet.",
				"Fehler beim Eintragen für die Schicht.",
				"Erreur lors de l'inscription au quart.",
				"Errore durante l'iscrizione al turno.",
				"Błąd podczas zapisywania na zmianę.",
				"Помилка запису на зміну.",
				"حدث خطأ أثناء التسجيل في المناوبة."),

			["Shift_SignupPendingApproval"] = L(
				"Signup requested for the shift on {0}. It is waiting for a supervisor's approval.",
				"Inscripción solicitada para el turno del {0}. Está pendiente de la aprobación de un supervisor.",
				"Anmälan till skiftet den {0} är skickad. Den väntar på godkännande av en arbetsledare.",
				"Eintragung für die Schicht am {0} angefragt. Sie wartet auf die Freigabe durch einen Vorgesetzten.",
				"Inscription demandée pour le quart du {0}. Elle attend l'approbation d'un superviseur.",
				"Iscrizione richiesta per il turno del {0}. È in attesa dell'approvazione di un supervisore.",
				"Zgłoszono zapis na zmianę w dniu {0}. Czeka na zatwierdzenie przez przełożonego.",
				"Запит на запис на зміну {0} надіслано. Він очікує схвалення керівника.",
				"تم طلب التسجيل في مناوبة يوم {0}. وهو بانتظار موافقة المشرف."),

			["Shift_DayInPast"] = L(
				"That shift day is already over.",
				"Ese día de turno ya terminó.",
				"Den skiftdagen är redan över.",
				"Dieser Schichttag ist bereits vorbei.",
				"Ce jour de quart est déjà terminé.",
				"Quel giorno di turno è già terminato.",
				"Ten dzień zmiany już się zakończył.",
				"Цей день зміни вже минув.",
				"انتهى يوم المناوبة هذا بالفعل."),

			["Shift_GroupRequired"] = L(
				"This shift is staffed by group and your group isn't one of them. Sign up in the Resgrid app or website to choose a group.",
				"Este turno se cubre por grupos y tu grupo no es uno de ellos. Inscríbete en la aplicación o el sitio web de Resgrid para elegir un grupo.",
				"Detta skift bemannas per grupp och din grupp är inte en av dem. Anmäl dig i Resgrid-appen eller på webbplatsen för att välja en grupp.",
				"Diese Schicht wird nach Gruppen besetzt, und Ihre Gruppe gehört nicht dazu. Tragen Sie sich in der Resgrid-App oder auf der Website ein, um eine Gruppe zu wählen.",
				"Ce quart est pourvu par groupe et votre groupe n'en fait pas partie. Inscrivez-vous dans l'application ou sur le site Resgrid pour choisir un groupe.",
				"Questo turno è coperto per gruppi e il tuo gruppo non è tra questi. Iscriviti nell'app o sul sito Resgrid per scegliere un gruppo.",
				"Ta zmiana jest obsadzana według grup, a Twojej grupy wśród nich nie ma. Zapisz się w aplikacji lub na stronie Resgrid, aby wybrać grupę.",
				"Ця зміна комплектується за групами, і вашої групи серед них немає. Запишіться в застосунку або на сайті Resgrid, щоб вибрати групу.",
				"تُشغل هذه المناوبة حسب المجموعات ومجموعتك ليست من بينها. سجّل عبر تطبيق Resgrid أو موقعه الإلكتروني لاختيار مجموعة."),

			["Shift_NotOpenForSignup"] = L(
				"This shift doesn't take signups; its roster is assigned.",
				"Este turno no admite inscripciones; su personal se asigna.",
				"Detta skift tar inte emot anmälningar; bemanningen tilldelas.",
				"Für diese Schicht kann man sich nicht eintragen; die Besetzung wird zugewiesen.",
				"Ce quart n'accepte pas d'inscriptions ; son effectif est attribué.",
				"Questo turno non accetta iscrizioni; il personale viene assegnato.",
				"Na tę zmianę nie można się zapisać; obsada jest przydzielana.",
				"На цю зміну не можна записатися; склад призначається.",
				"لا تقبل هذه المناوبة التسجيل؛ يتم تعيين طاقمها."),

			["Shift_SpecifyDrop"] = L(
				"Please specify the shift day number to drop (e.g., 'drop shift 5').",
				"Indica el número del día de turno que quieres dejar (p. ej., 'drop shift 5').",
				"Ange numret på skiftdagen du vill lämna (t.ex. 'drop shift 5').",
				"Bitte geben Sie die Nummer des Schichttags an, den Sie abgeben möchten (z. B. 'drop shift 5').",
				"Veuillez indiquer le numéro du jour de quart à abandonner (p. ex. 'drop shift 5').",
				"Specifica il numero del giorno di turno da lasciare (es. 'drop shift 5').",
				"Podaj numer dnia zmiany do rezygnacji (np. 'drop shift 5').",
				"Вкажіть номер дня зміни, від якої відмовляєтесь (напр., 'drop shift 5').",
				"حدد رقم يوم المناوبة التي تريد التخلي عنها (مثال: 'drop shift 5')."),

			["Shift_NotSignedUp"] = L(
				"You're not signed up for this shift.",
				"No estás inscrito en este turno.",
				"Du är inte anmäld till detta skift.",
				"Sie sind nicht für diese Schicht eingetragen.",
				"Vous n'êtes pas inscrit à ce quart.",
				"Non sei iscritto a questo turno.",
				"Nie jesteś zapisany na tę zmianę.",
				"Ви не записані на цю зміну.",
				"أنت غير مسجّل في هذه المناوبة."),

			["Shift_NoDropPermission"] = L(
				"You don't have permission to drop this shift.",
				"No tienes permiso para dejar este turno.",
				"Du har inte behörighet att lämna detta skift.",
				"Sie haben keine Berechtigung, diese Schicht abzugeben.",
				"Vous n'avez pas la permission d'abandonner ce quart.",
				"Non hai il permesso di lasciare questo turno.",
				"Nie masz uprawnień do rezygnacji z tej zmiany.",
				"У вас немає дозволу відмовитися від цієї зміни.",
				"ليس لديك إذن للتخلي عن هذه المناوبة."),

			["Shift_Dropped"] = L(
				"Dropped your shift on {0}.",
				"Has dejado tu turno del {0}.",
				"Du har lämnat ditt skift den {0}.",
				"Ihre Schicht am {0} wurde abgegeben.",
				"Vous avez abandonné votre quart du {0}.",
				"Hai lasciato il tuo turno del {0}.",
				"Zrezygnowano ze zmiany w dniu {0}.",
				"Ви відмовилися від зміни {0}.",
				"تم التخلي عن مناوبتك يوم {0}."),

			["Shift_ErrorDrop"] = L(
				"Error dropping the shift.",
				"Error al dejar el turno.",
				"Det gick inte att lämna skiftet.",
				"Fehler beim Abgeben der Schicht.",
				"Erreur lors de l'abandon du quart.",
				"Errore durante l'abbandono del turno.",
				"Błąd podczas rezygnacji ze zmiany.",
				"Помилка відмови від зміни.",
				"حدث خطأ أثناء التخلي عن المناوبة."),

			// === Set unit status handler ('units'/YES/NO/command examples stay English) ===
			["Unit_SetUsage"] = L(
				"Usage: 'set unit [name] to [status]'.",
				"Uso: 'set unit [name] to [status]'.",
				"Användning: 'set unit [name] to [status]'.",
				"Verwendung: 'set unit [name] to [status]'.",
				"Utilisation : 'set unit [name] to [status]'.",
				"Uso: 'set unit [name] to [status]'.",
				"Użycie: 'set unit [name] to [status]'.",
				"Використання: 'set unit [name] to [status]'.",
				"الاستخدام: 'set unit [name] to [status]'."),

			["Unit_NotFound"] = L(
				"Unit '{0}' not found. Use 'units' to see current unit statuses.",
				"Unidad '{0}' no encontrada. Usa 'units' para ver los estados actuales de las unidades.",
				"Enheten '{0}' hittades inte. Använd 'units' för att se aktuella enhetsstatusar.",
				"Einheit '{0}' nicht gefunden. Verwenden Sie 'units', um die aktuellen Einheitenstatus zu sehen.",
				"Unité '{0}' introuvable. Utilisez 'units' pour voir les statuts actuels des unités.",
				"Unità '{0}' non trovata. Usa 'units' per vedere gli stati attuali delle unità.",
				"Nie znaleziono jednostki '{0}'. Użyj 'units', aby zobaczyć aktualne statusy jednostek.",
				"Підрозділ '{0}' не знайдено. Введіть 'units', щоб переглянути поточні статуси підрозділів.",
				"لم يتم العثور على الوحدة '{0}'. استخدم 'units' لعرض حالات الوحدات الحالية."),

			["Unit_NoPermission"] = L(
				"You don't have permission to modify this unit.",
				"No tienes permiso para modificar esta unidad.",
				"Du har inte behörighet att ändra denna enhet.",
				"Sie haben keine Berechtigung, diese Einheit zu ändern.",
				"Vous n'avez pas la permission de modifier cette unité.",
				"Non hai il permesso di modificare questa unità.",
				"Nie masz uprawnień do modyfikacji tej jednostki.",
				"У вас немає дозволу змінювати цей підрозділ.",
				"ليس لديك إذن لتعديل هذه الوحدة."),

			["Unit_UnknownStatus"] = L(
				"Unknown unit status '{0}'. Use 'units' to see current unit statuses.",
				"Estado de unidad desconocido '{0}'. Usa 'units' para ver los estados actuales de las unidades.",
				"Okänd enhetsstatus '{0}'. Använd 'units' för att se aktuella enhetsstatusar.",
				"Unbekannter Einheitenstatus '{0}'. Verwenden Sie 'units', um die aktuellen Einheitenstatus zu sehen.",
				"Statut d'unité inconnu '{0}'. Utilisez 'units' pour voir les statuts actuels des unités.",
				"Stato dell'unità sconosciuto '{0}'. Usa 'units' per vedere gli stati attuali delle unità.",
				"Nieznany status jednostki '{0}'. Użyj 'units', aby zobaczyć aktualne statusy jednostek.",
				"Невідомий статус підрозділу '{0}'. Введіть 'units', щоб переглянути поточні статуси.",
				"حالة وحدة غير معروفة '{0}'. استخدم 'units' لعرض حالات الوحدات الحالية."),

			["Unit_SetConfirm"] = L(
				"Set {0} to {1}? Reply YES to confirm or NO to cancel.",
				"¿Establecer {0} en {1}? Responde YES para confirmar o NO para cancelar.",
				"Ställa in {0} till {1}? Svara YES för att bekräfta eller NO för att avbryta.",
				"{0} auf {1} setzen? Antworten Sie YES zum Bestätigen oder NO zum Abbrechen.",
				"Définir {0} sur {1} ? Répondez YES pour confirmer ou NO pour annuler.",
				"Impostare {0} su {1}? Rispondi YES per confermare o NO per annullare.",
				"Ustawić {0} na {1}? Odpowiedz YES, aby potwierdzić, lub NO, aby anulować.",
				"Встановити {0} на {1}? Відповідайте YES для підтвердження або NO для скасування.",
				"تعيين {0} إلى {1}؟ أرسل YES للتأكيد أو NO للإلغاء."),

			["Unit_SetDone"] = L(
				"{0} set to {1}.",
				"{0} establecido en {1}.",
				"{0} inställd på {1}.",
				"{0} auf {1} gesetzt.",
				"{0} défini sur {1}.",
				"{0} impostato su {1}.",
				"Ustawiono {0} na {1}.",
				"{0} встановлено на {1}.",
				"تم تعيين {0} إلى {1}."),

			["Unit_ErrorSet"] = L(
				"Error setting the unit status.",
				"Error al establecer el estado de la unidad.",
				"Det gick inte att ställa in enhetsstatusen.",
				"Fehler beim Festlegen des Einheitenstatus.",
				"Erreur lors de la définition du statut de l'unité.",
				"Errore durante l'impostazione dello stato dell'unità.",
				"Błąd podczas ustawiania statusu jednostki.",
				"Помилка встановлення статусу підрозділу.",
				"حدث خطأ أثناء تعيين حالة الوحدة."),

			// === Weather alert handler ===
			["Weather_NoAlerts"] = L(
				"No active weather alerts for your area.",
				"No hay alertas meteorológicas activas para tu zona.",
				"Inga aktiva vädervarningar för ditt område.",
				"Keine aktiven Wetterwarnungen für Ihr Gebiet.",
				"Aucune alerte météo active pour votre région.",
				"Nessuna allerta meteo attiva per la tua zona.",
				"Brak aktywnych ostrzeżeń pogodowych dla Twojego obszaru.",
				"Немає активних погодних попереджень для вашого регіону.",
				"لا توجد تنبيهات طقس نشطة لمنطقتك."),

			["Weather_Header"] = L(
				"Active Weather Alerts:",
				"Alertas meteorológicas activas:",
				"Aktiva vädervarningar:",
				"Aktive Wetterwarnungen:",
				"Alertes météo actives :",
				"Allerte meteo attive:",
				"Aktywne ostrzeżenia pogodowe:",
				"Активні погодні попередження:",
				"تنبيهات الطقس النشطة:"),

			["Weather_AlertItem"] = EnOnly("- {0}"),

			["Weather_Effective"] = L(
				"  Effective: {0} UTC",
				"  Vigente: {0} UTC",
				"  Gäller: {0} UTC",
				"  Gültig ab: {0} UTC",
				"  En vigueur : {0} UTC",
				"  In vigore: {0} UTC",
				"  Obowiązuje: {0} UTC",
				"  Чинне: {0} UTC",
				"  ساري: {0} UTC"),

			["Weather_Expires"] = L(
				"  Expires: {0} UTC",
				"  Caduca: {0} UTC",
				"  Upphör: {0} UTC",
				"  Läuft ab: {0} UTC",
				"  Expire : {0} UTC",
				"  Scade: {0} UTC",
				"  Wygasa: {0} UTC",
				"  Закінчується: {0} UTC",
				"  ينتهي: {0} UTC"),

			["Weather_Error"] = L(
				"Error retrieving weather alerts.",
				"Error al recuperar las alertas meteorológicas.",
				"Det gick inte att hämta vädervarningar.",
				"Fehler beim Abrufen der Wetterwarnungen.",
				"Erreur lors de la récupération des alertes météo.",
				"Errore durante il recupero delle allerte meteo.",
				"Błąd podczas pobierania ostrzeżeń pogodowych.",
				"Помилка отримання погодних попереджень.",
				"حدث خطأ أثناء جلب تنبيهات الطقس."),

			// === Personnel handler ===
			["Personnel_NoPermission"] = L(
				"You don't have permission to view personnel for your department.",
				"No tienes permiso para ver el personal de tu departamento.",
				"Du har inte behörighet att se personal för din avdelning.",
				"Sie haben keine Berechtigung, das Personal Ihrer Abteilung anzuzeigen.",
				"Vous n'avez pas la permission de voir le personnel de votre département.",
				"Non hai il permesso di visualizzare il personale del tuo dipartimento.",
				"Nie masz uprawnień do wyświetlania personelu swojego działu.",
				"У вас немає дозволу переглядати персонал вашого підрозділу.",
				"ليس لديك إذن لعرض أفراد قسمك."),

			["Personnel_None"] = L(
				"No personnel found for your department.",
				"No se encontró personal para tu departamento.",
				"Ingen personal hittades för din avdelning.",
				"Kein Personal für Ihre Abteilung gefunden.",
				"Aucun personnel trouvé pour votre département.",
				"Nessun personale trovato per il tuo dipartimento.",
				"Nie znaleziono personelu dla Twojego działu.",
				"Персонал для вашого підрозділу не знайдено.",
				"لم يتم العثور على أفراد لقسمك."),

			["Personnel_NoMatch"] = L(
				"No personnel found matching '{0}'.",
				"No se encontró personal que coincida con '{0}'.",
				"Ingen personal matchade '{0}'.",
				"Kein Personal gefunden, das zu '{0}' passt.",
				"Aucun personnel correspondant à '{0}'.",
				"Nessun personale corrispondente a '{0}'.",
				"Nie znaleziono personelu pasującego do '{0}'.",
				"Не знайдено персоналу за запитом '{0}'.",
				"لم يتم العثور على أفراد يطابقون '{0}'."),

			["Personnel_HeaderQuery"] = L(
				"Personnel matching '{0}':",
				"Personal que coincide con '{0}':",
				"Personal som matchar '{0}':",
				"Personal, das zu '{0}' passt:",
				"Personnel correspondant à '{0}' :",
				"Personale corrispondente a '{0}':",
				"Personel pasujący do '{0}':",
				"Персонал за запитом '{0}':",
				"الأفراد المطابقون لـ '{0}':"),

			["Personnel_Header"] = L(
				"Personnel Status:",
				"Estado del personal:",
				"Personalstatus:",
				"Personalstatus:",
				"Statut du personnel :",
				"Stato del personale:",
				"Status personelu:",
				"Статус персоналу:",
				"حالة الأفراد:"),

			["Personnel_Line"] = EnOnly("{0}, {1}: {2} / {3}"),

			["Personnel_Unknown"] = L(
				"Unknown",
				"Desconocido",
				"Okänd",
				"Unbekannt",
				"Inconnu",
				"Sconosciuto",
				"Nieznany",
				"Невідомо",
				"غير معروف"),

			["Personnel_NA"] = EnOnly("N/A"),

			["Personnel_Error"] = L(
				"Error retrieving personnel.",
				"Error al recuperar el personal.",
				"Det gick inte att hämta personal.",
				"Fehler beim Abrufen des Personals.",
				"Erreur lors de la récupération du personnel.",
				"Errore durante il recupero del personale.",
				"Błąd podczas pobierania personelu.",
				"Помилка отримання персоналу.",
				"حدث خطأ أثناء جلب الأفراد."),

			// === Status / Staffing / MyStatus handlers (HELP token stays English) ===
			["Status_CouldNotDetermine"] = L(
				"Could not determine status to set. Text HELP for available commands.",
				"No se pudo determinar el estado a establecer. Escribe HELP para ver los comandos disponibles.",
				"Det gick inte att avgöra vilken status som ska anges. Skriv HELP för tillgängliga kommandon.",
				"Der zu setzende Status konnte nicht ermittelt werden. Senden Sie HELP für verfügbare Befehle.",
				"Impossible de déterminer le statut à définir. Tapez HELP pour les commandes disponibles.",
				"Impossibile determinare lo stato da impostare. Scrivi HELP per i comandi disponibili.",
				"Nie można określić statusu do ustawienia. Wpisz HELP, aby zobaczyć dostępne polecenia.",
				"Не вдалося визначити статус. Введіть HELP для списку команд.",
				"تعذّر تحديد الحالة المراد تعيينها. أرسل HELP لعرض الأوامر المتاحة."),

			["Status_Updated"] = L(
				"Status updated to: {0}",
				"Estado actualizado a: {0}",
				"Status uppdaterad till: {0}",
				"Status aktualisiert auf: {0}",
				"Statut mis à jour : {0}",
				"Stato aggiornato a: {0}",
				"Status zaktualizowano na: {0}",
				"Статус оновлено на: {0}",
				"تم تحديث الحالة إلى: {0}"),

			["Status_Error"] = L(
				"Error updating status. Please try again.",
				"Error al actualizar el estado. Inténtalo de nuevo.",
				"Det gick inte att uppdatera statusen. Försök igen.",
				"Fehler beim Aktualisieren des Status. Bitte versuchen Sie es erneut.",
				"Erreur lors de la mise à jour du statut. Veuillez réessayer.",
				"Errore durante l'aggiornamento dello stato. Riprova.",
				"Błąd podczas aktualizacji statusu. Spróbuj ponownie.",
				"Помилка оновлення статусу. Спробуйте ще раз.",
				"حدث خطأ أثناء تحديث الحالة. يرجى المحاولة مرة أخرى."),

			["Staffing_CouldNotDetermine"] = L(
				"Could not determine staffing level to set. Text HELP for available commands.",
				"No se pudo determinar el nivel de personal a establecer. Escribe HELP para ver los comandos disponibles.",
				"Det gick inte att avgöra bemanningsnivån. Skriv HELP för tillgängliga kommandon.",
				"Der zu setzende Personalstatus konnte nicht ermittelt werden. Senden Sie HELP für verfügbare Befehle.",
				"Impossible de déterminer le niveau d'effectif à définir. Tapez HELP pour les commandes disponibles.",
				"Impossibile determinare il livello di organico da impostare. Scrivi HELP per i comandi disponibili.",
				"Nie można określić poziomu obsady. Wpisz HELP, aby zobaczyć dostępne polecenia.",
				"Не вдалося визначити рівень укомплектування. Введіть HELP для списку команд.",
				"تعذّر تحديد مستوى التوظيف. أرسل HELP لعرض الأوامر المتاحة."),

			["Staffing_Updated"] = L(
				"Staffing level updated to: {0}",
				"Nivel de personal actualizado a: {0}",
				"Bemanningsnivå uppdaterad till: {0}",
				"Personalstatus aktualisiert auf: {0}",
				"Niveau d'effectif mis à jour : {0}",
				"Livello di organico aggiornato a: {0}",
				"Poziom obsady zaktualizowano na: {0}",
				"Рівень укомплектування оновлено на: {0}",
				"تم تحديث مستوى التوظيف إلى: {0}"),

			["Staffing_Error"] = L(
				"Error updating staffing. Please try again.",
				"Error al actualizar el personal. Inténtalo de nuevo.",
				"Det gick inte att uppdatera bemanningen. Försök igen.",
				"Fehler beim Aktualisieren des Personalstatus. Bitte versuchen Sie es erneut.",
				"Erreur lors de la mise à jour de l'effectif. Veuillez réessayer.",
				"Errore durante l'aggiornamento dell'organico. Riprova.",
				"Błąd podczas aktualizacji obsady. Spróbuj ponownie.",
				"Помилка оновлення укомплектування. Спробуйте ще раз.",
				"حدث خطأ أثناء تحديث التوظيف. يرجى المحاولة مرة أخرى."),

			["MyStatus_Summary"] = L(
				"Hello {0} at {1}.\nStatus: {2}\nStaffing: {3}",
				"Hola {0}, {1}.\nEstado: {2}\nPersonal: {3}",
				"Hej {0}, {1}.\nStatus: {2}\nBemanning: {3}",
				"Hallo {0}, {1}.\nStatus: {2}\nPersonal: {3}",
				"Bonjour {0}, {1}.\nStatut : {2}\nEffectif : {3}",
				"Ciao {0}, {1}.\nStato: {2}\nOrganico: {3}",
				"Cześć {0}, {1}.\nStatus: {2}\nObsada: {3}",
				"Привіт, {0}, {1}.\nСтатус: {2}\nУкомплектування: {3}",
				"مرحبًا {0}، {1}.\nالحالة: {2}\nالتوظيف: {3}"),

			["MyStatus_Error"] = L(
				"Error retrieving your status.",
				"Error al recuperar tu estado.",
				"Det gick inte att hämta din status.",
				"Fehler beim Abrufen Ihres Status.",
				"Erreur lors de la récupération de votre statut.",
				"Errore durante il recupero del tuo stato.",
				"Błąd podczas pobierania Twojego statusu.",
				"Помилка отримання вашого статусу.",
				"حدث خطأ أثناء جلب حالتك."),

			// === Shared ===
			["Common_YourDepartment"] = L(
				"your department",
				"tu departamento",
				"din avdelning",
				"Ihre Abteilung",
				"votre département",
				"il tuo dipartimento",
				"Twój dział",
				"ваш підрозділ",
				"قسمك"),

			// === Calls list handler ===
			["Calls_NoActive"] = L(
				"No active calls for {0}.",
				"No hay llamadas activas para {0}.",
				"Inga aktiva larm för {0}.",
				"Keine aktiven Einsätze für {0}.",
				"Aucun appel actif pour {0}.",
				"Nessuna chiamata attiva per {0}.",
				"Brak aktywnych zgłoszeń dla {0}.",
				"Немає активних викликів для {0}.",
				"لا توجد بلاغات نشطة لـ {0}."),

			["Calls_NoPermission"] = L(
				"You don't have permission to view calls for your department.",
				"No tienes permiso para ver las llamadas de tu departamento.",
				"Du har inte behörighet att se larm för din avdelning.",
				"Sie haben keine Berechtigung, die Einsätze Ihrer Abteilung anzuzeigen.",
				"Vous n'avez pas la permission de voir les appels de votre département.",
				"Non hai il permesso di visualizzare le chiamate del tuo dipartimento.",
				"Nie masz uprawnień do wyświetlania zgłoszeń swojego działu.",
				"У вас немає дозволу переглядати виклики вашого підрозділу.",
				"ليس لديك إذن لعرض بلاغات قسمك."),

			["Calls_Header"] = L(
				"Active Calls for {0}:",
				"Llamadas activas para {0}:",
				"Aktiva larm för {0}:",
				"Aktive Einsätze für {0}:",
				"Appels actifs pour {0} :",
				"Chiamate attive per {0}:",
				"Aktywne zgłoszenia dla {0}:",
				"Активні виклики для {0}:",
				"البلاغات النشطة لـ {0}:"),

			["Calls_Line"] = EnOnly("Call#{0} {1} - {2}"),

			["Calls_Error"] = L(
				"Error retrieving calls. Please try again.",
				"Error al recuperar las llamadas. Inténtalo de nuevo.",
				"Det gick inte att hämta larm. Försök igen.",
				"Fehler beim Abrufen der Einsätze. Bitte versuchen Sie es erneut.",
				"Erreur lors de la récupération des appels. Veuillez réessayer.",
				"Errore durante il recupero delle chiamate. Riprova.",
				"Błąd podczas pobierania zgłoszeń. Spróbuj ponownie.",
				"Помилка отримання викликів. Спробуйте ще раз.",
				"حدث خطأ أثناء جلب البلاغات. يرجى المحاولة مرة أخرى."),

			// === Units list handler ===
			["Units_None"] = L(
				"No units found for your department.",
				"No se encontraron unidades para tu departamento.",
				"Inga enheter hittades för din avdelning.",
				"Keine Einheiten für Ihre Abteilung gefunden.",
				"Aucune unité trouvée pour votre département.",
				"Nessuna unità trovata per il tuo dipartimento.",
				"Nie znaleziono jednostek dla Twojego działu.",
				"Підрозділів для вашого відділу не знайдено.",
				"لم يتم العثور على وحدات لقسمك."),

			["Units_NoPermission"] = L(
				"You don't have permission to view units for your department.",
				"No tienes permiso para ver las unidades de tu departamento.",
				"Du har inte behörighet att se enheter för din avdelning.",
				"Sie haben keine Berechtigung, die Einheiten Ihrer Abteilung anzuzeigen.",
				"Vous n'avez pas la permission de voir les unités de votre département.",
				"Non hai il permesso di visualizzare le unità del tuo dipartimento.",
				"Nie masz uprawnień do wyświetlania jednostek swojego działu.",
				"У вас немає дозволу переглядати підрозділи вашого відділу.",
				"ليس لديك إذن لعرض وحدات قسمك."),

			["Units_Header"] = L(
				"Unit Statuses for {0}:",
				"Estados de unidades para {0}:",
				"Enhetsstatusar för {0}:",
				"Einheitenstatus für {0}:",
				"Statuts des unités pour {0} :",
				"Stati delle unità per {0}:",
				"Statusy jednostek dla {0}:",
				"Статуси підрозділів для {0}:",
				"حالات الوحدات لـ {0}:"),

			["Units_Line"] = EnOnly("{0}: {1}"),

			["Units_Error"] = L(
				"Error retrieving unit statuses.",
				"Error al recuperar los estados de las unidades.",
				"Det gick inte att hämta enhetsstatusar.",
				"Fehler beim Abrufen der Einheitenstatus.",
				"Erreur lors de la récupération des statuts des unités.",
				"Errore durante il recupero degli stati delle unità.",
				"Błąd podczas pobierania statusów jednostek.",
				"Помилка отримання статусів підрозділів.",
				"حدث خطأ أثناء جلب حالات الوحدات."),

			// === Call detail handler (C1445 example stays English) ===
			["CallDetail_Specify"] = L(
				"Please specify a call number, e.g., C1445",
				"Indica un número de llamada, p. ej., C1445",
				"Ange ett larmnummer, t.ex. C1445",
				"Bitte geben Sie eine Einsatznummer an, z. B. C1445",
				"Veuillez indiquer un numéro d'appel, p. ex. C1445",
				"Specifica un numero di chiamata, es. C1445",
				"Podaj numer zgłoszenia, np. C1445",
				"Вкажіть номер виклику, напр., C1445",
				"يرجى تحديد رقم البلاغ، مثال: C1445"),

			["CallDetail_NoPermission"] = L(
				"You don't have permission to view this call.",
				"No tienes permiso para ver esta llamada.",
				"Du har inte behörighet att se detta larm.",
				"Sie haben keine Berechtigung, diesen Einsatz anzuzeigen.",
				"Vous n'avez pas la permission de voir cet appel.",
				"Non hai il permesso di visualizzare questa chiamata.",
				"Nie masz uprawnień do wyświetlenia tego zgłoszenia.",
				"У вас немає дозволу переглядати цей виклик.",
				"ليس لديك إذن لعرض هذا البلاغ."),

			["CallDetail_Header"] = L(
				"Call #{0}: {1}",
				"Llamada #{0}: {1}",
				"Larm #{0}: {1}",
				"Einsatz #{0}: {1}",
				"Appel #{0} : {1}",
				"Chiamata #{0}: {1}",
				"Zgłoszenie #{0}: {1}",
				"Виклик #{0}: {1}",
				"بلاغ #{0}: {1}"),

			["CallDetail_Priority"] = L(
				"Priority: {0}",
				"Prioridad: {0}",
				"Prioritet: {0}",
				"Priorität: {0}",
				"Priorité : {0}",
				"Priorità: {0}",
				"Priorytet: {0}",
				"Пріоритет: {0}",
				"الأولوية: {0}"),

			["CallDetail_Nature"] = L(
				"Nature: {0}",
				"Naturaleza: {0}",
				"Typ: {0}",
				"Art: {0}",
				"Nature : {0}",
				"Natura: {0}",
				"Rodzaj: {0}",
				"Характер: {0}",
				"الطبيعة: {0}"),

			["CallDetail_Address"] = L(
				"Address: {0}",
				"Dirección: {0}",
				"Adress: {0}",
				"Adresse: {0}",
				"Adresse : {0}",
				"Indirizzo: {0}",
				"Adres: {0}",
				"Адреса: {0}",
				"العنوان: {0}"),

			["CallDetail_Logged"] = L(
				"Logged: {0}",
				"Registrado: {0}",
				"Loggat: {0}",
				"Erfasst: {0}",
				"Enregistré : {0}",
				"Registrato: {0}",
				"Zarejestrowano: {0}",
				"Зареєстровано: {0}",
				"سُجِّل: {0}"),

			["CallDetail_Error"] = L(
				"Error retrieving call details.",
				"Error al recuperar los detalles de la llamada.",
				"Det gick inte att hämta larmdetaljer.",
				"Fehler beim Abrufen der Einsatzdetails.",
				"Erreur lors de la récupération des détails de l'appel.",
				"Errore durante il recupero dei dettagli della chiamata.",
				"Błąd podczas pobierania szczegółów zgłoszenia.",
				"Помилка отримання деталей виклику.",
				"حدث خطأ أثناء جلب تفاصيل البلاغ."),

			// === Department handler ('departments'/'switch to department [...]' commands stay English) ===
			["Dept_UnknownCommand"] = L(
				"Unknown department command.",
				"Comando de departamento desconocido.",
				"Okänt avdelningskommando.",
				"Unbekannter Abteilungsbefehl.",
				"Commande de département inconnue.",
				"Comando di dipartimento sconosciuto.",
				"Nieznane polecenie działu.",
				"Невідома команда підрозділу.",
				"أمر قسم غير معروف."),

			["Dept_NoMembership"] = L(
				"You are not a member of any department.",
				"No eres miembro de ningún departamento.",
				"Du är inte medlem i någon avdelning.",
				"Sie sind kein Mitglied einer Abteilung.",
				"Vous n'êtes membre d'aucun département.",
				"Non sei membro di alcun dipartimento.",
				"Nie należysz do żadnego działu.",
				"Ви не є членом жодного підрозділу.",
				"أنت لست عضوًا في أي قسم."),

			["Dept_NoActiveMemberships"] = L(
				"You have no active department memberships.",
				"No tienes membresías de departamento activas.",
				"Du har inga aktiva avdelningsmedlemskap.",
				"Sie haben keine aktiven Abteilungsmitgliedschaften.",
				"Vous n'avez aucune adhésion active à un département.",
				"Non hai appartenenze a dipartimenti attive.",
				"Nie masz aktywnych członkostw w działach.",
				"У вас немає активних членств у підрозділах.",
				"ليس لديك عضويات أقسام نشطة."),

			["Dept_YourDepartments"] = L(
				"Your departments:",
				"Tus departamentos:",
				"Dina avdelningar:",
				"Ihre Abteilungen:",
				"Vos départements :",
				"I tuoi dipartimenti:",
				"Twoje działy:",
				"Ваші підрозділи:",
				"أقسامك:"),

			["Dept_ListItem"] = EnOnly("{0}. {1}{2}"),

			["Dept_ActiveMarker"] = L(
				" [ACTIVE]",
				" [ACTIVO]",
				" [AKTIV]",
				" [AKTIV]",
				" [ACTIF]",
				" [ATTIVO]",
				" [AKTYWNY]",
				" [АКТИВНИЙ]",
				" [نشط]"),

			["Dept_DepartmentNum"] = L(
				"Department #{0}",
				"Departamento #{0}",
				"Avdelning #{0}",
				"Abteilung #{0}",
				"Département #{0}",
				"Dipartimento #{0}",
				"Dział #{0}",
				"Підрозділ #{0}",
				"القسم #{0}"),

			["Dept_SwitchHint"] = L(
				"To switch departments, type: switch to department [name or number]",
				"Para cambiar de departamento, escribe: switch to department [name or number]",
				"För att byta avdelning, skriv: switch to department [name or number]",
				"Um die Abteilung zu wechseln, geben Sie ein: switch to department [name or number]",
				"Pour changer de département, tapez : switch to department [name or number]",
				"Per cambiare dipartimento, scrivi: switch to department [name or number]",
				"Aby zmienić dział, wpisz: switch to department [name or number]",
				"Щоб змінити підрозділ, введіть: switch to department [name or number]",
				"لتبديل القسم، اكتب: switch to department [name or number]"),

			["Dept_ErrorList"] = L(
				"Error retrieving your departments.",
				"Error al recuperar tus departamentos.",
				"Det gick inte att hämta dina avdelningar.",
				"Fehler beim Abrufen Ihrer Abteilungen.",
				"Erreur lors de la récupération de vos départements.",
				"Errore durante il recupero dei tuoi dipartimenti.",
				"Błąd podczas pobierania Twoich działów.",
				"Помилка отримання ваших підрозділів.",
				"حدث خطأ أثناء جلب أقسامك."),

			["Dept_NoActiveSet"] = L(
				"You don't have an active department set. Type 'departments' to see your options.",
				"No tienes un departamento activo. Escribe 'departments' para ver tus opciones.",
				"Du har ingen aktiv avdelning. Skriv 'departments' för att se dina alternativ.",
				"Sie haben keine aktive Abteilung. Geben Sie 'departments' ein, um Ihre Optionen zu sehen.",
				"Vous n'avez pas de département actif. Tapez 'departments' pour voir vos options.",
				"Non hai un dipartimento attivo. Scrivi 'departments' per vedere le opzioni.",
				"Nie masz aktywnego działu. Wpisz 'departments', aby zobaczyć opcje.",
				"У вас немає активного підрозділу. Введіть 'departments', щоб переглянути варіанти.",
				"ليس لديك قسم نشط. اكتب 'departments' لعرض خياراتك."),

			["Dept_ActiveIs"] = L(
				"Your {0} department is: {1}{2}.",
				"Tu departamento {0} es: {1}{2}.",
				"Din {0} avdelning är: {1}{2}.",
				"Ihre {0} Abteilung ist: {1}{2}.",
				"Votre département {0} est : {1}{2}.",
				"Il tuo dipartimento {0} è: {1}{2}.",
				"Twój {0} dział to: {1}{2}.",
				"Ваш {0} підрозділ: {1}{2}.",
				"قسمك {0} هو: {1}{2}."),

			["Dept_Active"] = L(
				"active", "activo", "aktiva", "aktive", "actif", "attivo", "aktywny", "активний", "النشط"),

			["Dept_NotActive"] = L(
				"not active", "no activo", "inte aktiva", "nicht aktive", "non actif", "non attivo", "nieaktywny", "неактивний", "غير النشط"),

			["Dept_DefaultMarker"] = L(
				" (your default)",
				" (tu predeterminado)",
				" (din standard)",
				" (Ihre Standardabteilung)",
				" (votre département par défaut)",
				" (il tuo predefinito)",
				" (Twój domyślny)",
				" (ваш за замовчуванням)",
				" (الافتراضي لديك)"),

			["Dept_ErrorActive"] = L(
				"Error retrieving your active department.",
				"Error al recuperar tu departamento activo.",
				"Det gick inte att hämta din aktiva avdelning.",
				"Fehler beim Abrufen Ihrer aktiven Abteilung.",
				"Erreur lors de la récupération de votre département actif.",
				"Errore durante il recupero del tuo dipartimento attivo.",
				"Błąd podczas pobierania aktywnego działu.",
				"Помилка отримання активного підрозділу.",
				"حدث خطأ أثناء جلب قسمك النشط."),

			["Dept_SwitchSpecify"] = L(
				"Please specify the department name or number to switch to.\nType 'departments' to see your list.",
				"Indica el nombre o número del departamento al que cambiar.\nEscribe 'departments' para ver tu lista.",
				"Ange namnet eller numret på avdelningen att byta till.\nSkriv 'departments' för att se din lista.",
				"Bitte geben Sie den Namen oder die Nummer der Abteilung an.\nGeben Sie 'departments' ein, um Ihre Liste zu sehen.",
				"Veuillez indiquer le nom ou le numéro du département.\nTapez 'departments' pour voir votre liste.",
				"Specifica il nome o il numero del dipartimento.\nScrivi 'departments' per vedere l'elenco.",
				"Podaj nazwę lub numer działu.\nWpisz 'departments', aby zobaczyć listę.",
				"Вкажіть назву або номер підрозділу.\nВведіть 'departments', щоб переглянути список.",
				"حدد اسم أو رقم القسم للتبديل إليه.\nاكتب 'departments' لعرض قائمتك."),

			["Dept_SwitchNotFound"] = L(
				"Couldn't find a department matching \"{0}\".\nType 'departments' to see your list.",
				"No se encontró un departamento que coincida con \"{0}\".\nEscribe 'departments' para ver tu lista.",
				"Hittade ingen avdelning som matchar \"{0}\".\nSkriv 'departments' för att se din lista.",
				"Keine Abteilung gefunden, die zu \"{0}\" passt.\nGeben Sie 'departments' ein, um Ihre Liste zu sehen.",
				"Aucun département correspondant à \"{0}\".\nTapez 'departments' pour voir votre liste.",
				"Nessun dipartimento corrispondente a \"{0}\".\nScrivi 'departments' per vedere l'elenco.",
				"Nie znaleziono działu pasującego do \"{0}\".\nWpisz 'departments', aby zobaczyć listę.",
				"Не знайдено підрозділу за запитом \"{0}\".\nВведіть 'departments', щоб переглянути список.",
				"لم يتم العثور على قسم يطابق \"{0}\".\nاكتب 'departments' لعرض قائمتك."),

			["Dept_AlreadyActive"] = L(
				"Your active department is already {0}.",
				"Tu departamento activo ya es {0}.",
				"Din aktiva avdelning är redan {0}.",
				"Ihre aktive Abteilung ist bereits {0}.",
				"Votre département actif est déjà {0}.",
				"Il tuo dipartimento attivo è già {0}.",
				"Twój aktywny dział to już {0}.",
				"Ваш активний підрозділ вже {0}.",
				"قسمك النشط هو بالفعل {0}."),

			["Dept_Switched"] = L(
				"Switched to {0}.",
				"Cambiado a {0}.",
				"Bytte till {0}.",
				"Zu {0} gewechselt.",
				"Basculé vers {0}.",
				"Passato a {0}.",
				"Przełączono na {0}.",
				"Перемкнено на {0}.",
				"تم التبديل إلى {0}."),

			["Dept_SwitchFailed"] = L(
				"Failed to switch departments. Please try again or contact your administrator.",
				"No se pudo cambiar de departamento. Inténtalo de nuevo o contacta a tu administrador.",
				"Det gick inte att byta avdelning. Försök igen eller kontakta din administratör.",
				"Abteilungswechsel fehlgeschlagen. Bitte versuchen Sie es erneut oder wenden Sie sich an Ihren Administrator.",
				"Échec du changement de département. Veuillez réessayer ou contacter votre administrateur.",
				"Impossibile cambiare dipartimento. Riprova o contatta l'amministratore.",
				"Nie udało się zmienić działu. Spróbuj ponownie lub skontaktuj się z administratorem.",
				"Не вдалося змінити підрозділ. Спробуйте ще раз або зверніться до адміністратора.",
				"تعذّر تبديل القسم. حاول مرة أخرى أو اتصل بالمسؤول."),

			["Dept_ErrorSwitch"] = L(
				"Error switching departments.",
				"Error al cambiar de departamento.",
				"Det gick inte att byta avdelning.",
				"Fehler beim Wechseln der Abteilung.",
				"Erreur lors du changement de département.",
				"Errore durante il cambio di dipartimento.",
				"Błąd podczas zmiany działu.",
				"Помилка зміни підрозділу.",
				"حدث خطأ أثناء تبديل القسم."),

			// ---- AvailabilityActionHandler (who's available/around) ----

			["Avail_Header"] = L(
				"Available to Respond ({0}):",
				"Disponibles para responder ({0}):",
				"Tillgängliga att svara ({0}):",
				"Einsatzbereit ({0}):",
				"Disponibles pour intervenir ({0}) :",
				"Disponibili a rispondere ({0}):",
				"Dostępni do reagowania ({0}):",
				"Доступні для реагування ({0}):",
				"متاحون للاستجابة ({0}):"),

			["Avail_None"] = L(
				"No personnel are currently available to respond.",
				"No hay personal disponible para responder en este momento.",
				"Ingen personal är tillgänglig att svara just nu.",
				"Derzeit ist kein Personal einsatzbereit.",
				"Aucun personnel n'est actuellement disponible pour intervenir.",
				"Nessun membro del personale è attualmente disponibile a rispondere.",
				"Obecnie żaden personel nie jest dostępny do reagowania.",
				"Наразі немає доступного персоналу для реагування.",
				"لا يوجد أفراد متاحون للاستجابة حاليًا."),

			["Avail_Line"] = EnOnly("{0}, {1}: {2} / {3}"),

			["Avail_Error"] = L(
				"Error retrieving availability.",
				"Error al recuperar la disponibilidad.",
				"Det gick inte att hämta tillgängligheten.",
				"Fehler beim Abrufen der Verfügbarkeit.",
				"Erreur lors de la récupération de la disponibilité.",
				"Errore durante il recupero della disponibilità.",
				"Błąd podczas pobierania dostępności.",
				"Помилка отримання доступності.",
				"حدث خطأ أثناء استرداد التوفر."),

			// ---- UnitsAvailableActionHandler (units available) ----

			["UnitsAvail_Header"] = L(
				"Available Units ({0}):",
				"Unidades disponibles ({0}):",
				"Tillgängliga enheter ({0}):",
				"Verfügbare Einheiten ({0}):",
				"Unités disponibles ({0}) :",
				"Unità disponibili ({0}):",
				"Dostępne jednostki ({0}):",
				"Доступні підрозділи ({0}):",
				"الوحدات المتاحة ({0}):"),

			["UnitsAvail_None"] = L(
				"No units are currently available.",
				"No hay unidades disponibles en este momento.",
				"Inga enheter är tillgängliga just nu.",
				"Derzeit sind keine Einheiten verfügbar.",
				"Aucune unité n'est actuellement disponible.",
				"Nessuna unità è attualmente disponibile.",
				"Obecnie żadna jednostka nie jest dostępna.",
				"Наразі немає доступних підрозділів.",
				"لا توجد وحدات متاحة حاليًا."),

			["UnitsAvail_Line"] = EnOnly("{0} - {1}"),

			["UnitsAvail_Error"] = L(
				"Error retrieving unit availability.",
				"Error al recuperar la disponibilidad de unidades.",
				"Det gick inte att hämta enheternas tillgänglighet.",
				"Fehler beim Abrufen der Einheitenverfügbarkeit.",
				"Erreur lors de la récupération de la disponibilité des unités.",
				"Errore durante il recupero della disponibilità delle unità.",
				"Błąd podczas pobierania dostępności jednostek.",
				"Помилка отримання доступності підрозділів.",
				"حدث خطأ أثناء استرداد توفر الوحدات."),

			// ---- CallRespondersActionHandler (who's on/en route/on scene for a call) ----

			["CallResp_Specify"] = L(
				"Which call? Reply WHO'S ON <call id, number or keyword> (e.g. WHO'S ON C1445).",
				"¿Qué llamada? Responde WHO'S ON <id, número o palabra clave> (p. ej. WHO'S ON C1445).",
				"Vilket larm? Svara WHO'S ON <id, nummer eller nyckelord> (t.ex. WHO'S ON C1445).",
				"Welcher Einsatz? Antworten Sie WHO'S ON <ID, Nummer oder Stichwort> (z. B. WHO'S ON C1445).",
				"Quel appel ? Répondez WHO'S ON <id, numéro ou mot-clé> (p. ex. WHO'S ON C1445).",
				"Quale chiamata? Rispondi WHO'S ON <id, numero o parola chiave> (es. WHO'S ON C1445).",
				"Które zgłoszenie? Odpowiedz WHO'S ON <id, numer lub słowo kluczowe> (np. WHO'S ON C1445).",
				"Який виклик? Відповідайте WHO'S ON <id, номер або ключове слово> (напр. WHO'S ON C1445).",
				"أي بلاغ؟ أرسل WHO'S ON <المعرف أو الرقم أو الكلمة المفتاحية> (مثال: WHO'S ON C1445)."),

			["CallResp_HeaderAll"] = L(
				"Responding & on scene for {0}:",
				"Respondiendo y en escena para {0}:",
				"Svarar och på plats för {0}:",
				"Auf Anfahrt & vor Ort für {0}:",
				"En route et sur les lieux pour {0} :",
				"In risposta e sul posto per {0}:",
				"W drodze i na miejscu dla {0}:",
				"Реагують та на місці для {0}:",
				"في الطريق وفي الموقع للبلاغ {0}:"),

			["CallResp_HeaderEnroute"] = L(
				"En route to {0}:",
				"En camino a {0}:",
				"På väg till {0}:",
				"Auf Anfahrt zu {0}:",
				"En route vers {0} :",
				"In arrivo a {0}:",
				"W drodze do {0}:",
				"У дорозі до {0}:",
				"في الطريق إلى {0}:"),

			["CallResp_HeaderOnScene"] = L(
				"On scene at {0}:",
				"En escena en {0}:",
				"På plats vid {0}:",
				"Vor Ort bei {0}:",
				"Sur les lieux de {0} :",
				"Sul posto per {0}:",
				"Na miejscu przy {0}:",
				"На місці події {0}:",
				"في موقع البلاغ {0}:"),

			["CallResp_None"] = L(
				"No personnel or units are currently responding to {0}.",
				"Ningún personal ni unidad está respondiendo actualmente a {0}.",
				"Ingen personal eller enhet svarar just nu på {0}.",
				"Derzeit reagieren keine Einsatzkräfte oder Einheiten auf {0}.",
				"Aucun personnel ni unité ne répond actuellement à {0}.",
				"Nessun personale o unità sta attualmente rispondendo a {0}.",
				"Żaden personel ani jednostka obecnie nie reaguje na {0}.",
				"Наразі жоден персонал чи підрозділ не реагує на {0}.",
				"لا يوجد أفراد أو وحدات يستجيبون حاليًا للبلاغ {0}."),

			["CallResp_Line"] = EnOnly("{0} - {1}"),

			["CallResp_Error"] = L(
				"Error retrieving call responders.",
				"Error al recuperar quiénes responden a la llamada.",
				"Det gick inte att hämta vilka som svarar på larmet.",
				"Fehler beim Abrufen der Einsatzkräfte.",
				"Erreur lors de la récupération des intervenants.",
				"Errore durante il recupero dei soccorritori della chiamata.",
				"Błąd podczas pobierania osób reagujących na zgłoszenie.",
				"Помилка отримання списку реагуючих на виклик.",
				"حدث خطأ أثناء استرداد المستجيبين للبلاغ."),

			// ---- Shared list section labels ----

			["Section_Personnel"] = L(
				"Personnel:",
				"Personal:",
				"Personal:",
				"Personal:",
				"Personnel :",
				"Personale:",
				"Personel:",
				"Персонал:",
				"الأفراد:"),

			["Section_Units"] = L(
				"Units:",
				"Unidades:",
				"Enheter:",
				"Einheiten:",
				"Unités :",
				"Unità:",
				"Jednostki:",
				"Підрозділи:",
				"الوحدات:"),

			["Section_Groups"] = L(
				"Groups:",
				"Grupos:",
				"Grupper:",
				"Gruppen:",
				"Groupes :",
				"Gruppi:",
				"Grupy:",
				"Групи:",
				"المجموعات:"),

			["Section_Roles"] = L(
				"Roles:",
				"Roles:",
				"Roller:",
				"Rollen:",
				"Rôles :",
				"Ruoli:",
				"Role:",
				"Ролі:",
				"الأدوار:"),

			// ---- CallDispatchedActionHandler (who got dispatched) ----

			["CallDisp_Header"] = L(
				"Dispatched to {0}:",
				"Despachados a {0}:",
				"Utlarmade till {0}:",
				"Alarmiert für {0}:",
				"Engagés sur {0} :",
				"Inviati a {0}:",
				"Zadysponowani do {0}:",
				"Відправлені на {0}:",
				"تم إرسالهم إلى {0}:"),

			["CallDisp_None"] = L(
				"No dispatches are recorded for {0}.",
				"No hay despachos registrados para {0}.",
				"Inga utlarmningar är registrerade för {0}.",
				"Für {0} sind keine Alarmierungen erfasst.",
				"Aucun engagement enregistré pour {0}.",
				"Nessun invio registrato per {0}.",
				"Brak zarejestrowanych dyspozycji dla {0}.",
				"Для {0} не зафіксовано жодних відправлень.",
				"لا توجد عمليات إرسال مسجلة للبلاغ {0}."),

			["CallDisp_Error"] = L(
				"Error retrieving the dispatch list.",
				"Error al recuperar la lista de despacho.",
				"Det gick inte att hämta utlarmningslistan.",
				"Fehler beim Abrufen der Alarmierungsliste.",
				"Erreur lors de la récupération de la liste d'engagement.",
				"Errore durante il recupero dell'elenco degli invii.",
				"Błąd podczas pobierania listy dyspozycji.",
				"Помилка отримання списку відправлень.",
				"حدث خطأ أثناء استرداد قائمة الإرسال."),

			// ---- MyCallsActionHandler (my calls / unit calls) ----

			["MyCalls_Header"] = L(
				"Your active calls:",
				"Tus llamadas activas:",
				"Dina aktiva larm:",
				"Ihre aktiven Einsätze:",
				"Vos appels actifs :",
				"Le tue chiamate attive:",
				"Twoje aktywne zgłoszenia:",
				"Ваші активні виклики:",
				"بلاغاتك النشطة:"),

			["MyCalls_None"] = L(
				"You are not dispatched to any active calls.",
				"No estás despachado a ninguna llamada activa.",
				"Du är inte utlarmad till några aktiva larm.",
				"Sie sind zu keinem aktiven Einsatz alarmiert.",
				"Vous n'êtes engagé sur aucun appel actif.",
				"Non sei stato inviato a nessuna chiamata attiva.",
				"Nie jesteś zadysponowany do żadnych aktywnych zgłoszeń.",
				"Вас не відправлено на жодний активний виклик.",
				"لم يتم إرسالك إلى أي بلاغات نشطة."),

			["MyCalls_Error"] = L(
				"Error retrieving your calls.",
				"Error al recuperar tus llamadas.",
				"Det gick inte att hämta dina larm.",
				"Fehler beim Abrufen Ihrer Einsätze.",
				"Erreur lors de la récupération de vos appels.",
				"Errore durante il recupero delle tue chiamate.",
				"Błąd podczas pobierania Twoich zgłoszeń.",
				"Помилка отримання ваших викликів.",
				"حدث خطأ أثناء استرداد بلاغاتك."),

			["UnitCalls_Header"] = L(
				"Active calls for {0}:",
				"Llamadas activas de {0}:",
				"Aktiva larm för {0}:",
				"Aktive Einsätze für {0}:",
				"Appels actifs pour {0} :",
				"Chiamate attive per {0}:",
				"Aktywne zgłoszenia dla {0}:",
				"Активні виклики для {0}:",
				"البلاغات النشطة للوحدة {0}:"),

			["UnitCalls_None"] = L(
				"{0} is not dispatched to any active calls.",
				"{0} no está despachada a ninguna llamada activa.",
				"{0} är inte utlarmad till några aktiva larm.",
				"{0} ist zu keinem aktiven Einsatz alarmiert.",
				"{0} n'est engagée sur aucun appel actif.",
				"{0} non è stata inviata a nessuna chiamata attiva.",
				"{0} nie jest zadysponowana do żadnych aktywnych zgłoszeń.",
				"{0} не відправлено на жодний активний виклик.",
				"لم يتم إرسال {0} إلى أي بلاغات نشطة."),

			["UnitCalls_Specify"] = L(
				"Which unit? Reply WHAT CALLS IS <unit name> ON.",
				"¿Qué unidad? Responde WHAT CALLS IS <nombre de unidad> ON.",
				"Vilken enhet? Svara WHAT CALLS IS <enhetsnamn> ON.",
				"Welche Einheit? Antworten Sie WHAT CALLS IS <Einheitsname> ON.",
				"Quelle unité ? Répondez WHAT CALLS IS <nom d'unité> ON.",
				"Quale unità? Rispondi WHAT CALLS IS <nome unità> ON.",
				"Która jednostka? Odpowiedz WHAT CALLS IS <nazwa jednostki> ON.",
				"Який підрозділ? Відповідайте WHAT CALLS IS <назва підрозділу> ON.",
				"أي وحدة؟ أرسل WHAT CALLS IS <اسم الوحدة> ON."),

			// ---- PollCreateHandler / poll replies ----

			["Poll_Usage"] = L(
				"To poll members: POLL <yes/no question>, e.g. POLL Are you available for a red flag on 7/22?",
				"Para encuestar a los miembros: POLL <pregunta de sí/no>, p. ej. POLL ¿Estás disponible el 22/7?",
				"För att fråga medlemmarna: POLL <ja/nej-fråga>, t.ex. POLL Är du tillgänglig 22/7?",
				"Um Mitglieder zu befragen: POLL <Ja/Nein-Frage>, z. B. POLL Bist du am 22.7. verfügbar?",
				"Pour sonder les membres : POLL <question oui/non>, p. ex. POLL Es-tu disponible le 22/7 ?",
				"Per un sondaggio ai membri: POLL <domanda sì/no>, es. POLL Sei disponibile il 22/7?",
				"Aby przeprowadzić ankietę: POLL <pytanie tak/nie>, np. POLL Czy jesteś dostępny 22.07?",
				"Щоб опитати членів: POLL <питання так/ні>, напр. POLL Чи доступні ви 22.07?",
				"لاستطلاع الأعضاء: POLL <سؤال نعم/لا>، مثال: POLL هل أنت متاح يوم 22/7؟"),

			["Poll_NoPermission"] = L(
				"Only department admins can poll members.",
				"Solo los administradores del departamento pueden encuestar a los miembros.",
				"Endast avdelningsadministratörer kan skicka omröstningar till medlemmar.",
				"Nur Abteilungsadministratoren können Mitglieder befragen.",
				"Seuls les administrateurs du département peuvent sonder les membres.",
				"Solo gli amministratori del dipartimento possono creare sondaggi.",
				"Tylko administratorzy działu mogą przeprowadzać ankiety.",
				"Лише адміністратори підрозділу можуть проводити опитування.",
				"يمكن لمسؤولي القسم فقط استطلاع الأعضاء."),

			["Poll_NoMembers"] = L(
				"No members found to poll.",
				"No se encontraron miembros para encuestar.",
				"Inga medlemmar hittades att fråga.",
				"Keine Mitglieder zum Befragen gefunden.",
				"Aucun membre trouvé à sonder.",
				"Nessun membro trovato per il sondaggio.",
				"Nie znaleziono członków do ankiety.",
				"Не знайдено членів для опитування.",
				"لم يتم العثور على أعضاء للاستطلاع."),

			["Poll_Confirm"] = L(
				"Send the poll \"{0}\" to {1} members? Reply YES to send or NO to cancel.",
				"¿Enviar la encuesta \"{0}\" a {1} miembros? Responde YES para enviar o NO para cancelar.",
				"Skicka omröstningen \"{0}\" till {1} medlemmar? Svara YES för att skicka eller NO för att avbryta.",
				"Umfrage \"{0}\" an {1} Mitglieder senden? Antworten Sie YES zum Senden oder NO zum Abbrechen.",
				"Envoyer le sondage \"{0}\" à {1} membres ? Répondez YES pour envoyer ou NO pour annuler.",
				"Inviare il sondaggio \"{0}\" a {1} membri? Rispondi YES per inviare o NO per annullare.",
				"Wysłać ankietę \"{0}\" do {1} członków? Odpowiedz YES, aby wysłać, lub NO, aby anulować.",
				"Надіслати опитування \"{0}\" {1} членам? Відповідайте YES, щоб надіслати, або NO, щоб скасувати.",
				"إرسال الاستطلاع \"{0}\" إلى {1} من الأعضاء؟ أرسل YES للإرسال أو NO للإلغاء."),

			["Poll_Sent"] = L(
				"Poll sent to {0} members. They can answer by replying YES or NO.",
				"Encuesta enviada a {0} miembros. Pueden contestar respondiendo YES o NO.",
				"Omröstningen skickades till {0} medlemmar. De kan svara med YES eller NO.",
				"Umfrage an {0} Mitglieder gesendet. Sie können mit YES oder NO antworten.",
				"Sondage envoyé à {0} membres. Ils peuvent répondre par YES ou NO.",
				"Sondaggio inviato a {0} membri. Possono rispondere con YES o NO.",
				"Ankieta wysłana do {0} członków. Mogą odpowiedzieć YES lub NO.",
				"Опитування надіслано {0} членам. Вони можуть відповісти YES або NO.",
				"تم إرسال الاستطلاع إلى {0} من الأعضاء. يمكنهم الرد بـ YES أو NO."),

			["Poll_Error"] = L(
				"Error creating the poll.",
				"Error al crear la encuesta.",
				"Det gick inte att skapa omröstningen.",
				"Fehler beim Erstellen der Umfrage.",
				"Erreur lors de la création du sondage.",
				"Errore durante la creazione del sondaggio.",
				"Błąd podczas tworzenia ankiety.",
				"Помилка створення опитування.",
				"حدث خطأ أثناء إنشاء الاستطلاع."),

			["Poll_ResponseRecorded"] = L(
				"Recorded your \"{0}\" reply to {1}.",
				"Se registró tu respuesta \"{0}\" a {1}.",
				"Ditt svar \"{0}\" på {1} har registrerats.",
				"Ihre Antwort \"{0}\" auf {1} wurde erfasst.",
				"Votre réponse \"{0}\" à {1} a été enregistrée.",
				"La tua risposta \"{0}\" a {1} è stata registrata.",
				"Zapisano Twoją odpowiedź \"{0}\" na {1}.",
				"Вашу відповідь \"{0}\" на {1} записано.",
				"تم تسجيل ردك \"{0}\" على {1}."),

			// ---- Shifts SM5 outreach: answers to an open shift offer, emergency recall or deployment poll by text ----

			["Outreach_OfferFilled"] = L(
				"The shift is yours: {0}. Thank you.",
				"El turno es tuyo: {0}. Gracias.",
				"Passet är ditt: {0}. Tack.",
				"Die Schicht gehört Ihnen: {0}. Danke.",
				"Le quart est à vous : {0}. Merci.",
				"Il turno è tuo: {0}. Grazie.",
				"Zmiana jest Twoja: {0}. Dziękujemy.",
				"Зміна ваша: {0}. Дякуємо.",
				"المناوبة لك: {0}. شكرًا لك."),

			["Outreach_OfferDeclined"] = L(
				"You passed on {0}. Thank you.",
				"Has rechazado {0}. Gracias.",
				"Du tackade nej till {0}. Tack.",
				"Sie haben {0} abgelehnt. Danke.",
				"Vous avez refusé {0}. Merci.",
				"Hai rinunciato a {0}. Grazie.",
				"Odrzucono {0}. Dziękujemy.",
				"Ви відмовилися від {0}. Дякуємо.",
				"لقد اعتذرت عن {0}. شكرًا لك."),

			["Outreach_OfferTooLate"] = L(
				"Sorry, someone else already took {0}. Thank you for answering.",
				"Lo sentimos, otra persona ya tomó {0}. Gracias por responder.",
				"Tyvärr har någon annan redan tagit {0}. Tack för ditt svar.",
				"Leider hat bereits jemand anderes {0} übernommen. Danke für Ihre Antwort.",
				"Désolé, quelqu'un d'autre a déjà pris {0}. Merci d'avoir répondu.",
				"Spiacenti, qualcun altro ha già preso {0}. Grazie per aver risposto.",
				"Niestety ktoś inny już przejął {0}. Dziękujemy za odpowiedź.",
				"На жаль, {0} уже взяв хтось інший. Дякуємо за відповідь.",
				"عذرًا، أخذ شخص آخر {0} بالفعل. شكرًا لردك."),

			["Outreach_OfferExpired"] = L(
				"The offer for {0} has ended.",
				"La oferta de {0} ha terminado.",
				"Erbjudandet för {0} har gått ut.",
				"Das Angebot für {0} ist abgelaufen.",
				"L'offre pour {0} est terminée.",
				"L'offerta per {0} è terminata.",
				"Oferta na {0} wygasła.",
				"Пропозиція щодо {0} завершилася.",
				"انتهى العرض الخاص بـ {0}."),

			["Outreach_OfferAlready"] = L(
				"You already answered the offer for {0}.",
				"Ya respondiste a la oferta de {0}.",
				"Du har redan svarat på erbjudandet för {0}.",
				"Sie haben das Angebot für {0} bereits beantwortet.",
				"Vous avez déjà répondu à l'offre pour {0}.",
				"Hai già risposto all'offerta per {0}.",
				"Już odpowiedziano na ofertę na {0}.",
				"Ви вже відповіли на пропозицію щодо {0}.",
				"لقد رددت بالفعل على العرض الخاص بـ {0}."),

			["Outreach_OfferBlocked"] = L(
				"You cannot take {0} because of a work-hour rule.",
				"No puedes tomar {0} por una regla de horas de trabajo.",
				"Du kan inte ta {0} på grund av en arbetstidsregel.",
				"Sie können {0} wegen einer Arbeitszeitregel nicht übernehmen.",
				"Vous ne pouvez pas prendre {0} à cause d'une règle sur les heures de travail.",
				"Non puoi prendere {0} a causa di una regola sull'orario di lavoro.",
				"Nie możesz przyjąć {0} z powodu zasady czasu pracy.",
				"Ви не можете взяти {0} через правило робочого часу.",
				"لا يمكنك أخذ {0} بسبب قاعدة ساعات العمل."),

			["Outreach_OfferConflict"] = L(
				"You cannot take {0} because you are already scheduled or on leave then.",
				"No puedes tomar {0} porque ya tienes turno o permiso en ese momento.",
				"Du kan inte ta {0} eftersom du redan är schemalagd eller ledig då.",
				"Sie können {0} nicht übernehmen, da Sie zu dieser Zeit bereits eingeteilt oder abwesend sind.",
				"Vous ne pouvez pas prendre {0} car vous êtes déjà planifié ou en congé à ce moment-là.",
				"Non puoi prendere {0} perché in quel momento sei già in turno o in ferie.",
				"Nie możesz przyjąć {0}, ponieważ masz wtedy już zmianę lub urlop.",
				"Ви не можете взяти {0}, бо в цей час уже маєте зміну або відпустку.",
				"لا يمكنك أخذ {0} لأنك مجدول بالفعل أو في إجازة في ذلك الوقت."),

			["Outreach_OfferBidRecorded"] = L(
				"Your bid for {0} is in. The shift is not yours yet: when bidding closes it goes to the first eligible bidder in list order.",
				"Tu oferta por {0} quedó registrada. El turno aún no es tuyo: al cerrar las ofertas se asigna al primer ofertante según el orden de la lista.",
				"Ditt bud på {0} är registrerat. Passet är inte ditt än: när budgivningen stänger går det till den första budgivaren i listordning.",
				"Ihr Gebot für {0} ist eingegangen. Die Schicht gehört noch nicht Ihnen: Nach Ende der Gebotsfrist geht sie an den ersten Bieter in Listenreihenfolge.",
				"Votre candidature pour {0} est enregistrée. La garde ne vous est pas encore attribuée : à la clôture, elle revient au premier candidat dans l'ordre de la liste.",
				"La tua candidatura per {0} è registrata. Il turno non è ancora tuo: alla chiusura va al primo candidato nell'ordine della lista.",
				"Twoje zgłoszenie na {0} zostało zapisane. Zmiana nie jest jeszcze Twoja: po zamknięciu zgłoszeń trafi do pierwszej osoby według kolejności listy.",
				"Вашу заявку на {0} прийнято. Зміна ще не ваша: після закриття заявок її отримає перший за порядком списку.",
				"تم تسجيل طلبك لـ {0}. الوردية ليست لك بعد: عند إغلاق الطلبات تُمنح لأول متقدم حسب ترتيب القائمة."),

			["Outreach_NotFound"] = L(
				"That request no longer needs an answer.",
				"Esa solicitud ya no necesita respuesta.",
				"Den förfrågan behöver inte längre något svar.",
				"Diese Anfrage benötigt keine Antwort mehr.",
				"Cette demande n'a plus besoin de réponse.",
				"Quella richiesta non ha più bisogno di una risposta.",
				"Ta prośba nie wymaga już odpowiedzi.",
				"Цей запит більше не потребує відповіді.",
				"لم يعد هذا الطلب بحاجة إلى رد."),

			["Outreach_RecallComing"] = L(
				"Thank you. You are marked as coming.",
				"Gracias. Estás marcado como que vienes.",
				"Tack. Du är markerad som på väg.",
				"Danke. Sie sind als kommend eingetragen.",
				"Merci. Vous êtes indiqué comme venant.",
				"Grazie. Sei segnato come in arrivo.",
				"Dziękujemy. Oznaczono, że przyjedziesz.",
				"Дякуємо. Вас позначено як того, хто прибуде.",
				"شكرًا لك. تم تسجيلك على أنك قادم."),

			["Outreach_RecallComingEta"] = L(
				"Thank you. You are marked as coming in {0} minutes.",
				"Gracias. Estás marcado como que llegas en {0} minutos.",
				"Tack. Du är markerad som på väg, framme om {0} minuter.",
				"Danke. Sie sind als kommend in {0} Minuten eingetragen.",
				"Merci. Vous êtes indiqué comme arrivant dans {0} minutes.",
				"Grazie. Sei segnato come in arrivo tra {0} minuti.",
				"Dziękujemy. Oznaczono, że przyjedziesz za {0} min.",
				"Дякуємо. Вас позначено як того, хто прибуде за {0} хв.",
				"شكرًا لك. تم تسجيلك على أنك قادم خلال {0} دقيقة."),

			["Outreach_RecallCant"] = L(
				"Thank you. You are marked as not coming.",
				"Gracias. Estás marcado como que no vienes.",
				"Tack. Du är markerad som att du inte kommer.",
				"Danke. Sie sind als nicht kommend eingetragen.",
				"Merci. Vous êtes indiqué comme ne venant pas.",
				"Grazie. Sei segnato come non in arrivo.",
				"Dziękujemy. Oznaczono, że nie przyjedziesz.",
				"Дякуємо. Вас позначено як того, хто не прибуде.",
				"شكرًا لك. تم تسجيلك على أنك لن تأتي."),

			["Outreach_RecallClosed"] = L(
				"That recall has closed. Your answer was not recorded.",
				"Ese llamado ha terminado. Tu respuesta no se registró.",
				"Den inkallelsen är avslutad. Ditt svar registrerades inte.",
				"Dieser Rückruf ist beendet. Ihre Antwort wurde nicht erfasst.",
				"Ce rappel est clos. Votre réponse n'a pas été enregistrée.",
				"Quel richiamo è chiuso. La tua risposta non è stata registrata.",
				"To wezwanie zostało zamknięte. Twoja odpowiedź nie została zapisana.",
				"Цей виклик закрито. Вашу відповідь не записано.",
				"تم إغلاق هذا الاستدعاء. لم يتم تسجيل ردك."),

			["Outreach_PollAvailable"] = L(
				"Thank you. You are marked as available for the deployment.",
				"Gracias. Estás marcado como disponible para el despliegue.",
				"Tack. Du är markerad som tillgänglig för insatsen.",
				"Danke. Sie sind als verfügbar für den Einsatz eingetragen.",
				"Merci. Vous êtes indiqué comme disponible pour le déploiement.",
				"Grazie. Sei segnato come disponibile per l'impiego.",
				"Dziękujemy. Oznaczono Cię jako dostępnego do wyjazdu.",
				"Дякуємо. Вас позначено як доступного для відрядження.",
				"شكرًا لك. تم تسجيلك على أنك متاح للانتشار."),

			["Outreach_PollUnavailable"] = L(
				"Thank you. You are marked as not available for the deployment.",
				"Gracias. Estás marcado como no disponible para el despliegue.",
				"Tack. Du är markerad som inte tillgänglig för insatsen.",
				"Danke. Sie sind als nicht verfügbar für den Einsatz eingetragen.",
				"Merci. Vous êtes indiqué comme non disponible pour le déploiement.",
				"Grazie. Sei segnato come non disponibile per l'impiego.",
				"Dziękujemy. Oznaczono Cię jako niedostępnego do wyjazdu.",
				"Дякуємо. Вас позначено як недоступного для відрядження.",
				"شكرًا لك. تم تسجيلك على أنك غير متاح للانتشار."),

			["Outreach_ReportTo"] = L(
				"Report to {0}.",
				"Preséntate en {0}.",
				"Rapportera till {0}.",
				"Melden Sie sich bei {0}.",
				"Présentez-vous à {0}.",
				"Presentati a {0}.",
				"Zgłoś się do {0}.",
				"Прибудьте до {0}.",
				"توجه إلى {0}."),

			["Outreach_Failed"] = L(
				"Your answer could not be recorded. Please answer in the Resgrid app.",
				"No se pudo registrar tu respuesta. Responde en la aplicación Resgrid.",
				"Ditt svar kunde inte registreras. Svara i Resgrid-appen.",
				"Ihre Antwort konnte nicht erfasst werden. Bitte antworten Sie in der Resgrid-App.",
				"Votre réponse n'a pas pu être enregistrée. Répondez dans l'application Resgrid.",
				"Non è stato possibile registrare la tua risposta. Rispondi nell'app Resgrid.",
				"Nie udało się zapisać odpowiedzi. Odpowiedz w aplikacji Resgrid.",
				"Не вдалося записати вашу відповідь. Дайте відповідь у застосунку Resgrid.",
				"تعذر تسجيل ردك. يرجى الرد في تطبيق Resgrid."),

			// ---- MyScheduleActionHandler (my schedule) ----

			["Sched_Header"] = L(
				"Your schedule for {0}:",
				"Tu agenda para {0}:",
				"Ditt schema för {0}:",
				"Ihr Zeitplan für {0}:",
				"Votre planning pour {0} :",
				"Il tuo programma per {0}:",
				"Twój harmonogram na {0}:",
				"Ваш розклад на {0}:",
				"جدولك ليوم {0}:"),

			["Sched_None"] = L(
				"Nothing on your schedule for {0}.",
				"No hay nada en tu agenda para {0}.",
				"Inget på ditt schema för {0}.",
				"Nichts auf Ihrem Zeitplan für {0}.",
				"Rien à votre planning pour {0}.",
				"Niente in programma per {0}.",
				"Brak pozycji w harmonogramie na {0}.",
				"У вашому розкладі на {0} нічого немає.",
				"لا يوجد شيء في جدولك ليوم {0}."),

			["Sched_ShiftLine"] = L(
				"Shift: {0} ({1})",
				"Turno: {0} ({1})",
				"Skift: {0} ({1})",
				"Schicht: {0} ({1})",
				"Garde : {0} ({1})",
				"Turno: {0} ({1})",
				"Zmiana: {0} ({1})",
				"Зміна: {0} ({1})",
				"المناوبة: {0} ({1})"),

			["Sched_EventLine"] = EnOnly("{0}: {1}"),

			["Sched_AllDay"] = L(
				"All day",
				"Todo el día",
				"Hela dagen",
				"Ganztägig",
				"Toute la journée",
				"Tutto il giorno",
				"Cały dzień",
				"Увесь день",
				"طوال اليوم"),

			["Sched_BadDate"] = L(
				"I couldn't understand that date. Try MY SCHEDULE FOR 7/22.",
				"No pude entender esa fecha. Prueba MY SCHEDULE FOR 7/22.",
				"Jag förstod inte det datumet. Prova MY SCHEDULE FOR 7/22.",
				"Ich konnte dieses Datum nicht verstehen. Versuchen Sie MY SCHEDULE FOR 7/22.",
				"Je n'ai pas compris cette date. Essayez MY SCHEDULE FOR 7/22.",
				"Non ho capito quella data. Prova MY SCHEDULE FOR 7/22.",
				"Nie rozumiem tej daty. Spróbuj MY SCHEDULE FOR 7/22.",
				"Не вдалося розпізнати цю дату. Спробуйте MY SCHEDULE FOR 7/22.",
				"لم أفهم هذا التاريخ. جرّب MY SCHEDULE FOR 7/22."),

			["Sched_Error"] = L(
				"Error retrieving your schedule.",
				"Error al recuperar tu agenda.",
				"Det gick inte att hämta ditt schema.",
				"Fehler beim Abrufen Ihres Zeitplans.",
				"Erreur lors de la récupération de votre planning.",
				"Errore durante il recupero del tuo programma.",
				"Błąd podczas pobierania harmonogramu.",
				"Помилка отримання вашого розкладу.",
				"حدث خطأ أثناء استرداد جدولك."),

			// ---- Incident command (ICS) assistant ----
			// English-only for now (EnOnly): these are dense operational strings whose ICS terminology
			// needs a subject-matter translator per locale rather than a literal translation. A missing
			// culture falls back to English at lookup time, so non-English users still get an answer.

			["Incident_NoActiveCommand"] = EnOnly("I don't see an incident command established that you're working. Open a command board, or ask again with the call number (for example: PAR for 26-1)."),
			["Incident_NoCommandOnCall"] = EnOnly("No incident command has been established on {0} yet."),
			["Incident_BoardUnavailable"] = EnOnly("I couldn't read the command board for that incident. Try again in a moment."),
			["Incident_Error"] = EnOnly("Something went wrong reading the incident. Try again in a moment."),
			["Incident_WhichOne"] = EnOnly("You have more than one incident running. Which one?"),
			["Incident_WhichOneHint"] = EnOnly("Ask again with the call number, for example: PAR for 26-1"),
			["Incident_Unknown"] = EnOnly("unknown"),

			// Status / size-up
			["Incident_Elapsed"] = EnOnly("Command running {0}."),
			["Incident_Commander"] = EnOnly("IC: {0}."),
			["Incident_CommandPost"] = EnOnly("ICP: {0}."),
			["Incident_Staging"] = EnOnly("Staging: {0}."),
			["Incident_ResourceCounts"] = EnOnly("{0} units and {1} personnel across {2} lanes ({3} unassigned)."),
			["Incident_ParSummary"] = EnOnly("PAR: {0} tracked, {1} overdue, {2} approaching."),
			["Incident_ObjectiveSummary"] = EnOnly("Objectives: {0} of {1} complete."),
			["Incident_OpenNeeds"] = EnOnly("{0} needs still open."),
			["Incident_TimersDue"] = EnOnly("{0} timer(s) due now."),
			["Incident_Important"] = EnOnly("Important: {0}"),
			["Incident_EstimatedEnd"] = EnOnly("Estimated end: {0}."),

			// Accountability (PAR)
			["Incident_ParNone"] = EnOnly("No personnel accountability is being tracked on {0} — nobody has checked in and no check-in timer is running."),
			["Incident_ParHeader"] = EnOnly("PAR for {0}: {1} personnel tracked."),
			["Incident_ParCounts"] = EnOnly("{0} green, {1} approaching, {2} overdue."),
			["Incident_ParCriticalHeader"] = EnOnly("Overdue — not accounted for:"),
			["Incident_ParWarningHeader"] = EnOnly("Approaching check-in:"),
			["Incident_ParOverdueRow"] = EnOnly("- {0}: {1} min overdue"),
			["Incident_ParDueRow"] = EnOnly("- {0}: due in {1} min"),
			["Incident_ParAllGood"] = EnOnly("Everyone is accounted for."),

			// Resources
			["Incident_NoResources"] = EnOnly("Nothing is assigned to {0} yet."),
			["Incident_ResourcesHeader"] = EnOnly("{0}: {1} units and {2} personnel working."),
			["Incident_LaneLine"] = EnOnly("- {0}: {1} — {2}"),
			["Incident_UnassignedLine"] = EnOnly("- Unassigned pool: {0}"),
			["Incident_ExternalResources"] = EnOnly("- External / mutual aid resources tracked: {0}"),
			["Incident_NoUnassigned"] = EnOnly("Everything tracked on {0} is placed in a lane."),
			["Incident_UnassignedHeader"] = EnOnly("Unassigned on {0} ({1}):"),
			["Incident_LaneNotFound"] = EnOnly("I don't see a lane called \"{0}\". Lanes on the board: {1}"),
			["Incident_NoLanes"] = EnOnly("none yet"),
			["Incident_NoLanesYet"] = EnOnly("No lanes have been created on {0} yet, so there's no span of control to check."),
			["Incident_LaneHeader"] = EnOnly("{0} ({1}): {2} resources."),
			["Incident_LaneLead"] = EnOnly("Lead: {0}."),
			["Incident_LaneEmpty"] = EnOnly("Nothing is assigned to this lane."),
			["Incident_LaneObjective"] = EnOnly("Primary objective: {0} ({1}%)."),
			["Incident_TimeInLane"] = EnOnly("({0} in lane)"),

			// Span of control
			["Incident_SpanHeader"] = EnOnly("{0}: {1} lanes, {2} resources assigned."),
			["Incident_SpanAllGood"] = EnOnly("Span of control looks reasonable — every lane is within its limits and no lane is over {0} resources."),
			["Incident_SpanOverRow"] = EnOnly("- {0} is carrying {1} resources (limit {2}) — consider splitting it or adding a supervisor."),
			["Incident_SpanUnderRow"] = EnOnly("- {0} has {1} resources against a minimum of {2}."),
			["Incident_SpanNoLead"] = EnOnly("- No lead assigned: {0}"),

			// Objectives
			["Incident_NoObjectives"] = EnOnly("No tactical objectives have been set on {0} yet."),
			["Incident_ObjectivesHeader"] = EnOnly("{0}: {1} of {2} objectives complete. Still open:"),
			["Incident_ObjectivesAllComplete"] = EnOnly("Every objective on the board is complete."),
			["Incident_ObjectiveRow"] = EnOnly("{0} — {1} ({2}%){3}"),
			["Incident_ObjectiveOverdue"] = EnOnly(" [past target]"),
			["Incident_MissingBenchmarks"] = EnOnly("Common {0} benchmarks not on the board yet: {1}"),

			// Needs
			["Incident_NoNeeds"] = EnOnly("No needs have been recorded on {0}."),
			["Incident_NeedsHeader"] = EnOnly("{0}: {1} needs outstanding ({2} met, {3} cancelled)."),
			["Incident_NeedsAllMet"] = EnOnly("Everything ordered has been filled."),
			["Incident_NeedRow"] = EnOnly("- {0} [{1}] {2} — open {3}"),
			["Incident_NeedQuantity"] = EnOnly("{0}/{1}"),

			// Roles
			["Incident_RolesHeader"] = EnOnly("{0}: {1} ICS position(s) assigned."),
			["Incident_RoleRow"] = EnOnly("{0}: {1}"),
			["Incident_RolesUnfilled"] = EnOnly("Unfilled positions a {0} usually needs: {1}"),
			["Incident_RoleFilled"] = EnOnly("{0}: {1}"),
			["Incident_RoleUnfilled"] = EnOnly("No {0} is assigned on {1}."),
			["Incident_RoleUnknown"] = EnOnly("I don't recognize the position \"{0}\". Ask for ICS roles to see everything assigned."),
			["Incident_NoRit"] = EnOnly("I don't see a RIT/RIC lane on {0}. On a working incident that's worth assigning before crews go interior."),
			["Incident_RitFound"] = EnOnly("{0} is standing by with {1} resource(s)."),

			// Timeline / notes
			["Incident_TimelineEmpty"] = EnOnly("Nothing has been logged on {0} yet."),
			["Incident_TimelineEmptyWindow"] = EnOnly("Nothing has been logged in the last {0} minutes on {1}."),
			["Incident_TimelineHeader"] = EnOnly("{0} — last {1} log entries:"),
			["Incident_TimelineWindowHeader"] = EnOnly("{0} — last {1} minutes ({2} entries):"),
			["Incident_TimelineRow"] = EnOnly("- {0}: {1}{2}"),
			["Incident_NoNotes"] = EnOnly("No status notes have been recorded on {0}."),
			["Incident_NotesHeader"] = EnOnly("{0} — {1} status note(s):"),
			["Incident_NoteRow"] = EnOnly("- {0}: {1} ({2})"),

			// Timers
			["Incident_NoTimers"] = EnOnly("No timers are running on {0}."),
			["Incident_TimersHeader"] = EnOnly("{0}: {1} timer(s)."),
			["Incident_TimerDueRow"] = EnOnly("- {0}: DUE NOW"),
			["Incident_TimerRunningRow"] = EnOnly("- {0}: due in {1}"),
			["Incident_TimerNoDueRow"] = EnOnly("- {0}: running"),

			// Briefing (ICS-201 / transfer of command)
			["Incident_BriefingHeader"] = EnOnly("TRANSFER OF COMMAND BRIEFING — {0}"),
			["Incident_BriefingSituation"] = EnOnly("SITUATION"),
			["Incident_BriefingType"] = EnOnly("Incident type: {0}"),
			["Incident_BriefingAddress"] = EnOnly("Location: {0}"),
			["Incident_BriefingEstablished"] = EnOnly("Command established: {0} (running {1})"),
			["Incident_BriefingImportant"] = EnOnly("Important information: {0}"),
			["Incident_BriefingCommand"] = EnOnly("COMMAND"),
			["Incident_BriefingCommander"] = EnOnly("Incident Commander: {0}"),
			["Incident_BriefingIcp"] = EnOnly("Command post: {0}"),
			["Incident_BriefingStaging"] = EnOnly("Staging: {0}"),
			["Incident_BriefingRehab"] = EnOnly("Rehab: {0}"),
			["Incident_BriefingObjectives"] = EnOnly("OBJECTIVES"),
			["Incident_BriefingNoObjectives"] = EnOnly("- No objectives recorded"),
			["Incident_BriefingActionPlan"] = EnOnly("Action plan: {0}"),
			["Incident_BriefingOrganization"] = EnOnly("ORGANIZATION AND RESOURCES"),
			["Incident_BriefingNoLanes"] = EnOnly("- No lanes established"),
			["Incident_BriefingLaneRow"] = EnOnly("{0} (lead: {1}) — {2} resources: {3}"),
			["Incident_NoLead"] = EnOnly("no lead"),
			["Incident_BriefingAccountability"] = EnOnly("ACCOUNTABILITY"),
			["Incident_BriefingNoPar"] = EnOnly("No personnel accountability is being tracked."),
			["Incident_BriefingNeeds"] = EnOnly("OUTSTANDING NEEDS"),
			["Incident_BriefingNoNeeds"] = EnOnly("- None"),

			// Checklist
			["Incident_ChecklistHeader"] = EnOnly("{0} checklist for {1}."),
			["Incident_ChecklistDone"] = EnOnly("Already done on the board: {0}."),
			["Incident_ChecklistOutstanding"] = EnOnly("Not showing on the board yet:"),
			["Incident_ChecklistConfirm"] = EnOnly("Standard {0} items to confirm:"),
			["Incident_ChecklistDisclaimer"] = EnOnly("This is general ICS guidance, not your department's policy — your SOGs and your judgement come first."),
			["Incident_CheckCommand"] = EnOnly("Command established with a named IC"),
			["Incident_CheckIcp"] = EnOnly("Command post location set"),
			["Incident_CheckActionPlan"] = EnOnly("Action plan or objectives recorded"),
			["Incident_CheckSafety"] = EnOnly("Safety Officer assigned"),
			["Incident_CheckPar"] = EnOnly("Accountability / check-in running"),
			["Incident_CheckStaging"] = EnOnly("Staging designated"),

			// Weather
			["Incident_WeatherUnavailable"] = EnOnly("I couldn't get current conditions for {0}."),
			["Incident_WeatherHeader"] = EnOnly("Weather at {0}:"),
			["Incident_WeatherConditions"] = EnOnly("Conditions: {0}"),
			["Incident_WeatherTemperature"] = EnOnly("Temperature: {0}C / {1}F"),
			["Incident_WeatherWind"] = EnOnly("Wind: from the {0} at {1} kph / {2} mph{3}"),
			["Incident_WeatherGusts"] = EnOnly(", gusting {0} kph / {1} mph"),
			["Incident_WeatherHumidity"] = EnOnly("Relative humidity: {0}%"),
			["Incident_WeatherDownwind"] = EnOnly("Downwind side is to the {0} — keep staging and rehab out of it."),
		};
	}
}
