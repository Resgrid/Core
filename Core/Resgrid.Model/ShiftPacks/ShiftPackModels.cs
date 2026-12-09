using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.DepartmentTasks;
using Newtonsoft.Json;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 segment packs (free tier, shifts plan SM9, D32 "dispatch, staffing and safety stay free"): one settings row per department
	/// and pack in the generic store (<see cref="WorkforceTables"/>). <see cref="Json"/> is the pack's settings object (operational: no money,
	/// no free text about people). <see cref="Revision"/> guards concurrent saves.
	/// </summary>
	public sealed class ShiftPackSetting : WorkforceRow
	{
		/// <summary><see cref="ShiftPackKeys"/>.</summary>
		public string PackKey { get; set; }
		public string Json { get; set; }
		public int Revision { get; set; } = 1;
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
	}

	/// <summary>The packs and their flags.</summary>
	public static class ShiftPackKeys
	{
		public const string ActivityPoints = "activity-points";
		public const string ResponseObjectives = "response-objectives";
		public const string Ecc = "ecc";
		public const string EmsDemand = "ems-demand";
		public const string Eoc = "eoc";
		public const string DeploymentAlerts = "deployment-alerts";

		public static readonly IReadOnlyList<string> All = new[] { ActivityPoints, ResponseObjectives, Ecc, EmsDemand, Eoc, DeploymentAlerts };

		/// <summary>The rollout flag of a pack (each is seeded on by M0461 and works as a kill switch).</summary>
		public static string FlagOf(string packKey) => packKey switch
		{
			ActivityPoints => FeatureFlagKeys.ShiftsActivityPoints,
			ResponseObjectives => FeatureFlagKeys.ShiftsResponseObjectives,
			Ecc => FeatureFlagKeys.ShiftsEccPack,
			EmsDemand => FeatureFlagKeys.ShiftsEmsDemand,
			Eoc => FeatureFlagKeys.ShiftsEocPack,
			DeploymentAlerts => FeatureFlagKeys.ShiftsDeploymentAlerts,
			_ => null
		};

		public static bool IsKnown(string packKey) => packKey != null && All.Contains(packKey);
	}

	/// <summary>A refused pack command: <see cref="StatusCode"/> is the HTTP status (400 invalid, 403 permission, 404 off, 409 stale).</summary>
	public sealed class ShiftPackException : Exception
	{
		public ShiftPackException(int statusCode, string code, IReadOnlyList<string> errors = null) : base(code)
		{
			StatusCode = statusCode;
			Code = code;
			Errors = errors ?? Array.Empty<string>();
		}

		public int StatusCode { get; }
		public string Code { get; }
		public IReadOnlyList<string> Errors { get; }
	}

	/// <summary>What the member may do with the packs (each false while the pack's flag or the Shifts module is off).</summary>
	public sealed class ShiftPackAccess
	{
		public bool ShiftsEnabled { get; set; }
		/// <summary>A current member of the department.</summary>
		public bool IsMember { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		public bool ActivityPoints { get; set; }
		public bool CanManageActivityPoints { get; set; }
		public bool ResponseObjectives { get; set; }
		public bool Ecc { get; set; }
		public bool EmsDemand { get; set; }
		public bool Eoc { get; set; }
		public bool DeploymentAlerts { get; set; }

		/// <summary>Configuration of the operational packs (objectives, ECC, EMS, EOC, deployment alerts): department admins.</summary>
		public bool CanConfigure => IsDepartmentAdmin;

		/// <summary>Any pack page this member can open.</summary>
		public bool Any => ActivityPoints || (IsDepartmentAdmin && (ResponseObjectives || Ecc || EmsDemand || Eoc || DeploymentAlerts));
	}

	/// <summary>Serializer settings for pack settings JSON (ignore nulls, no type names).</summary>
	public static class ShiftPackJson
	{
		private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
		{
			NullValueHandling = NullValueHandling.Ignore, TypeNameHandling = TypeNameHandling.None, MaxDepth = 16
		};

		public static string Write<T>(T value) => JsonConvert.SerializeObject(value, Settings);

		/// <summary>The settings object, or null when the text is empty or unreadable.</summary>
		public static T Read<T>(string json) where T : class
		{
			if (string.IsNullOrWhiteSpace(json)) return null;
			try { return JsonConvert.DeserializeObject<T>(json, Settings); }
			catch (JsonException) { return null; }
		}
	}

	/// <summary>Department-local helpers shared by the packs.</summary>
	public static class ShiftPackMath
	{
		/// <summary>Round half away from zero to <paramref name="places"/>.</summary>
		public static decimal Round(decimal value, int places = 2) => Math.Round(value, places, MidpointRounding.AwayFromZero);

		public static double Round(double value, int places = 2) => Math.Round(value, places, MidpointRounding.AwayFromZero);

		/// <summary>
		/// The value at the <paramref name="percentile"/> (0-100) of <paramref name="samples"/> by the nearest-rank method (the method NFPA
		/// fractile reporting uses: the smallest value at or below which at least that share of samples fall). Null for no samples.
		/// </summary>
		public static double? NearestRank(IReadOnlyCollection<double> samples, double percentile)
		{
			if (samples == null || samples.Count == 0) return null;
			var sorted = samples.OrderBy(s => s).ToList();
			var p = Math.Max(0d, Math.Min(100d, percentile));
			var rank = (int)Math.Ceiling(p / 100d * sorted.Count);
			if (rank < 1) rank = 1;
			return sorted[Math.Min(rank, sorted.Count) - 1];
		}

		/// <summary>Index of an hour of the week: Sunday 00:00-00:59 is 0, Saturday 23:00 is 167 (.NET <see cref="DayOfWeek"/> order).</summary>
		public static int HourOfWeek(DateTime local) => (int)local.DayOfWeek * 24 + local.Hour;

		public const int HoursPerWeek = 168;
	}
}
