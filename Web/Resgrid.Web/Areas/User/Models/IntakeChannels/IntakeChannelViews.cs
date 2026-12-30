using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.IntakeChannels
{
	/// <summary>Department → Intake Channels list.</summary>
	public class IntakeChannelsIndexView
	{
		public bool FeatureEnabled { get; set; }

		public List<IntakeChannelRow> Channels { get; set; } = new List<IntakeChannelRow>();

		/// <summary>Senders blocked from the department's intake channels (M0326), newest first.</summary>
		public List<IntakeBlockedSenderRow> BlockedSenders { get; set; } = new List<IntakeBlockedSenderRow>();

		/// <summary>The block list could not be read: the page says so rather than showing it empty.</summary>
		public bool BlockedSendersUnavailable { get; set; }

		public string Message { get; set; }

		public string ErrorMessage { get; set; }
	}

	/// <summary>One standing block (expired ones show until worker 80 purges them).</summary>
	public class IntakeBlockedSenderRow
	{
		public string IntakeBlockedSenderId { get; set; }

		public string Sender { get; set; }

		public IntakeChannelTypes ChannelType { get; set; }

		public int? CallId { get; set; }

		public string BlockedByName { get; set; }

		public DateTime BlockedOn { get; set; }

		/// <summary>Null = until lifted.</summary>
		public DateTime? ExpiresOn { get; set; }

		public bool Expired { get; set; }
	}

	public class IntakeChannelRow
	{
		public string IntakeChannelId { get; set; }

		public string Name { get; set; }

		public string Description { get; set; }

		public IntakeChannelTypes ChannelType { get; set; }

		public string Address { get; set; }

		public IntakeProcessingModes ProcessingMode { get; set; }

		public bool IsEnabled { get; set; }

		/// <summary>Messages this calendar month (UTC); voice: calls taken.</summary>
		public int ThisMonth { get; set; }
	}

	/// <summary>Create / edit form. Webhook channels never take an address (the token is generated).</summary>
	public class IntakeChannelEditView
	{
		public string IntakeChannelId { get; set; }

		public string Name { get; set; }

		/// <summary>What the channel is for (administrators only); optional.</summary>
		public string Description { get; set; }

		public int ChannelType { get; set; }

		public string Address { get; set; }

		public int ProcessingMode { get; set; } = (int)IntakeProcessingModes.Template;

		public int? TemplateFormat { get; set; }

		public string AllowedSenders { get; set; }

		public int? DefaultPriority { get; set; }

		public int? DefaultCallTypeId { get; set; }

		public bool SendAcknowledgement { get; set; }

		/// <summary>Email channels: CAD emails for a call the department already has update it (cad-email-call-updates-plan.md D8).</summary>
		public bool CadUpdates { get; set; }

		/// <summary>The department's CAD update settings are on, so the channel may accept CAD updates.</summary>
		public bool CadUpdatesAvailable { get; set; }

		/// <summary>The email formats the department's CAD update settings are on for (Generic covers the Enhanced AI mode).</summary>
		public List<int> CadUpdateFormats { get; set; } = new List<int>();

		public bool IsEnabled { get; set; } = true;

		public bool IsNew => string.IsNullOrWhiteSpace(IntakeChannelId);

		/// <summary>The inbound dispatch email domain shown in the email help ("name@{domain}").</summary>
		public string EmailDomain { get; set; }

		/// <summary>SMS and voice: the department's provisioned numbers the channel may listen on.</summary>
		public List<string> ProvisionedNumbers { get; set; } = new List<string>();

		/// <summary>SMS and voice: provisioned numbers another channel of this kind already has, with that channel's name.</summary>
		public Dictionary<string, string> NumbersInUse { get; set; } = new Dictionary<string, string>();

		/// <summary>The provisioned numbers this channel can take.</summary>
		public IEnumerable<string> FreeNumbers => ProvisionedNumbers.Where(n => !NumbersInUse.ContainsKey(n));

		public List<KeyValuePair<int, string>> Priorities { get; set; } = new List<KeyValuePair<int, string>>();

		public List<KeyValuePair<int, string>> CallTypes { get; set; } = new List<KeyValuePair<int, string>>();

		public List<KeyValuePair<int, string>> TemplateFormats { get; set; } = new List<KeyValuePair<int, string>>();

		public string ErrorMessage { get; set; }
	}

	/// <summary>A webhook channel's URL, signing help and (only right after it is created or rotated) its secret.</summary>
	public class IntakeWebhookView
	{
		public string IntakeChannelId { get; set; }

		public string Name { get; set; }

		public string Url { get; set; }

		/// <summary>The new secret in clear: set only on the response that created it, never stored or shown again.</summary>
		public string Secret { get; set; }

		public bool HasSecret { get; set; }

		public int ToleranceSeconds { get; set; }
	}
}
