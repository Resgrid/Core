using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM4 look-ahead coverage analyzer (shifts plan SM4, SF-11, VS17, VS18; free). Values stored as ints are append only.

	/// <summary>What a coverage shortfall is short of.</summary>
	public enum ShiftCoverageAlertKinds
	{
		/// <summary>A shift group's required personnel role count (ShiftGroupRole).</summary>
		GroupRole = 0,
		/// <summary>A required SM3 shift position's seats.</summary>
		Position = 1,
		/// <summary>A minimum complement seat (an SM3 position with no role).</summary>
		Complement = 2
	}

	/// <summary>
	/// One open (or resolved) shortfall the analyzer found on an upcoming shift day. One row per department and <see cref="Fingerprint"/>
	/// (day + kind + group + role/position): re-runs update the counts and <see cref="LastSeenOn"/>; a filled need sets
	/// <see cref="ResolvedOn"/>, and a later shortfall on the same need opens again (ResolvedOn cleared, NotifiedOn kept for the digest).
	/// </summary>
	[Table("ShiftCoverageAlerts")]
	public class ShiftCoverageAlert : IEntity
	{
		public const int MaxFingerprintLength = 128;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftCoverageAlertId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary>The shift day's department-local date.</summary>
		public DateTime Day { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary><see cref="ShiftCoverageAlertKinds"/>.</summary>
		public int Kind { get; set; }

		public int? DepartmentGroupId { get; set; }

		public int? RoleId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		/// <summary>"{ShiftDayId}:{Kind}:{GroupId|0}:{RoleId|0}:{PositionId|0}".</summary>
		public string Fingerprint { get; set; }

		public DateTime FirstSeenOn { get; set; }

		public DateTime LastSeenOn { get; set; }

		/// <summary>When schedulers were told (digest); null = not yet.</summary>
		public DateTime? NotifiedOn { get; set; }

		public DateTime? ResolvedOn { get; set; }

		[NotMapped]
		public int Shortfall => Math.Max(0, Required - Filled);

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftCoverageAlertId; }
			set { ShiftCoverageAlertId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftCoverageAlerts";

		[NotMapped]
		public string IdName => "ShiftCoverageAlertId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Shortfall" };
	}
}
