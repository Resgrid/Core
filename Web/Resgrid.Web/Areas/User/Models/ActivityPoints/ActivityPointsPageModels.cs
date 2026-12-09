using System;
using System.Collections.Generic;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Web.Areas.User.Models.ActivityPoints
{
	/// <summary>What every Activity points page's shell needs: the section strip, the flash message and the caller's rights.</summary>
	public sealed class ActivityPointsShellView
	{
		public string Section { get; set; }
		public bool CanManage { get; set; }
		public bool CanSeeOwn { get; set; }
		public bool HasProgram { get; set; }
		public string PresetKey { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
		public List<string> ErrorDetails { get; set; } = new List<string>();
	}

	/// <summary>The program editor (managers): the form, the preset picker and the calendar types a category can credit.</summary>
	public sealed class ActivityProgramEditView
	{
		public ActivityProgramForm Form { get; set; } = new ActivityProgramForm();
		public bool IsNew { get; set; }
		public bool FromPreset { get; set; }
		public List<KeyValuePair<int, string>> CalendarTypes { get; set; } = new List<KeyValuePair<int, string>>();
	}

	/// <summary>The program as posted. Numbers are strings (parsed invariant, so a German or French UI posts the same values).</summary>
	public sealed class ActivityProgramForm
	{
		public string Name { get; set; }
		public int YearStartMonth { get; set; } = 1;
		public string AnnualThreshold { get; set; }
		public bool MembersSeeOwnPoints { get; set; } = true;
		public string PresetKey { get; set; }
		public int? Revision { get; set; }
		public List<ActivityCategoryForm> Categories { get; set; } = new List<ActivityCategoryForm>();
	}

	public sealed class ActivityCategoryForm
	{
		public string Key { get; set; }
		public string Name { get; set; }
		public int Kind { get; set; } = (int)ActivityKinds.Other;
		public int Unit { get; set; }
		public string PointsPerUnit { get; set; }
		public string AnnualCap { get; set; }
		public int Mode { get; set; }
		/// <summary>Percent-of-calls tiers, one per line: "department calls from; percent; points".</summary>
		public string Tiers { get; set; }
		public List<int> CalendarTypeIds { get; set; } = new List<int>();
		public bool Enabled { get; set; } = true;
		public bool Remove { get; set; }
	}

	public sealed class ActivityCreditsView
	{
		public ActivityCreditPage Page { get; set; } = new ActivityCreditPage();
		public int Year { get; set; }
		public List<int> Years { get; set; } = new List<int>();
		public string MemberUserId { get; set; }
		public string CategoryKey { get; set; }
		public List<KeyValuePair<string, string>> Members { get; set; } = new List<KeyValuePair<string, string>>();
		public List<ActivityPointsCategory> Categories { get; set; } = new List<ActivityPointsCategory>();
		public bool CanManage { get; set; }
		public DateTime TodayLocal { get; set; }
		public int PageNumber { get; set; } = 1;
		public int PageCount { get; set; } = 1;
	}

	public sealed class ActivityCorrectionsView
	{
		public List<ActivityCorrectionView> Items { get; set; } = new List<ActivityCorrectionView>();
		public bool CanManage { get; set; }
		public bool PendingOnly { get; set; }
	}

	/// <summary>The member's own year: points per category, their credits, the correction form and their requests.</summary>
	public sealed class ActivityMineView
	{
		public ActivityPointsReport Report { get; set; } = new ActivityPointsReport();
		public ActivityPointsMemberResult Me { get; set; }
		public ActivityCreditPage Credits { get; set; } = new ActivityCreditPage();
		public List<ActivityCorrectionView> Corrections { get; set; } = new List<ActivityCorrectionView>();
		public List<ActivityPointsCategory> Categories { get; set; } = new List<ActivityPointsCategory>();
		public int Year { get; set; }
		public List<int> Years { get; set; } = new List<int>();
		public DateTime TodayLocal { get; set; }
		public string CorrectEntryId { get; set; }
		public int PageNumber { get; set; } = 1;
		public int PageCount { get; set; } = 1;
	}

	public sealed class ActivityReportView
	{
		public ActivityPointsReport Report { get; set; } = new ActivityPointsReport();
		public int Year { get; set; }
		public List<int> Years { get; set; } = new List<int>();
	}
}
