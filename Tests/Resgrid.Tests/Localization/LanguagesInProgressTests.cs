using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Resgrid.Localization;

namespace Resgrid.Tests.Localization
{
	/// <summary>
	/// Guards a language that is being filled in: its finished resource bases hold no English, every translated string says
	/// whether a speaker has checked it, and a screen that is not translated yet reads as English rather than as key names.
	/// </summary>
	[TestFixture]
	public class LanguagesInProgressTests
	{
		/// <summary>The resx comment on text that no speaker of the language has checked.</summary>
		private const string Unreviewed = "machine-translated";

		/// <summary>The resx comment once a speaker has.</summary>
		private const string Reviewed = "reviewed";

		private static readonly Regex Words = new(@"\p{L}{2}", RegexOptions.Compiled);
		private static readonly Regex FormatItem = new(@"\{[^}]*\}", RegexOptions.Compiled);

		/// <summary>Names, codes and words that are the same in Dutch.</summary>
		private static readonly HashSet<string> SameInDutch = new(StringComparer.Ordinal)
		{
			"42 CFR Part 2", "Add-ons", "Advanced Data Protection", "Alarm {0}", "April", "Audio & Push-To-Talk", "Authenticator",
			"Big Board", "Blog", "Budget", "Business Ops", "CO", "Cal OES MARS", "Chat",
			"Chats (WhatsApp, Slack, Teams, Telegram, Discord, Google Chat)", "Checklist", "Code", "Code {0}", "Compact", "Copyright", "Complex",
			"Conflict", "Contact", "Contract", "Dashboard", "Dashboards", "December", "Desk", "Details", "Dispatch", "Dispatcher",
			"Dispatchers", "Document", "Drone", "ETA", "Enhanced AI", "GPS", "Geofence", "Help", "Hydrant", "IC", "IC {0}", "ID {0}",
			"Id", "Imports", "Incident", "Incident Back Office", "Incident {0}", "Info", "Items", "Items per dispatcher", "Links",
			"Live GPS", "Mailbox", "Marker", "Maximum", "Minimum", "NW", "Native HTTPS", "Native TCP/UDP", "November", "OK",
			"Offline", "Online", "Open", "Overhead", "POI", "Passkeys", "Planning", "Printer", "Protocol", "Push", "Push-To-Talk",
			"Readiness Pro", "Resgrid Academy", "Responder", "Route", "Routes", "SMS", "September", "Shift", "Shift #{0}", "Shifts",
			"Single sign-on", "Spam", "Start >", "Start:", "Status", "Status:", "Supervisor", "Team", "Tracking", "Transport", "Type",
			"Type:", "Types", "URL", "UTC", "Video", "Web", "Week", "Weekend", "Widgets", "Wind", "Workflows", "Workforce Pro", "XL", "XS", "build", "km",
			"live", "mi", "open", "week", "xxxx-xxxx-xxxx", "{0} items", "{0} km", "{0} min", "{0} open", "{0} records",
			// Slice 2.
			"AI", "Account", "Add-on", "Admin Assist AI", "Alarm", "Ambulance", "American Memory", "Audit", "Azure Blob", "Azure Blob Storage",
			"Basic", "Basic Overcast", "Blueprint", "Bluesky", "Box", "Bubble", "Bulletin", "Bulletins", "Bytes", "CSV", "Cali Terrain",
			"California swing", "Cc", "Chatbot", "Checklists", "Code:", "Decimal", "Detail", "Determinant", "Discord", "District", "Downloads",
			"Dropbox", "ECC", "EMS", "EOC", "Enterprise", "Environment Canada", "Expert", "FHIR If-None-Exist", "Facebook", "Finland Topo",
			"Frank", "Google Chat", "Google Workspace", "HTML", "HTTP", "HTTP DELETE", "HTTP GET", "HTTP POST", "HTTP PUT", "Hash", "Host",
			"IC (Command)", "ID", "Ice Cream", "In Resgrid", "In {0}", "In:", "Incident:", "Instagram", "LMS", "Label", "Late RSVP", "Link",
			"LinkedIn", "Live", "Logo", "Lè Shine", "Mapbox Streets Japan", "Mastodon", "Microsoft Entra ID", "Microsoft Teams", "Mineral",
			"Minimo", "Modules", "Moonlight", "National Weather Service", "Neon Glow", "North Star",
			"OIDC (OpenID Connect) — Microsoft Entra, Okta, Google, Auth0", "Okta", "Ontario Employment Standards Act", "Opt-outs", "Overlay",
			"Parameter", "PayPal", "Pencil", "Plus Code", "Premium", "Professional", "Provider", "RSVP", "Recent", "Resets", "SCIM",
			"SOP / SOG", "SSO / SCIM", "Score", "Segment", "Set", "Shift: {0}", "Shifts: {0}", "Slack", "Standard", "Standard Oil Company",
			"Start", "Stop", "Stops", "Stripe", "Support", "Tags", "Teams", "Telegram", "Test", "Threads", "Token", "Tokens", "Trigger",
			"Triggers", "Twitter", "Type: {0}", "Ultimate", "Unicorn", "Unified", "VIN", "Website", "Website:", "Week {0}", "What3Words",
			"WhatsApp", "Workflow", "Zones", "array", "geofence", "https://app.resgrid.com/saml/DEPT", "https://idp.example.com/metadata.xml",
			"https://login.microsoftonline.com/{tenant-id}/v2.0", "test", "trace {0}", "via {0}", "via {0}: {1}", "what3words",
			"xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx", "{0} (web)",
			// Slice 2.
			"Bulldozer", "Bus",
			// Slice 2.
			"API", "Academy", "Academy:", "App", "Avgas", "Barcode", "Basis", "CAL FIRE", "CICCS", "Cal OES", "Cal OES Rate Letter",
			"Catering", "Claims", "Context", "County", "Credits", "Criteria", "De minimis", "Diesel", "Direct", "E-mail", "EMAC", "Exports",
			"FEIN", "Filters", "Filters (JSON)", "Florida EMS (CE Broker)", "GBR", "Generator", "Hotel", "ISO FSRS", "In", "Index", "Indirect",
			"Intake", "Internet", "Interval", "Item {0}", "Kiosk", "Kit", "Kits", "Km", "MOA", "MOU", "Min.", "Model", "Module", "Module {0}",
			"NAICS", "NIMS", "NREMT NCCP", "NWCG", "National EMS ID", "New Jersey EMS", "OSHA", "PDF", "Parameters", "Parking", "Partner",
			"Passkey", "Payload", "Per kilometer", "Per shift", "Percentage", "Pitot (psi)", "Printers", "Privacy", "Project", "Quiz", "Radio",
			"Resgrid", "Routine", "SAM UEI", "SCORM 1.2", "SCORM 2004", "SEIN (EDD)", "Salary Survey", "Scenario", "Schema (JSON)",
			"Score (0-4)", "Score: {0}%", "Snack", "Sponsor", "Sprinklers", "Statement", "Tag", "Tent", "Toilet", "Trends", "Type {0}", "USAR",
			"Virginia EMS", "Voucher", "Water", "chat", "cmi5", "website", "xAPI",
			// Slice 2.
			"Sector",
			// Slice 2.
			"Item",
			// Slice 2.
			"Bulk", "Deluge", "Emoji", "Exact", "Inc.", "Max P", "Max T", "Min P", "Min T", "Tab", "export", "ok", "workflow", "{0} bytes",
			// Slice 4.
			"Admin Assist", "Build {0}", "Deployment Finance", "Hotfix", "Relay", "Release {0}", "Resgrid Relay", "Resgrid web",
		};

