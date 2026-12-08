using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model.ShiftWorkspace
{
	/// <summary>What a <see cref="ShiftTemplate"/> holds. Persisted; never renumber.</summary>
	public enum ShiftTemplateKinds
	{
		/// <summary>One day's roster: who sits where (member, group, role, position ids) for one shift (VS10 "apply template").</summary>
		DayRoster = 1,

		/// <summary>A shift definition: times, groups and their role needs and positions, to start a new shift from (shift editor).</summary>
		ShiftDefinition = 2
	}

	/// <summary>
	/// A saved day roster or shift definition (M0455, shifts plan SM2, VS10). The payload is ids only, as JSON
	/// (<see cref="PayloadJson"/>); applying it re-checks every id against the department, the member's current state and the labor rules,
	/// so a template never puts a removed member or a deleted group back. Soft-deleted.
	/// </summary>
	public class ShiftTemplate : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftTemplateId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>A <see cref="ShiftTemplateKinds"/> value.</summary>
		public int Kind { get; set; }

		public string Name { get; set; }

		/// <summary>The shift a day roster template was saved from (applies to it by default); null for a shift definition.</summary>
		public int? ShiftId { get; set; }

		/// <summary>A group-scoped template (a group admin's own); null = whole shift.</summary>
		public int? DepartmentGroupId { get; set; }

		public string PayloadJson { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime CreatedOnUtc { get; set; }

		public string UpdatedByUserId { get; set; }

		public DateTime UpdatedOnUtc { get; set; }

		public bool IsDeleted { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftTemplateId; }
			set { ShiftTemplateId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftTemplates";

		[NotMapped]
		public string IdName => "ShiftTemplateId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>Views of a live roster link or station display on one department-local day (M0455). Counts only.</summary>
	public class RosterShareView : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int RosterShareViewId { get; set; }

		public int RosterShareTokenId { get; set; }

		public int DepartmentId { get; set; }

		public DateTime Day { get; set; }

		public int Views { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return RosterShareViewId; }
			set { RosterShareViewId = (int)value; }
		}

		[NotMapped]
		public string TableName => "RosterShareViews";

		[NotMapped]
		public string IdName => "RosterShareViewId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
