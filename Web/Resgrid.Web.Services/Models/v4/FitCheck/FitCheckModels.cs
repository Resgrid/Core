using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.FitCheck
{
	/// <summary>
	/// A prospective customer's description from resgrid.com/fit-check.
	/// </summary>
	public class FitCheckInput
	{
		/// <summary>The organization and its needs in the visitor's own words (about a paragraph or more).</summary>
		public string Text { get; set; }

		/// <summary>Site language code (en, es, sv, de, fr, it, pl, uk, ar, el); the answer is written in it.</summary>
		public string Language { get; set; }

		/// <summary>Hosting region the visitor picked: northAmerica or europe; null to infer it.</summary>
		public string Region { get; set; }

		/// <summary>People who need a login, when the visitor entered it.</summary>
		public int? Personnel { get; set; }

		/// <summary>Vehicles, apparatus or teams, when the visitor entered it.</summary>
		public int? Units { get; set; }
	}

	/// <summary>
	/// Result of a fit check
	/// </summary>
	public class FitCheckResult : StandardApiResponseV4Base
	{
		/// <summary>
		/// Response Data
		/// </summary>
		public FitCheckResultData Data { get; set; }

		/// <summary>
		/// Default constructor
		/// </summary>
		public FitCheckResult()
		{
			Data = new FitCheckResultData();
		}
	}

	/// <summary>
	/// Which catalog capabilities meet the visitor's needs. Prices are not included: the site derives plan, add-on and support
	/// costs from the matched ids.
	/// </summary>
	public class FitCheckResultData
	{
		/// <summary>Overall fit in a few sentences.</summary>
		public string Summary { get; set; }

		/// <summary>Matched catalog capabilities, most important first.</summary>
		public List<FitCheckMatchData> Matches { get; set; } = new List<FitCheckMatchData>();

		/// <summary>Needs Resgrid does not or only partly covers.</summary>
		public List<FitCheckGapData> Gaps { get; set; } = new List<FitCheckGapData>();

		/// <summary>Questions worth answering with Resgrid before deciding.</summary>
		public List<string> FollowUps { get; set; } = new List<string>();

		/// <summary>People needing a login, when the description stated it.</summary>
		public int? Personnel { get; set; }

		/// <summary>Vehicles, apparatus or teams, when the description stated it.</summary>
		public int? Units { get; set; }

		/// <summary>northAmerica or europe, when the description made it clear.</summary>
		public string Region { get; set; }
	}

	/// <summary>
	/// A catalog capability that meets one of the visitor's needs. How it meets it is the site's own catalog text, not model output.
	/// </summary>
	public class FitCheckMatchData
	{
		/// <summary>Capability id from the site's catalog.</summary>
		public string Id { get; set; }

		/// <summary>The visitor's need this capability answers.</summary>
		public string Need { get; set; }
	}

	/// <summary>A need Resgrid does not or only partly covers.</summary>
	public class FitCheckGapData
	{
		/// <summary>The visitor's need.</summary>
		public string Need { get; set; }

		/// <summary>What Resgrid can and cannot do about it.</summary>
		public string Note { get; set; }
	}
}
