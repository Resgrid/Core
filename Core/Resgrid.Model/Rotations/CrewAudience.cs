using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Model.Rotations
{
	/// <summary>
	/// Shifts SM3 crew audiences (D28, free): a crew label ("A platoon") or "the on-duty crew" as the target of a checklist schedule, a
	/// message or a fire watch. Both resolve at the moment of use through <see cref="IShiftRotationService.ResolveCrewAsync"/>: a label to
	/// the members of the crew's shifts, the on-duty crew to the members on duty through the roster resolver (sign-ups, trades, removals
	/// and leave). Nothing resolves while Shifts.Rotations is off (the rotation service reports no crews).
	/// </summary>
	public static class CrewAudience
	{
		/// <summary>
		/// The token for "the on-duty crew": every rotation crew on duty at the moment of use. A crew label can never be this token
		/// (labels start with a letter or digit, <see cref="RotationGrid"/>).
		/// </summary>
		public const string OnDutyCrew = "*";

		/// <summary>The v4 message recipient id prefix: "C:A platoon" is a crew, "C:*" the on-duty crew.</summary>
		public const string RecipientPrefix = "C:";

		public static bool IsOnDutyCrew(string token) => string.Equals(token?.Trim(), OnDutyCrew, StringComparison.Ordinal);

		/// <summary>The distinct crew labels (compared without case, first spelling kept), in label order.</summary>
		public static List<string> Labels(IEnumerable<CrewSummary> crews) =>
			(crews ?? Enumerable.Empty<CrewSummary>()).Where(c => !string.IsNullOrWhiteSpace(c?.Crew)).Select(c => c.Crew.Trim())
				.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();

		/// <summary>The v4 recipient id for a crew label or the on-duty token.</summary>
		public static string ToRecipientId(string token) => RecipientPrefix + token;

		/// <summary>The crew label or on-duty token in a v4 recipient id ("C:A platoon", "C:*"); null when the id is not a crew.</summary>
		public static string FromRecipientId(string id)
		{
			var trimmed = id?.Trim();
			if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith(RecipientPrefix, StringComparison.OrdinalIgnoreCase))
				return null;
			var token = trimmed.Substring(RecipientPrefix.Length).Trim();
			return token.Length == 0 ? null : token;
		}

		/// <summary>
		/// The members of the crews named by <paramref name="tokens"/> at <paramref name="atUtc"/>, distinct (without case), in resolution order.
		/// The on-duty token is every member on duty; a label is the crew's members, or with <paramref name="labelsOnDutyOnly"/> only those of
		/// the crew who are on duty. A label that names no crew resolves to nobody. Membership (active, same department) is the caller's check.
		/// </summary>
		public static async Task<List<string>> ResolveAsync(IShiftRotationService rotations, int departmentId, IEnumerable<string> tokens, DateTime atUtc,
			bool labelsOnDutyOnly = false)
		{
			var members = new List<string>();
			if (rotations == null || departmentId <= 0 || tokens == null)
				return members;

			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var token in tokens.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				var resolved = IsOnDutyCrew(token)
					? await rotations.ResolveCrewAsync(departmentId, null, true, atUtc)
					: await rotations.ResolveCrewAsync(departmentId, token, labelsOnDutyOnly, atUtc);
				foreach (var userId in resolved ?? new List<string>())
				{
					if (!string.IsNullOrWhiteSpace(userId) && seen.Add(userId))
						members.Add(userId);
				}
			}

			return members;
		}

		/// <summary>
		/// Message recipients from crews (web compose and v4 SendMessage): <see cref="ResolveAsync"/> at <paramref name="atUtc"/> (a label is all of
		/// the crew, "*" whoever is on duty), limited to current members of <paramref name="departmentMembers"/> (not deleted, disabled or
		/// dormant, as a picked person), without the sender and without <paramref name="excludedUserIds"/>. Ids come back as the department
		/// spells them.
		/// </summary>
		public static async Task<List<string>> ResolveRecipientsAsync(IShiftRotationService rotations, IEnumerable<DepartmentMember> departmentMembers, int departmentId,
			IEnumerable<string> tokens, DateTime atUtc, string senderUserId, IEnumerable<string> excludedUserIds = null)
		{
			var recipients = new List<string>();
			var crew = await ResolveAsync(rotations, departmentId, tokens, atUtc);
			if (crew.Count == 0)
				return recipients;

			var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in departmentMembers ?? Enumerable.Empty<DepartmentMember>())
			{
				if (DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
					current[member.UserId] = member.UserId;
			}

			var excluded = new HashSet<string>((excludedUserIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			foreach (var userId in crew)
			{
				if (!current.TryGetValue(userId, out var memberUserId) || excluded.Contains(memberUserId) ||
				    string.Equals(memberUserId, senderUserId, StringComparison.OrdinalIgnoreCase))
					continue;
				recipients.Add(memberUserId);
			}

			return recipients;
		}
	}
}
