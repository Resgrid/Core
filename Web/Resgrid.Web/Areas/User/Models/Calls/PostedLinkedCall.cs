using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Resgrid.Web.Areas.User.Models.Calls
{
	/// <summary>
	/// A linked call a call form posted: the hidden linkedCall_{id} input the page adds for each call picked, with the note
	/// typed for it (linkedCallNote_{id}). A refused Add Archived Call form lists these again, so a resubmit keeps the links.
	/// </summary>
	public class PostedLinkedCall
	{
		public const string CallPrefix = "linkedCall_";
		public const string NotePrefix = "linkedCallNote_";

		public int CallId { get; set; }

		/// <summary>The note typed for the link; null when the form posted none.</summary>
		public string Note { get; set; }

		/// <summary>How the linked call is named in the table; set by the controller from the stored call, never from the post.</summary>
		public string Text { get; set; }

		/// <summary>The linked calls of a posted form, in the order posted; keys that do not carry a usable id are left out.</summary>
		public static List<PostedLinkedCall> FromForm(IFormCollection collection)
		{
			var linked = new List<PostedLinkedCall>();
			if (collection == null)
				return linked;

			foreach (var key in collection.Keys)
			{
				if (string.IsNullOrEmpty(key) || !key.StartsWith(CallPrefix, StringComparison.Ordinal))
					continue;

				if (!int.TryParse(key.Substring(CallPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var callId) || callId <= 0 ||
					linked.Exists(x => x.CallId == callId))
					continue;

				var noteKey = NotePrefix + callId.ToString(CultureInfo.InvariantCulture);
				linked.Add(new PostedLinkedCall
				{
					CallId = callId,
					Note = collection.ContainsKey(noteKey) ? collection[noteKey].ToString() : null
				});
			}

			return linked;
		}
	}
}
