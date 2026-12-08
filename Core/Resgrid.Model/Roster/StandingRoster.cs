using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Model.Roster
{
	/// <summary>
	/// The effective-dated standing roster (M0455, shifts plan SM2 VS9). A shift's <see cref="Shift.Personnel"/> holds every
	/// <see cref="ShiftPerson"/> row, ended and future ones included; a reader picks the rows of the day it answers for
	/// (<see cref="On"/>) or of the department's today (<see cref="Current"/>). "From this day on" (<see cref="Plan"/>) ends a row the day
	/// before and starts another on the day, so days before it never change and running it twice changes nothing.
	/// </summary>
	public static class StandingRoster
	{
		/// <summary>The rows in effect on <paramref name="localDay"/> (department-local date).</summary>
		public static List<ShiftPerson> On(IEnumerable<ShiftPerson> rows, DateTime localDay) =>
			(rows ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId) && x.IsEffectiveOn(localDay)).ToList();

		/// <summary>The rows in effect on the department's today: "who is on this shift now" for lists, counts and audiences.</summary>
		public static List<ShiftPerson> Current(IEnumerable<ShiftPerson> rows, Department department, DateTime? utcNow = null) =>
			On(rows, LocalToday(department, utcNow));

		/// <summary>The rows in effect on <paramref name="localDay"/> or later (not ended before it): members who are or will be on the shift.</summary>
		public static List<ShiftPerson> OnOrAfter(IEnumerable<ShiftPerson> rows, DateTime localDay) =>
			(rows ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId) && x.IsEffectiveOnOrAfter(localDay)).ToList();

		/// <summary>The department's local date now (UTC date without a department).</summary>
		public static DateTime LocalToday(Department department, DateTime? utcNow = null)
		{
			var now = utcNow ?? DateTime.UtcNow;
			return department == null ? now.Date : now.TimeConverter(department).Date;
		}

		/// <summary>
		/// Plans "From this day on" changes to a shift's standing roster, applied in order over the shift's rows (<paramref name="rows"/>, every
		/// row of the shift). Pure: the caller writes <see cref="StandingRosterEdit.Inserts"/>, <see cref="StandingRosterEdit.Updates"/> and
		/// <see cref="StandingRosterEdit.Deletes"/>.
		/// <list type="bullet">
		/// <item>Add: the member is in the group from <paramref name="fromLocalDay"/>, open-ended. A row that already covers the day open-ended is a
		/// no-op; one that covers it with an end, or ends the day before, is extended; later rows of the same group are folded in; otherwise a
		/// row starting on the day is inserted.</item>
		/// <item>Remove: the member's rows in the group (<see cref="RosterChange.FromGroupId"/> null = every group) end the day before; a row that
		/// starts on the day or later is deleted. Nothing in effect on or after the day: a no-op.</item>
		/// <item>Move: Remove from <see cref="RosterChange.FromGroupId"/>, then Add to <see cref="RosterChange.ToGroupId"/>.</item>
		/// </list>
		/// </summary>
		public static StandingRosterEdit Plan(int shiftId, IEnumerable<ShiftPerson> rows, DateTime fromLocalDay, IEnumerable<RosterChange> changes)
		{
			var day = fromLocalDay.Date;
			var edit = new StandingRosterEdit { ShiftId = shiftId, FromLocalDay = day };
			var working = (rows ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).Select(Copy).ToList();

			foreach (var change in (changes ?? Enumerable.Empty<RosterChange>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)))
			{
				switch (change.Kind)
				{
					case RosterChangeKinds.Add:
						AddFrom(working, edit, shiftId, change.UserId, change.ToGroupId, day);
						break;
					case RosterChangeKinds.Remove:
						RemoveFrom(working, edit, change.UserId, change.FromGroupId, !change.FromGroupId.HasValue, day);
						break;
					case RosterChangeKinds.Move:
						if (change.FromGroupId == change.ToGroupId)
							break;
						RemoveFrom(working, edit, change.UserId, change.FromGroupId, !change.FromGroupId.HasValue, day);
						AddFrom(working, edit, shiftId, change.UserId, change.ToGroupId, day);
						break;
				}
			}

			return Finish(edit, rows, working);
		}

		/// <summary>
		/// Plans making the standing roster from <paramref name="fromLocalDay"/> equal to <paramref name="wanted"/> (member and group pairs;
		/// a null group is the groupless slot of a shift without groups): pairs in effect on the day that are not wanted end the day before,
		/// wanted pairs not in effect start on the day. Only pairs whose group passes <paramref name="inScope"/> (null = all) are removed. The
		/// classic Edit Shift save (from today) and a template applied "from this day on" in Replace mode use it.
		/// </summary>
		public static StandingRosterEdit PlanReplace(int shiftId, IEnumerable<ShiftPerson> rows, DateTime fromLocalDay,
			IEnumerable<StandingRosterMember> wanted, Func<int?, bool> inScope = null)
		{
			var day = fromLocalDay.Date;
			var edit = new StandingRosterEdit { ShiftId = shiftId, FromLocalDay = day };
			var working = (rows ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).Select(Copy).ToList();

			(string, int?) Key(string userId, int? groupId) => (userId?.ToUpperInvariant(), groupId);
			var wantedList = (wanted ?? Enumerable.Empty<StandingRosterMember>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
				.GroupBy(x => Key(x.UserId, x.GroupId)).Select(x => x.First()).ToList();
			var wantedKeys = new HashSet<(string, int?)>(wantedList.Select(x => Key(x.UserId, x.GroupId)));
			var current = working.Where(x => x.IsEffectiveOn(day)).ToList();
			var currentKeys = new HashSet<(string, int?)>(current.Select(x => Key(x.UserId, x.GroupId)));

			foreach (var row in current.Where(x => !wantedKeys.Contains(Key(x.UserId, x.GroupId)) && (inScope == null || inScope(x.GroupId)))
				         .GroupBy(x => Key(x.UserId, x.GroupId)).Select(x => x.First()).ToList())
				RemoveFrom(working, edit, row.UserId, row.GroupId, false, day);

			foreach (var member in wantedList.Where(x => !currentKeys.Contains(Key(x.UserId, x.GroupId))))
				AddFrom(working, edit, shiftId, member.UserId, member.GroupId, day);

			return Finish(edit, rows, working);
		}

		private static StandingRosterEdit Finish(StandingRosterEdit edit, IEnumerable<ShiftPerson> rows, List<ShiftPerson> working)
		{
			// An insert later folded away, or an update of a row later deleted, is not written; nor is an update that ends where it began
			// (removed and added back from the same day).
			var original = (rows ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null && x.ShiftPersonId > 0)
				.GroupBy(x => x.ShiftPersonId).ToDictionary(x => x.Key, x => x.First());
			edit.Updates.RemoveAll(x => edit.Deletes.Any(d => d.ShiftPersonId == x.ShiftPersonId) ||
				(original.TryGetValue(x.ShiftPersonId, out var before) && before.EffectiveFrom?.Date == x.EffectiveFrom && before.EffectiveTo?.Date == x.EffectiveTo));

			if (edit.IsEmpty)
			{
				edit.Added.Clear();
				edit.Removed.Clear();
			}

			edit.Result = working;
			return edit;
		}

		private static void AddFrom(List<ShiftPerson> working, StandingRosterEdit edit, int shiftId, string userId, int? groupId, DateTime day)
		{
			var rows = working.Where(x => SameUser(x.UserId, userId) && x.GroupId == groupId).ToList();

			var covering = rows.FirstOrDefault(x => x.IsEffectiveOn(day));
			if (covering != null && !covering.EffectiveTo.HasValue)
				return;

			// Later rows of the same group are folded into the open-ended one.
			foreach (var later in rows.Where(x => x != covering && x.EffectiveFrom.HasValue && x.EffectiveFrom.Value.Date > day).ToList())
				Drop(working, edit, later);

			var keep = covering ?? rows.FirstOrDefault(x => x.EffectiveTo.HasValue && x.EffectiveTo.Value.Date == day.AddDays(-1));
			if (keep != null)
			{
				keep.EffectiveTo = null;
				MarkUpdated(edit, keep);
			}
			else
			{
				var row = new ShiftPerson { ShiftId = shiftId, UserId = userId, GroupId = groupId, EffectiveFrom = day, EffectiveTo = null };
				working.Add(row);
				edit.Inserts.Add(row);
			}

			edit.Added.Add(new StandingRosterMember(userId, groupId));
		}

		private static void RemoveFrom(List<ShiftPerson> working, StandingRosterEdit edit, string userId, int? groupId, bool everyGroup, DateTime day)
		{
			var rows = working.Where(x => SameUser(x.UserId, userId) && (everyGroup || x.GroupId == groupId) && x.IsEffectiveOnOrAfter(day)).ToList();

			foreach (var row in rows)
			{
				if (row.EffectiveFrom.HasValue && row.EffectiveFrom.Value.Date >= day)
					Drop(working, edit, row);
				else
				{
					row.EffectiveTo = day.AddDays(-1);
					MarkUpdated(edit, row);
				}

				if (!edit.Removed.Any(x => SameUser(x.UserId, row.UserId) && x.GroupId == row.GroupId))
					edit.Removed.Add(new StandingRosterMember(row.UserId, row.GroupId));
			}
		}

		private static void Drop(List<ShiftPerson> working, StandingRosterEdit edit, ShiftPerson row)
		{
			working.Remove(row);

			if (row.ShiftPersonId > 0)
			{
				if (!edit.Deletes.Any(x => x.ShiftPersonId == row.ShiftPersonId))
					edit.Deletes.Add(row);
			}
			else
				edit.Inserts.Remove(row);
		}

		private static void MarkUpdated(StandingRosterEdit edit, ShiftPerson row)
		{
			if (row.ShiftPersonId > 0 && !edit.Updates.Contains(row))
				edit.Updates.Add(row);
		}

		private static ShiftPerson Copy(ShiftPerson x) => new ShiftPerson
		{
			ShiftPersonId = x.ShiftPersonId,
			ShiftId = x.ShiftId,
			UserId = x.UserId,
			GroupId = x.GroupId,
			EffectiveFrom = x.EffectiveFrom?.Date,
			EffectiveTo = x.EffectiveTo?.Date
		};

		private static bool SameUser(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>A member and group a standing roster change added or removed (for notices, F1 events and audiences).</summary>
	public sealed class StandingRosterMember
	{
		public StandingRosterMember() { }

		public StandingRosterMember(string userId, int? groupId)
		{
			UserId = userId;
			GroupId = groupId;
		}

		public string UserId { get; set; }

		public int? GroupId { get; set; }
	}

	/// <summary>What <see cref="StandingRoster.Plan"/> decided: rows to insert, rows whose dates change, rows to delete.</summary>
	public sealed class StandingRosterEdit
	{
		public int ShiftId { get; set; }

		public DateTime FromLocalDay { get; set; }

		public List<ShiftPerson> Inserts { get; } = new List<ShiftPerson>();

		public List<ShiftPerson> Updates { get; } = new List<ShiftPerson>();

		public List<ShiftPerson> Deletes { get; } = new List<ShiftPerson>();

		/// <summary>Member and group put on the roster from the day (in request order).</summary>
		public List<StandingRosterMember> Added { get; } = new List<StandingRosterMember>();

		/// <summary>Member and group taken off the roster from the day.</summary>
		public List<StandingRosterMember> Removed { get; } = new List<StandingRosterMember>();

		/// <summary>The shift's rows after the edit (every row, dated).</summary>
		public List<ShiftPerson> Result { get; set; } = new List<ShiftPerson>();

		public bool IsEmpty => Inserts.Count == 0 && Updates.Count == 0 && Deletes.Count == 0;
	}
}
