using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Resgrid.Model
{
	[Table("Notes")]
	public class Note : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int NoteId { get; set; }

		[Required]
		[ForeignKey("Department"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int DepartmentId { get; set; }

		public virtual Department Department { get; set; }

		public string UserId { get; set; }

		[Required]
		public string Title { get; set; }

		[Required]
		public string Body { get; set; }

		[Required]
		public bool IsAdminOnly { get; set; }

		public string Color { get; set; }

		public string Category { get; set; }

		public DateTime? ExpiresOn { get; set; }

		public DateTime? StartsOn { get; set; }

		public DateTime AddedOn { get; set; }

		/// <summary>
		/// Whether a member of the note's department may delete it: administrators any note, everyone else the notes they wrote.
		/// An admin-only note is left out of a member's lists, so whoever wrote it cannot delete it either once they are no
		/// longer an administrator.
		/// </summary>
		public bool CanBeDeletedBy(string userId, bool isDepartmentAdmin)
		{
			return isDepartmentAdmin
				|| (!IsAdminOnly && !string.IsNullOrWhiteSpace(userId) && string.Equals(UserId, userId, StringComparison.OrdinalIgnoreCase));
		}

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return NoteId; }
			set { NoteId = (int)value; }
		}

		[NotMapped]
		public string TableName => "Notes";

		[NotMapped]
		public string IdName => "NoteId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Department" };
	}
}
