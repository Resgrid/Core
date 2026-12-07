using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>Which pay codes a timecard line may be saved with.</summary>
	public static class TimeEntryPayCodes
	{
		/// <summary>
		/// The code a manual line may be saved with: an active code, or the code the line already carries (<paramref name="currentPayCodeId"/>)
		/// even when it was archived since, so editing an older line's hours or note keeps its code instead of failing or switching it. A new
		/// line, or a change to another code, takes active codes only. Null when the code is unknown or archived and not the line's own.
		/// </summary>
		public static WorkforcePayCode Selectable(IEnumerable<WorkforcePayCode> codes, string payCodeId, string currentPayCodeId)
		{
			if (string.IsNullOrWhiteSpace(payCodeId)) return null;
			return (codes ?? Enumerable.Empty<WorkforcePayCode>()).FirstOrDefault(c => c != null && string.Equals(c.Id, payCodeId, StringComparison.OrdinalIgnoreCase)
				&& (!c.IsArchived || !string.IsNullOrWhiteSpace(currentPayCodeId) && string.Equals(c.Id, currentPayCodeId, StringComparison.OrdinalIgnoreCase)));
		}
	}
}
