using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Repositories.DataRepository.Stores
{
	/// <summary>
	/// Identity's username and email rules, applied only when the username or email is new or changed. UserManager validates the
	/// whole user on every save, including the save that follows spending a recovery code, counting a failed code or turning
	/// two-factor on or off. An older account whose address is shared, missing or no longer well formed would fail all of those:
	/// a correct recovery code was spent and then reported as wrong, and turning two-factor off wiped the codes but left it on.
	/// </summary>
	public sealed class ResgridUserValidator : UserValidator<IdentityUser>
	{
		public ResgridUserValidator(IdentityErrorDescriber errors = null) : base(errors)
		{
		}

		public override async Task<IdentityResult> ValidateAsync(UserManager<IdentityUser> manager, IdentityUser user)
		{
			ArgumentNullException.ThrowIfNull(manager);
			ArgumentNullException.ThrowIfNull(user);

			var stored = await manager.FindByIdAsync(user.Id);
			if (stored != null && Same(stored.UserName, user.UserName) && Same(stored.Email, user.Email))
				return IdentityResult.Success;

			return await base.ValidateAsync(manager, user);
		}

		// The database compares both without case, so a change of case alone cannot collide with another account.
		private static bool Same(string stored, string current) => string.Equals(stored, current, StringComparison.OrdinalIgnoreCase);
	}
}
