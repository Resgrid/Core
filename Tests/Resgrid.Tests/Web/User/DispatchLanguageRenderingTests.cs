using System;
using System.Collections.Generic;
using System.IO;
using File = System.IO.File;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Departments;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Renders the private dispatch number, language and intake pages through the production views (no layout).</summary>
	[Area("User")]
	[DepartmentLocalTime]
	public class DispatchLanguageRenderingController : Controller
	{
		private static readonly DateTimeOffset At = new(2026, 12, 20, 14, 30, 0, TimeSpan.Zero);
		private static readonly PrivateDispatchSiteRoute Site = new() { Digit = 1, Name = "North yard" };
		private static readonly HostedVoiceProfile Profile = new(12, "n1", "en", "en",
			new("Processing notice wording.", "https://audio.example/processing.wav"), new("Recording notice wording.", "https://audio.example/recording.wav"),
			[
				new("location", "Location", "https://audio.example/location.wav", Settings: new("location", default, 10, 1, true, true, false, [new(HostedVoiceOutcomes.Unknown, null, "dispatcher")])),
				new("matter", "What happened", "https://audio.example/matter.wav", Choices: [new("1", "Fire", "finish", "fire"), new("2", "Medical", "finish", "medical")])
			], ["Level fifteen"])
		{
			Id = "p1",
			Routing = new(null, new("UTC", [DayOfWeek.Monday], new TimeOnly(8, 0), new TimeOnly(17, 0), null, null), HostedVoiceRoutingMode.GuidedFirst, 5),
			ScopedKeyterms = [new(null, "location", ["Tank farm"])]
		};

		public IActionResult Show(string page, string feedback = null)
		{
			ViewBag.Feedback = feedback;
			ViewBag.CallId = 77;
			var controller = page switch { "Number" or "NumberSearch" => "DedicatedNumber", "SiteHandoff" => "PrivateDispatchSiteHandoff", "Recovery" => "PrivateDispatchRecovery", _ => "HostedDispatchLanguage" };
			RouteData.Values["controller"] = controller;
			IActionResult Page(string view, object model) => PartialView($"/Areas/User/Views/{controller}/{view}.cshtml", model);

			var notice = new HostedDispatchLanguageApprovalNotice("1", "en", "First paragraph.\n\nSecond paragraph.", [new("a", "I may approve this for the department.")]);
			var purpose = new HostedDispatchLanguageChoice(HostedDispatchLanguagePurposes.GuidedVoice, "Guided voice intake");
			switch (page)
			{
				case "Number":
					return Page("Index", new DedicatedNumberView
					{
						Access = new DedicatedNumberAccess { HasActiveAddon = true, HasBillingRelationship = true, IsOffered = true, PaidNumbers = 3, AllowedCountries = ["US"] },
						IsOwner = true,
						Billing = new DedicatedNumberBillingStatus
						{
							Active = true, Quantity = 3, ScheduledQuantity = 2, MaximumQuantity = 50, CanChangeQuantity = true, PaidThroughUtc = At.UtcDateTime,
							ContractedUnitAmount = 45, ContractedRenewalCurrency = "USD"
						},
						Numbers =
						[
							new()
							{
								Number = new() { DepartmentPhoneNumberId = "n1", PhoneNumber = "+17755550100", CountryCode = "US", Status = (int)DepartmentPhoneNumberStatuses.Active, SmsCapable = true, VoiceCapable = true, SmsIntakeEnabled = true, ProvisionedOn = At.UtcDateTime },
								TextChannel = new() { IntakeChannelId = "c1", Name = "Site A texts", Description = "North <gate>", IsEnabled = true },
								PhoneChannel = new() { IntakeChannelId = "c2", Name = "Site A calls" }
							},
							new()
							{
								Number = new() { DepartmentPhoneNumberId = "n2", PhoneNumber = "+17755550122", CountryCode = "US", Status = (int)DepartmentPhoneNumberStatuses.Active, SmsCapable = true, AddonInactiveSince = At.UtcDateTime },
								Schedule = DedicatedNumberReleaseSchedule.For(new() { Status = (int)DepartmentPhoneNumberStatuses.Active, AddonInactiveSince = At.UtcDateTime })
							}
						]
					});
				case "NumberSearch":
					return Page("Index", new DedicatedNumberView
					{
						Access = new DedicatedNumberAccess { HasActiveAddon = true, HasBillingRelationship = true, IsOffered = true, AllowedCountries = ["US"] },
						Country = "US", Searched = true,
						Results = [new AvailablePhoneNumber { PhoneNumber = "+17755550101", Locality = "Reno", Region = "NV" }]
					});
				case "Index": return Page(page, new HostedDispatchLanguageApprovalState(0, null, HostedDispatchLanguagePurposes.None, HostedDispatchLanguagePurposes.None, []) { CanManageDelegation = true });
				case "IndexCurrent": return Page("Index", new HostedDispatchLanguageApprovalState(1, "+17755550100", purpose.Purpose, purpose.Purpose, [purpose]) { CanManageDelegation = true });
				case "IndexUnavailable": return Page("Index", null);
				case "Preview": return Page(page, new HostedDispatchLanguageApprovalPreview(purpose.Purpose, notice, "challenge", At, 0, false));
				case "History":
					return Page(page, new[] { new HostedDispatchLanguageReceipt { Revision = 1, DecisionId = "d1", ActorUserId = "u2", Purposes = purpose.Purpose, Notice = notice, AcknowledgedKeys = ["a"], RecordedOnUtc = At } });
				case "Delegates": return Page(page, new[] { new HostedDispatchLanguageDelegateOption("u3", "Pat <Admin>", 0, false), new HostedDispatchLanguageDelegateOption("u4", "Sam", 1, true) });
				case "CarrierRecordingRecovery": return Page(page, new[] { new VoiceCarrierRecordingLeg { CallId = 77 } });
				case "Usage":
					ViewBag.Month = "2026-12";
					ViewBag.Summary = new HostedDispatchOperations(12, 9, 3, 4, 90, 5, 6, 2, 4000, null);
					return Page(page, new[] { new HostedDispatchRatedUsage(HostedDispatchUsageKind.InboundSms, "r1", 12, 12, 0) });
				case "RecognitionGlossary":
					ViewBag.Sites = new[] { Site };
					return Page(page, new HostedVoiceGlossary(1, [new("t1", "en", "Tank farm", ["tankfarm"], 5, At, null, true)]));
				case "SiteDirectory":
					return Page(page, new ReporterSiteDirectory(1, [new("NY-1", "North yard", At, null, new("Gate", 39.5m, -119.8m), null, null)
						{ LocationId = "l1", AccessChange = new(At, At.AddDays(2), true, null, "Lee", "Use the east road") }]));
				case "VoiceProfile":
					ViewBag.ProfileId = "p1";
					return Page(page, new HostedVoiceProfileEditor(1, [Profile], "digest", null, true) { Sites = [Site] });
				case "PreviewVoiceProfile":
					ViewBag.Publication = new HostedVoicePublicationPreview(HostedVoiceProfileSimulation.Routes(Profile).ToArray(), [new("p1", "en", "Added")], []);
					return Page(page, new HostedVoiceProfileEditor(1, [Profile], "digest", null) { Sites = [Site] });
				case "IntakeHistory":
					ViewBag.Channel = "voice";
					ViewBag.Filter = new HostedIntakeHistoryFilter(null, null, false);
					ViewBag.CanReadTimeline = true;
					ViewBag.Brief = new HostedSiteHandoffBrief(1, "Verified summary", "Site lead", "None", At, "u2");
					return Page(page, new HostedIntakeHistoryPage([new(new(At.UtcDateTime, "k", 1), "voice", "Answered", "Original words", "Translated words", null, true) { Speaker = "reporter", AudioSource = "CA1" }], null));
				case "SiteHandoff": return Page("Index", new HostedSiteHandoffBrief(1, "Verified summary", "Site lead", "None", At, "u2"));
				case "EvidenceHold": return Page(page, new HostedDispatchEvidenceCaseStatus(1, HostedDispatchEvidenceCaseState.Held, "Investigation", At));
				case "RecordingProvenance": return Page(page, new[] { new HostedQuarantinedRecording(5, At.UtcDateTime, 2048) });
				case "SmsEvidence":
					return Page(page, new HostedSmsEvidencePage(77, "t", [new("k", 1, "Source", At, "Original text", "Translated text", null, "es", "en", null, null, null, 1, null, null)], null, 0));
				case "VoiceEvidence":
					var leg = new HostedVoiceLeg(12, "n1", "AC1", "CA1", "+1", "+2");
					return Page(page, new HostedDispatchVoiceEvidenceReview(
						[new(leg, 1, 1, "d", Profile, HostedVoiceStep.Captured, null, 0, At, At, Original: "Original words", Audio: [1])],
						[new("CA1", "RE1", At.UtcDateTime, 5, 1, 1, "s", "Captured")]));
				case "CaptionArchive":
					return Page(page, new HostedCaptionArchivePage([new("s1", "CA1", "es", "en", At, "Operator notice", true), new("s2", "CA2", "es", "en", At, "Operator notice")], "s1", [new(1, 2.5, "Hola", "Hello", 0.93)], 1));
				case "CaptionCorrections":
					return Page(page, new HostedCaptionCorrectionPage(77, "s1", "es", "en", new(1, 2.5, "Hola", "Hello", 0.93), [new(1, "Hi", "Tone", "u2", At)], 1, null));
				case "Recovery": return Page("Index", new[] { new HostedDispatchSmsRecoveryCode("ABC123", At.UtcDateTime, At.UtcDateTime.AddHours(1)) });
				default: return NotFound();
			}
		}
	}

	[TestFixture, NonParallelizable]
	public class DispatchLanguageRenderingTests
	{
		[Test]
		public async Task Number_language_and_intake_pages_share_the_module_heading_and_sections()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor();
			builder.Services.AddLocalization();
			builder.Services.AddAdminAssistFieldHelpStubs();
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(12, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 12, ManagingUserId = "owner" });
			builder.Services.AddSingleton(departments.Object);
			DepartmentPhoneNumber activeNumber = new() { DepartmentId = 12, VoiceCapable = true, Status = (int)DepartmentPhoneNumberStatuses.Active };
			var numbers = new Mock<IDepartmentPhoneNumbersService>();
			numbers.Setup(x => x.GetAllForDepartmentAsync(12)).ReturnsAsync(() => activeNumber == null ? new List<DepartmentPhoneNumber>() : new List<DepartmentPhoneNumber> { activeNumber });
			builder.Services.AddSingleton(numbers.Object);
			builder.Services.AddWebOptimizerForTests();
			builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews()
				.AddApplicationPart(typeof(Resgrid.Web.Areas.User.Controllers.HostedDispatchLanguageController).Assembly)
				.AddApplicationPart(typeof(DispatchLanguageRenderingController).Assembly);
			await using var app = builder.Build();

			var previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			var userId = "owner";
			app.Use(async (context, next) =>
			{
				context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, userId), new Claim(ClaimTypes.PrimaryGroupSid, "12") }, "Test"));
				try { await next(); } catch (Exception ex) { context.Response.StatusCode = 500; await context.Response.WriteAsync(ex.ToString()); }
			});
			app.UseRequestLocalization(new RequestLocalizationOptions().SetDefaultCulture("en").AddSupportedCultures("en").AddSupportedUICultures("en"));
			app.MapControllerRoute("areas", "{area:exists}/{controller}/{action=Index}/{id?}");

			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

				async Task<string> Render(string page, string feedback = null)
				{
					var response = await client.GetAsync($"/User/DispatchLanguageRendering/Show?page={page}&feedback={feedback}");
					var html = await response.Content.ReadAsStringAsync();
					response.StatusCode.Should().Be(HttpStatusCode.OK, $"{page}: {html}");
					html.Should().Contain("rgw-page-heading", page).And.Contain("class=\"breadcrumb\"", page).And.Contain("wrapper-content rgw-page", page);
					if (page is "IntakeHistory" or "RecordingProvenance")
						html.Should().Contain("6:30", page + " shows 14:30 UTC in the department's Pacific time");
					// A missing resource renders as its own key.
					html.Should().NotMatchRegex(@">\s*(LanguageApproval|LanguageDelegation|VoiceProfile|VoiceReview|VoiceEvidence|SiteDirectory|IntakeUsage|IntakeHistory|SmsEvidence|CaptionArchive|EvidenceHold)\.\w+", page);
					return html;
				}
				static string CurrentTab(string section) => $"<a\\b(?=[^>]*href=\"/User/{section}\")(?=[^>]*aria-current=\"page\")";

				var ownerSections = new[] { "VoiceProfile", "RecognitionGlossary", "SiteDirectory", "Delegates", "Usage", "History", "CarrierRecordingRecovery" };
				foreach (var section in ownerSections)
				{
					var html = await Render(section);
					html.Should().MatchRegex(CurrentTab("HostedDispatchLanguage/" + section));
					foreach (var other in ownerSections)
						html.Should().Contain($"href=\"/User/HostedDispatchLanguage/{other}\"", $"{section} links to {other}");
				}
				foreach (var page in new[] { "Number", "NumberSearch" })
					(await Render(page)).Should().MatchRegex(CurrentTab("DedicatedNumber")).And.Contain("href=\"/User/HostedDispatchLanguage\"")
						.And.Contain("data-confirm-text=").And.NotContain("data-confirm=", "jquery-ujs would ask a second time");
				// Every number is listed with the intake channel of each kind that listens on it, or a way to add one.
				var numbersPage = await Render("Number");
				numbersPage.Should().Contain("Your department holds 2 of the 3 numbers its add-on pays for.")
					.And.MatchRegex("IntakeChannels/Edit/c1\"[^>]*>Site A texts</a>").And.Contain("North &lt;gate&gt;").And.MatchRegex("IntakeChannels/Edit/c2\"[^>]*>Site A calls</a>")
					.And.Contain("IntakeChannels/Edit?type=" + (int)IntakeChannelTypes.Sms).And.Contain("Not supported by this number")
					.And.Contain("this number is no longer covered").And.Contain("name=\"expectedQuantity\" value=\"3\"").And.Contain("the add-on pays for 2 numbers")
					.And.NotMatchRegex(@">\s*(Quantity|Channel|Status\.|Numbers|Stop)\w+\s*<");
				System.Text.RegularExpressions.Regex.Matches(numbersPage, "name=\"departmentPhoneNumberId\" value=\"n2\"").Count.Should().Be(2, "the intake and release forms name their number");
				foreach (var page in new[] { "Index", "IndexCurrent", "IndexUnavailable", "Preview" })
					(await Render(page)).Should().MatchRegex(CurrentTab("HostedDispatchLanguage"));
				(await Render("PreviewVoiceProfile")).Should().MatchRegex(CurrentTab("HostedDispatchLanguage/VoiceProfile"));

				foreach (var page in new[] { "IntakeHistory", "SiteHandoff", "EvidenceHold", "RecordingProvenance", "SmsEvidence", "VoiceEvidence", "CaptionArchive", "CaptionCorrections" })
					(await Render(page)).Should().Contain("ViewCall?callId=77", $"{page} leads back to its call");
				await Render("Recovery");

				// Only the voice profile has a draft, and only the site directory removes site codes.
				(await Render("VoiceProfile")).Should().Contain("Save draft");
				foreach (var page in new[] { "RecognitionGlossary", "SiteDirectory", "IntakeHistory", "SiteHandoff" })
					(await Render(page)).Should().Contain(">Save</button>").And.NotContain("Save draft");
				(await Render("RecognitionGlossary")).Should().NotContain("Remove this site code");

				(await Render("VoiceProfile", "Saved")).Should().Contain("Voice profile draft saved.");
				(await Render("PreviewVoiceProfile", "Rejected")).Should().Contain("The profile could not be saved or published.");
				foreach (var page in new[] { "SiteDirectory", "RecognitionGlossary", "IntakeHistory", "EvidenceHold", "RecordingProvenance" })
				{
					(await Render(page, "Saved")).Should().Contain("alert alert-success").And.Contain("Your changes were saved.");
					(await Render(page, "Rejected")).Should().Contain("alert alert-warning").And.Contain("Your changes could not be saved.");
				}
				(await Render("Index", "Conflict")).Should().Contain("alert alert-warning");
				(await Render("SmsEvidence", "LinkRefused")).Should().Contain("alert alert-warning");

				// The voice sections answer Forbidden without an active voice number, so they are not offered.
				activeNumber = null;
				(await Render("Index")).Should().Contain("HostedDispatchLanguage/SiteDirectory").And.NotContain("HostedDispatchLanguage/VoiceProfile").And.NotContain("HostedDispatchLanguage/RecognitionGlossary");

				// Someone other than the managing member is not offered the pages reserved for that member.
				userId = "delegate";
				(await Render("Index")).Should().Contain("href=\"/User/DedicatedNumber\"").And.NotContain("HostedDispatchLanguage/History").And.NotContain("HostedDispatchLanguage/Delegates");
				(await Render("Number")).Should().NotContain("href=\"/User/HostedDispatchLanguage");
			}
			finally
			{
				ClaimsAuthorizationHelper._httpContextAccessor = previousAccessor;
				await app.StopAsync();
			}
		}
	}
}
