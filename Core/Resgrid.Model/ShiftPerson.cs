using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;
using Resgrid.Model.Identity;

namespace Resgrid.Model
{
	[Table("ShiftPersons")]
	public class ShiftPerson : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftPersonId { get; set; }

		[Required]
		[ForeignKey("Shift"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int ShiftId { get; set; }

		[JsonIgnore]
		public virtual Shift Shift { get; set; }

		[Required]
		[ForeignKey("User"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public string UserId { get; set; }

		[JsonIgnore]
		public virtual IdentityUser User { get; set; }

		[ForeignKey("Group"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int? GroupId { get; set; }

		[JsonIgnore]
		public virtual DepartmentGroup Group { get; set; }

		/// <summary>
		/// The first department-local day the row puts the member on the shift (inclusive); null = open (every day before). M0455, shifts plan
		/// SM2 VS9: "From this day on" ends one row and starts another instead of rewriting the past.
		/// </summary>
		public DateTime? EffectiveFrom { get; set; }

		/// <summary>The last department-local day the row applies (inclusive); null = open-ended.</summary>
		public DateTime? EffectiveTo { get; set; }

		/// <summary>
		/// The row puts its member on the shift's standing roster on <paramref name="localDay"/> (a department-local date; only the date part
		/// is used). Rows written before M0455 have no dates and apply every day.
		/// </summary>
		public bool IsEffectiveOn(DateTime localDay)
		{
			var day = localDay.Date;
			return (!EffectiveFrom.HasValue || EffectiveFrom.Value.Date <= day) && (!EffectiveTo.HasValue || EffectiveTo.Value.Date >= day);
		}

		/// <summary>The row applies on <paramref name="localDay"/> or on some later day (not ended before it).</summary>
		public bool IsEffectiveOnOrAfter(DateTime localDay) => !EffectiveTo.HasValue || EffectiveTo.Value.Date >= localDay.Date;

		[NotMapped]
		[JsonIgnore]public object IdValue
		{
			get { return ShiftPersonId; }
			set { ShiftPersonId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftPersons";

		[NotMapped]
		public string IdName => "ShiftPersonId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Shift", "User", "Group" };
	}
}
