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
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Calls;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The web call forms' custom fields and their linked calls (PR #598 round 3). The check before a call is saved
	/// is the save's own, so a form opened before an administrator published the fields again is refused before the call is
	/// stored; a save refused after the call was stored sends the dispatcher to the call's edit page with a notice instead of
	/// dropping the values without a word; a refused archived-call form lists its linked calls again.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallCustomFieldsMvcTests
	{
		private const int DepartmentId = 12;
		private const string UserId = "dispatcher-1";
		private const int CallId = 42;
		private const int LinkedCallId = 40;
		private const int OtherDepartmentsCallId = 77;
		private const string CurrentFieldId = "field-v2";
		private const string RenderedFields = "<div class=\"udf\">rendered</div>";

		private Dictionary<Type, Mock> _mocks;
		private Call _saved;
		private Call _stored;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_saved = null;
			_stored = null;

			Localizer<Resgrid.Localization.Areas.User.Dispatch.Call>();
			Localizer<Resgrid.Localization.Common>();
			Localizer<Resgrid.Localization.Areas.User.Department.Department>();

			var department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<IdentityUser>());
			M<IDepartmentGroupsService>().Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			M<IUnitsService>().Setup(x => x.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>());
			M<IUnitsService>().Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>());
			M<ICallsService>().Setup(x => x.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());
			M<ICallsService>().Setup(x => x.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<DepartmentCallPriority> { new DepartmentCallPriority { DepartmentCallPriorityId = 0, Name = "Low", IsDefault = true } });
			M<ICallsService>().Setup(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.Callback<Call, CancellationToken>((c, _) => _saved = c)
				.ReturnsAsync((Call c, CancellationToken _) =>
				{
					if (c.CallId == 0)
						c.CallId = CallId;
					return c;
				});
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(() => _stored);
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(LinkedCallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = LinkedCallId, DepartmentId = DepartmentId, Number = "26-40", Name = "Earlier fire", State = (int)CallStates.Closed });
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(OtherDepartmentsCallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = OtherDepartmentsCallId, DepartmentId = 99, Number = "26-77", Name = "Not ours" });
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			M<IAuthorizationService>().Setup(x => x.CanUserCreateCallAsync(UserId, DepartmentId)).ReturnsAsync(true);
			M<IAuthorizationService>().Setup(x => x.CanUserEditCallAsync(UserId, CallId)).ReturnsAsync(true);
			M<IProtectedReadService>().Setup(x => x.ResolveForReadAsync(DepartmentId, It.IsAny<Call>(), It.IsAny<string>(), UserId, It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, Call c, string __, string ___, CancellationToken ____) => new ProtectedReadResult { Call = c });
			M<ICallRoutesService>().Setup(x => x.GetLocationPoiAsync(DepartmentId, It.IsAny<int>())).ReturnsAsync((Poi)null);
			M<ICallRoutesService>().Setup(x => x.GetEligibleRoutePlanAsync(DepartmentId, It.IsAny<string>(), It.IsAny<int?>())).ReturnsAsync((CallRoutePlan)null);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private void Localizer<T>()
		{
			M<IStringLocalizer<T>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
		}

		private DispatchController Build()
		{
			var constructor = typeof(DispatchController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, UserId),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}, "test");
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (DispatchController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			controller.TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		private static FormCollection Form(params (string Key, string Value)[] values) =>
			new FormCollection(values.ToDictionary(x => x.Key, x => new StringValues(x.Value)));

		private static NewCallView NewCallForm() => new NewCallView
		{
			Call = new Call { Name = "Structure Fire", NatureOfCall = "Smoke showing", Address = "1 Main St" },
			Latitude = "39.7392",
			Longitude = "-104.9903"
		};

		private static UpdateCallView UpdateCallForm() => new UpdateCallView
		{
			Call = new Call { CallId = CallId, Name = "Structure Fire", NatureOfCall = "Smoke showing", Address = "1 Main St" },
			Latitude = "39.7392",
			Longitude = "-104.9903"
		};

		private void Stored()
		{
			_stored = new Call
			{
				CallId = CallId,
				DepartmentId = DepartmentId,
				State = (int)CallStates.Active,
				Name = "Structure Fire",
				Address = "1 Main St",
				GeoLocationData = "39.7392,-104.9903",
				Dispatches = new List<CallDispatch>(),
				GroupDispatches = new List<CallDispatchGroup>(),
				UnitDispatches = new List<CallDispatchUnit>(),
				RoleDispatches = new List<CallDispatchRole>(),
				References = new List<CallReference>(),
				Protocols = new List<CallProtocol>(),
				Contacts = new List<CallContact>()
			};
		}

		/// <summary>The department has call custom fields: one field everyone sees, drawn by the renderer as <see cref="RenderedFields"/>.</summary>
		private void CustomFields(Dictionary<string, List<string>> checkErrors = null, Dictionary<string, List<string>> saveErrors = null)
		{
			var definition = new UdfDefinition { UdfDefinitionId = "definition-v2", DepartmentId = DepartmentId, EntityType = (int)UdfEntityType.Call, IsActive = true };
			var fields = new List<UdfField> { new UdfField { UdfFieldId = CurrentFieldId, UdfDefinitionId = definition.UdfDefinitionId, Name = "referral", Label = "Referral", IsEnabled = true } };

			M<IUserDefinedFieldsService>().Setup(x => x.GetActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call)).ReturnsAsync(definition);
			M<IUserDefinedFieldsService>().Setup(x => x.GetVisibleFieldsForActiveDefinitionAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(fields);
			M<IUserDefinedFieldsService>().Setup(x => x.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>()))
				.ReturnsAsync(new List<UdfFieldValue>());
			M<IUserDefinedFieldsService>().Setup(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<List<UdfFieldValue>>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(checkErrors ?? new Dictionary<string, List<string>>());
			M<IUserDefinedFieldsService>().Setup(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, CallId.ToString(), It.IsAny<List<UdfFieldValue>>(),
					UserId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(saveErrors ?? new Dictionary<string, List<string>>());
			M<IUdfRenderingService>().Setup(x => x.GenerateHtmlFormFields(definition, It.IsAny<List<UdfField>>(), It.IsAny<List<UdfFieldValue>>())).Returns(RenderedFields);
		}

		private static Dictionary<string, List<string>> Errors(string fieldId, string message) =>
			new Dictionary<string, List<string>> { [fieldId] = new List<string> { message } };

		private void VerifySavedCustomFields(Times times) =>
			M<IUserDefinedFieldsService>().Verify(x => x.SaveFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call, It.IsAny<string>(), It.IsAny<List<UdfFieldValue>>(),
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), times);

		#region Check before saving

		[Test]
		public async Task Creation_rejects_a_posted_call_number_before_saving()
		{
			var result = await Build().NewCall(NewCallForm(), Form(("Call.Number", "26-142")), CancellationToken.None);
			result.Should().BeOfType<BadRequestResult>();
		}

		[Test]
		public async Task Archived_creation_rejects_the_retired_recalculation_flag()
		{
			var model = NewCallForm();
			model.ReCalcuateCallNumbers = true;
			var result = await Build().AddArchivedCall(model, Form(), CancellationToken.None);
			result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
		}

		[Test]
		public async Task A_new_call_posting_fields_an_administrator_has_since_republished_is_refused_before_it_is_saved()
		{
			// The form was drawn from the previous definition: its field id is not one of the current definition's.
			CustomFields(checkErrors: Errors("field-v1", "Field is not visible to the current caller."));
			var controller = Build();

			var result = await controller.NewCall(NewCallForm(), Form(("udf_field-v1", "Walk-in")), CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewCallView>().Which;
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Equal("CallCustomFieldsChanged");
			controller.ModelState.ContainsKey("udf_field-v1").Should().BeFalse("one message asks for the fields again, not one per old id");
			model.UdfFormHtml.Should().Be(RenderedFields, "the fields are drawn again as now defined");
			_saved.Should().BeNull("the call is not stored without the values the save would refuse");
			VerifySavedCustomFields(Times.Never());
		}

		[Test]
		public async Task A_current_fields_error_is_shown_on_that_field()
		{
			CustomFields(checkErrors: Errors(CurrentFieldId, "Referral is required."));
			var controller = Build();

			var result = await controller.AddArchivedCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "")), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState[$"udf_{CurrentFieldId}"].Errors.Single().ErrorMessage.Should().Be("Referral is required.");
			controller.ModelState.ContainsKey(string.Empty).Should().BeFalse();
			_saved.Should().BeNull();
		}

		[Test]
		public async Task The_check_uses_the_saves_own_rules_for_the_callers_role()
		{
			CustomFields();

			await Build().NewCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			M<IUserDefinedFieldsService>().Verify(x => x.ValidateFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Call,
				It.Is<List<UdfFieldValue>>(v => v.Single().UdfFieldId == CurrentFieldId && v.Single().Value == "Walk-in"), false, false), Times.Once());
			M<IUserDefinedFieldsService>().Verify(x => x.ValidateFieldValues(It.IsAny<List<UdfField>>(), It.IsAny<List<UdfFieldValue>>()), Times.Never());
		}

		#endregion Check before saving

		#region Refused after the call was saved

		[Test]
		public async Task A_new_call_whose_values_the_save_refuses_goes_to_its_edit_page_with_a_notice()
		{
			CustomFields(saveErrors: Errors(CurrentFieldId, "Referral is required."));
			var controller = Build();

			var result = await controller.NewCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Which;
			redirect.ActionName.Should().Be("UpdateCall");
			redirect.RouteValues["callId"].Should().Be(CallId);
			controller.TempData[DispatchController.CallCustomFieldsNotSavedKey].Should().Be("CallCustomFieldsNotSaved");
			M<ICallsService>().Verify(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Once(), "the call is stored once, not again");
		}

		[Test]
		public async Task A_pending_call_whose_values_the_save_refuses_also_goes_to_its_edit_page()
		{
			CustomFields(saveErrors: Errors(CurrentFieldId, "Referral is required."));
			var model = NewCallForm();
			model.SaveAsPending = true;

			var result = await Build().NewCall(model, Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("UpdateCall");
		}

		[Test]
		public async Task A_new_call_whose_values_are_saved_goes_to_the_dashboard_as_before()
		{
			CustomFields();
			var controller = Build();

			var result = await controller.NewCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Dashboard");
			controller.TempData.ContainsKey(DispatchController.CallCustomFieldsNotSavedKey).Should().BeFalse();
			VerifySavedCustomFields(Times.Once());
		}

		[Test]
		public async Task An_edit_whose_values_the_save_refuses_comes_back_to_the_edit_page_with_a_notice()
		{
			Stored();
			CustomFields(saveErrors: Errors(CurrentFieldId, "Referral is required."));
			var controller = Build();

			var result = await controller.UpdateCall(UpdateCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Which;
			redirect.ActionName.Should().Be("UpdateCall");
			redirect.RouteValues["callId"].Should().Be(CallId);
			controller.TempData[DispatchController.CallCustomFieldsNotSavedKey].Should().Be("CallCustomFieldsNotSaved");
			_saved.Should().NotBeNull("the rest of the edit is saved");
		}

		[Test]
		public async Task An_archived_call_whose_values_the_save_refuses_goes_to_its_edit_page_with_a_notice()
		{
			CustomFields(saveErrors: Errors(CurrentFieldId, "Referral is required."));
			var controller = Build();

			var result = await controller.AddArchivedCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Which;
			redirect.ActionName.Should().Be("UpdateCall");
			redirect.RouteValues["callId"].Should().Be(CallId);
			controller.TempData[DispatchController.CallCustomFieldsNotSavedKey].Should().Be("CallCustomFieldsNotSaved");
			M<ICallsService>().Verify(x => x.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()), Times.Once());
		}

		[Test]
		public async Task An_archived_call_whose_values_are_saved_goes_to_the_archived_calls_as_before()
		{
			CustomFields();

			var result = await Build().AddArchivedCall(NewCallForm(), Form(($"udf_{CurrentFieldId}", "Walk-in")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ArchivedCalls");
			VerifySavedCustomFields(Times.Once());
		}

		[Test]
		public void The_edit_page_shows_the_notice()
		{
			var view = Read("Areas", "User", "Views", "Dispatch", "UpdateCall.cshtml");

			view.Should().Contain($"TempData[\"{DispatchController.CallCustomFieldsNotSavedKey}\"]");
		}

		#endregion Refused after the call was saved

		#region Linked calls on Add Archived Call

		[Test]
		public async Task A_refused_archived_call_lists_its_linked_calls_again_with_their_notes()
		{
			CustomFields(checkErrors: Errors(CurrentFieldId, "Referral is required."));
			var controller = Build();

			var result = await controller.AddArchivedCall(NewCallForm(),
				Form(($"udf_{CurrentFieldId}", ""), ($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address")),
				CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewCallView>().Which;
			var link = model.PostedLinkedCalls.Should().ContainSingle().Which;
			link.CallId.Should().Be(LinkedCallId);
			link.Note.Should().Be("Same address");
			link.Text.Should().StartWith("26-40 - ").And.EndWith(" - Earlier fire", "named from the stored call, as the picker names it");
			_saved.Should().BeNull();
		}

		[Test]
		public async Task A_linked_call_that_is_not_the_departments_refuses_the_form_with_a_message()
		{
			var controller = Build();

			var result = await controller.AddArchivedCall(NewCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCall_{OtherDepartmentsCallId}", OtherDepartmentsCallId.ToString()),
					("linkedCall_555", "555")),
				CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewCallView>().Which;
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Equal("LinkedCallUnavailable");
			model.PostedLinkedCalls.Select(x => x.CallId).Should().Equal(LinkedCallId);
			_saved.Should().BeNull("a link is not dropped without a word");
		}

		[Test]
		public async Task A_deleted_linked_call_refuses_the_form()
		{
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(LinkedCallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = LinkedCallId, DepartmentId = DepartmentId, IsDeleted = true });
			var controller = Build();

			var result = await controller.AddArchivedCall(NewCallForm(), Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString())), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Equal("LinkedCallUnavailable");
			_saved.Should().BeNull();
		}

		[Test]
		public async Task An_archived_call_saves_its_linked_calls_with_their_notes()
		{
			var result = await Build().AddArchivedCall(NewCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ArchivedCalls");
			var reference = _saved.References.Should().ContainSingle().Which;
			reference.TargetCallId.Should().Be(LinkedCallId);
			reference.Note.Should().Be("Same address");
			reference.AddedByUserId.Should().Be(UserId);
		}

		[Test]
		public void FromForm_reads_each_linked_call_once_with_its_note()
		{
			var linked = PostedLinkedCall.FromForm(new FormCollection(new Dictionary<string, StringValues>
			{
				["linkedCall_40"] = "40",
				["linkedCallNote_40"] = "Same address",
				["linkedCall_41"] = "41",
				["linkedCall_abc"] = "abc",
				["linkedCall_0"] = "0",
				["linkedCall_-2"] = "-2",
				["dispatchUnit_3"] = "on"
			}));

			linked.Select(x => x.CallId).Should().Equal(40, 41);
			linked[0].Note.Should().Be("Same address");
			linked[1].Note.Should().BeNull("no note was posted for it");
			linked.Should().OnlyContain(x => x.Text == null, "the name comes from the stored call, never from the post");
			PostedLinkedCall.FromForm(null).Should().BeEmpty();
		}

		[Test]
		public void The_posted_linked_calls_are_never_bound_from_the_form()
		{
			typeof(NewCallView).GetProperty(nameof(NewCallView.PostedLinkedCalls))!
				.GetCustomAttribute<BindNeverAttribute>().Should().NotBeNull("only the controller sets them, from the checked links");
		}

		[Test]
		public void The_page_lists_the_posted_linked_calls_and_can_remove_them()
		{
			var view = Read("Areas", "User", "Views", "Dispatch", "AddArchivedCall.cshtml");
			var script = Read("wwwroot", "js", "app", "internal", "dispatch", "resgrid.dispatch.addArchivedCall.js");

			view.Should().Contain("@foreach (var link in Model.PostedLinkedCalls");
			view.Should().Contain("name=\"linkedCall_@(link.CallId)\"");
			view.Should().Contain("name=\"linkedCallNote_@(link.CallId)\"");
			view.Should().Contain("linked-call-remove");
			script.Should().Contain("$('#linkedCalls').on('click', '.linked-call-remove'", "rows drawn by the page need the delegated handler");
		}

		#endregion Linked calls on Add Archived Call

		#region Linked calls on New Call and Update Call

		[Test]
		public async Task A_new_call_linking_another_departments_call_is_refused_and_lists_its_own_links_again()
		{
			var controller = Build();

			var result = await controller.NewCall(NewCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address"),
					($"linkedCall_{OtherDepartmentsCallId}", OtherDepartmentsCallId.ToString())),
				CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewCallView>().Which;
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Equal("LinkedCallUnavailable");
			var link = model.PostedLinkedCalls.Should().ContainSingle().Which;
			link.CallId.Should().Be(LinkedCallId);
			link.Note.Should().Be("Same address");
			_saved.Should().BeNull("another department's call is never linked");
		}

		[Test]
		public async Task A_new_call_saves_its_departments_linked_calls_with_their_notes()
		{
			var result = await Build().NewCall(NewCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Dashboard");
			var reference = _saved.References.Should().ContainSingle().Which;
			reference.TargetCallId.Should().Be(LinkedCallId);
			reference.Note.Should().Be("Same address");
			reference.AddedByUserId.Should().Be(UserId);
		}

		[Test]
		public async Task A_new_call_with_an_unreadable_linked_call_key_is_not_a_server_error()
		{
			var result = await Build().NewCall(NewCallForm(), Form(("linkedCall_abc", "abc")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>("the key is skipped, as the save always read it, instead of throwing");
			_saved.References.Should().BeEmpty();
		}

		[Test]
		public void The_new_call_page_lists_the_posted_linked_calls_and_can_remove_them()
		{
			var view = Read("Areas", "User", "Views", "Dispatch", "NewCall.cshtml");
			var script = Read("wwwroot", "js", "app", "internal", "dispatch", "resgrid.dispatch.newcall.js");

			view.Should().Contain("@foreach (var link in Model.PostedLinkedCalls");
			view.Should().Contain("name=\"linkedCall_@(link.CallId)\"");
			view.Should().Contain("name=\"linkedCallNote_@(link.CallId)\"");
			view.Should().Contain("linked-call-remove");
			script.Should().Contain("$('#linkedCalls').on('click', '.linked-call-remove'", "rows drawn by the page need the delegated handler");
		}

		[Test]
		public async Task An_edit_adding_another_departments_call_is_refused()
		{
			Stored();
			var controller = Build();

			var result = await controller.UpdateCall(UpdateCallForm(),
				Form(($"linkedCall_{OtherDepartmentsCallId}", OtherDepartmentsCallId.ToString())), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Equal("LinkedCallUnavailable");
			_saved.Should().BeNull();
			_stored.References.Should().BeEmpty();
		}

		[Test]
		public async Task An_edit_adds_a_departments_call_with_its_note()
		{
			Stored();

			var result = await Build().UpdateCall(UpdateCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			var reference = _saved.References.Should().ContainSingle().Which;
			reference.TargetCallId.Should().Be(LinkedCallId);
			reference.Note.Should().Be("Same address");
		}

		[Test]
		public async Task An_edit_keeps_a_link_whose_call_was_deleted_since_it_was_added()
		{
			Stored();
			var existing = new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId, Note = "Same address" };
			_stored.References.Add(existing);
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(LinkedCallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = LinkedCallId, DepartmentId = DepartmentId, IsDeleted = true });
			var controller = Build();

			var result = await controller.UpdateCall(UpdateCallForm(),
				Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString()), ($"linkedCallNote_{LinkedCallId}", "Same address")), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>("a link the call already has was checked when it was added");
			_saved.References.Should().ContainSingle().Which.Should().BeSameAs(existing);
			M<ICallsService>().Verify(x => x.DeleteCallReferenceAsync(It.IsAny<CallReference>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task An_edit_that_takes_off_the_only_link_removes_it()
		{
			Stored();
			var existing = new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId };
			_stored.References.Add(existing);

			var result = await Build().UpdateCall(UpdateCallForm(), Form(), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_saved.References.Should().BeEmpty();
			M<ICallsService>().Verify(x => x.DeleteCallReferenceAsync(existing, It.IsAny<CancellationToken>()), Times.Once());
		}

		[Test]
		public async Task An_edit_with_the_linked_calls_hidden_keeps_the_calls_links()
		{
			Stored();
			var existing = new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId };
			_stored.References.Add(existing);
			M<IDepartmentSettingsService>().Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.LinkedCall, Visible = false } } });

			var result = await Build().UpdateCall(UpdateCallForm(), Form(($"linkedCall_{OtherDepartmentsCallId}", OtherDepartmentsCallId.ToString())), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>("a hidden list is not read at all");
			_saved.References.Should().ContainSingle().Which.Should().BeSameAs(existing);
			M<ICallsService>().Verify(x => x.DeleteCallReferenceAsync(It.IsAny<CallReference>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task An_edit_taking_off_a_required_link_is_refused_and_keeps_it()
		{
			// PR #598 round 4 (N6): the required check reads the links the save keeps, not the stored ones it would remove.
			Stored();
			var existing = new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId };
			_stored.References.Add(existing);
			M<IDepartmentSettingsService>().Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.LinkedCall, Visible = true, Required = true } } });
			var controller = Build();

			var result = await controller.UpdateCall(UpdateCallForm(), Form(), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState.IsValid.Should().BeFalse();
			_saved.Should().BeNull();
			_stored.References.Should().ContainSingle().Which.Should().BeSameAs(existing);
			M<ICallsService>().Verify(x => x.DeleteCallReferenceAsync(It.IsAny<CallReference>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task An_edit_keeping_a_required_link_passes_the_check()
		{
			Stored();
			_stored.References.Add(new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId });
			M<IDepartmentSettingsService>().Setup(x => x.GetNewCallFieldPolicyAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new NewCallFieldPolicy { Rules = new List<NewCallFieldRule> { new NewCallFieldRule { Key = NewCallFieldKeys.LinkedCall, Visible = true, Required = true } } });

			var result = await Build().UpdateCall(UpdateCallForm(), Form(($"linkedCall_{LinkedCallId}", LinkedCallId.ToString())), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
		}

		[Test]
		public async Task An_edit_refused_for_its_dispatch_time_deletes_no_link()
		{
			// PR #598 round 4 (N7): the dispatch time is checked before the links taken off the call are deleted.
			Stored();
			var existing = new CallReference { CallReferenceId = "ref-5", SourceCallId = CallId, TargetCallId = LinkedCallId };
			_stored.References.Add(existing);
			var model = UpdateCallForm();
			model.ScheduleDispatchDate = new DateTime(2020, 1, 1, 8, 0, 0); // entered in the department's time; long past either way
			var controller = Build();

			var result = await controller.UpdateCall(model, Form(), CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState["ScheduleDispatchDate"].Errors.Select(e => e.ErrorMessage).Should().Equal("ScheduleDispatchValidationError");
			_saved.Should().BeNull();
			_stored.References.Should().ContainSingle().Which.Should().BeSameAs(existing);
			M<ICallsService>().Verify(x => x.DeleteCallReferenceAsync(It.IsAny<CallReference>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task An_edit_keeping_a_due_schedule_keeps_the_dispatch_the_worker_recorded_while_it_saved()
		{
			// PR #599: an unchanged schedule that is already due passes the time check, and the save writes every column. The
			// scheduled-calls worker sends the call after the edit read it; the save must not put HasBeenDispatched back to false.
			Stored();
			var dueUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-2), DateTimeKind.Utc);
			dueUtc = dueUtc.AddTicks(-(dueUtc.Ticks % TimeSpan.TicksPerMinute)); // the form posts whole minutes
			_stored.DispatchOn = dueUtc;
			_stored.HasBeenDispatched = false;
			var workerDispatched = false;
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(() => workerDispatched
				? new Call { CallId = CallId, DepartmentId = DepartmentId, State = (int)CallStates.Active, DispatchOn = dueUtc, HasBeenDispatched = true }
				: _stored);
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.Callback(() => workerDispatched = true)
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			var department = await M<IDepartmentsService>().Object.GetDepartmentByIdAsync(DepartmentId, false);
			var model = UpdateCallForm();
			model.ScheduleDispatchDate = Resgrid.Framework.DateTimeHelpers.GetLocalDateTime(dueUtc, department.TimeZone);

			var result = await Build().UpdateCall(model, Form(), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_saved.Should().NotBeNull();
			_saved.DispatchOn.Should().Be(dueUtc);
			_saved.HasBeenDispatched.Should().BeTrue("the worker sent the call after the edit read it");
		}

		[Test]
		public async Task An_edit_keeping_a_due_schedule_the_worker_has_not_sent_leaves_it_waiting()
		{
			Stored();
			var dueUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-2), DateTimeKind.Utc);
			dueUtc = dueUtc.AddTicks(-(dueUtc.Ticks % TimeSpan.TicksPerMinute));
			_stored.DispatchOn = dueUtc;
			_stored.HasBeenDispatched = false;
			var department = await M<IDepartmentsService>().Object.GetDepartmentByIdAsync(DepartmentId, false);
			var model = UpdateCallForm();
			model.ScheduleDispatchDate = Resgrid.Framework.DateTimeHelpers.GetLocalDateTime(dueUtc, department.TimeZone);

			var result = await Build().UpdateCall(model, Form(), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_saved.HasBeenDispatched.Should().BeFalse("nothing sent it, so the worker still owes the page");
		}

		[TestCase(true, TestName = "An_edit_that_meets_an_outstanding_dispatch_claim_keeps_the_dispatch_once_the_worker_completes_it")]
		[TestCase(false, TestName = "An_edit_that_meets_an_outstanding_dispatch_claim_leaves_the_call_waiting_when_the_worker_gives_it_back")]
		public async Task An_edit_waits_out_an_outstanding_dispatch_claim(bool completed)
		{
			// PR #599 round 2: the worker can claim the call after the edit read it and then give the claim back when the queue refuses
			// the page. Copying HasBeenDispatched from the outstanding claim would leave the call marked sent and never paged.
			Stored();
			var dueUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-2), DateTimeKind.Utc);
			dueUtc = dueUtc.AddTicks(-(dueUtc.Ticks % TimeSpan.TicksPerMinute));
			_stored.DispatchOn = dueUtc;
			_stored.HasBeenDispatched = false;
			var workerClaimed = false;
			var populates = 0;
			var reloads = 0;
			M<ICallsService>().Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>())).ReturnsAsync(() =>
			{
				if (!workerClaimed)
					return _stored;
				// The first reload meets the live claim; the next one sees how the worker ended it.
				return reloads++ == 0
					? new Call { CallId = CallId, DepartmentId = DepartmentId, State = (int)CallStates.Active, DispatchOn = dueUtc, HasBeenDispatched = true, DispatchClaimedOn = DateTime.UtcNow }
					: new Call { CallId = CallId, DepartmentId = DepartmentId, State = (int)CallStates.Active, DispatchOn = dueUtc, HasBeenDispatched = completed };
			});
			M<ICallsService>().Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				// The posted model is populated first, then the call the edit saves: the worker claims after that read.
				.Callback(() => workerClaimed = ++populates >= 2)
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) => c);
			var department = await M<IDepartmentsService>().Object.GetDepartmentByIdAsync(DepartmentId, false);
			var model = UpdateCallForm();
			model.ScheduleDispatchDate = Resgrid.Framework.DateTimeHelpers.GetLocalDateTime(dueUtc, department.TimeZone);

			var result = await Build().UpdateCall(model, Form(), CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			reloads.Should().Be(2, "the edit re-read the call until the claim ended");
			_saved.HasBeenDispatched.Should().Be(completed, completed ? "the worker paged the call" : "the worker gave the claim back, so it still owes the page");
		}

		#endregion Linked calls on New Call and Update Call

		#region Custom fields markup

		[Test]
		public void The_new_call_forms_custom_fields_markup_is_never_bound_from_the_form()
		{
			typeof(NewCallView).GetProperty(nameof(NewCallView.UdfFormHtml))!
				.GetCustomAttribute<BindNeverAttribute>().Should().NotBeNull("the pages write it out raw; only the renderer sets it");
		}

		[Test]
		public async Task A_refused_edit_does_not_echo_posted_custom_fields_markup()
		{
			// No custom fields in the department, so nothing replaces what was bound.
			Stored();
			var model = UpdateCallForm();
			model.UdfFormHtml = "<script>alert(1)</script>";
			model.Call.DestinationPoiId = 999;
			var controller = Build();

			var result = await controller.UpdateCall(model, Form(), CancellationToken.None);

			result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<UpdateCallView>().Which.UdfFormHtml.Should().BeNull();
		}

		#endregion Custom fields markup

		private static string Read(params string[] parts)
		{
			var directory = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			Assert.That(directory, Is.Not.Null, "the repository root should be locatable from the test directory");
			return System.IO.File.ReadAllText(System.IO.Path.Combine(directory!.FullName, "Web", "Resgrid.Web", System.IO.Path.Combine(parts)));
		}
	}
}
