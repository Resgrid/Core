using System;
using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Web.Areas.User.Models.PublicConditions
{
	/// <summary>Public Conditions (lifeguard use case G1): the staff screen that sets conditions and publishes notices.</summary>
	public sealed class PublicConditionsIndexView
	{
		public PublicConditionsStaffView Staff { get; set; }
		/// <summary>The public page's address (blank until the board is set up).</summary>
		public string PublicUrl { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
		/// <summary>The department's current local time, for the notice start/expiry fields.</summary>
		public DateTime LocalNow { get; set; }
	}

	/// <summary>Department admins: the board, its locations and its link.</summary>
	public sealed class PublicConditionsSettingsView
	{
		public PublicConditionsStaffView Staff { get; set; }
		public PublicConditionBoardInput Input { get; set; }
		public List<PublicConditionsLocationRow> Rows { get; set; } = new List<PublicConditionsLocationRow>();
		public string PublicUrl { get; set; }
		public string EmbedUrl { get; set; }
		public string FeedUrl { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>One station on the settings page (posted back as Rows[i]).</summary>
	public sealed class PublicConditionsLocationRow
	{
		public int DepartmentGroupId { get; set; }
		public string StationName { get; set; }
		public bool Included { get; set; }
		public string PublicName { get; set; }
		public int SortOrder { get; set; }
	}

	public sealed class PublicConditionsHistoryView
	{
		public string LocationName { get; set; }
		public string LevelSet { get; set; }
		public List<PublicConditionChangeView> Changes { get; set; } = new List<PublicConditionChangeView>();
		public Department Department { get; set; }
	}
}
