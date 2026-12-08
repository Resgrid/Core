using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// SM11 CrewLead reviewers (<see cref="ChecklistReviewerKinds.CrewLead"/>, §11.5 "the on-duty crew lead"; gap closed 2026-12-07). The policy's
	/// ReviewerId is an SM3 crew label, or <see cref="AnyCrew"/> for whichever crew is on duty. The lead is read at the moment of review, never
	/// stored: the members on duty now for that crew (the roster resolver: trades and sign-ups count) who are an admin of their group, or every
	/// one of them on duty when none is (the shift log's crew-lead rule). Rotations off or unreadable: no lead, so only department admins can act
	/// on such a review until the rotations come back; a new CrewLead policy is refused while no crew is bound.
	/// </summary>
	public sealed partial class ChecklistReviewService
	{
		/// <summary>The ReviewerId of a CrewLead policy that follows whichever crew is on duty.</summary>
		public const string AnyCrew = "*";

		/// <summary>The crews the rotations bind now; empty when the rotations are off, not wired or unreadable.</summary>
		private async Task<List<CrewSummary>> CrewsNowAsync(int departmentId)
		{
			if (_rotations == null || departmentId <= 0) return new List<CrewSummary>();
			try
			{
				return ((await _rotations.Value.GetCrewsAsync(departmentId, Now)) ?? new List<CrewSummary>())
					.Where(c => c != null && !string.IsNullOrWhiteSpace(c.Crew)).ToList();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Reviews: the crews of department {departmentId} could not be read.");
				return new List<CrewSummary>();
			}
		}

		/// <summary>The leads of one crew label now (see the class summary); empty when the crew is not on duty.</summary>
		private async Task<HashSet<string>> LeadsOfCrewAsync(int departmentId, string crew)
		{
			var leads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			List<string> onDuty;
			try { onDuty = ((await _rotations.Value.ResolveCrewAsync(departmentId, crew, true, Now)) ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).ToList(); }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Reviews: the on-duty crew {crew} of department {departmentId} could not be read.");
				return leads;
			}
			if (onDuty.Count == 0) return leads;
			foreach (var userId in onDuty.Distinct(StringComparer.OrdinalIgnoreCase))
			{
				var group = await _groups.GetGroupForUserAsync(userId, departmentId);
				if (group != null && group.DepartmentId == departmentId && group.IsUserGroupAdmin(userId)) leads.Add(userId);
			}
			if (leads.Count == 0) leads.UnionWith(onDuty);
			return leads;
		}

		/// <summary>The leads a CrewLead reviewer names now: the label's leads, or for <see cref="AnyCrew"/> the leads of every crew on duty.</summary>
		private async Task<HashSet<string>> CrewLeadsAsync(int departmentId, string reviewerId)
		{
			var leads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (_rotations == null || string.IsNullOrWhiteSpace(reviewerId)) return leads;
			var crews = await CrewsNowAsync(departmentId);
			var labels = reviewerId.Trim() == AnyCrew
				? crews.Where(c => c.OnDutyNow).Select(c => c.Crew)
				: crews.Where(c => c.OnDutyNow && string.Equals(c.Crew, reviewerId.Trim(), StringComparison.OrdinalIgnoreCase)).Select(c => c.Crew);
			foreach (var label in labels.Distinct(StringComparer.OrdinalIgnoreCase))
				leads.UnionWith(await LeadsOfCrewAsync(departmentId, label));
			return leads;
		}

		/// <summary>The CrewLead ReviewerIds the actor answers to now: each on-duty crew they lead, and <see cref="AnyCrew"/> when they lead any.</summary>
		private async Task<List<string>> CrewLeadReviewerIdsAsync(Ctx ctx)
		{
			var ids = new List<string>();
			if (_rotations == null) return ids;
			foreach (var label in (await CrewsNowAsync(ctx.DepartmentId)).Where(c => c.OnDutyNow).Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase))
				if ((await LeadsOfCrewAsync(ctx.DepartmentId, label)).Contains(ctx.UserId)) ids.Add(label);
			if (ids.Count > 0) ids.Add(AnyCrew);
			return ids;
		}

		/// <summary>Validates a CrewLead reviewer: <see cref="AnyCrew"/>, or a crew label bound to a shift now (its bound spelling).</summary>
		private async Task<string> CrewLeadReviewerAsync(int departmentId, string id)
		{
			var crews = await CrewsNowAsync(departmentId);
			if (crews.Count == 0) throw Fail(400, "ReviewerNotSupported");
			var trimmed = string.IsNullOrWhiteSpace(id) ? AnyCrew : id.Trim();
			if (trimmed == AnyCrew) return AnyCrew;
			if (trimmed.Length > DepartmentTaskAudiences.CrewMaxLength) throw Fail(400, "ReviewerNotFound");
			return crews.Where(c => string.Equals(c.Crew, trimmed, StringComparison.OrdinalIgnoreCase)).Select(c => c.Crew).FirstOrDefault()
				?? throw Fail(400, "ReviewerNotFound");
		}

		public async Task<List<string>> GetCrewLabelsAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			return (await CrewsNowAsync(ctx.DepartmentId)).Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
		}
	}
}
