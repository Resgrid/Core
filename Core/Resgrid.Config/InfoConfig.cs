using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Config
{
	public static class InfoConfig
	{
		public static int ConfigVersion = 0;

		public static string UnitAppKey = "UnitAppKey";

		public static string ResponderAppKey = "ResponderAppKey";

		public static string DispatchAppKey = "DispatchAppKey";

		public static string BigBoardKey = "BigBoardKey";

		public static string ICAppKey = "ICAppKey";

		public static string ApiKey = "ApiKey";

		public static string WebsiteKey = "WebsiteKey";

		public static string RelayAppKey = "RelayAppKey";

		public static string EmailProcessorKey = "EmailProcessorKey";

		public static List<ResgridSystemLocation> Locations = new List<ResgridSystemLocation>()
		{
			new ResgridSystemLocation()
			{
				Name = "US-West",
				DisplayName = "Resgrid North America (Global)",
				LocationInfo =
					"This is the Resgrid system hosted in the Western United States (private datacenter). This system services most Resgrid customers.",
				IsDefault = true,
				AppUrl = "https://app.resgrid.com",
				ApiUrl = "https://api.resgrid.com",
				AllowsFreeAccounts = true
			},
			new ResgridSystemLocation()
			{
				Name = "EU-Central",
				DisplayName = "Resgrid Europe",
				LocationInfo =
					"This is the Resgrid system hosted in Central Europe (on OVH). This system services Resgrid customers in the European Union to help with data (GDPR) compliance requirements.",
				IsDefault = false,
				AppUrl = "https://app-eu-central.resgrid.com",
				ApiUrl = "https://api-eu-central.resgrid.com",
				AllowsFreeAccounts = false
			}
		};

		/// <summary>
		/// True when this deployment is one of the Resgrid-hosted <see cref="Locations"/>, i.e.
		/// <see cref="SystemBehaviorConfig.ResgridBaseUrl"/> is that location's AppUrl (case-insensitive,
		/// trailing slash ignored). Self-hosted installs are not, so they must not offer the region
		/// switcher, which navigates to resgrid.com.
		/// </summary>
		public static bool IsHostedLocation()
		{
			var baseUrl = SystemBehaviorConfig.ResgridBaseUrl?.Trim().TrimEnd('/');

			if (String.IsNullOrEmpty(baseUrl) || Locations == null)
				return false;

			return Locations.Any(l => l?.AppUrl != null &&
				String.Equals(l.AppUrl.Trim().TrimEnd('/'), baseUrl, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>
		/// True when Resgrid itself runs this deployment: one of the hosted <see cref="Locations"/>
		/// (<see cref="IsHostedLocation"/>), or a Resgrid test environment whose
		/// <see cref="SystemBehaviorConfig.ResgridBaseUrl"/> host is resgrid.com, resgrid.dev or a subdomain
		/// of them (QA at qaapp.resgrid.dev, developer tunnels). Gates the region switcher on the logon and
		/// register pages: QA and dev keep it, self-hosted installs (which never use those domains) do not.
		/// <see cref="Locations"/> cannot be overridden by config, so QA can never match it by AppUrl.
		/// </summary>
		public static bool IsResgridOperated()
		{
			if (IsHostedLocation())
				return true;

			if (!Uri.TryCreate(SystemBehaviorConfig.ResgridBaseUrl?.Trim(), UriKind.Absolute, out var baseUri))
				return false;

			var host = baseUri.Host;
			return ResgridOperatedDomains.Any(d => String.Equals(host, d, StringComparison.OrdinalIgnoreCase) ||
				host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
		}

		private static readonly string[] ResgridOperatedDomains = { "resgrid.com", "resgrid.dev" };
	}

	public class ResgridSystemLocation
	{
		public string Name { get; set; }
		public string DisplayName { get; set; }
		public string LocationInfo { get; set; }
		public bool IsDefault { get; set; }
		public string AppUrl { get; set; }
		public string ApiUrl { get; set; }
		public bool AllowsFreeAccounts { get; set; }

		public string GetLogonUrl()
		{
			return AppUrl + "/Account/LogOn";
		}

		public string GetRegisterUrl()
		{
			return AppUrl + "/Account/Register";
		}
	}
}
