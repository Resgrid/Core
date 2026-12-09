using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.CallbackLists;
using Resgrid.Web.Areas.User.Models.ShiftCallbacks;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #602 review (fork BC2) on the ranking-list pages: the archived page shows archived lists only, a posted value that does not bind is
	/// refused before anything is saved, an archived list the policy still names stays selectable, an archived list's metrics stay that list's,
	/// a replay refusal shows on the page it renders, and a member's own voided or corrected rows carry their marks.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallbackListsControllerPr602BC2Tests
	{
		private const int DepartmentId = 41;
		private const string Me = "manager-1";

		private DefaultHttpContext _http;
		private IHttpContextAccessor _previousAccessor;
		private Mock<ICallbackListService> _lists;
		private Mock<IHiringMetricsService> _metrics;
		private CallbackListsController _controller;

		[SetUp]
		public void SetUp()
		{
			_http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "Test"))
			};
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			_lists = new Mock<ICallbackListService>();
			_metrics = new Mock<IHiringMetricsService>();
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>());
			var text = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.CallbackLists.CallbackLists>>();
			text.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key switch
			{
				"Error.InvalidValue" => "Invalid: {0}",
				"ArchivedListName" => "{0} (archived)",
				_ => key
			}));
			var callbacks = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks>>();
			callbacks.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			_controller = new CallbackListsController(_lists.Object, _metrics.Object, Mock.Of<IVacancyService>(), Mock.Of<IWorkforceProAccessService>(),
				departments.Object, Mock.Of<IShiftsService>(), Mock.Of<IDepartmentGroupsService>(), Mock.Of<IPersonnelRolesService>(), text.Object, callbacks.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http },
				TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>())
			};
			// The request gate (OnActionExecutionAsync) sets the caller's access; a seated list manager here.
			typeof(CallbackListsController).GetField("_access", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_controller, new CallbackListAccess
			{
				Offered = true, Licensed = true, IsMember = true, HoldsSeat = true, HasPermission = true
			});
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private static CallbackListSummary Summary(int id, string name, bool active, CallbackListPolicy policy = null) => new CallbackListSummary
		{
			List = new CallbackList { CallbackListId = id, DepartmentId = DepartmentId, Name = name, IsActive = active, Policy = (policy ?? new CallbackListPolicy()).ToJson() },
			Policy = policy ?? new CallbackListPolicy()
		};

		private void Lists(params CallbackListSummary[] summaries) =>
			_lists.Setup(l => l.GetListsAsync(DepartmentId, Me, true)).ReturnsAsync(HiringOutcome<List<CallbackListSummary>>.Ok(summaries.ToList()));

		[Test]
		public async Task The_archived_page_lists_archived_lists_only()
		{
			Lists(Summary(1, "Overtime", true), Summary(2, "Old overtime", false));

			var model = (CallbackListsIndexView)((ViewResult)await _controller.Index(archived: true)).Model;

			model.Lists.Select(l => l.Id).Should().Equal(2);
		}

		[Test]
		public async Task A_posted_value_that_does_not_bind_is_refused_and_nothing_is_saved()
		{
			Lists();
			_controller.ModelState.AddModelError(nameof(CallbackListForm.ShiftId), "The value 'abc' is not valid.");

			var result = await _controller.EditPost(5, new CallbackListForm { Name = "Overtime", ShiftId = null }, CancellationToken.None);

			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("Edit");
			((CallbackListEditView)view.Model).Errors.Should().Equal("Invalid: Field.Shift");
			_lists.Verify(l => l.SaveListAsync(It.IsAny<int>(), It.IsAny<CallbackListInput>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase("ShiftId", "Field.Shift")]
		[TestCase("form.Priority", "Field.Priority")]
		[TestCase("Fallback[1].CallbackListId", "Field.Fallback")]
		[TestCase("MandatoryListId", "Field.MandatoryListId")]
		[TestCase("", "Field.List")]
		public void A_binding_error_is_labelled_with_its_field(string key, string label) =>
			CallbackListsController.FieldLabelKey(key).Should().Be(label);

		[Test]
		public async Task An_archived_list_the_policy_names_stays_selectable_in_the_editor()
		{
			var policy = new CallbackListPolicy { MandatoryListId = 9, Fallback = { new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.NextList, CallbackListId = 12 } } };
			_lists.Setup(l => l.GetListAsync(DepartmentId, 5, Me, It.IsAny<CancellationToken>())).ReturnsAsync(HiringOutcome<CallbackListDetail>.Ok(new CallbackListDetail
			{
				List = new CallbackList { CallbackListId = 5, DepartmentId = DepartmentId, Name = "Overtime", IsActive = true, Policy = policy.ToJson() },
				Policy = policy
			}));
			Lists(Summary(5, "Overtime", true), Summary(7, "Holdover", true), Summary(9, "Old mandatory", false), Summary(11, "Unused", false),
				Summary(12, "Old fallback", false));

			var model = (CallbackListEditView)((ViewResult)await _controller.Edit(5, CancellationToken.None)).Model;

			model.OtherLists.Select(c => (c.Value, c.Text)).Should().Equal(("7", "Holdover"), ("9", "Old mandatory (archived)"), ("12", "Old fallback (archived)"));
			model.Form.MandatoryListId.Should().Be(9);
		}

		[Test]
		public async Task An_archived_lists_metrics_stay_that_lists_and_an_unknown_list_is_not_found()
		{
			Lists(Summary(7, "Holdover", true), Summary(9, "Old overtime", false));
			_metrics.Setup(m => m.GetFillMetricsAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new HiringFillMetrics());

			var model = (CallbackMetricsView)((ViewResult)await _controller.Metrics(30, 9)).Model;

			model.ListId.Should().Be(9);
			_metrics.Verify(m => m.GetFillMetricsAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), 9, It.IsAny<CancellationToken>()), Times.Once);
			_metrics.Verify(m => m.GetFillMetricsAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()), Times.Never);
			model.Lists.Select(c => c.Text).Should().Equal("Holdover", "Old overtime (archived)");

			(await _controller.Metrics(30, 99)).Should().BeOfType<NotFoundResult>("an unknown list is not widened to the whole department");
		}

		[Test]
		public async Task A_replay_refusal_shows_on_the_page_it_renders()
		{
			Lists(Summary(7, "Holdover", true));
			_lists.Setup(l => l.GetSnapshotsForVacancyAsync(DepartmentId, 100, Me)).ReturnsAsync(HiringOutcome<List<CallbackListSnapshot>>.Ok(new List<CallbackListSnapshot>
			{
				new CallbackListSnapshot { CallbackListSnapshotId = 3, DepartmentId = DepartmentId, CallbackListId = 7, TakenOn = DateTime.UtcNow }
			}));
			_lists.Setup(l => l.ReplayAsync(DepartmentId, 3, Me, It.IsAny<CancellationToken>())).ReturnsAsync(HiringOutcome<CallbackOfferReplay>.Fail(HiringErrors.NotAllowed));

			var result = await _controller.Replay(100, null, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			var shell = _controller.ViewData[ShiftCallbacksController.ShellKey].Should().BeOfType<CallbacksShellView>().Subject;
			shell.Error.Should().NotBeNullOrWhiteSpace("the page being rendered carries the refusal");
		}

		[Test]
		public void A_members_own_voided_and_corrected_rows_carry_their_marks()
		{
			var rows = new List<CallbackListCharge>
			{
				new CallbackListCharge { CallbackListChargeId = 4, Kind = (int)CallbackChargeKinds.Correction, CorrectsChargeId = 2, Hours = -2m },
				new CallbackListCharge { CallbackListChargeId = 3, Kind = (int)CallbackChargeKinds.Correction, CorrectsChargeId = 1, Flags = (int)CallbackChargeFlags.Void },
				new CallbackListCharge { CallbackListChargeId = 2, Kind = (int)CallbackChargeKinds.Declined, Hours = 8m },
				new CallbackListCharge { CallbackListChargeId = 1, Kind = (int)CallbackChargeKinds.Declined, Hours = 8m },
				new CallbackListCharge { CallbackListChargeId = 0, Kind = (int)CallbackChargeKinds.Offered }
			};

			var views = CallbackListsController.OwnChargeViews(rows).ToDictionary(v => v.Charge.CallbackListChargeId);

			(views[1].IsCorrected, views[1].IsVoided).Should().Be((true, true));
			(views[2].IsCorrected, views[2].IsVoided).Should().Be((true, false));
			(views[0].IsCorrected, views[0].IsVoided).Should().Be((false, false));
		}
	}
}
