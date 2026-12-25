using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Net;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>
	/// A saved view of a list page (§18.2 "saved views"): a name and the list's filter query string, kept for one member or, when a manager
	/// shares it, for the whole department. Generic: <see cref="ListKey"/> names the list (<see cref="SavedListKeys"/>), and each list says
	/// which query keys a view may keep. No foreign keys: department deletion clears it (UnlinkedDepartmentCleanup on both databases).
	/// </summary>
	[Table("SavedListViews")]
	public class SavedListView : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int SavedListViewId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The member who saved it.</summary>
		public string UserId { get; set; }

		/// <summary><see cref="SavedListKeys"/>.</summary>
		public string ListKey { get; set; }

		public string Name { get; set; }

		/// <summary>The filter query string without the leading "?" (only the list's allowed keys; see <see cref="SavedListViewRules.Normalize"/>).</summary>
		public string QueryString { get; set; }

		/// <summary>Everyone in the department sees it (only a manager of the list may share).</summary>
		public bool IsShared { get; set; }

		public DateTime CreatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return SavedListViewId; }
			set { SavedListViewId = (int)value; }
		}

		[NotMapped]
		public string TableName => "SavedListViews";

		[NotMapped]
		public string IdName => "SavedListViewId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>The lists that keep saved views (SavedListViews.ListKey). Persisted: never rename a value.</summary>
	public static class SavedListKeys
	{
		/// <summary>The protocol library (Protocols/Index).</summary>
		public const string Protocols = "protocols";

		/// <summary>The query keys a saved view of each list may keep (anything else is dropped).</summary>
		public static IReadOnlyCollection<string> AllowedKeys(string listKey)
		{
			switch (listKey)
			{
				case Protocols: return new[] { "q", "kind", "category", "status", "owner", "review", "audience" };
				default: return Array.Empty<string>();
			}
		}

		public static bool IsKnown(string listKey) => AllowedKeys(listKey).Count > 0;
	}

	/// <summary>The rules of a saved view (pure, so tests pin them).</summary>
	public static class SavedListViewRules
	{
		public const int MaxNameLength = 100;
		public const int MaxQueryLength = 1000;
		public const int MaxPerMember = 25;
		public const int MaxSharedPerList = 50;

		/// <summary>The trimmed name, cut to <see cref="MaxNameLength"/>; null when blank.</summary>
		public static string CleanName(string name)
		{
			var trimmed = (name ?? string.Empty).Trim();
			if (trimmed.Length == 0)
				return null;
			return trimmed.Length > MaxNameLength ? trimmed.Substring(0, MaxNameLength).TrimEnd() : trimmed;
		}

		/// <summary>
		/// The query string a view keeps: only <paramref name="allowedKeys"/> (case-insensitive, written as the list spells them), blank
		/// values dropped, the first value of a repeated key, re-encoded in the allowed keys' order, without the leading "?". Null when
		/// nothing is left or the result is longer than <see cref="MaxQueryLength"/>.
		/// </summary>
		public static string Normalize(string query, IEnumerable<string> allowedKeys)
		{
			var allowed = (allowedKeys ?? Enumerable.Empty<string>()).ToList();
			if (allowed.Count == 0 || string.IsNullOrWhiteSpace(query))
				return null;

			var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
			{
				var eq = part.IndexOf('=');
				var key = WebUtility.UrlDecode(eq < 0 ? part : part.Substring(0, eq))?.Trim();
				var value = eq < 0 ? string.Empty : WebUtility.UrlDecode(part.Substring(eq + 1))?.Trim();
				if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value) || values.ContainsKey(key))
					continue;
				var canonical = allowed.FirstOrDefault(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));
				if (canonical != null)
					values[canonical] = value;
			}

			var pairs = allowed.Where(values.ContainsKey).Select(k => WebUtility.UrlEncode(k) + "=" + WebUtility.UrlEncode(values[k])).ToList();
			if (pairs.Count == 0)
				return null;
			var result = string.Join("&", pairs);
			return result.Length > MaxQueryLength ? null : result;
		}

		/// <summary>The views a member sees on a list: their own and the department's shared ones, shared first, then by name.</summary>
		public static List<SavedListView> Visible(IEnumerable<SavedListView> views, string userId)
		{
			return (views ?? Enumerable.Empty<SavedListView>())
				.Where(v => v != null && (v.IsShared || string.Equals(v.UserId, userId, StringComparison.OrdinalIgnoreCase)))
				.OrderByDescending(v => v.IsShared).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		/// <summary>The member who saved a view may delete it; a manager of the list may also delete a shared one.</summary>
		public static bool CanDelete(SavedListView view, string userId, bool managesList)
		{
			if (view == null)
				return false;
			return string.Equals(view.UserId, userId, StringComparison.OrdinalIgnoreCase) || (view.IsShared && managesList);
		}
	}

	/// <summary>Why a view could not be saved.</summary>
	public enum SavedListViewErrors
	{
		None = 0,
		UnknownList = 1,
		NameRequired = 2,
		NothingToSave = 3,
		TooMany = 4,
		NotAllowedToShare = 5
	}
}
