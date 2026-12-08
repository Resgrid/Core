using System.Collections.Generic;
using Resgrid.Web.Areas.User.Models.ShiftCallbacks;

namespace Resgrid.Web.Areas.User.Models.CallbackLists
{
	// Workforce Pro SM6 Hiring Assistant pages (shifts plan §4.11): ranking lists, their editor, the ranking now, the charge ledger, replay,
	// metrics and the member's own picklist. Everything here is shaped text; ICallbackListService enforces every rule.

	/// <summary>The lapse and seat banners of the ranking list pages.</summary>
	public sealed class CallbackListsShellView
	{
		/// <summary>Offered but the add-on lapsed: lists are read-only (shown to list managers).</summary>
		public bool ReadOnly { get; set; }

		/// <summary>Licensed and permitted, but the member holds no Workforce Pro seat.</summary>
		public bool SeatMissing { get; set; }

		public bool IsDepartmentAdmin { get; set; }
	}

	public sealed class CallbackListsIndexView
	{
		public bool Archived { get; set; }

		public bool CanManage { get; set; }

		public List<CallbackListRow> Lists { get; set; } = new List<CallbackListRow>();
	}

	public sealed class CallbackListRow
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public int Priority { get; set; }

		public string StyleName { get; set; }

		public string FillKinds { get; set; }

		public string ModeName { get; set; }

		public int Members { get; set; }

		public int Exempt { get; set; }

		public string ShiftName { get; set; }

		public string LastCharged { get; set; }

