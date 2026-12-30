using FluentAssertions;
using NUnit.Framework;
using Resgrid.Providers.Messaging;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// The Android channel (and web urgency) Novu pushes get from their event code. Shifts time off sends <c>TO:{requestId}</c>,
	/// whose first letter is the 1 on 1 chat family's, so it must be caught before the chat check.
	/// </summary>
	[TestFixture]
	public class NovuEventCodeChannelTests
	{
		[TestCase("TO:55", "notifications")]
		[TestCase("to:55", "notifications")]
		[TestCase("t:55", "chats")]
		[TestCase("T:55", "chats")]
		[TestCase("g:12", "chats")]
		[TestCase("M:7", "messages")]
		[TestCase("C:9", "calls")]
		[TestCase("N:3", "notifications")]
		// Shifts SM1 shift notices: "SH:{shiftDayId}" is an ordinary notification, never the "calls" default an "s" code would fall to.
		[TestCase("SH:42", "notifications")]
		[TestCase("sh:42", "notifications")]
		// Workforce Pro SM8 bid turns: "BT:{roundId}" is an ordinary notification, never the "calls" default a "b" code would fall to.
		[TestCase("BT:5f0c1e2a-0000-4000-8000-000000000001", "notifications")]
		[TestCase("bt:5f0c1e2a-0000-4000-8000-000000000001", "notifications")]
		// Weather alerts: "W:{weatherAlertId}" is an ordinary notification, never the "calls" default a "w" code would fall to.
		[TestCase("W:5f0c1e2a-0000-4000-8000-000000000001", "notifications")]
		public void Event_codes_map_to_their_channel(string eventCode, string channel)
		{
			NovuProvider.GetAndroidChannelName(eventCode).Should().Be(channel);
		}
	}
}
