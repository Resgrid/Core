using System.ComponentModel.DataAnnotations;
using Resgrid.Model;

namespace Resgrid.Web.Services.Models.v4.ContactVerification
{
	public class SendVerificationCodeInput
	{
		/// <summary>Which contact method to send a verification code to.</summary>
		[Required]
		public ContactVerificationType Type { get; set; }

		/// <summary>
		/// Not used, kept for released apps: the code is always sent from the department's own number.
		/// </summary>
		public string DepartmentNumber { get; set; }
	}

	public class SendVerificationCodeResult
	{
		public bool Successful { get; set; }
		public string ErrorCode { get; set; }
		public string ErrorMessage { get; set; }
	}

	public class ConfirmVerificationCodeInput
	{
		/// <summary>Which contact method is being confirmed.</summary>
		[Required]
		public ContactVerificationType Type { get; set; }

		/// <summary>The numeric code the user received.</summary>
		[Required]
		public string Code { get; set; }
	}

	public class ConfirmVerificationCodeResult
	{
		public bool Successful { get; set; }
		public string ErrorMessage { get; set; }
	}
}

