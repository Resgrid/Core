namespace Resgrid.Web.Services.Models.v4.Shifts
{
	public class SignupShiftDayResult : StandardApiResponseV4Base
	{
		public string Id { get; set; }

		/// <summary>The signup is waiting for supervisor approval</summary>
		public bool ApprovalPending { get; set; }

		/// <summary>Why the signup failed (snake_case code), empty on success</summary>
		public string ErrorCode { get; set; }

		/// <summary>Labor rules (Shifts SM4): send the signup again with LaborRuleReason to go ahead (error code requires_reason)</summary>
		public bool RequiresReason { get; set; }

		/// <summary>Labor rule findings of the signup: why it was refused, or Warn/Info findings of one that went ahead</summary>
		public System.Collections.Generic.List<Resgrid.Web.Services.Models.v4.LaborRules.LaborRuleFindingData> LaborRuleFindings { get; set; } =
			new System.Collections.Generic.List<Resgrid.Web.Services.Models.v4.LaborRules.LaborRuleFindingData>();
	}
}
