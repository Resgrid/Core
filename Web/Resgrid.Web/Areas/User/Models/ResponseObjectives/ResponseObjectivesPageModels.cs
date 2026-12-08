using System.Collections.Generic;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Web.Areas.User.Models.ResponseObjectives
{
	public sealed class ResponseObjectivesShellView
	{
		public string Section { get; set; }
		public bool HasSet { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
		public List<string> ErrorDetails { get; set; } = new List<string>();
	}

	/// <summary>The objective set editor: the form, the preset picker, and the call types, priorities and groups an objective can be scoped to.</summary>
	public sealed class ObjectiveSetEditView
	{
		public ObjectiveSetForm Form { get; set; } = new ObjectiveSetForm();
		public bool IsNew { get; set; }
		public bool FromPreset { get; set; }
		public List<string> CallTypes { get; set; } = new List<string>();
		public List<KeyValuePair<int, string>> Priorities { get; set; } = new List<KeyValuePair<int, string>>();
		public List<KeyValuePair<int, string>> Groups { get; set; } = new List<KeyValuePair<int, string>>();
	}

	public sealed class ObjectiveSetForm
	{
		public string Name { get; set; }
		public string PresetKey { get; set; }
		public int? Revision { get; set; }
		public List<ObjectiveForm> Objectives { get; set; } = new List<ObjectiveForm>();
	}

	/// <summary>One objective as posted. The target percent is a string (parsed invariant).</summary>
	public sealed class ObjectiveForm
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int Metric { get; set; } = (int)ResponseObjectiveMetrics.Turnout;
		public int Seconds { get; set; }
		public string TargetPercent { get; set; }
		public int MinimumStaff { get; set; }
		public List<string> CallTypes { get; set; } = new List<string>();
		public List<int> Priorities { get; set; } = new List<int>();
		public List<int> GroupIds { get; set; } = new List<int>();
		public bool Enabled { get; set; } = true;
		public bool Remove { get; set; }
	}

	public sealed class ObjectivesReportView
	{
		public ResponseObjectivesReport Report { get; set; } = new ResponseObjectivesReport();
		/// <summary>The range as "yyyy-MM-dd" (the date inputs' values).</summary>
		public string From { get; set; }
		public string To { get; set; }
		public string Max { get; set; }
	}
}
