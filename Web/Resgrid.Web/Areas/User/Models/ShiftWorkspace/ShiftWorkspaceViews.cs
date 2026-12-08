using System;
using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ShiftWorkspace
{
	/// <summary>What every Shifts workspace page hands its React element: the strings and the member's language.</summary>
	public abstract class ShiftWorkspaceElementView
	{
		/// <summary>Every ShiftWorkspace resx key the element reads (Board., Day., Editor., Crews.), in the member's language.</summary>
		public Dictionary<string, string> Strings { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
		public int DepartmentId { get; set; }
		public string Culture { get; set; }
		public string LoadingText { get; set; }
	}

	/// <summary>ShiftWorkspace/Board: the roster board (rg-shift-roster-board).</summary>
	public sealed class ShiftWorkspaceBoardView : ShiftWorkspaceElementView
	{
		/// <summary>yyyy-MM-dd, or empty for the department's today.</summary>
		public string Date { get; set; }
		/// <summary>day | week | period | 4weeks.</summary>
		public string View { get; set; }
		public int? ShiftId { get; set; }
		public int? GroupId { get; set; }
		/// <summary>The day page; the element appends ?shiftDayId=.</summary>
		public string DayUrl { get; set; }
		public bool CanCreateShift { get; set; }
		public bool CanCreateStaticShift { get; set; }
	}

	/// <summary>ShiftWorkspace/Day: one shift day (rg-shift-day-view).</summary>
	public sealed class ShiftWorkspaceDayView : ShiftWorkspaceElementView
	{
		public int ShiftDayId { get; set; }
		public int ShiftId { get; set; }
		public string ShiftName { get; set; }
		/// <summary>The day in the department's calendar, yyyy-MM-dd (the board link and the template form).</summary>
		public string Date { get; set; }
		public string DateText { get; set; }
		/// <summary>The board on this day; the element appends ?date=.</summary>
		public string BoardUrl { get; set; }
		public bool CanEditShift { get; set; }
		/// <summary>The caller supervises the shift: may save the day as a template.</summary>
		public bool CanSaveTemplate { get; set; }
		public List<ShiftWorkspaceOption> Groups { get; set; } = new List<ShiftWorkspaceOption>();
	}

	/// <summary>ShiftWorkspace/Editor: the one-page shift editor (rg-shift-editor).</summary>
	public sealed class ShiftWorkspaceEditorView : ShiftWorkspaceElementView
	{
		public bool IsNew { get; set; }
		public int ShiftId { get; set; }
		public string ShiftName { get; set; }
		/// <summary>The element's initial state (EditorInitial in ShiftEditorElement.tsx), serialized.</summary>
		public string InitialJson { get; set; }
		public string ReturnUrl { get; set; }
		/// <summary>The caller may save the shift as a definition template (an existing shift they supervise).</summary>
		public bool CanSaveTemplate { get; set; }
	}

	/// <summary>ShiftWorkspace/Crews: static shifts (Workshifts) and their unit crews (rg-shift-crews, SF-26).</summary>
	public sealed class ShiftWorkspaceCrewsView : ShiftWorkspaceElementView
	{
		public string Date { get; set; }
		public bool CanCreate { get; set; }
		public bool CanEdit { get; set; }
		public bool CanDelete { get; set; }
		public string EditUrl { get; set; }
		public string DayUrl { get; set; }
		public List<ShiftWorkspaceCrewRow> Workshifts { get; set; } = new List<ShiftWorkspaceCrewRow>();
	}

	public sealed class ShiftWorkspaceCrewRow
	{
		public string WorkshiftId { get; set; }
		public string Name { get; set; }
		public string Color { get; set; }
		public string Times { get; set; }
		public string Units { get; set; }
	}

	/// <summary>ShiftWorkspace/Templates: saved day rosters and shift definitions (agent B's IShiftRosterChangesService).</summary>
	public sealed class ShiftWorkspaceTemplatesView
	{
		public List<ShiftWorkspaceTemplateRow> Templates { get; set; } = new List<ShiftWorkspaceTemplateRow>();
		/// <summary>Shifts the caller supervises (apply targets, save-a-shift source).</summary>
		public List<ShiftWorkspaceOption> Shifts { get; set; } = new List<ShiftWorkspaceOption>();
		public bool CanSave { get; set; }
		public bool CanCreateShift { get; set; }
		public string Today { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }

		/// <summary>The template the apply form is open for (a preview round trip), else null.</summary>
		public ShiftWorkspaceTemplateApplyInput Apply { get; set; }
		public ShiftWorkspaceTemplateRow ApplyTemplate { get; set; }
		public List<ShiftWorkspaceChangeRow> Preview { get; set; }
		/// <summary>A labor rule needs a reason before the apply runs (the preview says so; the reason field shows).</summary>
		public bool RequiresReason { get; set; }
	}

	public sealed class ShiftWorkspaceTemplateRow
	{
		public int ShiftTemplateId { get; set; }
		public string Name { get; set; }
		public int Kind { get; set; }
		public string KindText { get; set; }
		public int? ShiftId { get; set; }
		public string ShiftName { get; set; }
		public string GroupName { get; set; }
		public int EntryCount { get; set; }
		public string Updated { get; set; }
		public bool CanManage { get; set; }
	}

	public sealed class ShiftWorkspaceTemplateApplyInput
	{
		public int ShiftTemplateId { get; set; }
		public int ShiftId { get; set; }
		/// <summary>yyyy-MM-dd, the department's calendar.</summary>
		public string Start { get; set; }
		public int Days { get; set; } = 1;
		public int Scope { get; set; }
		public int Mode { get; set; }
		public string LaborRuleReason { get; set; }
	}

	public sealed class ShiftWorkspaceChangeRow
	{
		public string Date { get; set; }
		public string Member { get; set; }
		public string Change { get; set; }
		public string State { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>ShiftWorkspace/Settings: the hub of the module's configuration and personal settings pages.</summary>
	public sealed class ShiftWorkspaceSettingsView
	{
		public List<ShiftWorkspaceSettingsGroup> Groups { get; set; } = new List<ShiftWorkspaceSettingsGroup>();
	}

	public sealed class ShiftWorkspaceSettingsGroup
	{
		public string Title { get; set; }
		public List<ShiftWorkspaceSettingsCard> Cards { get; set; } = new List<ShiftWorkspaceSettingsCard>();
	}

	public sealed class ShiftWorkspaceSettingsCard
	{
		public string Id { get; set; }
		public string Title { get; set; }
		public string Help { get; set; }
		public string Icon { get; set; }
		public string Controller { get; set; }
		public string Action { get; set; }
	}

	public sealed class ShiftWorkspaceOption
	{
		public int Id { get; set; }
		public string Name { get; set; }
	}
}
