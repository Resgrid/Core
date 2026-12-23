using Resgrid.WebCore.Models;
using Resgrid.Framework;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Resgrid.Web.Models.AccountViewModels
{
	public class RegisterViewModel: GoogleReCaptchaModelBase
	{
		public string CaptchaId { get; set; }
		public string UserEnteredCaptchaCode { get; set; }

		public string SiteKey { get; set; }

		[Required]
		[StringLength(50)]
		[Display(Name = "FirstName")]
		public string FirstName { get; set; }

		[Required]
		[StringLength(50)]
		[Display(Name = "LastName")]
		public string LastName { get; set; }

		[Required]
		[Display(Name = "Username")]
		public string Username { get; set; }
		
		[Required]
		[Display(Name = "Department Name")]
		public string DepartmentName { get; set; }

		[Required]
		[Display(Name = "Department Type")]
		public string DepartmentType { get; set; }

		[Required]
		[EmailAddress]
		[Display(Name = "Email")]
		public string Email { get; set; }

		[Required]
		[StringLength(100, ErrorMessage = "The password must be at least 8 characters long", MinimumLength = 8)]
		[PasswordComplexity(
			MinLength = 8,
			RequireUppercase = true,
			RequireLowercase = true,
			RequireDigit = true,
			RequireSpecialChar = false)]
		[DataType(DataType.Password)]
		[Display(Name = "Password")]
		public string Password { get; set; }

		[DataType(DataType.Password)]
		[Display(Name = "Confirm password")]
		[Compare("Password", ErrorMessage = "The password and confirmation password do not match.")]
		public string ConfirmPassword { get; set; }

		[Display(Name = "Discount Code")]
		public string DiscountCode { get; set; }

		/// <summary>Partner/account code: issued to external partners and Resgrid account executives. Stored as Department.AffiliateCode.</summary>
		[Display(Name = "Partner/Account Code")]
		public string AffiliateCode { get; set; }
	}
}
