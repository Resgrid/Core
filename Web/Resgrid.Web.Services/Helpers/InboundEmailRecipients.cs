using System;
using System.Collections.Generic;
using System.Linq;
using PostmarkDotNet;
using Resgrid.Config;
using Resgrid.Framework;

namespace Resgrid.Web.Services.Helpers
{
	/// <summary>What a Resgrid inbound address asks for, by its domain (<see cref="InboundEmailConfig"/>).</summary>
	public enum InboundEmailRecipientTypes
	{
		None = 0,

		/// <summary>The dispatch domain: a department's dispatch code or an email intake channel.</summary>
		Dispatch = 1,
		DistributionList = 2,
		GroupDispatch = 3,
		GroupMessage = 4
	}

	/// <summary>One Resgrid address an inbound email was sent to.</summary>
	public sealed class InboundEmailRecipient
	{
		public InboundEmailRecipientTypes Type { get; init; }

		/// <summary>The part before the @, as the sender wrote it.</summary>
		public string LocalPart { get; init; }

		/// <summary>Distribution lists: the member address a bounce is about (list+member=example.com@lists), else empty.</summary>
		public string BounceEmail { get; init; } = String.Empty;
	}

	/// <summary>
	/// Finds the Resgrid addresses in a Postmark inbound message. The domain must match exactly, ignoring case: part of a longer
	/// domain (code@dispatch.example.com.other.net) is somebody else's address.
	/// </summary>
	public static class InboundEmailRecipients
	{
		/// <summary>
		/// Every distinct Resgrid address, in the order the dispatch path prefers them: To, then Cc, then Bcc, then the address
		/// Postmark received the mail for (<c>OriginalRecipient</c>, the only place a forwarded message names it), then the
		/// Received-SPF header when nothing else names one. Cc and Bcc are read from the end, because the last Resgrid address there
		/// has always been the one dispatched.
		/// </summary>
		public static List<InboundEmailRecipient> Find(PostmarkInboundMessage message)
		{
			var recipients = new List<InboundEmailRecipient>();
			if (message == null)
				return recipients;

			void Add(string address)
			{
				var recipient = Parse(address);
				if (recipient != null && !recipients.Any(r => r.Type == recipient.Type &&
						String.Equals(r.LocalPart, recipient.LocalPart, StringComparison.OrdinalIgnoreCase) &&
						String.Equals(r.BounceEmail, recipient.BounceEmail, StringComparison.OrdinalIgnoreCase)))
					recipients.Add(recipient);
			}

			foreach (var to in message.ToFull ?? Enumerable.Empty<ToFull>())
				Add(to?.Email);
			foreach (var cc in (message.CcFull ?? Enumerable.Empty<CcFull>()).Reverse())
				Add(cc?.Email);
			foreach (var bcc in (message.BccFull ?? Enumerable.Empty<BccFull>()).Reverse())
				Add(bcc?.Email);
			Add(message.OriginalRecipient);

			if (recipients.Count == 0)
			{
				var spf = message.Headers?.FirstOrDefault(x => x.Name == "Received-SPF")?.Value;
				if (!String.IsNullOrWhiteSpace(spf))
					Add(spf.Substring(spf.LastIndexOf('=') + 1));
			}

			return recipients;
		}

		/// <summary>The Resgrid address in <paramref name="address"/>, or null when it is not one.</summary>
		public static InboundEmailRecipient Parse(string address)
		{
			var email = address?.Trim();
			if (String.IsNullOrEmpty(email) || !StringHelpers.ValidateEmail(email))
				return null;

			var at = email.LastIndexOf('@');
			var type = TypeOf(email.Substring(at + 1));
			var localPart = email.Substring(0, at).Trim();
			if (type == InboundEmailRecipientTypes.None || localPart.Length == 0)
				return null;

			var bounceEmail = String.Empty;
			if (type == InboundEmailRecipientTypes.DistributionList)
			{
				var plus = localPart.IndexOf('+');
				if (plus >= 0 && localPart.Contains('='))
				{
					bounceEmail = localPart.Substring(plus + 1).Replace("=", "@");
					localPart = localPart.Substring(0, plus);
				}
			}

			return new InboundEmailRecipient { Type = type, LocalPart = localPart, BounceEmail = bounceEmail };
		}

		private static InboundEmailRecipientTypes TypeOf(string domain)
		{
			bool Is(params string[] configured) =>
				configured.Any(x => !String.IsNullOrWhiteSpace(x) && String.Equals(x.Trim(), domain, StringComparison.OrdinalIgnoreCase));

			if (Is(InboundEmailConfig.DispatchDomain, InboundEmailConfig.DispatchTestDomain))
				return InboundEmailRecipientTypes.Dispatch;
			if (Is(InboundEmailConfig.ListsDomain, InboundEmailConfig.ListsTestDomain))
				return InboundEmailRecipientTypes.DistributionList;
			if (Is(InboundEmailConfig.GroupsDomain, InboundEmailConfig.GroupsTestDomain))
				return InboundEmailRecipientTypes.GroupDispatch;
			if (Is(InboundEmailConfig.GroupMessageDomain, InboundEmailConfig.GroupTestMessageDomain))
				return InboundEmailRecipientTypes.GroupMessage;

			return InboundEmailRecipientTypes.None;
		}
	}
}