		public bool IsActive { get; set; }
	}

	/// <summary>One fallback step of the editor ("" kind: no step).</summary>
	public sealed class CallbackFallbackForm
	{
		public int? Kind { get; set; }

		public int? CallbackListId { get; set; }
	}

	/// <summary>The posted list editor (name, priority, bound shift and the whole policy). Field names match <see cref="Resgrid.Model.Hiring.CallbackListPolicy"/>.</summary>
	public sealed class CallbackListForm
	{
		public int CallbackListId { get; set; }

		public int Version { get; set; }

		public string PresetKey { get; set; }

		public string Name { get; set; }

		public int Priority { get; set; }

		public int? ShiftId { get; set; }

		public int Style { get; set; }

		public int SeedSource { get; set; }

		public bool RankFirst { get; set; }

		/// <summary><see cref="Resgrid.Model.CallbackFillKinds"/> values checked.</summary>
		public int[] FillKinds { get; set; }

		public int[] RoleIds { get; set; }

		public int[] GroupIds { get; set; }

		public int[] LaborClassKinds { get; set; }

		public int ProbationDays { get; set; }

		public bool UseTiers { get; set; }

		public int HoursBasis { get; set; }

		/// <summary><see cref="Resgrid.Model.CallbackMoveOutcomes"/> values checked.</summary>
		public int[] MoveIf { get; set; }

		public int AcceptedHours { get; set; }

		public int DeclinedHours { get; set; }

		public int NoAnswerHours { get; set; }

		public int ContactErrorHours { get; set; }

		public int ForcedHireHours { get; set; }

		public int ResetSchedule { get; set; }

		public int ResetMonth { get; set; } = 1;

		public bool ResetKeepsOrder { get; set; }

		public int NewMemberPlacement { get; set; }

		public List<CallbackFallbackForm> Fallback { get; set; } = new List<CallbackFallbackForm>();

		public int? MandatoryListId { get; set; }

		public int EscalationMode { get; set; }

		public int EscalationLeadHours { get; set; }

		/// <summary><see cref="Resgrid.Model.CallbackAutoStartSources"/> values checked.</summary>
		public int[] AutoStart { get; set; }

		public int CampaignMode { get; set; }

		public int PostingMinutes { get; set; }
	}

	/// <summary>A choice with its help line (styles and presets).</summary>
	public sealed class CallbackHelpChoice
	{
		public string Value { get; set; }

		public string Text { get; set; }

		public string Help { get; set; }

		public bool Selected { get; set; }
	}

	public sealed class CallbackListEditView
	{
		public CallbackListForm Form { get; set; } = new CallbackListForm();

		public bool IsNew => Form == null || Form.CallbackListId <= 0;

		public List<string> Errors { get; set; } = new List<string>();

		public List<CallbackHelpChoice> Presets { get; set; } = new List<CallbackHelpChoice>();

		public List<CallbackHelpChoice> Styles { get; set; } = new List<CallbackHelpChoice>();

		public List<CallbackChoice> Seeds { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> FillKinds { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Shifts { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Roles { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Groups { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> LaborClasses { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> HoursBases { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> MoveIf { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> HoursCharges { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Resets { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Months { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Placements { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> FallbackKinds { get; set; } = new List<CallbackChoice>();

		/// <summary>The department's other lists (fallback NextList and the mandatory list).</summary>
		public List<CallbackChoice> OtherLists { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> EscalationModes { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> AutoStart { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> CampaignModes { get; set; } = new List<CallbackChoice>();

		public int MaxFallbackSteps { get; set; }

		public int MaxEscalationLeadHours { get; set; }

		public int MinPostingMinutes { get; set; }

		public int MaxPostingMinutes { get; set; }

		public int MaxProbationDays { get; set; }
	}

	/// <summary>One member's line on a list.</summary>
	public sealed class CallbackLineRow
	{
		public int Position { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int Tier { get; set; }

		public string Hours { get; set; }

		public string ChargedHours { get; set; }

		public string WorkedHours { get; set; }

		public string SeniorityDate { get; set; }

		/// <summary>1 = most senior (empty when unknown).</summary>
		public string SeniorityPosition { get; set; }

		public string RankName { get; set; }

		public string LastCharged { get; set; }

		public bool IsExempt { get; set; }

		public string ExemptReason { get; set; }

		public bool IsIneligible { get; set; }

		/// <summary>Replay: the member's place differs on replay.</summary>
		public bool Mismatched { get; set; }

		/// <summary>Replay: the member took the seat.</summary>
		public bool FilledSeat { get; set; }

		/// <summary>Replay: ranked above the member who took the seat with no recorded outcome.</summary>
		public bool Gap { get; set; }
	}

	/// <summary>One ledger row with its correction state.</summary>
	public sealed class CallbackChargeRow
	{
		public int Id { get; set; }

		public long Sequence { get; set; }

		public string When { get; set; }

		public string Kind { get; set; }

		public string Member { get; set; }

		public string Hours { get; set; }

		public bool Moves { get; set; }

		public string Reason { get; set; }

		public string Flags { get; set; }

		public string Actor { get; set; }

		public int? VacancyId { get; set; }

		public int? CorrectsChargeId { get; set; }

		public bool IsCorrected { get; set; }

		public bool IsVoided { get; set; }

		public bool IsCorrection { get; set; }

		/// <summary>A manager may correct it: licensed and seated, not their own row, not a reset or correction, not voided.</summary>
		public bool CanCorrect { get; set; }

		public string Hash { get; set; }
	}

	/// <summary>The ledger rows table with its correction forms.</summary>
	public sealed class CallbackChargesTableView
	{
		public int ListId { get; set; }

		/// <summary>The page the correction returns to ("Details" or "Charges").</summary>
		public string ReturnTo { get; set; }

		public string Member { get; set; }

		public int Page { get; set; } = 1;

		public List<CallbackChargeRow> Rows { get; set; } = new List<CallbackChargeRow>();

		public List<CallbackChoice> CorrectionReasons { get; set; } = new List<CallbackChoice>();

		public bool ShowVacancy { get; set; } = true;
	}

	public sealed class CallbackListDetailView
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public int Version { get; set; }

		public int Priority { get; set; }

		public bool IsActive { get; set; }

		public string StyleName { get; set; }

		public string FillKinds { get; set; }

		public string ShiftName { get; set; }

		public string PeriodStarted { get; set; }

		public string NextReset { get; set; }

		public string LastReset { get; set; }

		public bool CanManage { get; set; }

		/// <summary>Rotating and static lists take a manual place.</summary>
		public bool CanMove { get; set; }

		public bool ShowWorked { get; set; }

		public List<KeyValuePair<string, string>> Policy { get; set; } = new List<KeyValuePair<string, string>>();

		public List<CallbackLineRow> Ranking { get; set; } = new List<CallbackLineRow>();

		public List<CallbackLineRow> Others { get; set; } = new List<CallbackLineRow>();

		public CallbackChargesTableView Recent { get; set; } = new CallbackChargesTableView();

		public bool ChainVerified { get; set; }

		public bool ChainBroken { get; set; }

		public long ChainSequence { get; set; }

		public string ChainVerifiedOn { get; set; }
	}

	/// <summary>One member on one list: their line, then the tier and exemption form and the manual move form.</summary>
	public sealed class CallbackMemberView
	{
		public int ListId { get; set; }

		public string ListName { get; set; }

		public CallbackLineRow Line { get; set; } = new CallbackLineRow();

		public int ExemptReasonCode { get; set; }

		public bool CanManage { get; set; }

		public bool CanMove { get; set; }

		public bool UseTiers { get; set; }

		public int MaxTier { get; set; }

		public int Members { get; set; }

		public List<CallbackChoice> ExemptReasons { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> OverrideReasons { get; set; } = new List<CallbackChoice>();
	}

	public sealed class CallbackChargesView
	{
		public int ListId { get; set; }

		public string ListName { get; set; }

		public string Member { get; set; }

		public int Page { get; set; } = 1;

		public bool HasPrevious { get; set; }

		public bool HasNext { get; set; }

		public List<CallbackChoice> Members { get; set; } = new List<CallbackChoice>();

		public CallbackChargesTableView Table { get; set; } = new CallbackChargesTableView();
	}

	public sealed class CallbackSnapshotRow
	{
		public int Id { get; set; }

		public string Purpose { get; set; }

		public string ListName { get; set; }

		public int ListVersion { get; set; }

		public string TakenOn { get; set; }

		public string TakenBy { get; set; }

		public bool Selected { get; set; }
	}

	public sealed class CallbackReplayView
	{
		public int VacancyId { get; set; }

		public string VacancyLabel { get; set; }

		public List<CallbackSnapshotRow> Snapshots { get; set; } = new List<CallbackSnapshotRow>();

		public bool HasReplay { get; set; }

		public int SnapshotId { get; set; }

		public string SnapshotHash { get; set; }

		public long ChargeSequence { get; set; }

		public string PolicyUsed { get; set; }

		public bool HashMatches { get; set; }

		public bool OrderMatches { get; set; }

		/// <summary>Null: the ledger was not read.</summary>
		public bool? LedgerMatches { get; set; }

		public bool IsIntact { get; set; }

		public List<string> Mismatched { get; set; } = new List<string>();

		public string FilledBy { get; set; }

		public List<CallbackLineRow> Lines { get; set; } = new List<CallbackLineRow>();

		public List<CallbackLineRow> Gaps { get; set; } = new List<CallbackLineRow>();

		public CallbackChargesTableView Charges { get; set; } = new CallbackChargesTableView();
	}

	public sealed class CallbackEqualizationRow
	{
		public int ListId { get; set; }

		public string ListName { get; set; }

		public int Members { get; set; }

		public string Average { get; set; }

		public string Spread { get; set; }

		public string StandardDeviation { get; set; }

		public string PeriodStarted { get; set; }

		public bool Selected { get; set; }
	}

	public sealed class CallbackRankHoursRow
	{
		public string Rank { get; set; }

		public int SortWeight { get; set; }

		public int Members { get; set; }

		public string HoursOffered { get; set; }

		public string HoursCharged { get; set; }
	}

	public sealed class CallbackMetricsView
	{
		public int Days { get; set; }

		public int? ListId { get; set; }

		public List<CallbackChoice> Lists { get; set; } = new List<CallbackChoice>();

		public int Vacancies { get; set; }

		public int Filled { get; set; }

		public int FilledVoluntary { get; set; }

		public int FilledByPosting { get; set; }

		public int ForcedHires { get; set; }

		public int Unfilled { get; set; }

		public string FillRate { get; set; }

		public string MedianHoursToFill { get; set; }

		public string OffersPerFill { get; set; }

		public string MedianResponse { get; set; }

		public int Offers { get; set; }

		public int Accepted { get; set; }

		public int Declined { get; set; }

		public int NoAnswer { get; set; }

		public int ContactErrors { get; set; }

		public int Skipped { get; set; }

		public int Bypassed { get; set; }

		public List<CallbackRankHoursRow> ByRank { get; set; } = new List<CallbackRankHoursRow>();

		public List<CallbackEqualizationRow> Equalization { get; set; } = new List<CallbackEqualizationRow>();

		/// <summary>The chosen list's members by hours (equalization detail).</summary>
		public string SelectedListName { get; set; }

		public List<CallbackLineRow> SelectedMembers { get; set; } = new List<CallbackLineRow>();
	}

	public sealed class MyListRow
	{
		public int ListId { get; set; }

		public string ListName { get; set; }

		public string StyleName { get; set; }

		public string FillKinds { get; set; }

		/// <summary>"3 of 12", or why the member is not ranked now.</summary>
		public string Position { get; set; }

		public int Tier { get; set; }

		public bool ShowTier { get; set; }

		public string Hours { get; set; }

		public bool IsExempt { get; set; }

		public string PeriodStarted { get; set; }

		public List<CallbackChargeRow> Charges { get; set; } = new List<CallbackChargeRow>();
	}

	public sealed class MyOfferHistoryRow
	{
		public string When { get; set; }

		public string ShiftName { get; set; }

		public string ListName { get; set; }

		public string ListRank { get; set; }

		public string OfferStatus { get; set; }

		public string Outcome { get; set; }

		public string Hours { get; set; }

		public string Recorded { get; set; }
	}

	public sealed class MyListsView
	{
		public List<MyListRow> Lists { get; set; } = new List<MyListRow>();

		public List<MyOfferHistoryRow> History { get; set; } = new List<MyOfferHistoryRow>();
	}
}
