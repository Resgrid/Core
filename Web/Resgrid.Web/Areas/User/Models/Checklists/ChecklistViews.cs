using System.Collections.Generic;
using Resgrid.Model.Checklists;

namespace Resgrid.Web.Areas.User.Models.Checklists
{
	public class ChecklistIndexView { public List<ChecklistDefinitionView> Definitions { get; set; } public bool HasMore { get; set; } public bool CanManage { get; set; } public int Page { get; set; } }
	public class ChecklistEditView
	{
		public bool AssetsAvailable { get; set; } public string Id { get; set; } public int Revision { get; set; } public ChecklistForm Form { get; set; }
		/// <summary>Workforce Pro SM10b: the "Create a task on failure" item options, shown only while Workforce Pro and Workforce.Tasks are offered.</summary>
		public ChecklistTaskOptionsView TaskOptions { get; set; } = new ChecklistTaskOptionsView();
	}
	/// <summary>What the builder offers for a failed item's task: the active task categories and the department's roles (ids and names only).</summary>
	public class ChecklistTaskOptionsView
	{
		public bool Available { get; set; }
		public List<ChecklistTaskOption> Categories { get; set; } = new List<ChecklistTaskOption>();
		public List<ChecklistTaskOption> Roles { get; set; } = new List<ChecklistTaskOption>();
	}
	public class ChecklistTaskOption { public string Id { get; set; } public string Name { get; set; } }
	public class ChecklistDetailView
	{
		public ChecklistDefinitionView Definition { get; set; }
		public List<ChecklistHistoryEntry> History { get; set; }
		public List<ChecklistTarget> Targets { get; set; } = new List<ChecklistTarget>();
		public bool CanManage { get; set; }
		public bool CanStart { get; set; }
		public bool HasMore { get; set; }
		public int Page { get; set; }
	}
	public class ChecklistLockedView { public string Page { get; set; } public string Id { get; set; } }
}
