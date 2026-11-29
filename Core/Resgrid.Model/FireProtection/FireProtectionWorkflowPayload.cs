using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Model.Services;

namespace Resgrid.Model.FireProtection
{
	/// <summary>
	/// Workflow payloads of the fire-protection module (triggers 299-304, producer "FireProtection", a readiness producer). Only ids, states,
	/// kinds, counts, minutes, the red-tag number and UTC times cross the boundary: never an area, a title, a contact or a member name (the
	/// workflow resolves members by id under its own rules).
	/// </summary>
	public static class FireProtectionWorkflowPayload
	{
		public const string Producer = "FireProtection";

		public static readonly int[] ImpairmentTriggers =
		{
			(int)WorkflowTriggerEventType.FireImpairmentOpened, (int)WorkflowTriggerEventType.FireImpairmentThresholdExceeded,
			(int)WorkflowTriggerEventType.FireImpairmentRestored
		};

		public static readonly int[] WatchTriggers =
		{
			(int)WorkflowTriggerEventType.FireWatchStarted, (int)WorkflowTriggerEventType.FireWatchRoundMissed, (int)WorkflowTriggerEventType.FireWatchClosed
		};

		public static readonly int[] Triggers = ImpairmentTriggers.Concat(WatchTriggers).ToArray();

		public static bool IsFireProtection(int trigger) => Triggers.Contains(trigger);

		public static bool IsFireProtection(JObject payload) => payload != null && (payload["ImpairmentId"] != null || payload["WatchId"] != null);

		public static readonly (string Variable, string Property)[] ImpairmentVariables =
		{
			("id", "ImpairmentId"), ("state", "State"), ("kind", "Kind"), ("tag_number", "TagNumber"), ("systems", "Systems"),
			("out_of_service_minutes", "OutOfServiceMinutes"), ("threshold_minutes", "ThresholdMinutes"), ("measure", "Measure"),
			("watch_id", "WatchId"), ("work_order_id", "WorkOrderId"), ("coordinator_user_id", "CoordinatorUserId"),
			("started_on", "StartedOn"), ("restored_on", "RestoredOn"), ("restoration_tested", "RestorationTested")
		};

		public static readonly (string Variable, string Property)[] WatchVariables =
		{
			("id", "WatchId"), ("kind", "Kind"), ("source", "Source"), ("state", "State"), ("permit_id", "PermitId"),
			("impairment_id", "ImpairmentId"), ("call_id", "CallId"), ("round_interval_minutes", "RoundIntervalMinutes"),
			("rounds", "Rounds"), ("missed_rounds", "MissedRounds"), ("escalation_step", "EscalationStep"), ("due_on", "DueOn"),
			("started_on", "StartedOn"), ("closed_on", "ClosedOn"), ("watchers", "Watchers")
		};

		private static readonly string[] Guids = { "ImpairmentId", "WatchId", "WorkOrderId", "PermitId" };
		private static readonly (string Name, long Max)[] Integers =
		{
			("State", 10), ("Kind", 10), ("Source", 10), ("Systems", 1000), ("OutOfServiceMinutes", 10_000_000), ("ThresholdMinutes", 100_000),
			("Measure", 10), ("CallId", int.MaxValue), ("RoundIntervalMinutes", 10_000), ("Rounds", 1_000_000), ("MissedRounds", 1_000_000),
			("EscalationStep", 10), ("Watchers", 1000)
		};
		private static readonly string[] Dates = { "StartedOn", "RestoredOn", "DueOn", "ClosedOn" };
		private static readonly Regex Tag = new Regex("^[A-Za-z0-9 ._/#-]{1,64}$", RegexOptions.CultureInvariant);
		private static readonly Regex UserId = new Regex("^[A-Za-z0-9-]{1,128}$", RegexOptions.CultureInvariant);

		public static string Routing(JObject payload)
		{
			var safe = new JObject();
			if (payload == null) return safe.ToString(Formatting.None);
			foreach (var name in Guids)
				if (payload[name]?.Type == JTokenType.String && Guid.TryParse(payload[name].Value<string>(), out var id)) safe[name] = id.ToString("D");
			foreach (var (name, max) in Integers)
				if (payload[name]?.Type == JTokenType.Integer && payload[name].Value<long>() >= 0 && payload[name].Value<long>() <= max) safe[name] = payload[name].DeepClone();
			foreach (var name in Dates)
			{
				var token = payload[name];
				if (token?.Type == JTokenType.Date)
				{
					// A re-parsed payload holds real dates: read the value, never its culture-dependent text.
					var value = (DateTime)token;
					safe[name] = (value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime()).ToString("O");
				}
				else if (token?.Type == JTokenType.String && DateTimeOffset.TryParse(token.Value<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date))
					safe[name] = date.UtcDateTime.ToString("O");
			}
			if (payload["TagNumber"]?.Type == JTokenType.String && Tag.IsMatch(payload["TagNumber"].Value<string>())) safe["TagNumber"] = payload["TagNumber"].DeepClone();
			if (payload["CoordinatorUserId"]?.Type == JTokenType.String && UserId.IsMatch(payload["CoordinatorUserId"].Value<string>())) safe["CoordinatorUserId"] = payload["CoordinatorUserId"].DeepClone();
			if (payload["RestorationTested"]?.Type == JTokenType.Boolean) safe["RestorationTested"] = payload["RestorationTested"].DeepClone();
			return safe.ToString(Formatting.None);
		}

		public static async Task<string> ProjectAsync(int departmentId, JObject payload, IProtectedProjectionService protection, bool wrapped)
		{
			var projected = await protection.BuildSafeWorkflowPayloadAsync(departmentId, JObject.Parse(Routing(payload)))
				?? throw new InvalidOperationException("Fire protection workflow projection unavailable.");
			var safe = JObject.Parse(Routing(JObject.Parse(projected)));
			return (wrapped ? new JObject { ["Payload"] = safe } : safe).ToString(Formatting.None);
		}

		public static bool IsText(string variable) => variable is "id" or "tag_number" or "watch_id" or "work_order_id" or "permit_id" or "impairment_id" or "coordinator_user_id"
			|| variable.EndsWith("_on", StringComparison.Ordinal);
	}
}
