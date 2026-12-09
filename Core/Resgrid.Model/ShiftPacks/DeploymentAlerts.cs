using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>The SAR/WL deployment rotation alert settings (pack "deployment-alerts").</summary>
	public sealed class DeploymentAlertSettings
	{
		/// <summary>Days on assignment (day 1 = the first day) on which an alert goes.</summary>
		public List<int> AlertDays { get; set; } = new List<int>();
		public bool NotifyMember { get; set; } = true;
		/// <summary>Department admins and the deployment's managers (Manage deployments holders).</summary>
		public bool NotifyManagers { get; set; } = true;
		/// <summary><see cref="DeploymentAlertPresets"/> the days came from.</summary>
		public string PresetKey { get; set; }

		public List<string> Validate()
		{
			var errors = new List<string>();
			var days = AlertDays ?? new List<int>();
			if (days.Count > 10 || days.Any(d => d < 1 || d > 365)) errors.Add("AlertDays");
			if (days.Distinct().Count() != days.Count) errors.Add("AlertDaysDuplicate");
			return errors;
		}

		public List<int> Days() => (AlertDays ?? new List<int>()).Where(d => d >= 1 && d <= 365).Distinct().OrderBy(d => d).ToList();
	}

	public static class DeploymentAlertPresets
	{
		/// <summary>
		/// NWCG length of assignment (PMS 902, May 2025 edition, chapter 10): 14 days (travel excluded; staging and pre-position days count), then
		/// 3 mandatory days off; an extension adds up to 14 days, and an assignment past 21 days must include 2 days off before day 22. Alerts on
		/// day 14 (the standard length), 21 (the days-off point of an extension) and 28 (the extension's end). The guide sets no earlier notice
		/// day; departments that want warning ahead add their own days.
		/// </summary>
		public const string Nwcg = "nwcg";
		public const string Custom = "custom";

		public static readonly IReadOnlyList<string> All = new[] { Nwcg, Custom };

		public const string NwcgSource = "NWCG Standards for Interagency Incident Business Management (PMS 902, May 2025), chapter 10: 14-day assignments, extensions and mandatory days off; confirm against the current edition, your geographic-area guide and your agreements";

		public static DeploymentAlertSettings Build(string key) => key == Nwcg
			? new DeploymentAlertSettings { PresetKey = Nwcg, AlertDays = new List<int> { 14, 21, 28 } }
			: new DeploymentAlertSettings { PresetKey = Custom, AlertDays = new List<int> { 14 } };
	}

	/// <summary>
	/// An alert claimed for one member's day on one deployment (dedupe: unique per department, deployment, member and day). The row is written
	/// before the notice is handed to the notification service; <see cref="DeliveredOn"/> is set once that handoff succeeded (or when the day is
	/// recorded as skipped), so a claim whose handoff never finished (the worker stopped, the service refused it) is retried by a later pass.
	/// </summary>
	public sealed class DeploymentRotationAlert : WorkforceRow
	{
		public string DeploymentId { get; set; }
		public string UserId { get; set; }
		public int Day { get; set; }
		/// <summary>When the send was claimed, or its pending handoff last re-claimed: the start of the claim's lease.</summary>
		public DateTime AlertedOn { get; set; }
		/// <summary>When the notice was handed off, or the day recorded as skipped (never sent); null while the handoff is pending.</summary>
		public DateTime? DeliveredOn { get; set; }
		/// <summary>Bumped by every claim and completion (conditional update), so only one host at a time retries a pending handoff.</summary>
		public int Revision { get; set; } = 1;
	}

	/// <summary>One department's alert pass: alerts handed off, and whether the department is done for its local day.</summary>
	public sealed class DeploymentAlertSweep
	{
		public int Sent { get; set; }
		/// <summary>Every deployed member was reached and no claimed alert is waiting for its handoff (false: the next pass comes back).</summary>
		public bool Complete { get; set; }
	}

	/// <summary>A deployed member's day count.</summary>
	public sealed class DeploymentDayCount
	{
		public string DeploymentId { get; set; }
		public string DeploymentName { get; set; }
		public string UserId { get; set; }
		public string Name { get; set; }
		public DateTime StartLocal { get; set; }
		/// <summary>Today is this day of the assignment (day 1 = the start day).</summary>
		public int Day { get; set; }
		public int? NextAlertDay { get; set; }
		/// <summary>The deployment's own maximum days, when it has one.</summary>
		public int? MaxDays { get; set; }
		/// <summary>Alert days already reached (sent or due).</summary>
		public List<int> ReachedAlertDays { get; set; } = new List<int>();
	}

	/// <summary>Day counting and due alerts (pure).</summary>
	public static class DeploymentDayMath
	{
		/// <summary>Day number of <paramref name="todayLocal"/> on an assignment that started on <paramref name="startLocal"/> (day 1 = start day).</summary>
		public static int DayNumber(DateTime startLocal, DateTime todayLocal) => Math.Max(0, (todayLocal.Date - startLocal.Date).Days + 1);

		/// <summary>The alert days due today: reached and not sent yet. Only the latest is sent when several are due at once (a late start or a
		/// sweep outage never sends a burst); the earlier ones are recorded as sent so they never go.</summary>
		public static (int? Send, List<int> Skip) Due(DeploymentAlertSettings settings, int day, IReadOnlyCollection<int> alreadySent)
		{
			var sent = new HashSet<int>(alreadySent ?? Array.Empty<int>());
			var due = (settings?.Days() ?? new List<int>()).Where(d => d <= day && !sent.Contains(d)).ToList();
			if (due.Count == 0) return (null, new List<int>());
			var send = due.Max();
			return (send, due.Where(d => d != send).ToList());
		}

		public static int? NextAlertDay(DeploymentAlertSettings settings, int day) => settings?.Days().Where(d => d > day).Select(d => (int?)d).FirstOrDefault();
	}
}
