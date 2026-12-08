using System;
using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ShiftCallbacks
{
	/// <summary>Banners and section tabs of the callback pages (Shifts SM5).</summary>
	public sealed class CallbacksShellView
	{
		/// <summary>Holds Manage Vacancies (150) or is a department admin.</summary>
		public bool CanManage { get; set; }

		/// <summary>Department-wide work: the delivery settings and the whole offer log.</summary>
		public bool CanManageDepartment { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	public sealed class CallbackChoice
	{
		public CallbackChoice()
		{
		}

		public CallbackChoice(string value, string text, bool selected = false)
		{
			Value = value;
			Text = text;
			Selected = selected;
		}

		public string Value { get; set; }

		public string Text { get; set; }

		public bool Selected { get; set; }
	}

	public sealed class CallbacksIndexView
	{
		public int Open { get; set; }

		public int Offering { get; set; }

		public int Filled30Days { get; set; }

		public int Unfilled30Days { get; set; }

		public int? Status { get; set; }

		public int? GroupId { get; set; }

		public int? Cause { get; set; }

		public List<CallbackChoice> Statuses { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Groups { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Causes { get; set; } = new List<CallbackChoice>();

		public List<VacancyRow> Vacancies { get; set; } = new List<VacancyRow>();
	}

	public sealed class VacancyRow
	{
		public int Id { get; set; }

		public string When { get; set; }

		public string ShiftName { get; set; }

		public string Seat { get; set; }

		public string CauseName { get; set; }

		public string SourceName { get; set; }

		public string StatusName { get; set; }

		public string StatusClass { get; set; }

		public string ReplacesName { get; set; }

		public string FilledByName { get; set; }

		public bool IsOpen { get; set; }
	}

	/// <summary>The posted fields of a new vacancy (dates and times are department-local).</summary>
	public sealed class VacancyNewForm
	{
		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public int? DepartmentGroupId { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string StartDate { get; set; }

		/// <summary>HH:mm.</summary>
		public string StartTime { get; set; }

		public string EndDate { get; set; }

		public string EndTime { get; set; }

		public int Cause { get; set; } = 1;

		public string ReplacesUserId { get; set; }
	}

	public sealed class VacancyNewView
	{
		public VacancyNewForm Form { get; set; } = new VacancyNewForm();

		public List<CallbackChoice> ShiftDays { get; set; } = new List<CallbackChoice>();

		/// <summary>The chosen shift day's label and window (empty for an explicit window).</summary>
		public string ShiftDayLabel { get; set; }

		public List<CallbackChoice> Positions { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Roles { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Groups { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Causes { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Members { get; set; } = new List<CallbackChoice>();

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class VacancyDetailView
	{
		public int Id { get; set; }

		public string ShiftName { get; set; }

		public string Seat { get; set; }

		public string When { get; set; }

		public string CauseName { get; set; }

		public string SourceName { get; set; }

		public string StatusName { get; set; }

		public string StatusClass { get; set; }

		public string ReasonName { get; set; }

		public string ReplacesName { get; set; }

		public string FilledByName { get; set; }

		public string FilledVia { get; set; }

		public string FilledOn { get; set; }

		public string CreatedOn { get; set; }

		public string UnfilledNotifiedOn { get; set; }

		public bool CanStart { get; set; }

		public bool CanStop { get; set; }

		public bool CanFill { get; set; }

		public bool CanCancel { get; set; }

		public bool CanVerify { get; set; }

		public List<CampaignRow> Campaigns { get; set; } = new List<CampaignRow>();

		public List<OfferRow> Offers { get; set; } = new List<OfferRow>();

		public List<LogRow> Log { get; set; } = new List<LogRow>();

		/// <summary>Rows whose own hash no longer matches their content.</summary>
		public int TamperedCount { get; set; }

		public bool ChainVerified { get; set; }

		public bool ChainBroken { get; set; }

		public long ChainSequence { get; set; }

		public string ChainVerifiedOn { get; set; }
	}

	public sealed class CampaignRow
	{
		public int Id { get; set; }

		public string StatusName { get; set; }

		public string StatusClass { get; set; }

		public string Channels { get; set; }

		public string Waves { get; set; }

		public int OfferMinutes { get; set; }

		public bool RespectQuietHours { get; set; }

		public string Started { get; set; }

		public string StartedBy { get; set; }

		public string Ended { get; set; }

		public string EndReason { get; set; }

		public int PushesSent { get; set; }

		public int SmsSent { get; set; }

		public int VoiceCalls { get; set; }

		public int EmailsSent { get; set; }

		public string SmsCap { get; set; }

		public string VoiceCap { get; set; }

		public string NextWave { get; set; }
	}

	public sealed class OfferRow
	{
		public int CampaignId { get; set; }

		public string Member { get; set; }

		public int Wave { get; set; }

		public int ListPosition { get; set; }

		public string StatusName { get; set; }

		public string StatusClass { get; set; }

		public string SkipReason { get; set; }

		public string Channels { get; set; }

		public string Sent { get; set; }

		public string Expires { get; set; }

		public string Responded { get; set; }

		public string ResponseChannel { get; set; }
	}

	public sealed class LogRow
	{
		public long Sequence { get; set; }

		public string When { get; set; }

		public string Action { get; set; }

		public string Member { get; set; }

		public string Channel { get; set; }

		public string Wave { get; set; }

		public string Reason { get; set; }

		public string Actor { get; set; }

		public string Hash { get; set; }

		public bool Tampered { get; set; }
	}

	/// <summary>The campaign start form (GET refreshes the preview, POST starts).</summary>
	public sealed class CampaignForm
	{
		/// <summary><see cref="Resgrid.Model.OutreachChannels"/> values checked.</summary>
		public int[] Channels { get; set; }

		public int? WaveSize { get; set; }

		public int? WaveMinutes { get; set; }

		public int? OfferMinutes { get; set; }

		public bool? RespectQuietHours { get; set; }
	}

	public sealed class CampaignStartView
	{
		public int Id { get; set; }

		public string ShiftName { get; set; }

		public string Seat { get; set; }

		public string When { get; set; }

		public int Channels { get; set; }

		public List<CallbackChoice> ChannelChoices { get; set; } = new List<CallbackChoice>();

		public int WaveSize { get; set; }

		public int WaveMinutes { get; set; }

		public int OfferMinutes { get; set; }

		public bool RespectQuietHours { get; set; }

		public int Waves { get; set; }

		public string FirstWave { get; set; }

		public string LastWave { get; set; }

		public List<CandidateRow> Candidates { get; set; } = new List<CandidateRow>();

		public List<CandidateRow> Skipped { get; set; } = new List<CandidateRow>();

		public int EstimatedPushes { get; set; }

		public int EstimatedSms { get; set; }

		public int EstimatedVoice { get; set; }

		public int EstimatedEmails { get; set; }

		public int SmsCap { get; set; }

		public int VoiceCap { get; set; }

		public int? MonthlySmsRemaining { get; set; }

		public int? MonthlyVoiceRemaining { get; set; }

		public bool SmsCapped { get; set; }

		public bool VoiceCapped { get; set; }

		public bool QuietNow { get; set; }

		public string Error { get; set; }
	}

	public sealed class CandidateRow
	{
		public string Name { get; set; }

		public int ListPosition { get; set; }

		public int Wave { get; set; }

		public string Channels { get; set; }

		public string SkipReason { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool InVacancyGroup { get; set; }

		public bool LaborWarning { get; set; }
	}

	/// <summary>Stop a campaign or cancel a vacancy: a reason code.</summary>
	public sealed class ReasonView
	{
		public int Id { get; set; }

		public string Action { get; set; }

		public string Title { get; set; }

		public string Prompt { get; set; }

		public string Summary { get; set; }

		public bool ReasonRequired { get; set; }

		public List<CallbackChoice> Reasons { get; set; } = new List<CallbackChoice>();
	}

	public sealed class FillView
	{
		public int Id { get; set; }

		public string ShiftName { get; set; }

		public string Seat { get; set; }

		public string When { get; set; }

		public string MemberUserId { get; set; }

		public List<CallbackChoice> Members { get; set; } = new List<CallbackChoice>();

		public List<CallbackChoice> Reasons { get; set; } = new List<CallbackChoice>();
	}

	public sealed class MyOffersView
	{
		public List<MyOfferRow> Offers { get; set; } = new List<MyOfferRow>();
	}

	public sealed class MyOfferRow
	{
		public int OfferId { get; set; }

		public string ShiftName { get; set; }

		public string Seat { get; set; }

		public string When { get; set; }

		public string Expires { get; set; }
	}

	/// <summary>The delivery settings form (setting 157); field names match <see cref="Resgrid.Model.VacancyDeliveryPolicy"/>.</summary>
	public sealed class DeliveryForm
	{
		public int[] DefaultChannels { get; set; }

		public bool AllowSms { get; set; }

		public bool AllowVoice { get; set; }

		public int WaveSize { get; set; }

		public int WaveMinutes { get; set; }

		public int OfferMinutes { get; set; }

		public bool QuietHoursEnabled { get; set; }

		/// <summary>HH:mm.</summary>
		public string QuietStartMinute { get; set; }

		/// <summary>HH:mm.</summary>
		public string QuietEndMinute { get; set; }

		public int CampaignSmsCap { get; set; }

		public int CampaignVoiceCap { get; set; }

		public int MonthlySmsCap { get; set; }

		public int MonthlyVoiceCap { get; set; }

		public bool OpenFromTimeOff { get; set; }

		public bool OpenFromAnalyzer { get; set; }

		public bool BackfillDeployments { get; set; }

		public int UnfilledAlertHours { get; set; }
	}

	public sealed class DeliveryView
	{
		public DeliveryForm Form { get; set; } = new DeliveryForm();

		public List<CallbackChoice> ChannelChoices { get; set; } = new List<CallbackChoice>();

		public int MonthlySmsUsed { get; set; }

		public int MonthlyVoiceUsed { get; set; }

		public int? MonthlySmsRemaining { get; set; }

		public int? MonthlyVoiceRemaining { get; set; }

		public bool QuietNow { get; set; }

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class MetricsView
	{
		public int Days { get; set; }

		public int Opened { get; set; }

		public int Filled { get; set; }

		public int FilledByOffer { get; set; }

		public int FilledManually { get; set; }

		public int Expired { get; set; }

		public int Cancelled { get; set; }

		public int StillOpen { get; set; }

		public string FillRate { get; set; }

		public string AverageHoursToFill { get; set; }

		public string MedianHoursToFill { get; set; }

		public string OffersPerFill { get; set; }

		public int OffersSent { get; set; }

		public int Accepted { get; set; }

		public int Declined { get; set; }

		public int NoAnswer { get; set; }

		public List<KeyValuePair<string, int>> AnswersByChannel { get; set; } = new List<KeyValuePair<string, int>>();
	}
}
