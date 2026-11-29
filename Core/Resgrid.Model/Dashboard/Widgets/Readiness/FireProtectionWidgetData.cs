namespace Resgrid.Model.Dashboard.Widgets.Readiness
{
	/// <summary>fireProtection.status (Industrial ERT G11 MR1, Readiness Pro): open impairments and fire watches, counts only.</summary>
	public sealed class FireProtectionStatusWidgetData
	{
		public int ActiveImpairments { get; set; }
		public int ImpairedSystems { get; set; }
		public int NeedsMeasure { get; set; }
		public int OverThreshold { get; set; }
		public int ActiveWatches { get; set; }
		public int OverdueWatches { get; set; }
		public int WatchesWithoutWatcher { get; set; }
		public int MyWatches { get; set; }
	}

	/// <summary>equipment.due (Industrial ERT G11 MR1, Readiness Pro): equipment service due soon, overdue and failed, counts only.</summary>
	public sealed class EquipmentDueWidgetData
	{
		public int Classes { get; set; }
		public int DueSoon { get; set; }
		public int Overdue { get; set; }
		public int Failed { get; set; }
	}
}
