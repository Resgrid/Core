using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Academy
{
	/// <summary>What a department has, for Academy and release-note visibility (R-S2 "visibility follows entitlement").</summary>
	public sealed class AcademyEntitlements
	{
		/// <summary>Module names that are on ("Records", "Shifts"… the DepartmentModuleSettings switch without "Disabled").</summary>
		public HashSet<string> Modules { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public HashSet<string> Flags { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Active add-ons by <see cref="PlanAddonTypes"/> name.</summary>
		public HashSet<string> Addons { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Whether every key in <paramref name="visibilityKeys"/> is held. An unknown key kind hides the item (fail closed).</summary>
		public bool Allows(string visibilityKeys)
		{
			foreach (var raw in (visibilityKeys ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
			{
				var key = raw.Trim();
				var colon = key.IndexOf(':');
				if (colon <= 0)
					return false;
				var kind = key.Substring(0, colon);
				var value = key.Substring(colon + 1);
				var held = kind.Equals("module", StringComparison.OrdinalIgnoreCase) ? Modules.Contains(value)
					: kind.Equals("flag", StringComparison.OrdinalIgnoreCase) ? Flags.Contains(value)
					: kind.Equals("addon", StringComparison.OrdinalIgnoreCase) && Addons.Contains(value);
				if (!held)
					return false;
			}
			return true;
		}

		/// <summary>The flag and add-on names the keys mention (what a caller needs to evaluate).</summary>
		public static (HashSet<string> Flags, HashSet<string> Addons) Mentioned(IEnumerable<string> visibilityKeys)
		{
			var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var addons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var key in (visibilityKeys ?? Enumerable.Empty<string>()).SelectMany(k => (k ?? string.Empty).Split(',')).Select(k => k.Trim()))
			{
				if (key.StartsWith("flag:", StringComparison.OrdinalIgnoreCase))
					flags.Add(key.Substring(5));
				else if (key.StartsWith("addon:", StringComparison.OrdinalIgnoreCase))
					addons.Add(key.Substring(6));
			}
			return (flags, addons);
		}
	}
}
