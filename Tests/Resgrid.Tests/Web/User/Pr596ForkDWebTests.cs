using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Web.Areas.User.Models.Subscription;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review round 2 (fork D), web scripts and the add-on billing page: the task page's conceal hook follows only a same-origin path
	/// rebuilt from encoded segments (CodeQL "DOM text reinterpreted as HTML", tasks.js:40); croppic's field-name pattern no longer backtracks
	/// exponentially (CodeQL "inefficient regular expression", croppic.js:905) and accepts exactly the names it did; the add-on page offers a
	/// pack checkout only with the Billing API's schedule (R2-21) and posts the stored pack count as the change's expected count (R2-20).
	/// </summary>
	[TestFixture]
	public sealed class Pr596ForkDWebTests
	{
		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		/// <summary>Runs tasks.js in node with a stub page whose conceal attribute is each value; prints what the hook would navigate to.</summary>
		private const string ConcealHarness = @"
const fs = require('fs'); const vm = require('vm');
const src = fs.readFileSync(process.argv[1], 'utf8');
const values = JSON.parse(process.argv[2]);
const out = values.map(function (attr) {
  let replaced = null;
  // The reveal module's helper follows withheldUrl when nothing typed is held (PR #599 round 2); the stub records what it was given.
  const window = { location: { origin: 'https://resgrid.example', replace: function (p) { replaced = p; } },
    resgridAdpReveal: { concealServerContent: function (o) { replaced = o.withheldUrl; } } };
  const page = { getAttribute: function () { return attr; } };
  const document = { querySelectorAll: function () { return []; }, querySelector: function (s) { return s === '[data-task-conceal]' ? page : null; } };
  vm.runInNewContext(src, { window: window, document: document, URL: URL, encodeURIComponent: encodeURIComponent, decodeURIComponent: decodeURIComponent });
  if (window.resgridAdpPageConcealed) window.resgridAdpPageConcealed();
  return replaced;
});
process.stdout.write(JSON.stringify(out));";

		[Test]
		public void The_task_conceal_hook_follows_only_a_same_origin_path_rebuilt_from_encoded_segments()
		{
			var path = RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/tasks/tasks.js");
			var script = File.ReadAllText(path);
			script.Should().Contain("return parsed.pathname.split('/').map(encodeSegment).join('/');", "the followed value is built only from encoded segments");
			script.Should().Contain("return encodeURIComponent(decodeURIComponent(segment));");
			script.Should().NotContain("parsed.pathname + parsed.search + parsed.hash");

			var backslash = "/" + "\\" + "evil.example";
			var values = new[] { "/User/Tasks/View/5", "/User/Tasks/New", "/User/Tasks/Edit/12", "//evil.example/x", backslash, "javascript:alert(1)", "https://evil.example/", "/a%2Fb/c", "/x/%zz", "/User/Tasks/View/5?q=1#h", "/a b/<c>" };
			string output;
			try
			{
				var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
				start.ArgumentList.Add("-e");
				start.ArgumentList.Add(ConcealHarness);
				start.ArgumentList.Add(path);
				start.ArgumentList.Add(Newtonsoft.Json.JsonConvert.SerializeObject(values));
				using var process = Process.Start(start);
				output = process.StandardOutput.ReadToEnd();
				var error = process.StandardError.ReadToEnd();
				process.WaitForExit(30000).Should().BeTrue();
				process.ExitCode.Should().Be(0, error);
			}
			catch (System.ComponentModel.Win32Exception)
			{
				Assert.Ignore("node is not available on PATH; the static checks above still ran.");
				return;
			}

			var followed = Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(output);
			followed.Should().Equal(
				"/User/Tasks/View/5", "/User/Tasks/New", "/User/Tasks/Edit/12",
				null, null, null, null,
				"/a%2Fb/c", null,
				"/User/Tasks/View/5",
				"/a%20b/%3Cc%3E");
		}

		[Test]
		public void Croppic_field_name_pattern_has_no_overlapping_alternation_and_accepts_the_same_names()
		{
			var script = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/clib/croppic/js/croppic.js"));
			var literal = Regex.Match(script, @"""validate"": /(?<pattern>.+)/,").Groups["pattern"].Value;
			literal.Should().Be(@"^[a-zA-Z][a-zA-Z0-9_]*(?:\[[a-zA-Z0-9_]*\])*$");

			// The upstream pattern, kept here to prove the replacement is the same language.
			var upstream = new Regex(@"^[a-zA-Z][a-zA-Z0-9_]*(?:\[(?:\d*|[a-zA-Z0-9_]+)\])*$", RegexOptions.ECMAScript);
			var current = new Regex(literal, RegexOptions.ECMAScript, TimeSpan.FromSeconds(1));
			var alphabet = new[] { "a", "Z", "0", "_", "[", "]", "-", "x" };
			var names = new[] { "" }.AsEnumerable();
			for (var length = 0; length < 5; length++)
				names = names.Concat(names.SelectMany(n => alphabet.Select(c => n + c))).Distinct().ToList();
			foreach (var name in names.Concat(new[] { "user[name]", "a[0][x_y][]", "a[-1]", "0a", "a[0" }))
				current.IsMatch(name).Should().Be(upstream.IsMatch(name), name);

			// A long unmatched name answers at once.
			current.IsMatch("A[" + string.Concat(Enumerable.Repeat("0][", 5000)) + "!").Should().BeFalse();
		}

		[Test]
		public void The_addon_page_gates_its_checkout_on_the_pack_schedule_and_posts_the_stored_pack_count()
		{
			var view = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shared/_AddonBilling.cshtml"));

			view.Should().Contain("@if (Model.CanCheckout)").And.NotContain("@if (Model.CanBuy)");
			view.Should().Contain("else if (Model.CheckoutUnpriced || (Model.IsOwner && Model.Offered && !status.Active && !status.CheckoutAvailable && !Model.AwaitingActivation))",
				"an unpriced pack checkout says checkout is unavailable instead of showing nothing");
			view.Should().Contain("<input type=\"hidden\" name=\"expectedPacks\" value=\"@packs.Packs\" />");
			Regex.Matches(view, Regex.Escape("value=\"@packs.ProposedPacks\"")).Count.Should().Be(2, "both quantity fields start inside the range sold");
		}

		[Test]
		public void A_flat_addon_checkout_does_not_depend_on_a_pack_schedule()
		{
			var view = new AddonBillingView
			{
				Addon = AddonCatalog.Get(Resgrid.Model.PlanAddonTypes.EnhancedAi), IsOwner = true, CanViewBilling = true, Offered = true,
				Status = new AddonBillingStatusView { Provider = "Stripe", Currency = "USD", CheckoutAvailable = true }
			};

			view.CanBuy.Should().BeTrue();
			view.CanCheckout.Should().BeTrue();
			view.CheckoutUnpriced.Should().BeFalse();
		}
	}
}
