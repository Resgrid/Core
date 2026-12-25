namespace Resgrid.Config
{
	public static class InboundEmailConfig
	{
		public static string DispatchDomain = "d.yourcompany.local";
		public static string DispatchTestDomain = "testd.yourcompany.local";

		public static string ListsDomain = "l.yourcompany.local";
		public static string ListsTestDomain = "testl.yourcompany.local";

		public static string GroupsDomain = "g.yourcompany.local";
		public static string GroupsTestDomain = "testg.yourcompany.local";

		public static string GroupMessageDomain = "gm.yourcompany.local";
		public static string GroupTestMessageDomain = "testgm.yourcompany.local";

		/// <summary>
		/// Shared secret of the inbound email webhook (api/Email/Receive). Once set, every post must carry it: as the password in the
		/// webhook URL (https://resgrid:SECRET@api.example.com/api/Email/Receive, which Postmark sends as basic authentication) or in
		/// the X-Resgrid-Webhook-Secret header. Put it in the mail provider's webhook URL first, then set it here. While it is blank
		/// anyone can post, and an error is logged.
		/// </summary>
		public static string WebhookSecret = "";
	}
}
