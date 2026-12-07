using System;
using System.ComponentModel;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>
	/// ProtoBuf-serialized <see cref="DepartmentSettingTypes.VacancyDeliveryPolicy"/> (shifts plan §4.10 "SMS and voice cost", SM5): how
	/// callbacks and recalls reach members. Push and in-app first; SMS and voice only when on here (and on the campaign). Caps are counts:
	/// SMS and voice are billed at the existing message rates (D2), so the preview shows counts, not money. A missing or unreadable row
	/// means the defaults. Members with a true default carry a matching <see cref="DefaultValueAttribute"/> (ProtoBuf drops a value equal to
	/// its default, protobuf true-default trap).
	/// </summary>
	[ProtoContract]
	public class VacancyDeliveryPolicy
	{
		public const int MaxWaveSize = 500;
		public const int MaxWaveMinutes = 24 * 60;
		public const int MaxOfferMinutes = 7 * 24 * 60;
		public const int MaxCap = 100000;

		/// <summary><see cref="OutreachChannels"/> a new campaign starts with (push by default).</summary>
		[ProtoMember(1), DefaultValue((int)OutreachChannels.Push)]
		public int DefaultChannels { get; set; } = (int)OutreachChannels.Push;

		/// <summary>Allow SMS on campaigns and recalls at all.</summary>
		[ProtoMember(2)]
		public bool AllowSms { get; set; }

		/// <summary>Allow voice calls on campaigns and recalls at all.</summary>
		[ProtoMember(3)]
		public bool AllowVoice { get; set; }

		[ProtoMember(4), DefaultValue(10)]
		public int WaveSize { get; set; } = 10;

		[ProtoMember(5), DefaultValue(15)]
		public int WaveMinutes { get; set; } = 15;

		/// <summary>Minutes an offer stays open.</summary>
		[ProtoMember(6), DefaultValue(60)]
		public int OfferMinutes { get; set; } = 60;

		/// <summary>Quiet hours on: SMS and voice for callbacks and deployment polls wait until they end (push still goes; recall ignores them).</summary>
		[ProtoMember(7), DefaultValue(true)]
		public bool QuietHoursEnabled { get; set; } = true;

		/// <summary>Department-local minute of day quiet hours start (22:00 by default).</summary>
		[ProtoMember(8), DefaultValue(22 * 60)]
		public int QuietStartMinute { get; set; } = 22 * 60;

		/// <summary>Department-local minute of day quiet hours end (07:00 by default).</summary>
		[ProtoMember(9), DefaultValue(7 * 60)]
		public int QuietEndMinute { get; set; } = 7 * 60;

		/// <summary>Most SMS one campaign may send (0: no per-campaign cap).</summary>
		[ProtoMember(10), DefaultValue(50)]
		public int CampaignSmsCap { get; set; } = 50;

		/// <summary>Most voice calls one campaign may place (0: no per-campaign cap).</summary>
		[ProtoMember(11), DefaultValue(20)]
		public int CampaignVoiceCap { get; set; } = 20;

		/// <summary>Most SMS callbacks and recalls together may send in a calendar month (0: no monthly cap).</summary>
		[ProtoMember(12), DefaultValue(500)]
		public int MonthlySmsCap { get; set; } = 500;

		/// <summary>Most voice calls callbacks and recalls together may place in a calendar month (0: no monthly cap).</summary>
		[ProtoMember(13), DefaultValue(200)]
		public int MonthlyVoiceCap { get; set; } = 200;

		/// <summary>Open a vacancy automatically when an SM4 time-off request for a rostered member is approved.</summary>
		[ProtoMember(14), DefaultValue(true)]
		public bool OpenFromTimeOff { get; set; } = true;

		/// <summary>Open a vacancy automatically for each new SM4 coverage shortfall (position and role needs).</summary>
		[ProtoMember(15)]
		public bool OpenFromAnalyzer { get; set; }

		/// <summary>Hold deployed members off home rosters and open their home seats (VS45).</summary>
		[ProtoMember(16), DefaultValue(true)]
		public bool BackfillDeployments { get; set; } = true;

		/// <summary>An open vacancy this many hours from its start with no fill raises VacancyUnfilled and the scheduler notice (0: at start only).</summary>
		[ProtoMember(17), DefaultValue(12)]
		public int UnfilledAlertHours { get; set; } = 12;

		public bool IsQuietAt(int localMinuteOfDay)
		{
			if (!QuietHoursEnabled || QuietStartMinute == QuietEndMinute)
				return false;
			return QuietStartMinute < QuietEndMinute
				? localMinuteOfDay >= QuietStartMinute && localMinuteOfDay < QuietEndMinute
				: localMinuteOfDay >= QuietStartMinute || localMinuteOfDay < QuietEndMinute;
		}

		/// <summary>The channels a campaign or recall may use: SMS and voice drop when the policy does not allow them; push is always kept.</summary>
		public int AllowedChannels(int requested)
		{
			var channels = (OutreachChannels)requested | OutreachChannels.Push;
			if (!AllowSms) channels &= ~OutreachChannels.Sms;
			if (!AllowVoice) channels &= ~OutreachChannels.Voice;
			return (int)channels;
		}

		public VacancyDeliveryPolicy Normalized()
		{
			static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
			var policy = new VacancyDeliveryPolicy
			{
				AllowSms = AllowSms,
				AllowVoice = AllowVoice,
				WaveSize = Clamp(WaveSize, 0, MaxWaveSize),
				WaveMinutes = Clamp(WaveMinutes, 1, MaxWaveMinutes),
				OfferMinutes = Clamp(OfferMinutes, 5, MaxOfferMinutes),
				QuietHoursEnabled = QuietHoursEnabled,
				QuietStartMinute = Clamp(QuietStartMinute, 0, 24 * 60 - 1),
				QuietEndMinute = Clamp(QuietEndMinute, 0, 24 * 60 - 1),
				CampaignSmsCap = Clamp(CampaignSmsCap, 0, MaxCap),
				CampaignVoiceCap = Clamp(CampaignVoiceCap, 0, MaxCap),
				MonthlySmsCap = Clamp(MonthlySmsCap, 0, MaxCap),
				MonthlyVoiceCap = Clamp(MonthlyVoiceCap, 0, MaxCap),
				OpenFromTimeOff = OpenFromTimeOff,
				OpenFromAnalyzer = OpenFromAnalyzer,
				BackfillDeployments = BackfillDeployments,
				UnfilledAlertHours = Clamp(UnfilledAlertHours, 0, 14 * 24)
			};
			policy.DefaultChannels = policy.AllowedChannels(DefaultChannels & (int)(OutreachChannels.Push | OutreachChannels.Sms |
				OutreachChannels.Voice | OutreachChannels.Email));
			return policy;
		}
	}
}
