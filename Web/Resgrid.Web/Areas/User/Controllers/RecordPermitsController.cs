using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Records;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>RMS-5 permits and plan review (RMS plan section 4.3): permit types, applications, the state machine, review cycles, conditions and the fee reference.</summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Record_View)]
	public class RecordPermitsController : RecordsPreventionMvcControllerBase
	{
		private readonly IRecordsPermitsService _permits;
		private readonly IRecordsOccupancyService _occupancies;
		private readonly IFireProtectionService _fire;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly ISignaturePointService _signaturePoints;

		public RecordPermitsController(IRecordsPermitsService permits, IRecordsOccupancyService occupancies, IRecordsCutoverService cutover, IFeatureToggleService featureToggles,
			IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records> localizer, IFireProtectionService fire, IDepartmentsService departments, IUserProfileService profiles,
			ISignaturePointService signaturePoints)
			: base(cutover, featureToggles, localizer)
		{
			_signaturePoints = signaturePoints;
			_permits = permits;
			_occupancies = occupancies;
			_fire = fire;
			_departments = departments;
			_profiles = profiles;
		}

		/// <summary>
		/// Active members for the operator / authorizer pickers, plus each id in <paramref name="keep"/> (the permit's current assignments)
		/// even when that member is no longer active: without its option the select would post the blank placeholder and an unrelated
		/// edit would clear the assignment. Choosing "-" still clears it on purpose.
		/// </summary>
		private async Task<List<SelectListItem>> MembersAsync(params string[] keep)
		{
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();
			string Name(string userId) => profiles.TryGetValue(userId, out var p) && p?.FullName != null ? p.FullName.AsFirstNameLastName : userId;
			var members = ((await _departments.GetAllMembersForDepartmentAsync(DepartmentId)) ?? new List<DepartmentMember>())
				.Where(m => Resgrid.Model.Helpers.DepartmentMemberStateHelper.IsActiveMember(m, DepartmentId))
				.Select(m => new SelectListItem { Value = m.UserId, Text = Name(m.UserId) })
				.ToList();
			foreach (var userId in (keep ?? Array.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				if (!members.Any(m => string.Equals(m.Value, userId, StringComparison.OrdinalIgnoreCase)))
					members.Add(new SelectListItem { Value = userId, Text = Name(userId) });
			return new[] { new SelectListItem { Value = "", Text = "-" } }.Concat(members.OrderBy(i => i.Text, StringComparer.CurrentCultureIgnoreCase)).ToList();
		}

		/// <summary>e-Sign §20: a permit is issued by signing it (the PermitIssuance signature point) whenever that point is registered.</summary>
		private bool IssueBySignature => _signaturePoints.IsRegistered(SignatureSubjectKinds.PermitIssuance);

		/// <summary>Hot work: record when the work ended; with fire protection on and a watch type on the permit type, go start the post-work watch.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> WorkCompleted(string id, string completedOn, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				// The completion time is set once (a later different time is refused), so a blank or unreadable value is an error rather
				// than "now": the manager must be able to record the real time.
				var completed = ParseEnteredUtc(completedOn) ?? throw new ArgumentException(Localizer["InvalidDate"].Value);
				var permit = await _permits.RecordWorkCompletedAsync(DepartmentId, UserId, id, completed, cancellationToken);
				Notify("PermitSaved");
				var aggregate = await _permits.GetAsync(DepartmentId, UserId, id);
				if (string.IsNullOrWhiteSpace(permit.FireWatchId) && !string.IsNullOrWhiteSpace(aggregate?.Type?.FireWatchTypeId) && await _fire.IsAvailableAsync(DepartmentId)
					&& await _fire.CanManageAsync(new Resgrid.Model.FireProtection.FireProtectionActor { DepartmentId = DepartmentId, UserId = UserId }))
					return RedirectToAction("NewWatch", "FireProtection", new { area = "User", source = "Permit", permitId = id });
			}
			catch (Exception ex) { var f = Fail(ex); if (f != null) return f; }
			return RedirectToAction(nameof(Details), new { id });
		}

		private const string Flag = FeatureFlagKeys.RecordsPreventionPermits;

		[HttpGet]
		public async Task<IActionResult> Index(int? state = null, string typeId = null, bool expiring = false, int page = 1, string number = null)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var model = Prepare(new RecordPermitsIndexView { State = state, PermitTypeId = typeId, ExpiringOnly = expiring, Number = IdentifierSearchKeys.FilterSearch(number), Page = Math.Max(1, page) });
				var query = new RmsPermitQuery { States = state.HasValue ? new List<int> { state.Value } : null, PermitTypeId = typeId, ExpiresBefore = expiring ? DateTime.UtcNow.AddDays(30) : (DateTime?)null, Number = model.Number, Skip = (model.Page - 1) * model.PageSize, Take = model.PageSize };
				model.Permits = await _permits.ListAsync(DepartmentId, UserId, query);
				model.Total = await _permits.CountAsync(DepartmentId, UserId, query);
				model.Types = await _permits.GetTypesAsync(DepartmentId, UserId, true);
				await PopulateOccupancyNamesAsync(model.OccupancyNames, model.Permits.Select(p => p.RmsOccupancyId));
				return View(model);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		[HttpGet]
		public async Task<IActionResult> Details(string id)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var aggregate = await _permits.GetAsync(DepartmentId, UserId, id);
				if (aggregate == null) return NotFound();
				var details = Prepare(new RecordPermitDetailsView { Aggregate = aggregate, IssueBySignature = IssueBySignature });
				var permit = aggregate.Permit;
				var profiles = await _profiles.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();
				foreach (var memberId in new[] { permit.OperatorUserId, permit.AuthorizedByUserId, permit.ReviewedByUserId, permit.IssuedByUserId }.Concat((aggregate.PlanReviews ?? new List<RmsPlanReview>()).Select(r => r.ReviewerUserId)).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
					details.Names[memberId] = profiles.TryGetValue(memberId, out var profile) && profile != null ? profile.FullName.AsFirstNameLastName : memberId;
				details.FireProtectionAvailable = await _fire.IsAvailableAsync(DepartmentId);
				if (details.FireProtectionAvailable && !string.IsNullOrWhiteSpace(permit.FireWatchId))
				{
					try { details.Watch = (await _fire.WatchAsync(new Resgrid.Model.FireProtection.FireProtectionActor { DepartmentId = DepartmentId, UserId = UserId }, permit.FireWatchId)).Watch; }
					catch (Resgrid.Model.FireProtection.FireProtectionException) { details.Watch = null; }
				}
				return View(details);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Edit(string id = null, string occupancyId = null)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var model = Prepare(new RecordPermitEditView());
				if (!string.IsNullOrWhiteSpace(id))
				{
					var aggregate = await _permits.GetAsync(DepartmentId, UserId, id);
					if (aggregate == null) return NotFound();
					model.Permit = aggregate.Permit;
				}
				else if (!string.IsNullOrWhiteSpace(occupancyId)) model.Permit.RmsOccupancyId = occupancyId;
				await PopulateEditAsync(model);
				return View(model);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Edit(RecordPermitEditView model, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var saved = model.IsNew
					? await _permits.ApplyAsync(DepartmentId, UserId, model.Permit, cancellationToken)
					: await _permits.UpdateAsync(DepartmentId, UserId, model.Permit, cancellationToken);
				Notify("PermitSaved");
				return RedirectToAction(nameof(Details), new { id = saved.RmsPermitId });
			}
			catch (Exception ex)
			{
				var failure = Fail(ex);
				if (failure != null) return failure;
				Prepare(model);
				model.ErrorMessage = TempData["RecordsError"] as string;
				await PopulateEditAsync(model);
				return View(model);
			}
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Transition(string id, int target, string reason, string effectiveOn, string expiresOn, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			// e-Sign §20: issuing is an L2 signature (the PermitIssuance point on the permit page); this form issues nothing.
			if (target == (int)RmsPermitState.Issued && IssueBySignature)
			{
				NotifyError(Localizer["PermitIssueBySignature"].Value);
				return RedirectToAction(nameof(Details), new { id });
			}
			try { await _permits.TransitionAsync(DepartmentId, UserId, id, (RmsPermitState)target, reason, DateTime.TryParse(effectiveOn, out var effective) ? effective.Date : (DateTime?)null, DateTime.TryParse(expiresOn, out var expires) ? expires.Date : (DateTime?)null, cancellationToken); Notify("PermitTransitioned"); }
			catch (Exception ex) { var f = Fail(ex); if (f != null) return f; }
			return RedirectToAction(nameof(Details), new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> PlanReview(string id, int outcome, string comments, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try { await _permits.RecordPlanReviewAsync(DepartmentId, UserId, id, (RmsPlanReviewOutcome)outcome, comments, cancellationToken); Notify("PlanReviewRecorded"); }
			catch (Exception ex) { var f = Fail(ex); if (f != null) return f; }
			return RedirectToAction(nameof(Details), new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Fee(string id, decimal amount, string invoiceReference, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try { await _permits.RecordFeePaidAsync(DepartmentId, UserId, id, amount, invoiceReference, cancellationToken); Notify("FeeRecorded"); }
			catch (Exception ex) { var f = Fail(ex); if (f != null) return f; }
			return RedirectToAction(nameof(Details), new { id });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Types(string id = null)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var model = Prepare(new RecordPermitTypesView { Types = await _permits.GetTypesAsync(DepartmentId, UserId, true) });
				if (!string.IsNullOrWhiteSpace(id)) model.Editing = model.Types.FirstOrDefault(t => t.RmsPermitTypeId == id) ?? model.Editing;
				if (await _fire.IsAvailableAsync(DepartmentId))
				{
					// Active watch types, plus the one this permit type already links to even when it was deactivated since: without its
					// option the select would post "Not hot work" and an unrelated edit would drop the link.
					var linked = model.Editing?.FireWatchTypeId;
					model.WatchTypes = (await _fire.WatchTypesAsync(new Resgrid.Model.FireProtection.FireProtectionActor { DepartmentId = DepartmentId, UserId = UserId }, true))
						.Where(t => t.IsActive || string.Equals(t.Id, linked, StringComparison.OrdinalIgnoreCase))
						.Select(t => new SelectListItem { Value = t.Id, Text = t.Name }).ToList();
					if (!string.IsNullOrWhiteSpace(linked) && !model.WatchTypes.Any(t => string.Equals(t.Value, linked, StringComparison.OrdinalIgnoreCase)))
						model.WatchTypes.Add(new SelectListItem { Value = linked, Text = linked });
				}
				return View(model);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> SaveType(RecordPermitTypesView model, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try { await _permits.SaveTypeAsync(DepartmentId, UserId, model.Editing, cancellationToken); Notify("PermitTypeSaved"); return RedirectToAction(nameof(Types)); }
			catch (Exception ex) { return Fail(ex) ?? RedirectToAction(nameof(Types), new { id = model.Editing?.RmsPermitTypeId }); }
		}

		private async Task PopulateEditAsync(RecordPermitEditView model)
		{
			model.Types = (await _permits.GetTypesAsync(DepartmentId, UserId, false)).Select(t => new SelectListItem { Value = t.RmsPermitTypeId, Text = t.Name, Selected = t.RmsPermitTypeId == model.Permit?.RmsPermitTypeId }).ToList();
			model.Members = await MembersAsync(model.Permit?.OperatorUserId, model.Permit?.AuthorizedByUserId);
			try
			{
				model.Occupancies = new[] { new SelectListItem { Value = "", Text = "-" } }
					.Concat((await _occupancies.ListAsync(DepartmentId, UserId, new RmsOccupancyQuery { Take = 2000 })).OrderBy(o => o.Name).Select(o => new SelectListItem { Value = o.RmsOccupancyId, Text = (o.OccupancyNumber + " " + o.Name + " - " + o.AddressText).Trim(), Selected = o.RmsOccupancyId == model.Permit?.RmsOccupancyId }))
					.ToList();
			}
			catch (RecordsModuleDisabledException) { }
		}

		private async Task PopulateOccupancyNamesAsync(Dictionary<string, string> map, IEnumerable<string> ids)
		{
			var wanted = new HashSet<string>(ids.Where(i => !string.IsNullOrWhiteSpace(i)), StringComparer.Ordinal);
			if (wanted.Count == 0) return;
			try
			{
				foreach (var o in await _occupancies.ListAsync(DepartmentId, UserId, new RmsOccupancyQuery { Take = 2000 }))
					if (wanted.Contains(o.RmsOccupancyId)) map[o.RmsOccupancyId] = (o.OccupancyNumber + " " + o.Name).Trim();
			}
			catch (RecordsModuleDisabledException) { }
		}
	}

	/// <summary>RMS-5 community risk reduction activities (RMS plan section 4.3), including the smoke / CO alarm counts (M0284).</summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Record_View)]
	public class RecordCrrController : RecordsPreventionMvcControllerBase
	{
		private readonly IRecordsCrrService _crr;
		private readonly IRecordsOccupancyService _occupancies;
		private readonly IRecordsAlarmRequestsService _alarmRequests;
		private readonly ICallsService _calls;
		private readonly IRecordsAuthorizationService _authorization;

		public RecordCrrController(IRecordsCrrService crr, IRecordsOccupancyService occupancies, IRecordsCutoverService cutover, IFeatureToggleService featureToggles,
			IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records> localizer, IRecordsAlarmRequestsService alarmRequests, ICallsService calls,
			IRecordsAuthorizationService authorization) : base(cutover, featureToggles, localizer)
		{
			_crr = crr;
			_occupancies = occupancies;
			_alarmRequests = alarmRequests;
			_calls = calls;
			_authorization = authorization;
		}

		private const string Flag = FeatureFlagKeys.RecordsPreventionCrr;

		[HttpGet]
		public async Task<IActionResult> Index(string start = null, string end = null)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var model = Prepare(new RecordCrrIndexView { Start = ParseUtc(start) ?? Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ToUtc(Resgrid.Web.Helpers.DepartmentTime.From(ViewData).Today.AddDays(-90)), End = ParseUtc(end) ?? Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ToUtc(Resgrid.Web.Helpers.DepartmentTime.From(ViewData).Today.AddDays(1)) });
				model.Activities = await _crr.ListAsync(DepartmentId, UserId, model.Start, model.End, 500);
				model.Summary = await _crr.GetSummaryAsync(DepartmentId, UserId, model.Start, model.End);
				return View(model);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		/// <summary>New or existing activity. From an occupancy or a call the form opens as an alarm installation there.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Edit(string id = null, string occupancyId = null, int? callId = null)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				var model = Prepare(new RecordCrrEditView());
                model.Activity.OccurredOn = Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ToUtc(Resgrid.Web.Helpers.DepartmentTime.From(ViewData).Today);
				if (!string.IsNullOrWhiteSpace(id))
				{
					var activity = await _crr.GetAsync(DepartmentId, UserId, id);
					if (activity == null) return NotFound();
					model.Activity = activity;
				}
				else
				{
					if (!string.IsNullOrWhiteSpace(occupancyId))
					{
						model.Activity.RmsOccupancyId = occupancyId;
						model.Activity.Kind = (int)RmsCrrActivityKind.SmokeAlarmInstallation;
						model.ReturnOccupancyId = occupancyId;
					}
					if (callId.HasValue)
					{
						var call = await ReadableCallAsync(callId.Value);
						if (call != null)
						{
							model.Activity.CallId = call.CallId;
							model.Activity.Kind = (int)RmsCrrActivityKind.SmokeAlarmInstallation;
							if (!ProtectedDataEnvelope.HasEnvelopePrefix(call.Address))
								model.Activity.LocationText = call.Address;
							model.Activity.Title = Localizer["AlarmLeftDuringCall"].Value + " " + (string.IsNullOrWhiteSpace(call.Number) ? call.CallId.ToString() : call.Number);
						}
					}
				}
				await PopulateAsync(model);
				return View(model);
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Edit(RecordCrrEditView model, string occurredOn, int? callId, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try
			{
				model.Activity.OccurredOn = ParseEnteredUtc(occurredOn) ?? model.Activity.OccurredOn;
				model.Activity.CallId = callId;
				await _crr.SaveAsync(DepartmentId, UserId, model.Activity, cancellationToken);
				Notify("CrrSaved");
				if (!string.IsNullOrWhiteSpace(model.ReturnOccupancyId))
					return RedirectToAction("Details", "RecordOccupancies", new { area = "User", id = model.ReturnOccupancyId });
				return RedirectToAction(nameof(Index));
			}
			catch (Exception ex)
			{
				var failure = Fail(ex);
				if (failure != null) return failure;
				Prepare(model);
				model.ErrorMessage = TempData["RecordsError"] as string;
				await PopulateAsync(model);
				return View(model);
			}
		}

		[HttpPost, ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Record_PreventionAdmin)]
		public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
		{
			if (!await ModuleOnAsync(Flag)) return NotFound();
			try { await _crr.DeleteAsync(DepartmentId, UserId, id, cancellationToken); Notify("CrrDeleted"); }
			catch (Exception ex) { var f = Fail(ex); if (f != null) return f; }
			return RedirectToAction(nameof(Index));
		}

		private async Task<Call> ReadableCallAsync(int callId)
		{
			var call = await _calls.GetCallByIdAsync(callId);
			return call != null && !call.IsDeleted && await _authorization.CanReadSourceCallAsync(UserId, DepartmentId, call) ? call : null;
		}

		private async Task PopulateAsync(RecordCrrEditView model)
		{
			try
			{
				model.Occupancies = new[] { new SelectListItem { Value = "", Text = "-" } }
					.Concat((await _occupancies.ListAsync(DepartmentId, UserId, new RmsOccupancyQuery { Take = 2000 })).OrderBy(o => o.Name).Select(o => new SelectListItem { Value = o.RmsOccupancyId, Text = (o.OccupancyNumber + " " + o.Name).Trim(), Selected = o.RmsOccupancyId == model.Activity?.RmsOccupancyId }))
					.ToList();
			}
			catch (RecordsModuleDisabledException) { }
			if (!string.IsNullOrWhiteSpace(model.Activity?.RmsCrrAlarmRequestId))
				model.AlarmRequest = await _alarmRequests.GetAsync(DepartmentId, UserId, model.Activity.RmsCrrAlarmRequestId);
		}
	}
}
