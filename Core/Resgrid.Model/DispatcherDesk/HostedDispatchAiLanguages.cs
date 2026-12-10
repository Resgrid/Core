using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Resgrid.Model;

/// <summary>End-to-end qualified candidates for the hosted Nova-3, Azure Translator and Azure Speech pilot.</summary>
public static class HostedDispatchAiLanguages
{
	public const string RecognitionModel = "nova-3";

	public static bool Allows(string language) => language is "en" or "es";

	public static bool AllowsTranslation(string from, string to) => Allows(from) && Allows(to) && from != to;

	/// <summary>The same bounded keyterm set is validated at publication and before a Nova-3 request.</summary>
	public static bool AllowsKeyterms(IReadOnlyList<string> terms)
	{
		if (terms == null)
			return true;
		if (terms.Count > 50)
			return false;
		var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var bytes = 0;
		foreach (var term in terms)
		{
			if (string.IsNullOrWhiteSpace(term) || term.Length > 80 || term.AsSpan().Trim().Length != term.Length ||
				term.Any(char.IsControl) || !distinct.Add(term))
				return false;

			bytes += Encoding.UTF8.GetByteCount(term);
		}
		return bytes <= 400;
	}
}
