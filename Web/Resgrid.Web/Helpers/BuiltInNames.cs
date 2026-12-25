using System;
using System.Linq;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// The names Resgrid itself gives to statuses, staffing levels, call priorities and dropdown types, in the viewer's language. The
	/// stored and outbound text stays English, so translate where a page shows the name, never where it is compared, saved or sent.
	/// Names a department chose are its own words and come back as written.
	/// </summary>
	public static class BuiltInNames
	{
		private static readonly Type[] SharedNames = { typeof(UserStateTypes), typeof(ActionTypes), typeof(UnitStateTypes), typeof(CallStates), typeof(ClosedOnlyCallStates), typeof(CallPriority) };

		public static string DisplayText(this CustomStateDetail state) =>
			state.CustomStateId == 0 ? Translate(state.ButtonText) : state.ButtonText;

		public static string DisplayText(this DepartmentCallPriority priority) =>
			priority.IsSystemPriority ? Translate(priority.Name) : priority.Name;

		public static string DisplayText(this MapIconLegendState state) =>
			state.IsBuiltIn ? Translate(state.Name) : state.Name;

		/// <summary>A built-in English name ("On Scene") in the viewer's language; anything else is returned unchanged.</summary>
		public static string Translate(string name) =>
			string.IsNullOrWhiteSpace(name) ? name : ScreenTexts.Find("BuiltIn." + Token(name)) ?? name;

		/// <summary>A dropdown option's name, or the enum member's own name when it has no text (mobile carriers are brands).</summary>
		public static string ForEnum(object value)
		{
			var type = value.GetType();

			return ScreenTexts.Find(SharedNames.Contains(type) ? $"BuiltIn.{value}" : $"Enum.{type.Name}.{value}") ?? value.ToString();
		}

		// "Out Of Service", "Out of Service" and OutOfService are one name.
		private static string Token(string name) =>
			string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => char.ToUpperInvariant(word[0]) + word.Substring(1)));
	}
}
