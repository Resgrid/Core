using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Web.Areas.User.Models.ShiftBids
{
	/// <summary>The shell of the bids pages: access, the dunning grace end, and the flashed message or refusal.</summary>
	public sealed class ShiftBidShellView
	{
		public ShiftBidModuleAccess Access { get; set; } = new ShiftBidModuleAccess();
		public DateTime? GraceEndsUtc { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	public sealed class ShiftBidRoundsPageView
	{
		public ShiftBidModuleAccess Access { get; set; } = new ShiftBidModuleAccess();
		public List<BidRoundSummaryView> Rounds { get; set; } = new List<BidRoundSummaryView>();
		public bool IncludeFinished { get; set; }
	}

	/// <summary>The round board: the round, its bidders and ledger, and the stamp the page polls to know when to reload.</summary>
	public sealed class ShiftBidRoundPageView
	{
		public BidRoundView View { get; set; }
		public string Stamp { get; set; }

		/// <summary>The bidders on turn, for the manager's "pick for" forms.</summary>
		public List<BidderView> OnTurn { get; set; } = new List<BidderView>();
	}

	/// <summary>One choice the round form can offer: a shift (and group), or a position on a shift.</summary>
	public sealed class BidOptionChoice
	{
		/// <summary>"s:{shiftId}:{groupId or 0}" or "p:{shiftId}:{positionId}".</summary>
		public string Key { get; set; }
		public string Label { get; set; }
		public bool Selected { get; set; }
		public int? Capacity { get; set; }
	}

	/// <summary>The round form (dates and times as the department's local inputs).</summary>
	public sealed class BidRoundForm
	{
		public string RoundId { get; set; }
		public int Revision { get; set; }
		public string Name { get; set; }
		public ShiftBidRoundKinds Kind { get; set; }
		public ShiftBidOrderModes OrderMode { get; set; }
		public ShiftBidLaneModes LaneMode { get; set; }
		public ShiftBidAudienceKinds AudienceKind { get; set; }
		public List<int> AudienceGroupIds { get; set; } = new List<int>();
		public List<int> AudienceShiftIds { get; set; } = new List<int>();
		public List<int> AudienceRoleIds { get; set; } = new List<int>();
		public string OpensOn { get; set; }
		public string ClosesOn { get; set; }
		public int TurnMinutes { get; set; } = 1440;
		public ShiftBidTimeoutBehaviors TimeoutBehavior { get; set; }
		public int PicksPerMember { get; set; } = 1;
		public string PeriodStart { get; set; }
		public string PeriodEnd { get; set; }
		public string ApplyFrom { get; set; }
		public int? TimeOffTypeId { get; set; }
		public int MinDaysPerPick { get; set; } = 1;
		public int MaxDaysPerPick { get; set; } = 14;
		public int? MaxDaysPerMember { get; set; }
		public ShiftBidSlotScopes SlotScope { get; set; }
		public int? SlotLimitPerDay { get; set; }
		public bool CountExistingTimeOff { get; set; } = true;
		public int? ReliefRuleId { get; set; }
		public bool Notify { get; set; } = true;
		public List<string> OptionKeys { get; set; } = new List<string>();
	}

	public sealed class ShiftBidEditPageView
	{
		public BidRoundForm Form { get; set; } = new BidRoundForm();

		/// <summary>The round is a draft (or new): everything can change; otherwise name, deadline, turn length and notices only.</summary>
		public bool IsDraft { get; set; } = true;
		public ShiftBidRoundStatuses Status { get; set; }
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Shifts { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Roles { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> TimeOffTypes { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> ReliefRules { get; set; } = new List<SelectListItem>();
		public List<BidOptionChoice> ShiftChoices { get; set; } = new List<BidOptionChoice>();
		public List<BidOptionChoice> PositionChoices { get; set; } = new List<BidOptionChoice>();
	}

	/// <summary>The bids pages name every enum the same way ("Kind{name}", "Status{name}", ...).</summary>
	public static class ShiftBidLabels
	{
		public static string Kind(IStringLocalizer l, int value) => l["Kind" + (ShiftBidRoundKinds)value].Value;
		public static string Status(IStringLocalizer l, int value) => l["Status" + (ShiftBidRoundStatuses)value].Value;
		public static string State(IStringLocalizer l, int value) => l["State" + (ShiftBidderStates)value].Value;
		public static string PickKind(IStringLocalizer l, int value) => l["PickKind" + (ShiftBidPickKinds)value].Value;
		public static string Reason(IStringLocalizer l, int value) => l["Reason" + (ShiftBidReasons)value].Value;

		/// <summary>An option's label; a relief group reads "Relief group {n}" in the reader's language.</summary>
		public static string Option(IStringLocalizer l, string label, int? reliefGroup) =>
			reliefGroup.HasValue ? string.Format(System.Globalization.CultureInfo.CurrentCulture, l["ReliefGroupN"].Value, reliefGroup.Value) : label;
	}
}
