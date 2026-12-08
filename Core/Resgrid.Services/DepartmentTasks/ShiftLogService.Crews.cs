using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NodaTime;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// SM12 Crew anchors (<see cref="ShiftLogAnchorKinds.Crew"/>, D37; gap closed 2026-12-07). A Crew anchor is a crew label (SM3) in a group:
	/// one log per tour the crew works, opened at the tour's start, whichever shifts the label is bound to at the time (a rotation moved to
	/// another shift takes its logs with it). Each window is a day of a bound shift, found by the ShiftGroup code unchanged through a probe
	/// anchor (<see cref="ProbeAnchor"/>), so the crew of a window is that day's on-duty roster in the group (trades and sign-ups included) and
	/// whatever SM1 changes in shift-day windows applies to crews too. The handover goes to the crew that comes on next in the group, whichever
	/// crew that is (A to B), not to the same crew's next tour. Rotations off (Shifts.Rotations) or unreadable: no crews, so a Crew anchor opens
	/// nothing and none can be saved; anchors already saved keep their label and open again when the rotations come back.
	/// </summary>
	public sealed partial class ShiftLogService
	{
		/// <summary>How far ahead the next crew is looked for (the same reach as a ShiftGroup anchor's successor).</summary>
		private const int NextCrewDays = 14;

		/// <summary>The crews the rotations bind now; empty when the rotations are off, not wired or unreadable.</summary>
		private async Task<List<CrewSummary>> CrewsNowAsync(int departmentId)
		{
			if (_rotations == null || departmentId <= 0) return new List<CrewSummary>();
			try
			{
				return ((await _rotations.Value.GetCrewsAsync(departmentId, Now)) ?? new List<CrewSummary>())
					.Where(c => c != null && !string.IsNullOrWhiteSpace(c.Crew) && c.ShiftId > 0).ToList();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Shift logs: the crews of department {departmentId} could not be read.");
				return new List<CrewSummary>();
			}
		}

		/// <summary>The bound spelling of a crew label (case-insensitive), or null when no shift is bound to it.</summary>
		private static string CrewLabel(IEnumerable<CrewSummary> crews, string label)
		{
			var trimmed = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
			if (trimmed == null || trimmed.Length > DepartmentTaskAudiences.CrewMaxLength) return null;
			return crews.Where(c => string.Equals(c.Crew, trimmed, StringComparison.OrdinalIgnoreCase)).Select(c => c.Crew).FirstOrDefault();
		}

		/// <summary>A ShiftGroup stand-in for one bound shift, for <see cref="ShiftWindowsAsync"/> (it reads the department, shift and group only).</summary>
		private static ShiftLogAnchor ProbeAnchor(ShiftLogAnchor anchor, int shiftId) => new ShiftLogAnchor
		{
			Id = anchor.Id, DepartmentId = anchor.DepartmentId, Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = shiftId, GroupId = anchor.GroupId, TimeZoneId = anchor.TimeZoneId
		};

		/// <summary>The windows of <paramref name="crew"/> in the anchor's group between two local dates: the days of every shift bound to the label.
		/// Two bound shifts starting at the same instant make one window (the link is unique per anchor and start), with both rosters.</summary>
		private async Task<List<AnchorWindow>> CrewWindowsAsync(ShiftLogAnchor anchor, string crew, DateTimeZone zone, DateTime fromLocalDate, DateTime toLocalDate,
			List<CrewSummary> crews = null)
		{
			if (string.IsNullOrWhiteSpace(crew)) return new List<AnchorWindow>();
			crews ??= await CrewsNowAsync(anchor.DepartmentId);
			var windows = new List<AnchorWindow>();
			foreach (var shiftId in crews.Where(c => string.Equals(c.Crew, crew.Trim(), StringComparison.OrdinalIgnoreCase)).Select(c => c.ShiftId).Distinct())
				windows.AddRange(await ShiftWindowsAsync(ProbeAnchor(anchor, shiftId), zone, fromLocalDate, toLocalDate));
			return windows.GroupBy(w => w.Window.StartUtc).Select(g => g.Count() == 1 ? g.First() : new AnchorWindow
			{
				Window = g.OrderByDescending(w => w.Window.EndUtc).First().Window, ShiftName = g.First().ShiftName, ShiftId = g.First().ShiftId,
				Crew = g.SelectMany(w => w.Crew).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
			}).OrderBy(w => w.Window.StartUtc).ToList();
		}

		/// <summary>
		/// The window that follows <paramref name="link"/> in its group for a Crew anchor: the earliest window of any crew label after the log's start
		/// (within <see cref="NextCrewDays"/>), with the active Crew anchor of that label in the same group (null when none is set up). An overlap at
		/// handover is fine: a window starting before this one ends still follows it.
		/// </summary>
		private async Task<(AnchorWindow Window, string AnchorId)> NextCrewWindowAsync(ShiftLogLink link, ShiftLogAnchor anchor, DateTimeZone zone)
		{
			var crews = await CrewsNowAsync(anchor.DepartmentId);
			if (crews.Count == 0) return (null, null);
			var localEnd = ShiftLogRules.ToLocal(link.WindowEndUtc, zone).Date;
			AnchorWindow best = null;
			string bestCrew = null;
			foreach (var label in crews.Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				var next = (await CrewWindowsAsync(anchor, label, zone, localEnd.AddDays(-1), localEnd.AddDays(NextCrewDays), crews))
					.Where(w => w.Window.StartUtc > link.WindowStartUtc)
					.OrderBy(w => w.Window.StartUtc).FirstOrDefault();
				if (next != null && (best == null || next.Window.StartUtc < best.Window.StartUtc)) { best = next; bestCrew = label; }
			}
			if (best == null) return (null, null);
			var anchors = (await _rows.ListAsync<ShiftLogAnchor>(anchor.DepartmentId, new { IsActive = true, Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = anchor.GroupId }, 0, MaxAnchors))
				?? new List<ShiftLogAnchor>();
			var successor = anchors.FirstOrDefault(a => a.DepartmentId == anchor.DepartmentId && string.Equals(a.Crew, bestCrew, StringComparison.OrdinalIgnoreCase));
			return (best, successor?.Id);
		}

		public async Task<List<string>> GetCrewLabelsAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			return (await CrewsNowAsync(ctx.DepartmentId)).Select(c => c.Crew).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>Validates a Crew anchor's label and group (see <see cref="SaveAnchorAsync"/>): the label's bound spelling.</summary>
		private async Task<string> CrewAnchorLabelAsync(int departmentId, string crew, int groupId)
		{
			var crews = await CrewsNowAsync(departmentId);
			if (crews.Count == 0) throw Fail(400, "AnchorKindNotSupported");
			var label = CrewLabel(crews, crew) ?? throw Fail(400, "CrewNotFound");
			// The group must be on at least one of the crew's shifts (a shift with no groups takes any group): its roster there is the crew.
			var onShift = false;
			foreach (var shiftId in crews.Where(c => c.Crew == label).Select(c => c.ShiftId).Distinct())
			{
				var shift = await _shifts.GetShiftByIdAsync(shiftId);
				if (shift == null || shift.DepartmentId != departmentId) continue;
				if (shift.Groups == null || shift.Groups.Count == 0 || shift.Groups.Any(g => g != null && g.DepartmentGroupId == groupId)) { onShift = true; break; }
			}
			if (!onShift) throw Fail(400, "GroupNotOnShift");
			return label;
		}
	}
}
