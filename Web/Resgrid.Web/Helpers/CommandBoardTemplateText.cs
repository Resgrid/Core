using System.Linq;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.CommandBoards;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// The command board examples in the viewer's language: how the gallery shows them, and the text a board made from one starts with. An
	/// example or lane without a translation stays as the catalog wrote it.
	/// </summary>
	public static class CommandBoardTemplateText
	{
		private static string Shown(string key, string english) => ScreenTexts.Find("Command.Template" + key) ?? english;
		private static string Token(string english) => string.Concat(english.Where(char.IsLetterOrDigit));

		public static string Category(string category) => Shown("Category." + Token(category), category);
		public static string Name(CommandBoardTemplate template) => Shown("Name." + template.Id, template.Name);
		public static string Description(CommandBoardTemplate template) => Shown("Description." + template.Id, template.Description);
		public static string LaneName(CommandBoardTemplateLane lane) => Shown("Lane." + Token(lane.Name), lane.Name);
		public static string LaneDescription(CommandBoardTemplate template, CommandBoardTemplateLane lane) =>
			Shown("LaneHelp." + template.Id + "." + Token(lane.Name), lane.Description);

		/// <summary>The words the gallery searches: the viewer's language, and English so an English discipline or keyword still finds the example.</summary>
		public static string SearchText(CommandBoardTemplate template) => template.SearchText + " " + string.Join(" ",
			new[] { Name(template), Category(template.Category), Description(template) }
				.Concat(template.Lanes.SelectMany(lane => new[] { LaneName(lane), LaneDescription(template, lane) }))).ToLower(System.Globalization.CultureInfo.CurrentUICulture);

		/// <summary>Words an unsaved board made from the example in the viewer's language. Lane types, limits and requirements stay as they are.</summary>
		public static CommandDefinition Word(CommandDefinition definition, CommandBoardTemplate template)
		{
			definition.Name = Name(template);
			definition.Description = Description(template);
			foreach (var (assignment, lane) in definition.Assignments.OrderBy(a => a.SortOrder).Zip(template.Lanes))
			{
				assignment.Name = LaneName(lane);
				assignment.Description = LaneDescription(template, lane);
			}
			return definition;
		}
	}
}
