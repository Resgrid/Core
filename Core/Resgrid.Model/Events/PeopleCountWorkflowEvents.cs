using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened to a people count area's capacity level (<see cref="PeopleCountWorkflowEvent"/>). The trigger is 323 + the value (324-326).</summary>
	public enum PeopleCountWorkflowChanges
	{
		NearlyFull = 1,
		Full = 2,
		BackToNormal = 3
	}

	/// <summary>
	/// Family "people_count_event" (triggers 324-326): an area's occupancy count reached its nearly-full threshold, reached its capacity, or
	/// fell back below the nearly-full threshold (with the hysteresis margin). Raised by PeopleCountsService after the count is stored, once
	/// per crossing. Counts, ids and names of areas and stations only: there is nothing about people to carry.
	/// </summary>
	public class PeopleCountWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 323;

		public int DepartmentId { get; set; }

		public PeopleCountWorkflowChanges Change { get; set; }

		public int AreaId { get; set; }

		public string AreaName { get; set; }

		public string AreaCode { get; set; }

		/// <summary>The area's station or venue group (0 when none).</summary>
		public int StationGroupId { get; set; }

		public string StationName { get; set; }

		public int Occupancy { get; set; }

		public int Capacity { get; set; }

		public int WarningPercent { get; set; }

		/// <summary>Occupancy as a percent of capacity, one decimal.</summary>
		public decimal PercentOfCapacity { get; set; }

		/// <summary>When the count was taken (UTC).</summary>
		public DateTime CountedOn { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>PeopleCountNearlyFull (324), PeopleCountFull (325) or PeopleCountBackToNormal (326).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