		private static string Root()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			return Path.Combine(directory!.FullName, "Core", "Resgrid.Localization");
		}

		private static List<(string Key, string Value, string Comment)> Load(string path) => XDocument.Load(path).Root!.Elements("data")
			.Select(x => ((string)x.Attribute("name"), (string)x.Element("value") ?? string.Empty, (string)x.Element("comment")))
			.ToList();

		private static bool HasWords(string value) => Words.IsMatch(FormatItem.Replace(value, string.Empty));

		[Test]
		public void The_list_covers_exactly_the_languages_the_product_calls_unfinished() =>
			Assert.That(LanguagesInProgress.All, Is.EquivalentTo(SupportedLocales.GetSupportedCultures().Except(LanguagesInProgress.CompleteCultures())));

		[Test]
		public void Finished_bases_hold_no_English()
		{
			var left = new List<string>();
			foreach (var language in LanguagesInProgress.All)
				foreach (var resourceBase in LanguagesInProgress.FinishedBases(language))
				{
					var english = Load(Path.Combine(Root(), resourceBase + ".en.resx")).ToDictionary(x => x.Key, x => x.Value);
					left.AddRange(Load(Path.Combine(Root(), $"{resourceBase}.{language}.resx"))
						.Where(x => HasWords(x.Value) && english.TryGetValue(x.Key, out var source) && source == x.Value && !SameInDutch.Contains(x.Value))
						.Select(x => $"{resourceBase}.{language}: {x.Key} = {x.Value}"));
				}

			Assert.That(left, Is.Empty, "translate these, or list the text when Dutch uses the same words");
		}

