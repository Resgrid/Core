using System;
using System.Collections.Generic;

namespace Resgrid.Model.Dashboard.Widgets.Workforce
{
	/// <summary>tasks.mine (Workforce Pro SM10, shifts plan §11.4): the member's open tasks, assigned to them or waiting unclaimed in their audiences.</summary>
	public sealed class TasksMineWidgetData
	{
		/// <summary>Open tasks returned (at most the widget's page).</summary>
		public int Open { get; set; }

		public int Overdue { get; set; }

		/// <summary>The service returned a full page: there may be more on My tasks.</summary>
		public bool HasMore { get; set; }

		/// <summary>Workforce Pro has lapsed: the tasks are read-only.</summary>
		public bool ReadOnly { get; set; }

		public List<TasksMineItem> Items { get; set; } = new List<TasksMineItem>();
	}

	public sealed class TasksMineItem
	{
		/// <summary>Opens /User/Tasks/View/{Id}.</summary>
		public string Id { get; set; }

		public string Number { get; set; }

		public string Title { get; set; }

		/// <summary>DepartmentTaskStates 1–6.</summary>
		public int State { get; set; }

		/// <summary>DepartmentTaskPriorities 1–4.</summary>
		public int Priority { get; set; }

		public DateTime? DueOn { get; set; }

		public bool Overdue { get; set; }

		/// <summary>Waiting in one of the member's roles, groups or units, not claimed yet.</summary>
		public bool Unclaimed { get; set; }

		public string CategoryName { get; set; }

		/// <summary>#rrggbb, or null.</summary>
		public string CategoryColor { get; set; }
	}

	/// <summary>tasks.overdue (Workforce Pro SM10, managers): the board's counts, each drilling to the filtered board.</summary>
	public sealed class TasksOverdueWidgetData
	{
		/// <summary>The viewer may open the board (Manage tasks + a Workforce Pro seat + licensed); counts are zero otherwise.</summary>
		public bool CanManage { get; set; }

		/// <summary>The viewer holds Manage tasks but no seat (the widget says so instead of showing zeros).</summary>
		public bool SeatMissing { get; set; }

		public bool ReadOnly { get; set; }

		public int Open { get; set; }

		public int Overdue { get; set; }

		public int Blocked { get; set; }

		public int NeedsOwner { get; set; }

		public int AwaitingVerification { get; set; }
	}
}
