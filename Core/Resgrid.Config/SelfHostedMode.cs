using System;
using System.Globalization;
using System.Linq;

namespace Resgrid.Config
{
	/// <summary>
	/// The one place that says whether this server runs in self-hosted entitlement mode (industrial-ert-self-hosted-gap-plan.md G2,
	/// REQ-G2-01). Read by the add-on entitlement service and the startup guard of every host; nothing else decides it.
	/// No fields: ConfigProcessor only sets public static fields, so this class never takes a value from configuration.
	/// </summary>
	public static class SelfHostedMode
	{
		/// <summary>The Billing API is configured: its URL and the backend key are both set (the add-on gates' long-standing test).</summary>
		public static bool IsBillingConfigured =>
			!string.IsNullOrWhiteSpace(SystemBehaviorConfig.BillingApiBaseUrl) &&
			!string.IsNullOrWhiteSpace(ApiConfig.BackendInternalApikey);

		/// <summary>
		/// Self-hosted entitlement mode is on: the operator set <see cref="SystemBehaviorConfig.SelfHostedEntitlements"/> and no
		/// Billing API URL is set. A billing URL alone, even without the backend key, keeps the mode off, so a hosted cluster missing
		/// one billing setting fails closed instead of unlocking add-ons.
		/// </summary>
		public static bool IsActive =>
			SystemBehaviorConfig.SelfHostedEntitlements &&
			string.IsNullOrWhiteSpace(SystemBehaviorConfig.BillingApiBaseUrl);

		/// <summary>
		/// The reason this server must not start, or null when the configuration is consistent: self-hosted entitlements switched on
		/// while a Billing API URL is set. Hosted clusters always set the URL, so they can never run in self-hosted mode.
		/// </summary>
		public static string GetStartupError()
		{
			if (!SystemBehaviorConfig.SelfHostedEntitlements || string.IsNullOrWhiteSpace(SystemBehaviorConfig.BillingApiBaseUrl))
				return null;

			return "Resgrid configuration error: SystemBehaviorConfig.SelfHostedEntitlements is true while SystemBehaviorConfig.BillingApiBaseUrl " +
				"is set. Self-hosted entitlements are only for servers without the Resgrid Billing API. Remove " +
				"RESGRID__SystemBehaviorConfig__SelfHostedEntitlements (or set it to false) on a hosted cluster, or clear " +
				"RESGRID__SystemBehaviorConfig__BillingApiBaseUrl on a self-hosted server.";
		}

		/// <summary>Throws when <see cref="GetStartupError"/> reports a problem. Every web, API and worker host calls it after loading configuration.</summary>
		public static void EnsureConsistentAtStartup()
		{
			var error = GetStartupError();
			if (error != null)
				throw new InvalidOperationException(error);
		}

		/// <summary>The departments listed in <see cref="AiConfig.SelfHostedDepartmentIds"/> (comma separated ids; anything else ignored).</summary>
		public static int[] ListedAiDepartmentIds() =>
			(AiConfig.SelfHostedDepartmentIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(id => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0)
				.Where(id => id > 0).Distinct().ToArray();

		/// <summary>
		/// The department may use AI on the operator's own model without the Enhanced AI add-on. Outside self-hosted mode only the
		/// departments the operator listed in <see cref="AiConfig.SelfHostedDepartmentIds"/>. In self-hosted mode (decision ERT-D16,
		/// owner 2026-12-15) every department when the list is blank, and the list restricts it when it is not.
		/// </summary>
		public static bool IsOperatorModelDepartment(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			var listed = ListedAiDepartmentIds();
			if (IsActive && listed.Length == 0)
				return true;

			return listed.Contains(departmentId);
		}
	}
}
