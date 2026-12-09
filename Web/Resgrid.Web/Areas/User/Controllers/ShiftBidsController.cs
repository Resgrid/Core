using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Web.Areas.User.Models.ShiftBids;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts-scheduling-modernization-plan.md §4.16, SM8): my bid rounds and my turn (pick or finish),
	/// the rounds a manager runs (set up, open, pause, resume, close, cancel; skip a bidder, extend a turn, void a pick, pick or finish on a
	/// bidder's behalf) with a live board, and the seniority list (dates, list numbers, ranks and their order, the tie-breaks). The pages 404
	/// while Workforce.Pro or Workforce.Bids is off; a lapsed add-on leaves them read-only. Plain forms with post-redirect-get; a refused
	/// command comes back as a message on the page it was sent from. IShiftBidService enforces every rule (gate, seat, permission, turn).
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftBidsController : SecureBaseController
	{
		public const string ErrorKey = "ShiftBidsError";
		public const string MessageKey = "ShiftBidsMessage";
		public const string ShellKey = "ShiftBidsShell";

		private readonly IShiftBidService _bids;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftBids.ShiftBids> _strings;
		private readonly IShiftsService _shifts;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IShiftPositionsService _positions;
		private readonly IShiftRotationService _rotations;
		private readonly ITimeOffService _timeOff;

		private ShiftBidModuleAccess _access;

		public ShiftBidsController(IShiftBidService bids, IWorkforceProAccessService workforcePro, IStringLocalizer<Resgrid.Localization.Areas.User.ShiftBids.ShiftBids> strings,
			IShiftsService shifts, IDepartmentGroupsService groups, IPersonnelRolesService roles, IShiftPositionsService positions, IShiftRotationService rotations,
			ITimeOffService timeOff)
		{
			_bids = bids; _workforcePro = workforcePro; _strings = strings; _shifts = shifts; _groups = groups; _roles = roles; _positions = positions;
			_rotations = rotations; _timeOff = timeOff;
		}

		// ---------------------------------------------------------------- request plumbing

		internal ShiftBidActor Actor => new ShiftBidActor
		{
			DepartmentId = DepartmentId, UserId = UserId, IpAddress = RequestIp(),
			UserAgent = Request?.Headers["User-Agent"].ToString() is { Length: > 0 } agent ? (agent.Length > 500 ? agent.Substring(0, 500) : agent) : null
		};

		private string RequestIp()
		{
			if (Request == null) return null;
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private ShiftBidModuleAccess Access => _access ?? new ShiftBidModuleAccess();
		private DepartmentTime Time => DepartmentTime.From(ViewData);

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			// Workforce Pro (§11.3): invisible while Workforce.Pro is off; the service adds the Workforce.Bids child flag.
			var workforcePro = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (workforcePro == null || !workforcePro.Offered)
			{
				context.Result = NotFound();
				return;
			}
			_access = await _bids.GetAccessAsync(Actor);
			if (_access == null || !_access.Offered)
			{
				context.Result = NotFound();
				return;
			}

			ViewData[ShellKey] = new ShiftBidShellView
			{
				Access = _access,
				GraceEndsUtc = _access.IsDepartmentAdmin && _access.InDunningGrace ? workforcePro.GraceEndsUtc : null,
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string
			};

			var executed = await next();
			if (executed?.Exception is not ShiftBidException ex || executed.ExceptionHandled)
				return;

			executed.ExceptionHandled = true;
			var action = context.RouteData?.Values["action"]?.ToString();
			if (string.Equals(action, nameof(RoundState), StringComparison.OrdinalIgnoreCase))
			{
				// The live board's poll reads JSON: a refusal is its status code (no flash, no redirect to a page), so the board stops and says why.
				executed.Result = StatusCode(ex.StatusCode);
				return;
			}
			if (IsGet && (ex.StatusCode == 404 || string.Equals(action, "Index", StringComparison.OrdinalIgnoreCase)))
			{
				executed.Result = ex.StatusCode == 404 ? NotFound() : StatusCode(ex.StatusCode);
				return;
			}
			Flash(error: Message(ex));
			executed.Result = IsGet ? RedirectToAction("Index") : BackOrIndex();
		}

		private bool IsGet => string.Equals(Request?.Method, "GET", StringComparison.OrdinalIgnoreCase);

		/// <summary>A refusal's localized message ("Error{code}"; SlotsFull names the full days), or the generic one.</summary>
		internal string Message(ShiftBidException ex)
		{
			var text = Message(ex?.Code);
			if (ex?.FullDays != null && ex.FullDays.Count > 0)
				text += " " + string.Join(", ", ex.FullDays.Take(14).Select(d => d.ToString("d", CultureInfo.CurrentCulture)));
			return text;
		}

		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _strings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _strings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
		}

		/// <summary>Back to the bids page the form was posted from (same host), else my rounds.</summary>
		private IActionResult BackOrIndex()
		{
			var back = Request?.Headers.Referer.ToString();
			if (!string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
			    && uri.AbsolutePath.StartsWith("/User/ShiftBids", StringComparison.OrdinalIgnoreCase))
				return Redirect(uri.PathAndQuery);
			return RedirectToAction("Index");
		}

		private void Section(string section, string title = null)
		{
			ViewData["ShiftBidsSection"] = section;
			if (title != null) ViewData["Title"] = title;
		}

		private static DateTime? ParseDate(string value) =>
			DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 1900 and <= 2200 ? d.Date : null;

		/// <summary>A local date-time input (the department's time) as UTC; null when blank or unreadable. DepartmentTime.Parse already converts
		/// the department's time to UTC, so the value is converted exactly once.</summary>
		private DateTime? ParseLocal(string value)
		{
			if (string.IsNullOrWhiteSpace(value)) return null;
			var utc = Time?.Parse(value);
			if (utc == null || utc.Value.Year < 1900 || utc.Value.Year > 2200) return null;
			return DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc);
		}

		// ---------------------------------------------------------------- my rounds and my turn

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			Section("Mine", L("MyBids"));
			return View(await _bids.GetMyRoundsAsync(Actor));
		}

		[HttpGet]
		public async Task<IActionResult> Turn(string id)
		{
			Section("Mine", L("MyTurn"));
			var view = await _bids.GetTurnAsync(Actor, id);
			ViewData["Subtitle"] = view.Round?.Name;
			return View(view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Pick(string roundId, string optionId, string startDate, string endDate, string requestId, string onBehalfOf)
		{
			var result = await _bids.PickAsync(Actor, new BidPickInput
			{
				RoundId = roundId, OptionId = string.IsNullOrWhiteSpace(optionId) ? null : optionId, StartDate = ParseDate(startDate), EndDate = ParseDate(endDate),
				RequestId = requestId, OnBehalfOfUserId = string.IsNullOrWhiteSpace(onBehalfOf) ? null : onBehalfOf
			});
			Flash(message: result.LaborWarnings > 0 ? string.Format(CultureInfo.CurrentCulture, L("PickedWithWarnings"), result.LaborWarnings) : L("Picked"));
			return string.IsNullOrWhiteSpace(onBehalfOf) ? RedirectToAction("Turn", new { id = roundId }) : RedirectToAction("Round", new { id = roundId });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Finish(string roundId, string onBehalfOf)
		{
			await _bids.FinishTurnAsync(Actor, roundId, string.IsNullOrWhiteSpace(onBehalfOf) ? null : onBehalfOf);
			Flash(message: L("TurnFinished"));
			return string.IsNullOrWhiteSpace(onBehalfOf) ? RedirectToAction("Turn", new { id = roundId }) : RedirectToAction("Round", new { id = roundId });
		}

		// ---------------------------------------------------------------- rounds (managers)

		[HttpGet]
		public async Task<IActionResult> Rounds(bool all = false)
		{
			Section("Rounds", L("Rounds"));
			return View(new ShiftBidRoundsPageView { Access = Access, IncludeFinished = all, Rounds = await _bids.GetRoundsAsync(Actor, all) });
		}

		[HttpGet]
		public async Task<IActionResult> Round(string id)
		{
			Section("Rounds", L("Round"));
			var view = await _bids.GetRoundAsync(Actor, id);
			ViewData["Subtitle"] = view.Round?.Name;
			return View(new ShiftBidRoundPageView { View = view, Stamp = Stamp(view), OnTurn = view.Bidders.Where(b => b.State == ShiftBidderStates.OnTurn).ToList() });
		}

		/// <summary>The board polls this: a stamp that changes whenever the round, a bidder or the ledger changes (the page reloads then).</summary>
		[HttpGet]
		public async Task<IActionResult> RoundState(string id)
		{
			var view = await _bids.GetRoundAsync(Actor, id);
			return Json(new { stamp = Stamp(view) });
		}

		private static string Stamp(BidRoundView view) =>
			view?.Round == null ? string.Empty
				: string.Join(":", view.Round.Revision, view.Picks.Count, view.Bidders.Sum(b => b.Revision), view.Round.Status);

		[HttpGet]
		public async Task<IActionResult> Edit(string id = null)
		{
			// The form lists the department's roles, positions and relief rules: managers only, for a new round as for an existing one.
			RequireManageRead();
			Section("Rounds", string.IsNullOrWhiteSpace(id) ? L("NewRound") : L("EditRound"));
			var page = new ShiftBidEditPageView();
			if (!string.IsNullOrWhiteSpace(id))
			{
				var view = await _bids.GetRoundAsync(Actor, id);
				page.Form = FormOf(view.Round, view.Options);
				page.IsDraft = view.Round.IsDraft;
				page.Status = (ShiftBidRoundStatuses)view.Round.Status;
			}
			await FillChoicesAsync(page);
			return View(page);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Edit(BidRoundForm form)
		{
			form ??= new BidRoundForm();
			var input = InputOf(form);
			try
			{
				var saved = await _bids.SaveRoundAsync(Actor, input);
				Flash(message: L("RoundSaved"));
				return RedirectToAction("Round", new { id = saved.Id });
			}
			catch (ShiftBidException ex) when (ex.StatusCode == 400)
			{
				// A refused round keeps what the manager entered: the form comes back with the message, not a blank one.
				return await RedisplayAsync(form, Message(ex));
			}
		}

		/// <summary>Managers only (the round pages' read gate); a refusal is handled like the service's.</summary>
		private void RequireManageRead()
		{
			if (!Access.HoldsManagePermission) throw new ShiftBidException(403, ShiftBidCodes.PermissionRequired);
		}

		/// <summary>The round form again with the submitted values, its choices rebuilt from them and <paramref name="error"/> shown.</summary>
		private async Task<IActionResult> RedisplayAsync(BidRoundForm form, string error)
		{
			Section("Rounds", string.IsNullOrWhiteSpace(form.RoundId) ? L("NewRound") : L("EditRound"));
			form.AudienceGroupIds ??= new List<int>();
			form.AudienceShiftIds ??= new List<int>();
			form.AudienceRoleIds ??= new List<int>();
			form.OptionKeys ??= new List<string>();
			var page = new ShiftBidEditPageView { Form = form };
			if (!string.IsNullOrWhiteSpace(form.RoundId))
			{
				var view = await _bids.GetRoundAsync(Actor, form.RoundId);
				page.IsDraft = view.Round.IsDraft;
				page.Status = (ShiftBidRoundStatuses)view.Round.Status;
			}
			foreach (var key in form.OptionKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct())
				if (Capacity(key) is int capacity)
					ViewData["cap." + key] = capacity;
			await FillChoicesAsync(page);
			if (ViewData[ShellKey] is ShiftBidShellView shell)
				shell.Error = error;
			return View("Edit", page);
		}

		/// <summary>The places entered beside an offered choice ("cap.{key}"), when positive.</summary>
		private int? Capacity(string key) =>
			Request != null && Request.HasFormContentType && int.TryParse(Request.Form["cap." + key].ToString(), out var c) && c > 0 ? c : null;

		private BidRoundForm FormOf(WorkforceBidRound r, IEnumerable<BidOptionView> options)
		{
			var form = new BidRoundForm
			{
				RoundId = r.Id, Revision = r.Revision, Name = r.Name, Kind = (ShiftBidRoundKinds)r.Kind, OrderMode = (ShiftBidOrderModes)r.OrderMode,
				LaneMode = (ShiftBidLaneModes)r.LaneMode, AudienceKind = (ShiftBidAudienceKinds)r.AudienceKind, OpensOn = Time?.Input(r.OpensOn), ClosesOn = Time?.Input(r.ClosesOn),
				TurnMinutes = r.TurnMinutes, TimeoutBehavior = (ShiftBidTimeoutBehaviors)r.TimeoutBehavior, PicksPerMember = r.PicksPerMember,
				PeriodStart = r.PeriodStart?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), PeriodEnd = r.PeriodEnd?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
				ApplyFrom = r.ApplyFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TimeOffTypeId = r.TimeOffTypeId, MinDaysPerPick = r.MinDaysPerPick,
				MaxDaysPerPick = r.MaxDaysPerPick, MaxDaysPerMember = r.MaxDaysPerMember, SlotScope = (ShiftBidSlotScopes)r.SlotScope, SlotLimitPerDay = r.SlotLimitPerDay,
				CountExistingTimeOff = r.CountExistingTimeOff, ReliefRuleId = r.ReliefRuleId, Notify = r.Notify
			};
			var ids = r.AudienceIdList().ToList();
			switch ((ShiftBidAudienceKinds)r.AudienceKind)
			{
				case ShiftBidAudienceKinds.Groups: form.AudienceGroupIds = ids; break;
				case ShiftBidAudienceKinds.Shifts: form.AudienceShiftIds = ids; break;
				case ShiftBidAudienceKinds.Roles: form.AudienceRoleIds = ids; break;
			}
			foreach (var o in options ?? Enumerable.Empty<BidOptionView>())
			{
				// A relief group is keyed by its rule ("r:{rule}:{group}"), so the draft's groups and places survive an edit that keeps the rule.
				var key = o.ShiftPositionId.HasValue ? "p:" + o.ShiftId + ":" + o.ShiftPositionId
					: o.ReliefGroup.HasValue ? (r.ReliefRuleId.HasValue ? "r:" + r.ReliefRuleId + ":" + o.ReliefGroup : null)
					: o.ShiftId.HasValue ? "s:" + o.ShiftId + ":" + (o.GroupId ?? 0) : null;
				if (key == null) continue;
				form.OptionKeys.Add(key);
				if (o.Capacity.HasValue)
					ViewData["cap." + key] = o.Capacity;
			}
			return form;
		}

		private BidRoundInput InputOf(BidRoundForm form)
		{
			var input = new BidRoundInput
			{
				RoundId = string.IsNullOrWhiteSpace(form.RoundId) ? null : form.RoundId, Revision = form.Revision, Name = form.Name, Kind = form.Kind, OrderMode = form.OrderMode,
				LaneMode = form.LaneMode, AudienceKind = form.AudienceKind, OpensOn = ParseLocal(form.OpensOn), ClosesOn = ParseLocal(form.ClosesOn), TurnMinutes = form.TurnMinutes,
				TimeoutBehavior = form.TimeoutBehavior, PicksPerMember = form.PicksPerMember, PeriodStart = ParseDate(form.PeriodStart), PeriodEnd = ParseDate(form.PeriodEnd),
				ApplyFrom = ParseDate(form.ApplyFrom), TimeOffTypeId = form.TimeOffTypeId, MinDaysPerPick = form.MinDaysPerPick, MaxDaysPerPick = form.MaxDaysPerPick,
				MaxDaysPerMember = form.MaxDaysPerMember, SlotScope = form.SlotScope, SlotLimitPerDay = form.SlotLimitPerDay, CountExistingTimeOff = form.CountExistingTimeOff,
				ReliefRuleId = form.ReliefRuleId, Notify = form.Notify
			};
			input.AudienceIds = form.AudienceKind switch
			{
				ShiftBidAudienceKinds.Groups => form.AudienceGroupIds ?? new List<int>(),
				ShiftBidAudienceKinds.Shifts => form.AudienceShiftIds ?? new List<int>(),
				ShiftBidAudienceKinds.Roles => form.AudienceRoleIds ?? new List<int>(),
				_ => new List<int>()
			};
			// A relief round sends the groups it kept only while its rule is the one they belong to: another rule offers all of its groups.
			var prefix = form.Kind == ShiftBidRoundKinds.Position ? "p:" : form.Kind == ShiftBidRoundKinds.ShiftAssignment ? "s:"
				: form.Kind == ShiftBidRoundKinds.ReliefDay && form.ReliefRuleId.HasValue ? "r:" + form.ReliefRuleId.Value.ToString(CultureInfo.InvariantCulture) + ":" : null;
			if (prefix != null)
				foreach (var key in (form.OptionKeys ?? new List<string>()).Where(k => k != null && k.StartsWith(prefix, StringComparison.Ordinal)).Distinct())
				{
					var parts = key.Split(':');
					if (parts.Length != 3 || !int.TryParse(parts[1], out var shiftId) || !int.TryParse(parts[2], out var second)) continue;
					var capacity = Capacity(key);
					input.Options.Add(prefix == "p:" ? new BidOptionInput { ShiftId = shiftId, ShiftPositionId = second, Capacity = capacity }
						: prefix == "s:" ? new BidOptionInput { ShiftId = shiftId, GroupId = second > 0 ? second : null, Capacity = capacity }
						: new BidOptionInput { ReliefGroup = second, Capacity = capacity });
				}
			return input;
		}

		/// <summary>The form's pickers: groups, assigned shifts (and their groups), roles, time-off types, relief rules and positions.</summary>
		private async Task FillChoicesAsync(ShiftBidEditPageView page)
		{
			var selected = new HashSet<string>(page.Form.OptionKeys ?? new List<string>(), StringComparer.Ordinal);
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var groupNames = groups.ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			page.Groups = groups.Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), page.Form.AudienceGroupIds.Contains(g.DepartmentGroupId))).ToList();
			page.Roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(r => new SelectListItem(r.Name, r.PersonnelRoleId.ToString(CultureInfo.InvariantCulture), page.Form.AudienceRoleIds.Contains(r.PersonnelRoleId))).ToList();
			try
			{
				page.TimeOffTypes = (await _timeOff.GetTypesAsync(DepartmentId) ?? new List<TimeOffType>())
					.Select(t => new SelectListItem(t.Name, t.TimeOffTypeId.ToString(CultureInfo.InvariantCulture), page.Form.TimeOffTypeId == t.TimeOffTypeId)).ToList();
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); }

			var shifts = (await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				.Where(s => s.AssignmentType == (int)ShiftAssignmentTypes.Assigned).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			page.Shifts = shifts.Select(s => new SelectListItem(s.Name, s.ShiftId.ToString(CultureInfo.InvariantCulture), page.Form.AudienceShiftIds.Contains(s.ShiftId))).ToList();
			foreach (var shift in shifts)
			{
				var full = shift.Groups == null ? await _shifts.GetShiftByIdAsync(shift.ShiftId) : shift;
				var shiftGroups = (full?.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId).Distinct().ToList();
				if (shiftGroups.Count == 0)
					page.ShiftChoices.Add(Choice("s:" + shift.ShiftId + ":0", shift.Name, selected));
				foreach (var groupId in shiftGroups)
					page.ShiftChoices.Add(Choice("s:" + shift.ShiftId + ":" + groupId, shift.Name + " · " + (groupNames.TryGetValue(groupId, out var n) ? n : "#" + groupId), selected));
				foreach (var position in (await _positions.GetPositionsAsync(DepartmentId, shift.ShiftId) ?? new List<Resgrid.Model.ShiftPosition>()).Where(p => !p.IsDeleted)
				         .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
					page.PositionChoices.Add(Choice("p:" + shift.ShiftId + ":" + position.ShiftPositionId, position.Name + " (" + shift.Name + ")", selected));
				foreach (var rule in await _rotations.GetReliefRulesAsync(DepartmentId, shift.ShiftId) ?? new List<Resgrid.Model.ReliefRule>())
					if (rule.IsActive)
						page.ReliefRules.Add(new SelectListItem(rule.Name + " (" + shift.Name + ")", rule.ReliefRuleId.ToString(CultureInfo.InvariantCulture), page.Form.ReliefRuleId == rule.ReliefRuleId));
			}
		}

		private BidOptionChoice Choice(string key, string label, HashSet<string> selected) =>
			new BidOptionChoice { Key = key, Label = label, Selected = selected.Contains(key), Capacity = ViewData["cap." + key] as int? };

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Delete(string id)
		{
			await _bids.DeleteDraftAsync(Actor, id);
			Flash(message: L("RoundDeleted"));
			return RedirectToAction("Rounds");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Open(string id)
		{
			var round = await _bids.OpenRoundAsync(Actor, id);
			Flash(message: round.Status == (int)ShiftBidRoundStatuses.Scheduled ? L("RoundScheduled") : L("RoundOpened"));
			return RedirectToAction("Round", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Pause(string id)
		{
			await _bids.PauseRoundAsync(Actor, id);
			Flash(message: L("RoundPaused"));
			return RedirectToAction("Round", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Resume(string id)
		{
			await _bids.ResumeRoundAsync(Actor, id);
			Flash(message: L("RoundResumed"));
			return RedirectToAction("Round", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Close(string id)
		{
			await _bids.CloseRoundAsync(Actor, id);
			Flash(message: L("RoundClosed"));
			return RedirectToAction("Round", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Cancel(string id)
		{
			await _bids.CancelRoundAsync(Actor, id);
			Flash(message: L("RoundCancelled"));
			return RedirectToAction("Round", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Skip(string roundId, string bidderId)
		{
			await _bids.SkipBidderAsync(Actor, roundId, bidderId);
			Flash(message: L("BidderSkipped"));
			return RedirectToAction("Round", new { id = roundId });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Extend(string roundId, string bidderId, int minutes)
		{
			await _bids.ExtendTurnAsync(Actor, roundId, bidderId, minutes);
			Flash(message: L("TurnExtended"));
			return RedirectToAction("Round", new { id = roundId });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Void(string roundId, string pickId)
		{
			await _bids.VoidPickAsync(Actor, roundId, pickId);
			Flash(message: L("PickVoided"));
			return RedirectToAction("Round", new { id = roundId });
		}

		// ---------------------------------------------------------------- seniority

		[HttpGet]
		public async Task<IActionResult> Seniority()
		{
			Section("Seniority", L("SeniorityList"));
			return View(await _bids.GetSeniorityListAsync(Actor));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveSeniority(string userId, int? rankId, string seniorityDate, int? listNumber)
		{
			await _bids.SaveSeniorityAsync(Actor, new SeniorityEditInput { UserId = userId, RankId = rankId > 0 ? rankId : null, SeniorityDate = ParseDate(seniorityDate), ListNumber = listNumber });
			Flash(message: L("SenioritySaved"));
			return RedirectToAction("Seniority");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SavePolicy(bool defaultFromEmployment, List<SeniorityTieBreaks> tieBreaks)
		{
			await _bids.SaveSeniorityPolicyAsync(Actor, new SeniorityPolicyInput { DefaultFromEmployment = defaultFromEmployment, TieBreaks = tieBreaks ?? new List<SeniorityTieBreaks>() });
			Flash(message: L("PolicySaved"));
			return RedirectToAction("Seniority");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRank(int? rankId, string name, string code, int sortOrder)
		{
			await _bids.SaveRankAsync(Actor, new RankInput { RankId = rankId > 0 ? rankId : null, Name = name, Code = code, SortOrder = sortOrder });
			Flash(message: L("RankSaved"));
			return RedirectToAction("Seniority");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteRank(int rankId)
		{
			await _bids.DeleteRankAsync(Actor, rankId);
			Flash(message: L("RankDeleted"));
			return RedirectToAction("Seniority");
		}
	}
}
