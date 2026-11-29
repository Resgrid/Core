using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Model.Services;

namespace Resgrid.Model.Readiness
{
	/// <summary>
	/// Workflow payloads of asset lifecycle (triggers 305-306, producer "AssetLifecycle", a readiness producer): ids, the requirement code,
	/// the result, the performer kind and UTC dates only; never an asset tag, a vendor or a technician.
	/// </summary>
	public static class AssetLifecycleWorkflowPayload
	{
		public const string Producer = "AssetLifecycle";
		public static readonly int[] Triggers = { (int)WorkflowTriggerEventType.AssetServiceDue, (int)WorkflowTriggerEventType.AssetServiceFailed };
		public static bool IsAssetLifecycle(int trigger) => Triggers.Contains(trigger);
		public static bool IsAssetLifecycle(JObject payload) => payload?["RequirementId"] != null && payload["StateId"] != null;

		public static readonly (string Variable, string Property)[] Variables =
		{
			("id", "StateId"), ("asset_id", "AssetId"), ("item_id", "ItemId"), ("class_id", "ClassId"), ("requirement_id", "RequirementId"),
			("requirement_code", "RequirementCode"), ("result", "Result"), ("due_on", "DueOn"), ("last_service_on", "LastServiceOn"), ("performer", "Performer")
		};

		private static readonly string[] Guids = { "StateId", "AssetId", "ItemId", "ClassId", "RequirementId" };
		private static readonly Regex Code = new Regex("^[a-z0-9._-]{1,32}$", RegexOptions.CultureInvariant);

		public static string Routing(JObject payload)
		{
			var safe = new JObject();
			if (payload == null) return safe.ToString(Formatting.None);
			foreach (var name in Guids)
				if (payload[name]?.Type == JTokenType.String && Guid.TryParse(payload[name].Value<string>(), out var id)) safe[name] = id.ToString("D");
			foreach (var (name, max) in new[] { ("Result", 10L), ("Performer", 10L) })
				if (payload[name]?.Type == JTokenType.Integer && payload[name].Value<long>() >= 0 && payload[name].Value<long>() <= max) safe[name] = payload[name].DeepClone();
			if (payload["RequirementCode"]?.Type == JTokenType.String && Code.IsMatch(payload["RequirementCode"].Value<string>())) safe["RequirementCode"] = payload["RequirementCode"].DeepClone();
			foreach (var name in new[] { "DueOn", "LastServiceOn" })
			{
				var token = payload[name];
				if (token?.Type == JTokenType.Date)
				{
					var value = (DateTime)token;
					safe[name] = (value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime()).ToString("O");
				}
				else if (token?.Type == JTokenType.String && DateTimeOffset.TryParse(token.Value<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date))
					safe[name] = date.UtcDateTime.ToString("O");
			}
			return safe.ToString(Formatting.None);
		}

		public static async Task<string> ProjectAsync(int departmentId, JObject payload, IProtectedProjectionService protection, bool wrapped)
		{
			var projected = await protection.BuildSafeWorkflowPayloadAsync(departmentId, JObject.Parse(Routing(payload)))
				?? throw new InvalidOperationException("Asset lifecycle workflow projection unavailable.");
			var safe = JObject.Parse(Routing(JObject.Parse(projected)));
			return (wrapped ? new JObject { ["Payload"] = safe } : safe).ToString(Formatting.None);
		}

		public static bool IsText(string variable) => variable is "id" or "asset_id" or "item_id" or "class_id" or "requirement_id" or "requirement_code" || variable.EndsWith("_on", StringComparison.Ordinal);
	}
}
