using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Http;

namespace Resgrid.Web.Areas.User.Models.Calls
{
	/// <summary>
	/// The people, groups, roles and units a call form had checked when it was posted (the dispatchUser_/dispatchGroup_/
	/// dispatchRole_/dispatchUnit_ checkboxes). A refused form is shown again with its grids reloaded from the server, which
	/// would otherwise come back with every box unchecked: a dispatcher who fixes the refused field and submits again without
	/// rechecking them would save the call without those resources. The page checks these again as its grids load.
	/// </summary>
	public class PostedDispatchSelection
	{
		public const string UserPrefix = "dispatchUser_";
		public const string GroupPrefix = "dispatchGroup_";
		public const string RolePrefix = "dispatchRole_";
		public const string UnitPrefix = "dispatchUnit_";

		public List<string> UserIds { get; set; } = new List<string>();
		public List<int> GroupIds { get; set; } = new List<int>();
		public List<int> RoleIds { get; set; } = new List<int>();
		public List<int> UnitIds { get; set; } = new List<int>();

		/// <summary>The checked boxes of a posted form; keys that do not carry a usable id are left out.</summary>
		public static PostedDispatchSelection FromForm(IFormCollection collection)
		{
			var selection = new PostedDispatchSelection();
			if (collection == null)
				return selection;

			foreach (var key in collection.Keys)
			{
				if (string.IsNullOrEmpty(key))
					continue;

				if (key.StartsWith(UserPrefix, StringComparison.Ordinal))
				{
					var userId = key.Substring(UserPrefix.Length);
					if (userId.Length > 0 && !selection.UserIds.Contains(userId, StringComparer.Ordinal))
						selection.UserIds.Add(userId);
				}
				else if (key.StartsWith(GroupPrefix, StringComparison.Ordinal))
					AddId(selection.GroupIds, key.Substring(GroupPrefix.Length));
				else if (key.StartsWith(RolePrefix, StringComparison.Ordinal))
					AddId(selection.RoleIds, key.Substring(RolePrefix.Length));
				else if (key.StartsWith(UnitPrefix, StringComparison.Ordinal))
					AddId(selection.UnitIds, key.Substring(UnitPrefix.Length));
			}

			return selection;
		}

		private static void AddId(List<int> ids, string value)
		{
			if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && !ids.Contains(id))
				ids.Add(id);
		}
	}
}
