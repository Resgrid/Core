using System.Text.RegularExpressions;

namespace Resgrid.Web.Services.Middleware
{
	/// <summary>
	/// Routing reads <c>v4</c>, <c>v4.0</c> and <c>v04</c> as the same version, but the per-address rate rules (appsettings.json) match the
	/// literal <c>/api/v4/</c>. The other spellings are rewritten to it before the rules run, so none of them skips a limit.
	/// </summary>
	public static class ApiVersionPath
	{
		private static readonly Regex VersionFour = new Regex(@"\A/api/v0*4(?:\.0+)?(?=/|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

		public static string Normalize(string path) =>
			string.IsNullOrEmpty(path) ? path : VersionFour.Replace(path, "/api/v4");
	}
}
