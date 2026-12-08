using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;
using Resgrid.WebCore.Areas.User.Models.Protocols;
using File = System.IO.File;
using Match = System.Text.RegularExpressions.Match;
using MvcControllers = Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// ADP pages rendered in plain text by a grant-carrying post (the *Revealed actions, the module Reopen posts) take the values back when the
	/// grant expires: the reveal module runs the page's conceal hook for a server-revealed page even though it never revealed anything itself
	/// (PR #599 found TimePay's pay data left on screen). Every view that hands the module a server grant's expiry says whether the page was
	/// rendered revealed, each such page names its withheld GET, and the protocol step-through page now carries the grant's expiry at all.
	/// The hooks hand that content to the module's concealServerContent: the plain text leaves the DOM, but unsaved input is held in memory
	/// for the next grant instead of being thrown away with the page (PR #599 round 2: the module's contract that typed work survives expiry).
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public sealed class AdpServerRevealedConcealTests
	{
		private const int Dept = 52;
		private const string Member = "reviewer-1";
		private const int CallId = 9100;
		private const int CallProtocolId = 77;

		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		private static string View(string relative) => File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/" + relative));

		/// <summary>Each <c>AdpRevealView { ... }</c> object initializer in a view, braces balanced.</summary>
		private static IEnumerable<string> RevealInitializers(string source)
		{
			foreach (Match match in Regex.Matches(source, @"AdpRevealView\s*\{"))
			{
				var start = match.Index + match.Length - 1;
				var depth = 0;
				for (var i = start; i < source.Length; i++)
				{
					if (source[i] == '{') depth++;
					else if (source[i] == '}' && --depth == 0)
					{
						yield return source.Substring(start, i - start + 1);
						break;
					}
				}
			}
		}

		[Test]
		public void Every_view_that_hands_the_module_a_server_grant_says_whether_it_rendered_revealed()
		{
			var root = RepositoryFile("Web/Resgrid.Web/Areas/User/Views");
			var serverGrantPages = new List<string>();
			var missing = new List<string>();
			foreach (var file in Directory.GetFiles(root, "*.cshtml", SearchOption.AllDirectories))
			{
				foreach (var initializer in RevealInitializers(File.ReadAllText(file)))
				{
					if (!initializer.Contains("GrantExpiresOnUtc"))
						continue;
					var page = Path.GetRelativePath(root, file).Replace('\\', '/');
					serverGrantPages.Add(page);
					if (!initializer.Contains("ServerRevealed"))
						missing.Add(page);
				}
			}

			serverGrantPages.Count.Should().BeGreaterThanOrEqualTo(15, "the Records, incident, case review, step-through, TimePay, Checklists, Inventory, RecordsInventory, Tasks and Work Orders pages all carry a server grant");
			missing.Should().BeEmpty("a page rendered revealed by a grant-carrying post must opt in to the conceal hook, or its plain text outlives the grant");
		}

		/// <summary>The page (or the script it loads) that defines the conceal hook, and what the hook must contain: its withheld GET.</summary>
		private static readonly object[] ConcealHooks =
		{
			new object[] { "Records/Edit.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.getElementById('record-edit-form')", "Url.Action(\"Edit\", \"Records\"", "Url.Action(\"New\", \"Records\"", "ServerRevealed = holdsGrant" } },
			new object[] { "Records/EditDefinition.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.getElementById('record-edit-form')", "Url.Action(\"Edit\", \"Records\"", "Url.Action(\"New\", \"Records\"", "ServerRevealed = holdsGrant" } },
			new object[] { "IncidentReports/Edit.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.getElementById('incident-edit-form')", "Url.Action(\"Edit\", \"IncidentReports\"", "ServerRevealed = holdsGrant" } },
			new object[] { "DispatchCaseReviews/Review.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.querySelector('.wrapper-content')", "Url.Action(\"Review\", \"DispatchCaseReviews\"", "ServerRevealed = Model.ProtectedGrant != null" } },
			new object[] { "ProtocolTools/Steps.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.querySelector('.wrapper-content')", "Url.Action(\"Steps\", \"ProtocolTools\"", "ServerRevealed = serverRevealed", "GrantExpiresOnUtc = serverRevealed ? Model.ProtectedGrantExpiresOnUtc : null" } },
			new object[] { "RecordsInventory/Edit.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.getElementById('record-inventory-protected')", "Url.Action(\"Edit\", \"RecordsInventory\"", "ServerRevealed = !string.IsNullOrWhiteSpace(Model.ProtectedGrant)" } },
			new object[] { "Checklists/_ProtectionScripts.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.querySelector('.wrapper-content')", "Url.Action(\"Index\", \"Checklists\")", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "TimePay/Member.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.querySelector('.wrapper-content')", "Url.Action(\"Member\", \"TimePay\"", "ServerRevealed = Model.ProtectedGrant != null" } },
			new object[] { "TimePay/_TimecardScripts.cshtml", new[] { "window.resgridAdpPageConcealed", "concealServerContent({ hold: document.querySelector('.wrapper-content')", "Url.Action(\"Timecard\", \"TimePay\"", "ServerRevealed = Model.ProtectedGrant != null" } },
			new object[] { "Tasks/_Scripts.cshtml", new[] { "tasks.js", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "WorkOrders/_Scripts.cshtml", new[] { "work-orders.js", "index = Url.Action(\"Index\")", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "Inventory/Workspace.cshtml", new[] { "inventory-modern.js", "index = Url.Action(\"Index\", new { tab = Model.Tab, page = Model.Page, id = Model.Id", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "Inventory/Operations.cshtml", new[] { "inventory-modern.js", "itemId = Model.ItemId, locationId = Model.LocationId, kind = (int)Model.ReportKind", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "Inventory/Purchasing.cshtml", new[] { "inventory-modern.js", "locationId = Model.LocationId", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } },
			new object[] { "Inventory/Import.cshtml", new[] { "inventory-modern.js", "index = Url.Action(\"Import\")", "ServerRevealed = !string.IsNullOrWhiteSpace((string)ViewBag.ProtectedGrant)" } }
		};

		[TestCaseSource(nameof(ConcealHooks))]
		public void A_server_revealed_page_names_its_withheld_GET_for_the_conceal_hook(string view, string[] fragments)
		{
			var source = View(view);

			foreach (var fragment in fragments)
				source.Should().Contain(fragment, "{0} must take its plain text back when the grant expires", view);

			// The page itself is never torn down by the hook: emptying or removing the content, or navigating straight away, throws away
			// what the person typed. The module decides (navigate only when nothing is unsaved).
			if (view.EndsWith(".cshtml", StringComparison.Ordinal) && !view.StartsWith("Tasks/", StringComparison.Ordinal) && !view.StartsWith("WorkOrders/", StringComparison.Ordinal)
				&& !view.StartsWith("Inventory/", StringComparison.Ordinal))
			{
				var start = source.IndexOf("window.resgridAdpPageConcealed = function () {", StringComparison.Ordinal);
				var hook = source.Substring(start, source.IndexOf("};", start, StringComparison.Ordinal) - start);
				hook.Should().Contain("concealServerContent", "{0}'s hook must hand its content to the module", view);
				hook.Should().NotContain("form.remove()").And.NotContain("replaceChildren()").And.NotContain("window.location.replace(", "{0} must not discard unsaved input", view);
			}
		}

		[Test]
		public void The_module_scripts_behind_the_shared_partials_define_the_hook_they_rely_on()
		{
			var inventory = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/inventory/inventory-modern.js"));
			inventory.Should().Contain("window.resgridAdpPageConcealed = () => { window.resgridAdpReveal.concealServerContent({ hold: document.querySelector('.wrapper-content'), withheldUrl: settings.index }); };");

			// A work-order save in flight keeps the page (and its RequestId) and still opens its result, withheld.
			var workOrders = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/workorders/work-orders.js"));
			workOrders.Should().Contain("window.resgridAdpPageConcealed = function () {")
				.And.Contain("concealServerContent({ hold: '.work-order-protected', withheldUrl: config.index, isDirty: function () { return inFlight > 0; } })")
				.And.NotContain("replaceChildren()");

			// tasks.js installs the hook only on a page that names its withheld GET: the task, its editor and a recurrence show protected text.
			var tasks = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/tasks/tasks.js"));
			tasks.Should().Contain("document.querySelector('[data-task-conceal]')").And.Contain("concealServerContent({ hold: page, withheldUrl: path })");
			View("Tasks/Detail.cshtml").Should().Contain("data-task-conceal=\"@Url.Action(\"View\", \"Tasks\"");
			View("Tasks/Edit.cshtml").Should().Contain("data-task-conceal=");
			View("Tasks/EditRecurrence.cshtml").Should().Contain("data-task-conceal=\"@Url.Action(\"EditRecurrence\", \"Tasks\", new { area = \"User\", id = input.Id })\"");
		}

		[Test]
		public void The_call_protocols_tab_goes_back_to_withheld_without_the_grant_when_the_call_is_concealed()
		{
			var source = View("Dispatch/ViewCall.cshtml");
			var start = source.IndexOf("window.resgridAdpPageConcealed = function () {", StringComparison.Ordinal);
			start.Should().BeGreaterThan(0, "CallProtocolsRevealed swaps plain text into the tab; conceal must take it out");
			var hook = source.Substring(start, source.IndexOf("};", start, StringComparison.Ordinal) - start);

			hook.Should().Contain("$('#tab-8').empty();").And.Contain("CallProtocolsRevealed");
			hook.Should().NotContain("applyGrantHeader", "the withheld tab is fetched without the grant, so the answers come back REDACTED");

			// A failed reload says so with a retry instead of leaving the tab blank, and a late answer never overwrites a newer reveal.
			hook.Should().Contain(".fail(function () {").And.Contain("localizer[\"ProtocolsWithheldReloadFailed\"]").And.Contain("localizer[\"ProtocolsReloadRetry\"]");
			hook.Should().Contain("var request = ++protocolsRequest;").And.Contain("if (request !== protocolsRequest) return;");
			var revealedStart = source.IndexOf("window.resgridAdpPageRevealed = function () {", StringComparison.Ordinal);
			source.Substring(revealedStart, start - revealedStart).Should().Contain("var request = ++protocolsRequest;").And.Contain("if (request !== protocolsRequest) return;");

			// PR #600: the conceal retry would start a newer withheld request and drop the reveal's answer, so it is off while a reveal is in
			// flight and comes back only if that reveal fails.
			var revealed = source.Substring(revealedStart, start - revealedStart);
			revealed.Should().Contain("$('#tab-8 .adp-protocols-retry').prop('disabled', true);")
				.And.Contain("$('#tab-8 .adp-protocols-retry').prop('disabled', false);");
			revealed.IndexOf("prop('disabled', true)", StringComparison.Ordinal).Should().BeLessThan(revealed.IndexOf("$.ajax(", StringComparison.Ordinal),
				"the retry is disabled before the reveal request starts");
			hook.Should().Contain("btn btn-default btn-xs adp-protocols-retry");
		}

		[Test]
		public void The_records_inventory_reveal_keeps_a_held_draft_instead_of_reopening_the_record()
		{
			// PR #600: a re-verify through the banner's reveal button restores the held section and then runs the revealed hook. Reopening
			// the record there would reload it and drop what was typed, so a held draft stays on the page with the new grant.
			var source = View("RecordsInventory/Edit.cshtml");
			var revealedStart = source.IndexOf("window.resgridAdpPageRevealed = function () {", StringComparison.Ordinal);
			var concealedStart = source.IndexOf("window.resgridAdpPageConcealed = function () {", StringComparison.Ordinal);
			revealedStart.Should().BeGreaterThan(0);
			concealedStart.Should().BeGreaterThan(revealedStart);

			var revealed = source.Substring(revealedStart, concealedStart - revealedStart);
			revealed.IndexOf("if (heldDraft) {", StringComparison.Ordinal).Should().BeGreaterThan(0)
				.And.BeLessThan(revealed.IndexOf("submitWithGrant(document.getElementById('record-inventory-reopen'))", StringComparison.Ordinal));
			source.Substring(concealedStart).Should().Contain("heldDraft = resgridAdpReveal.concealServerContent({ hold: document.getElementById('record-inventory-protected')");
		}

		[Test]
		public void The_module_offers_the_held_draft_with_localized_text()
		{
			var partial = View("Shared/_AdpRevealScripts.cshtml");
			partial.Should().Contain("held: @Html.ScriptJson(commonLocalizer[\"AdpHeldDraft\"].Value)").And.Contain("discard: @Html.ScriptJson(commonLocalizer[\"AdpLeaveWithoutSaving\"].Value)");

			var module = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/dataprotection/resgrid.adp.reveal.js"));
			module.Should().Contain("concealServerContent: concealServerContent").And.Contain("restoreHeld();").And.Contain("'adp:draft-saved'");

			foreach (var language in new[] { "en", "ar", "de", "el", "es", "fr", "it", "pl", "sv", "uk" })
			{
				var common = File.ReadAllText(RepositoryFile("Core/Resgrid.Localization/Common." + language + ".resx"));
				common.Should().Contain("<data name=\"AdpHeldDraft\"").And.Contain("<data name=\"AdpLeaveWithoutSaving\"");
				var call = File.ReadAllText(RepositoryFile("Core/Resgrid.Localization/Areas/User/Dispatch/Call." + language + ".resx"));
				call.Should().Contain("<data name=\"ProtocolsWithheldReloadFailed\"").And.Contain("<data name=\"ProtocolsReloadRetry\"");
			}
		}

		// ---------------------------------------------------------------- the reveal module itself (node)

		/// <summary>
		/// Runs resgrid.adp.reveal.js in node against a chainable jQuery stub. Each case initialises the module with a server grant expiring in ten
		/// minutes, then fires the expiry timer or the conceal button, and prints how many times the page's conceal hook ran.
		/// </summary>
		private const string RevealHarness = @"
const fs = require('fs'); const vm = require('vm');
const src = fs.readFileSync(process.argv[1], 'utf8');
const cases = JSON.parse(process.argv[2]);
const out = cases.map(function (c) {
  let concealed = 0; const timers = []; const handlers = {};
  function chain(sel) {
    const o = { length: 0 };
    ['hide','show','text','css','append','val','prop','modal','toggle','find','first','removeData','data','is','attr','filter','each'].forEach(function (m) { o[m] = function () { return o; }; });
    o.on = function (evt, fn) { handlers[sel + ' ' + evt] = fn; return o; };
    return o;
  }
  const $ = function (sel) { return chain(typeof sel === 'string' ? sel : 'window'); };
  $.each = function (list, fn) { (list || []).forEach(function (v, i) { fn(i, v); }); };
  const form = { addEventListener: function () {}, querySelector: function () { return null; }, appendChild: function () {}, dispatchEvent: function () {} };
  const window = {
    setTimeout: function (fn) { timers.push(fn); return timers.length; }, clearTimeout: function () {},
    setInterval: function () { return 0; }, clearInterval: function () {}, addEventListener: function () {},
    document: { querySelector: function () { return form; } }
  };
  vm.runInNewContext(src, { window: window, jQuery: $ });
  window.resgridAdpReveal.init({
    serverRevealed: c.serverRevealed, grantExpiresOnUtc: new Date(Date.now() + 600000).toISOString(),
    bindForms: c.forms ? ['#bound-form'] : [], onConcealed: function () { concealed++; }
  });
  if (c.trigger === 'expiry') timers[0]();
  else handlers['#adpConcealButton click']();
  return concealed;
});
process.stdout.write(JSON.stringify(out));";

		[Test]
		public void The_reveal_module_runs_the_conceal_hook_for_a_server_revealed_page_at_expiry_and_on_conceal()
		{
			var path = RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/dataprotection/resgrid.adp.reveal.js");
			var cases = new[]
			{
				new { serverRevealed = true, forms = false, trigger = "expiry" },
				new { serverRevealed = true, forms = true, trigger = "expiry" },
				new { serverRevealed = true, forms = false, trigger = "conceal" },
				new { serverRevealed = false, forms = false, trigger = "expiry" },
				new { serverRevealed = false, forms = true, trigger = "conceal" }
			};
			string output;
			try
			{
				var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
				start.ArgumentList.Add("-e");
				start.ArgumentList.Add(RevealHarness);
				start.ArgumentList.Add(path);
				start.ArgumentList.Add(Newtonsoft.Json.JsonConvert.SerializeObject(cases));
				using var process = Process.Start(start);
				output = process!.StandardOutput.ReadToEnd();
				var error = process.StandardError.ReadToEnd();
				process.WaitForExit(30000).Should().BeTrue();
				process.ExitCode.Should().Be(0, error);
			}
			catch (System.ComponentModel.Win32Exception)
			{
				Assert.Ignore("node is not available on PATH.");
				return;
			}

			// A server-revealed page conceals at expiry (bound forms or not) and on the conceal button; a page that revealed nothing itself and
			// was not rendered revealed has nothing in plain text, so the hook stays quiet as before.
			Newtonsoft.Json.JsonConvert.DeserializeObject<int[]>(output).Should().Equal(1, 1, 1, 0, 0);
		}

		// ---------------------------------------------------------------- StepsRevealed carries the grant's expiry

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private static MvcControllers.ProtocolToolsController StepsController(Dictionary<string, StringValues> form)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "test"))
			};
			if (form != null)
			{
				http.Request.Method = "POST";
				http.Request.ContentType = "application/x-www-form-urlencoded";
				http.Request.Form = new FormCollection(form);
			}
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(a => a.CanUserViewCallAsync(Member, CallId)).ReturnsAsync(true);
			authorization.Setup(a => a.CanUserEditCallAsync(Member, CallId)).ReturnsAsync(true);
			var calls = new Mock<ICallsService>();
			calls.Setup(c => c.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = CallId, DepartmentId = Dept, Name = "Structure fire" });
			var steps = new Mock<IProtocolStepThroughService>();
			steps.Setup(s => s.GetCallChecklistAsync(Dept, CallId, CallProtocolId)).ReturnsAsync(new ProtocolCallChecklist
			{
				Row = new CallProtocol { CallProtocolId = CallProtocolId, CallId = CallId }, Protocol = new DispatchProtocol { Name = "Mayday" }
			});
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonName>());

			return new MvcControllers.ProtocolToolsController(Mock.Of<IProtocolsService>(), Mock.Of<IProtocolAccessService>(), Mock.Of<IProtocolLibraryService>(), steps.Object,
				Mock.Of<IProtocolBookService>(), Mock.Of<IProtocolTranslationService>(), Mock.Of<IDocumentSealingService>(), Mock.Of<IAiKnowledgeService>(), calls.Object,
				authorization.Object, departments.Object, Mock.Of<IStringLocalizer<Resgrid.Localization.Areas.User.Protocols.Protocols>>(),
				Mock.Of<IStringLocalizer<Resgrid.Localization.Areas.User.Signatures.Signatures>>())
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		private static ProtocolStepRunModel StepsModel(IActionResult result)
		{
			var view = result.Should().BeOfType<ViewResult>().Subject;
			(view.ViewName ?? "Steps").Should().Be("Steps");
			return view.Model.Should().BeOfType<ProtocolStepRunModel>().Subject;
		}

		[Test]
		public async Task The_step_through_page_revealed_by_the_grant_carries_its_expiry_and_the_plain_GET_does_not()
		{
			var revealed = StepsModel(await StepsController(new Dictionary<string, StringValues>
			{
				[HttpProtectedGrantContext.FormFieldName] = "steps-grant", [HttpProtectedGrantContext.ExpiresOnFormFieldName] = "2030-01-01T00:00:00Z"
			}).StepsRevealed(CallId, CallProtocolId));
			revealed.Revealed.Should().BeTrue("the notes resolved under the posted grant are plain text until it expires");
			revealed.ProtectedGrantExpiresOnUtc.Should().Be(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));

			var withoutGrant = StepsModel(await StepsController(new Dictionary<string, StringValues>()).StepsRevealed(CallId, CallProtocolId));
			withoutGrant.Revealed.Should().BeFalse("a reveal post without the grant renders the notes withheld");
			withoutGrant.ProtectedGrantExpiresOnUtc.Should().BeNull();

			var plain = StepsModel(await StepsController(null).Steps(CallId, CallProtocolId));
			plain.Revealed.Should().BeFalse();
			plain.ProtectedGrantExpiresOnUtc.Should().BeNull();
		}
	}
}
