using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NodaTime;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using TimeZoneConverter;

namespace Resgrid.Services.CallEmailTemplates
{
	public class ParklandCounty2Template : ICallEmailTemplate, ICallEmailMatchKeyTemplate
	{
		public async Task<Call> GenerateCall(CallEmail email, string managingUser, List<IdentityUser> users, Department department, List<Call> activeCalls, List<Unit> units,
			int priority, List<DepartmentCallPriority> activePriorities, List<CallType> callTypes, IGeoLocationProvider geolocationProvider)
		{
			if (email == null)
				return null;

			if (String.IsNullOrEmpty(email.Body))
				return null;

			if (String.IsNullOrEmpty(email.Subject))
				return null;

			if (!email.Subject.Contains("Parkland County Incident") && !email.Subject.Contains("Incident Message"))
				return null;

			bool is2ndPage = false;
			string priorityChar = null;
			DateTime callTimeUtc = DateTime.UtcNow;

			var c = new Call();
			c.Notes = email.Body;

			try
			{
				var data = new List<string>();
				string[] rawData = email.Body.Split(new string[] { "\r\n", "\r\n\r\n" }, StringSplitOptions.None);

				if (rawData != null && rawData.Any())
				{
					foreach (string s in rawData)
					{
						if (!string.IsNullOrWhiteSpace(s))
							data.Add(s);
					}

					if (data.Count > 0)
					{
						c.Name = data[1].Trim().Replace("Type: ", "");

						var priorityString = c.Name.Substring(0, c.Name.IndexOf(char.Parse("-"))).Trim();
						priorityChar = Regex.Replace(priorityString, @"\d", "").Trim();

						// NodaTime tzdb (no ICU / OS tzdata) — DHI runs in globalization-invariant mode where
						// TimeZoneInfo.FindSystemTimeZoneById can't resolve a Windows zone id. InZoneLeniently is
						// DST-aware (the prior BaseUtcOffset ignored DST, drifting an hour for ~8 months/year) and never throws.
						// Default to Pacific (matches TimeConverterHelper) so WindowsToIana never receives a null/blank id
						// and throws InvalidTimeZoneException, which would silently downgrade callTimeUtc to processing-time UTC.
						var windowsTz = String.IsNullOrWhiteSpace(department.TimeZone)
							? "Pacific Standard Time"
							: department.TimeZone;
						var ianaTz = TZConvert.WindowsToIana(windowsTz);
						var localCallTime = LocalDateTime.FromDateTime(DateTime.Parse(data[0].Replace("Date:", "").Trim()));
						callTimeUtc = localCallTime.InZoneLeniently(DateTimeZoneProviders.Tzdb[ianaTz]).ToDateTimeUtc();

						is2ndPage = c.Notes.Contains("WCT2ndPage");

						try
						{
							var location = data.FirstOrDefault(x => x.StartsWith("Location:"));

							if (!String.IsNullOrWhiteSpace(location))
								c.Address = location.Replace("//", "").Replace("Business Name:", "");

							var coordinates = data.FirstOrDefault(x => x.Contains("(") && x.Contains(")"));

							if (!String.IsNullOrWhiteSpace(coordinates))
							{
								coordinates = coordinates.Replace("Common Place:", "");
								coordinates = coordinates.Trim();
								c.GeoLocationData = coordinates.Replace("(", "").Replace(")", "");
							}
						}
						catch
						{ }
					}
				}
				else
				{
					c.Name = "Call Import Type: Unknown";
				}
			}
			catch
			{
				c.Name = "Call Import Type: Unknown";
			}

			c.NatureOfCall = email.Body;
			c.LoggedOn = callTimeUtc;
			c.Priority = PriorityMapping(priorityChar, is2ndPage, priority);
			c.ReportingUserId = managingUser;
			c.Dispatches = new Collection<CallDispatch>();
			c.UnitDispatches = new Collection<CallDispatchUnit>();
			c.CallSource = (int)CallSources.EmailImport;
			c.SourceIdentifier = email.MessageId;

			foreach (var u in users)
			{
				var cd = new CallDispatch();
				cd.UserId = u.UserId;

				c.Dispatches.Add(cd);
			}

			if (units != null && units.Any())
			{
				foreach (var unit in units)
				{
					var ud = new CallDispatchUnit();
					ud.UnitId = unit.UnitId;
					ud.LastDispatchedOn = DateTime.UtcNow;
					
					c.UnitDispatches.Add(ud);
				}
			}

			// Always a new call: a follow-up page (the same name and call time) updates the open call through the CAD update engine
			// (EmailCallUpdateService, cad-email-call-updates-plan.md D1) with this format's preset: priority and notes taken, the
			// page sent again as the next alarm.
			return c;
		}

