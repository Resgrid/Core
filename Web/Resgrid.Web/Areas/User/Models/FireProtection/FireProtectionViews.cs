using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;

namespace Resgrid.Web.Areas.User.Models.FireProtection
{
	public sealed class FireUnavailableView { public string Message { get; set; } public int StatusCode { get; set; } }

	public sealed class FireBoardView
	{
		public FireProtectionBoard Board { get; set; }
		public List<FireWatchSummary> Mine { get; set; } = new List<FireWatchSummary>();
		public string Error { get; set; }
	}

	public sealed class FireImpairmentListView
	{
		public List<FireImpairmentSummary> Rows { get; set; } = new List<FireImpairmentSummary>();
		public bool HasMore { get; set; }
		public bool Closed { get; set; }
		public int Page { get; set; }
		public bool CanManage { get; set; }
	}

	/// <summary>
	/// The impairment form posts six system rows; the empty ones post a system type of 0, which the enum binder cannot bind, so the row
	/// keeps the input's default type and would be saved as an unnamed sprinkler zone. A row is kept only when the member named it, linked
	/// an asset or chose a type; a named row with no type becomes "Other".
	/// </summary>
	public static class FireImpairmentSystemRows
	{
		public static List<FireImpairmentSystemInput> Filled(IList<FireImpairmentSystemInput> rows, Func<int, string> postedType)
		{
			var kept = new List<FireImpairmentSystemInput>();
			for (var i = 0; i < (rows?.Count ?? 0); i++)
			{
				var row = rows[i];
				if (row == null) continue;
				var posted = postedType?.Invoke(i);
				var typeChosen = int.TryParse(posted, out var value) ? value != 0 && Enum.IsDefined(typeof(FireProtectionSystemType), value) : posted == null && row.SystemType != 0;
				var named = !string.IsNullOrWhiteSpace(row.Label) || !string.IsNullOrWhiteSpace(row.InventoryAssetId);
				if (!typeChosen && !named) continue;
				if (!typeChosen) row.SystemType = FireProtectionSystemType.Other;
				kept.Add(row);
			}
			return kept;
		}
	}

	public sealed class FireImpairmentEditView
	{
		public FireImpairmentInput Input { get; set; }
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		/// <summary>Serialized Inventory assets to link a system to ("item — tag / serial"); empty when the member cannot view Inventory.</summary>
		public List<SelectListItem> Assets { get; set; } = new List<SelectListItem>();
		public bool IsNew { get; set; }
		public FireImpairmentState State { get; set; } = FireImpairmentState.Planned;
		public string Error { get; set; }
	}

	public sealed class FireImpairmentDetailView
	{
		public FireImpairmentView View { get; set; }
		public bool WorkOrdersAvailable { get; set; }
		public string Error { get; set; }
	}

	public sealed class FireWatchListView
	{
		public List<FireWatchSummary> Rows { get; set; } = new List<FireWatchSummary>();
		public bool HasMore { get; set; }
		public bool Closed { get; set; }
		public int Page { get; set; }
		public bool CanManage { get; set; }
	}

	public sealed class FireWatchStartView
	{
		public FireWatchStartInput Input { get; set; }
		public List<FireWatchType> Types { get; set; } = new List<FireWatchType>();
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		/// <summary>Shifts SM3: crew labels for "watchers from a crew"; empty (no picker) while Shifts.Rotations is off.</summary>
		public List<string> Crews { get; set; } = new List<string>();
		public List<ReadinessLabel> CheckpointLabels { get; set; } = new List<ReadinessLabel>();
		public string Context { get; set; }
		public string Error { get; set; }
	}

	public sealed class FireWatchDetailView
	{
		public FireWatchView View { get; set; }
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		public string Error { get; set; }
	}

	public sealed class FireWatchTypesView
	{
		public List<FireWatchType> Types { get; set; } = new List<FireWatchType>();
		public bool CanManage { get; set; }
		public string Error { get; set; }
	}

	public sealed class FireWatchTypeEditView
	{
		public FireWatchTypeInput Input { get; set; }
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Roles { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
		public string Error { get; set; }
	}

	public sealed class FireCheckpointLabelsView
	{
		public List<ReadinessLabel> Labels { get; set; } = new List<ReadinessLabel>();
		public bool CanManage { get; set; }
		public string Error { get; set; }
	}

	public sealed class ReadinessLabelPageView
	{
		public ReadinessLabelResolution Resolution { get; set; }
		public string Message { get; set; }
	}
}
