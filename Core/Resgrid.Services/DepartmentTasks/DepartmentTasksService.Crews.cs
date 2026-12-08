using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// SM3 crews as task audiences and recurrence anchors (§11.4 "Audiences", D28, D33; §15.1 gap closed 2026-12-07). A crew is read from the
	/// rotations at the moment of use, never copied onto the task: <see cref="DepartmentTaskAudienceKinds.Crew"/> (a crew label) is the members
	/// standing on the label's bound shifts plus whoever is on duty for it now (trades and sign-ups through the roster resolver), so a task due on
	/// C platoon's next tour reaches whoever is on C then; <see cref="DepartmentTaskAudienceKinds.OnDutyCrew"/> is whoever is on duty for any crew
	/// now. Rotations off (Shifts.Rotations) or a failed read: no crew, so nobody is in a crew audience and new crew tasks are refused; tasks
	/// already stored keep their audience and come back when the rotations do.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		/// <summary>The crews the rotations bind now (one read); empty when the rotations are off, not wired or unreadable.</summary>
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
				Framework.Logging.LogException(ex, $"Tasks: the crews of department {departmentId} could not be read.");
				return new List<CrewSummary>();
			}
		}

		/// <summary>The members on duty now for <paramref name="crew"/> (null: every crew) through the roster resolver; empty on a failed read.</summary>
		private async Task<List<string>> OnDutyNowAsync(int departmentId, string crew)
		{
			if (_rotations == null) return new List<string>();
			try { return (await _rotations.Value.ResolveCrewAsync(departmentId, crew, true, Now)) ?? new List<string>(); }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Tasks: the on-duty crew of department {departmentId} could not be read.");
				return new List<string>();
			}
		}

		/// <summary>The acting member's crew audiences now: each crew label they stand on, plus, while they are on duty for a crew, that crew and
		/// the on-duty crew.</summary>
		private async Task<List<(int Kind, string Id)>> CrewAudiencesOfAsync(int departmentId, string userId)
		{
			var audiences = new List<(int Kind, string Id)>();
			var crews = await CrewsNowAsync(departmentId);
			if (crews.Count == 0 || string.IsNullOrWhiteSpace(userId)) return audiences;
			foreach (var crew in crews.Where(c => (c.MemberUserIds ?? new List<string>()).Contains(userId, StringComparer.OrdinalIgnoreCase)))
				audiences.Add(((int)DepartmentTaskAudienceKinds.Crew, crew.Crew));
			if (!crews.Any(c => c.OnDutyNow)) return audiences;
			if (!(await OnDutyNowAsync(departmentId, null)).Contains(userId, StringComparer.OrdinalIgnoreCase)) return audiences;
			audiences.Add(((int)DepartmentTaskAudienceKinds.OnDutyCrew, DepartmentTaskAudiences.AnyCrew));
			// On duty for a crew they do not stand on (a trade or sign-up): that crew is theirs while the tour runs.
			var standing = new HashSet<string>(audiences.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
			foreach (var label in crews.Where(c => c.OnDutyNow && !standing.Contains(c.Crew)).Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase))
				if ((await OnDutyNowAsync(departmentId, label)).Contains(userId, StringComparer.OrdinalIgnoreCase))
					audiences.Add(((int)DepartmentTaskAudienceKinds.Crew, label));
			return audiences;
		}

		/// <summary>A crew audience's members now (before the inactive-member filter): see the class summary.</summary>
		private async Task<HashSet<string>> CrewMembersAsync(int departmentId, int kind, string id)
		{
			var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (_rotations == null || string.IsNullOrWhiteSpace(id)) return members;
			if (kind == (int)DepartmentTaskAudienceKinds.OnDutyCrew)
			{
				members.UnionWith(await OnDutyNowAsync(departmentId, null));
				return members;
			}
			var crew = (await CrewsNowAsync(departmentId)).Where(c => string.Equals(c.Crew, id.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
			if (crew.Count == 0) return members;
			foreach (var summary in crew) members.UnionWith((summary.MemberUserIds ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)));
			if (crew.Any(c => c.OnDutyNow)) members.UnionWith(await OnDutyNowAsync(departmentId, crew[0].Crew));
			return members;
		}

		/// <summary>Validates a crew audience (see <see cref="AudienceAsync"/>).</summary>
		private async Task<(int Kind, string Id)> CrewAudienceAsync(int departmentId, int kind, string id)
		{
			var crews = await CrewsNowAsync(departmentId);
			if (crews.Count == 0) throw Fail(400, "AudienceNotSupported");
			if (kind == (int)DepartmentTaskAudienceKinds.OnDutyCrew)
			{
				var any = string.IsNullOrWhiteSpace(id) ? DepartmentTaskAudiences.AnyCrew : id.Trim();
				if (any != DepartmentTaskAudiences.AnyCrew) throw Fail(400, "AudienceNotFound");
				return (kind, DepartmentTaskAudiences.AnyCrew);
			}
			var label = CrewLabel(crews, id);
			if (label == null) throw Fail(400, "AudienceNotFound");
			return (kind, label);
		}

		/// <summary>The bound spelling of a crew label (case-insensitive match), or null when no shift is bound to it.</summary>
		private static string CrewLabel(IEnumerable<CrewSummary> crews, string label)
		{
			var trimmed = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
			if (trimmed == null || trimmed.Length > DepartmentTaskAudiences.CrewMaxLength) return null;
			return crews.Where(c => string.Equals(c.Crew, trimmed, StringComparison.OrdinalIgnoreCase)).Select(c => c.Crew).FirstOrDefault();
		}

		/// <summary>A crew audience's label: the crew label; for the on-duty crew, the crews on duty now ("B", or empty when none is).</summary>
		private async Task<string> CrewAudienceLabelAsync(int departmentId, int kind, string id)
		{
			if (kind == (int)DepartmentTaskAudienceKinds.Crew) return id ?? string.Empty;
			var onDuty = (await CrewsNowAsync(departmentId)).Where(c => c.OnDutyNow).Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
			return string.Join(", ", onDuty);
		}

		/// <summary>The shifts a crew label is bound to now (a per-crew recurrence's anchor); empty when none is.</summary>
		private async Task<List<int>> CrewShiftIdsAsync(int departmentId, string crew) =>
			string.IsNullOrWhiteSpace(crew) ? new List<int>()
				: (await CrewsNowAsync(departmentId)).Where(c => string.Equals(c.Crew, crew.Trim(), StringComparison.OrdinalIgnoreCase)).Select(c => c.ShiftId).Distinct().ToList();

		public async Task<List<DepartmentTaskCrewChoice>> GetCrewChoicesAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			return (await CrewsNowAsync(ctx.DepartmentId)).GroupBy(c => c.Crew, StringComparer.OrdinalIgnoreCase).Select(g => new DepartmentTaskCrewChoice
			{
				Crew = g.First().Crew,
				ShiftNames = g.Select(c => c.ShiftName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList(),
				OnDutyNow = g.Any(c => c.OnDutyNow),
				NextWorkDay = g.Select(c => c.NextWorkDay).Where(d => d.HasValue).OrderBy(d => d).FirstOrDefault()
			}).OrderBy(c => c.Crew, StringComparer.OrdinalIgnoreCase).ToList();
		}
	}
}