		/// <summary>
		/// This format has no incident number: a page belongs to the incident with the same name and call time. The key is a hash of
		/// both (the whole name and the time, so a long name still keeps the time), because it is stored in the update ledger, which
		/// keeps no email text. Calls opened under the earlier readable key are still found by <see cref="IsSameIncident"/>.
		/// </summary>
		public string GetMatchKey(Call parsed)
		{
			if (parsed == null || string.IsNullOrWhiteSpace(parsed.Name) || parsed.LoggedOn == DateTime.MinValue)
				return null;

			// The full time (ticks), as IsSameIncident compares it: two calls with one name inside the same second (a Date: line with
			// fractional seconds, or two unreadable emails stamped with their receipt time) must not share a key.
			var stamp = parsed.LoggedOn.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
			return "PC2-" + ExactHash(parsed.Name.Trim() + "|" + stamp).Substring(0, 32);
		}

		/// <summary>
		/// SHA-256 of the exact text (no case folding or whitespace collapsing, unlike <see cref="CadEmailText.Hash"/>): the key must keep
		/// apart names <see cref="IsSameIncident"/> keeps apart, such as "C - Fire" and "C - FIRE".
		/// </summary>
		private static string ExactHash(string value)
		{
			var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
			return Convert.ToHexString(bytes).ToLowerInvariant();
		}

		/// <summary>The comparison this format used to find its own open calls before the update ledger existed.</summary>
		public bool IsSameIncident(Call parsed, Call existing)
		{
			return parsed != null && existing != null && existing.Name == parsed.Name && existing.LoggedOn == parsed.LoggedOn;
		}

		private int PriorityMapping(string priority, bool is2ndPage, int priorityDefault)
		{
			if (String.IsNullOrWhiteSpace(priority))
				return priorityDefault;

			if (priority.Equals("E", StringComparison.CurrentCultureIgnoreCase))    // Emergency
			{
				return (int)CallPriority.Emergency;
			}
			else if (priority.Equals("C", StringComparison.CurrentCultureIgnoreCase)) // High
			{
				if (is2ndPage)
					return (int)CallPriority.Emergency;
				else
					return (int)CallPriority.High;
			}
			else if (priority.Equals("D", StringComparison.CurrentCultureIgnoreCase)) // High
			{
				if (is2ndPage)
					return (int)CallPriority.Emergency;
				else
					return (int)CallPriority.High;
			}
			else if (priority.Equals("B", StringComparison.CurrentCultureIgnoreCase)) // Medium
			{
				if (is2ndPage)
					return (int)CallPriority.High;
				else
					return (int)CallPriority.Medium;
			}
			else if (priority.Equals("O", StringComparison.CurrentCultureIgnoreCase)) // Low
			{
				if (is2ndPage)
					return (int)CallPriority.Medium;
				else
					return (int)CallPriority.Low;
			}
			else if (priority.Equals("A", StringComparison.CurrentCultureIgnoreCase)) // Low
			{
				if (is2ndPage)
					return (int)CallPriority.Medium;
				else
					return (int)CallPriority.Low;
			}

			return priorityDefault;
		}
	}
}
