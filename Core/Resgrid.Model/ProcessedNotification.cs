using System;
using System.Collections.Generic;
using Resgrid.Model.Events;

namespace Resgrid.Model
{
	public class ProcessedNotification
	{
		public string MessageId { get; set; }
		public int DepartmentId { get; set; }
		public int ItemId { get; set; }
		public EventTypes Type { get; set; }
		public string Data { get; set; }
		public string Value { get; set; }
		public List<string> Users { get; set; }
		public int PersonnelRoleTargeted { get; set; }
		public string UnitTypeTargeted { get; set; }

		/// <summary>Every role whose availability rule matched this event (<see cref="PersonnelRoleTargeted"/> is the last one).</summary>
		public List<int> PersonnelRolesTargeted { get; set; }

		/// <summary>Every unit type, by name, whose availability rule matched this event (<see cref="UnitTypeTargeted"/> is the last one).</summary>
		public List<string> UnitTypesTargeted { get; set; }

		public ProcessedNotification()
		{
			Users = new List<string>();
			PersonnelRolesTargeted = new List<int>();
			UnitTypesTargeted = new List<string>();
		}
	}
}