using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Reports.Personnel
{
	public class StaffingReportRow
	{
		public string Name { get; set; }
		public string Group { get; set; }
		public string Roles { get; set; }
		public int ActionTypeId { get; set; }
		public int Staffing { get; set; }
		public string StaffingTimestamp { get; set; }
		public string LastAction { get; set; }
		public int NextStaffing { get; set; }
		public string NextStaffingTimestamp { get; set; }
		public string StaffingNote { get; set; }
	}

	public class StaffingReportView
	{
		public Department Department { get; set; }
		public DateTime RunOn { get; set; }
		public List<StaffingReportRow> Rows { get; set; }
		//public StaffingBreakdown StaffingBreakdown { get; set; }
		public List<Tuple<string,int>> CustomStaffingBreakdown { get; set; }

		public List<GroupBreakdown> GroupBreakdowns { get; set; }
		public CustomState CustomStaffing { get; set; }

		public void AddStaffing(int staffingId)
		{
			if (CustomStaffingBreakdown == null)
				CustomStaffingBreakdown = new List<Tuple<string, int>>();


			if (!CustomStaffingBreakdown.Any())
			{
				var data = new Tuple<string,int>(GetStaffingName(staffingId), 1);
				CustomStaffingBreakdown.Add(data);
			}
			else
			{
				Tuple<string, int> newData;

				var name = GetStaffingName(staffingId);
				var data = CustomStaffingBreakdown.FirstOrDefault(x => x.Item1 == name);

				if (data != null)
				{
					newData = new Tuple<string, int>(name, data.Item2 + 1);
					CustomStaffingBreakdown.Remove(data);
				}
				else
					newData = new Tuple<string, int>(name, 1);

				CustomStaffingBreakdown.Add(newData);
			}
		}

		public string GetStaffingName(int staffingId)
		{
			// The department's own staffing level first, deleted ones included so older rows keep their name
			// (StatusOptionIds), then the built-in level.
			var staffing = CustomStaffing?.Details?.FirstOrDefault(x => x != null && x.CustomStateDetailId == staffingId);
			if (staffing != null)
				return staffing.ButtonText;

			switch (((UserStateTypes) staffingId))
			{
				case UserStateTypes.Available:
					return ScreenTexts.Get("BuiltIn.Available");
				case UserStateTypes.Delayed:
					return ScreenTexts.Get("BuiltIn.Delayed");
				case UserStateTypes.Unavailable:
					return ScreenTexts.Get("BuiltIn.Unavailable");
				case UserStateTypes.Committed:
					return ScreenTexts.Get("BuiltIn.Committed");
				case UserStateTypes.OnShift:
					return ScreenTexts.Get("Reports.StaffingOnShift");
				default:
					return ScreenTexts.Get("Msg.Unknown");
			}
		}
	}

	public class StaffingBreakdown
	{
		public int Available { get; set; }
		public int Delayed { get; set; }
		public int Unavailable { get; set; }
		public int Committed { get; set; }
		public int OnShift { get; set; }
	}

	//public class GroupBreakdown
	//{
	//	public string Name { get; set; }
	//	public int Available { get; set; }
	//	public int Delayed { get; set; }
	//	public int Unavailable { get; set; }
	//	public int Committed { get; set; }
	//	public int OnShift { get; set; }
	//}

	public class GroupBreakdown
	{
		public string Name { get; set; }
		public List<Tuple<string, int>> CustomStaffingBreakdown { get; set; }

		public GroupBreakdown()
		{
			CustomStaffingBreakdown = new List<Tuple<string, int>>();
		}

		public void AddStaffing(string name)
		{
			if (CustomStaffingBreakdown == null)
				CustomStaffingBreakdown = new List<Tuple<string, int>>();


			if (!CustomStaffingBreakdown.Any())
			{
				var data = new Tuple<string, int>(name, 1);
				CustomStaffingBreakdown.Add(data);
			}
			else
			{
				Tuple<string, int> newData;

				var data = CustomStaffingBreakdown.FirstOrDefault(x => x.Item1 == name);

				if (data != null)
				{
					newData = new Tuple<string, int>(name, data.Item2 + 1);
					CustomStaffingBreakdown.Remove(data);
				}
				else
					newData = new Tuple<string, int>(name, 1);

				CustomStaffingBreakdown.Add(newData);
			}
		}
	}
}