		[Test]
		public void Every_translated_string_says_whether_a_speaker_checked_it()
		{
			var unmarked = LanguagesInProgress.All
				.SelectMany(language => Directory.EnumerateFiles(Root(), $"*.{language}.resx", SearchOption.AllDirectories))
				.SelectMany(path => Load(path).Where(x => HasWords(x.Value) && x.Comment != Unreviewed && x.Comment != Reviewed).Select(x => $"{Path.GetFileName(path)}: {x.Key}"))
				.ToList();

			Assert.That(unmarked, Is.Empty, $"each needs the comment \"{Unreviewed}\" or \"{Reviewed}\"");
		}

		[Test]
		public void Messages_to_members_stay_in_English()
		{
			var translated = new List<string>();
			foreach (var language in LanguagesInProgress.All)
				foreach (var path in Directory.EnumerateFiles(Root(), $"*.{language}.resx", SearchOption.AllDirectories))
				{
					var resourceBase = Path.GetRelativePath(Root(), path)[..^$".{language}.resx".Length].Replace(Path.DirectorySeparatorChar, '/');
					translated.AddRange(Load(path).Where(x => LanguagesInProgress.IsMessage(resourceBase, x.Key)).Select(x => $"{resourceBase}.{language}: {x.Key}"));
				}

			Assert.That(translated, Is.Empty, "take these out until a speaker has checked them and the replies they ask for are understood");
		}

		[Test]
		public void Text_that_is_not_translated_yet_shows_in_English()
		{
			var before = CultureInfo.CurrentUICulture;
			try
			{
				var factory = new ResourceManagerStringLocalizerFactory(Options.Create(new LocalizationOptions()), NullLoggerFactory.Instance);
				foreach (var language in LanguagesInProgress.All)
				{
					CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
					foreach (var englishPath in Directory.EnumerateFiles(Root(), "*.en.resx", SearchOption.AllDirectories))
					{
						var resourceBase = Path.GetRelativePath(Root(), englishPath)[..^".en.resx".Length].Replace(Path.DirectorySeparatorChar, '.');
						var translatedPath = englishPath[..^".en.resx".Length] + $".{language}.resx";
						var expected = Load(englishPath).ToDictionary(x => x.Key, x => x.Value);
						if (File.Exists(translatedPath))
							foreach (var entry in Load(translatedPath))
								expected[entry.Key] = entry.Value;

						var localizer = factory.Create(resourceBase, typeof(SupportedLocales).Assembly.GetName().Name!);
						// Looked up one by one, as pages do: AdminAssist also ships a partial language-neutral file that GetAllStrings stops at.
						// Of two keys that differ only by letter case the resource compiler keeps one, in every language.
						var single = expected.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() == 1).Select(x => x.Single());
						Assert.That(single.Where(x => Normalize(localizer[x.Key].Value) != Normalize(x.Value)).Select(x => $"{x.Key}: {localizer[x.Key].Value}"), Is.Empty, $"{resourceBase} in {language}");
					}
				}
			}
			finally
			{
				CultureInfo.CurrentUICulture = before;
			}
		}

		private static string Normalize(string value) => value.Replace("\r\n", "\n");
	}
}
