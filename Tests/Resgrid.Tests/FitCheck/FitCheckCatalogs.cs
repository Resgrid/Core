using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Resgrid.Ai.FitCheck;

namespace Resgrid.Tests.FitCheck
{
	/// <summary>
	/// The capability catalog resgrid.com publishes at /fit-check/catalog.json, captured from the Public repo's develop branch
	/// (Fixtures/public-catalog.json, 70 capabilities and 4 known gaps with the multilingual offer enabled), so the prompt budget is tested against
	/// the real shape without depending on that repo.
	/// </summary>
	public static class FitCheckCatalogs
	{
		public static string PublicJson() =>
			File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "FitCheck", "Fixtures", "public-catalog.json"));

		public static FitCheckCatalog Public() => FitCheckCatalog.Parse(PublicJson());

		/// <summary>
		/// The published catalog cut or grown to <paramref name="count"/> capabilities: extra entries repeat the real ones in order
		/// with a numbered id suffix, so the catalog keeps the site's mix of id, summary and availability lengths.
		/// </summary>
		public static FitCheckCatalog PublicShaped(int count)
		{
			var root = JsonNode.Parse(PublicJson())!;
			var source = root["capabilities"]!.AsArray().Select(n => n!.DeepClone()).ToList();
			var capabilities = new JsonArray();
			for (var i = 0; i < count; i++)
			{
				var item = source[i % source.Count].DeepClone();
				var round = i / source.Count;
				if (round > 0)
					item["id"] = item["id"]!.GetValue<string>() + "-" + (round + 1);
				capabilities.Add(item);
			}

			root["capabilities"] = capabilities;
			return FitCheckCatalog.Parse(root.ToJsonString());
		}
	}
}
