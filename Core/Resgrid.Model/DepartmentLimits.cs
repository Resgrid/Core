using ProtoBuf;

namespace Resgrid.Model
{
	[ProtoContract]
	public class DepartmentLimits
	{
		[ProtoMember(1)]
		public int PersonnelLimit { get; set; }

		[ProtoMember(2)]
		public int UnitsLimit { get; set; }

		[ProtoMember(3)]
		public int EntityTotal { get; set; }

		[ProtoMember(4)]
		public int PersonnelCount { get; set; }

		[ProtoMember(5)]
		public int UnitsCount { get; set; }

		[ProtoMember(6)]
		public bool IsEntityPlan { get; set; }

		/// <summary>
		/// Billing did not answer, so the limits are a stand-in: good for refusing an add, never for cutting a list of members or units
		/// short. Not serialized, because limits like these must never be cached.
		/// </summary>
		public bool IsUnknown { get; set; }

		/// <summary>True when the department has more members or units than its plan allows, so lists held to the limits are cut short.</summary>
		public bool IsOverLimit() => !IsUnknown && (PersonnelCount > PersonnelLimit || UnitsCount > UnitsLimit);

		public int GetCurrentEntityTotal()
		{
			return PersonnelCount + UnitsCount;
		}
	}
}
