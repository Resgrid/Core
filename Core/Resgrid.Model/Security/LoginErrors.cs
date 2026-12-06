using System;

namespace Resgrid.Model.Security
{
	/// <summary>
	/// Why a password sign-in at the token endpoint was refused. Sent as the <c>login_error</c> parameter beside the
	/// standard <c>invalid_grant</c> error, so OAuth clients keep working and Resgrid apps can say what to do next. Only
	/// <see cref="InvalidCredentials"/> and <see cref="AccountLockedOut"/> are reported before the password is verified;
	/// every other reason needs the right password first, so it never tells a caller anything about an account it cannot
	/// already sign in to.
	/// </summary>
	public static class LoginErrors
	{
		public const string Parameter = "login_error";
		public const string LockoutMinutesParameter = "lockout_minutes_remaining";

		public const string InvalidCredentials = "invalid_credentials";
		public const string AccountLockedOut = "account_locked_out";
		public const string AccountDisabled = "account_disabled";
		public const string AccountNotActivated = "account_not_activated";
		public const string NoDepartment = "no_department";
		public const string SsoRequired = "sso_required";
		public const string MaximumSessions = "maximum_sessions";
		public const string DepartmentAccessDenied = "department_access_denied";

		public const string InvalidCredentialsDescription = "The username or password is invalid.";

		/// <summary>A lockout longer than this was set by hand (or is permanent), not by failed sign-ins, so waiting will not lift it.</summary>
		public static readonly TimeSpan TemporaryLockoutLimit = TimeSpan.FromDays(1);

		/// <summary>
		/// Whole minutes left on a temporary lockout, rounded up so it never reads zero while still locked; null when the
		/// lockout has no end or is longer than <see cref="TemporaryLockoutLimit"/>.
		/// </summary>
		public static int? LockoutMinutesRemaining(DateTimeOffset? lockoutEnd, DateTimeOffset now)
		{
			if (lockoutEnd == null)
				return null;

			var remaining = lockoutEnd.Value - now;
			if (remaining > TemporaryLockoutLimit)
				return null;

			return Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
		}

		/// <summary>Why this membership cannot sign in with a password, or null when it can. Asked only after the password is verified.</summary>
		public static string ForMembership(DepartmentMember membership)
		{
			if (membership == null || membership.IsDeleted)
				return NoDepartment;
			if (membership.IsImportDormant)
				return AccountNotActivated;
			if (membership.IsDisabled == true)
				return AccountDisabled;
			return null;
		}

		/// <summary>The error_description for a refusal; what older clients that only read the description show.</summary>
		public static string Describe(string loginError) => loginError switch
		{
			NoDepartment => "This account is not a member of an active department. Ask your department administrator to add you.",
			AccountNotActivated => "This account has not been activated yet. Use the invitation sent by your department, or ask your department administrator to send one.",
			AccountDisabled => "This account has been disabled by your department. Contact your department administrator.",
			SsoRequired => "Your department requires single sign-on. Sign in with SSO instead of a password.",
			MaximumSessions => "The department's maximum number of active sessions has been reached.",
			DepartmentAccessDenied => "The user is no longer allowed to sign in to this department.",
			_ => InvalidCredentialsDescription
		};

		public static string LockedOutDescription(int? minutesRemaining) => minutesRemaining switch
		{
			null => "This account is locked. Contact your department administrator to unlock it.",
			1 => "This account is temporarily locked after too many failed sign-in attempts. Try again in 1 minute, or reset your password.",
			_ => $"This account is temporarily locked after too many failed sign-in attempts. Try again in {minutesRemaining} minutes, or reset your password."
		};
	}
}
