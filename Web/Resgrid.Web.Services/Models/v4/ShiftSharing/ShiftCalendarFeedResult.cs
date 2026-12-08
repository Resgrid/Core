using System;

namespace Resgrid.Web.Services.Models.v4.ShiftSharing
{
	/// <summary>The member's shift calendar feed (shifts plan SM1 VS49). The URL is only ever in the answer to CreateMyFeed.</summary>
	public class ShiftCalendarFeedResult : StandardApiResponseV4Base
	{
		public ShiftCalendarFeedData Data { get; set; } = new ShiftCalendarFeedData();
	}

	public class ShiftCalendarFeedData
	{
		/// <summary>True when the member has an active feed.</summary>
		public bool Active { get; set; }

		/// <summary>The first characters of the token (to tell feeds apart; not enough to use one).</summary>
		public string TokenPrefix { get; set; }

		public DateTime? CreatedOnUtc { get; set; }

		public DateTime? LastUsedOnUtc { get; set; }

		/// <summary>The https feed URL: set only by CreateMyFeed, shown once.</summary>
		public string Url { get; set; }

		/// <summary>The webcal: form of <see cref="Url"/> (calendar apps subscribe to it): set only by CreateMyFeed.</summary>
		public string WebcalUrl { get; set; }

		/// <summary>RevokeMyFeed: true when a feed was revoked.</summary>
		public bool Revoked { get; set; }
	}
}
