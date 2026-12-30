using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftRecall;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Recall (Shifts SM5, shifts plan §4.10, VS26, VS28, VS45; free, SMS and voice metered by count): start an emergency recall and
	/// watch its headcount on the console, poll who is available for a deployment, see the members held off home rosters by a deployment with
	/// their backfill vacancies, and answer one's own recall. Start Recall (151) holders and department admins run recalls; every active member
	/// answers their own. Every page 404s while the Shifts.Recall flag or the Shifts module is off. <see cref="IRecallService"/> enforces every
	/// rule; this controller shapes pages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftRecallController : SecureBaseController
	{
		public const string ShellKey = "ShiftRecallShell";
		public const string MessageKey = "ShiftRecallMessage";
		public const string ErrorKey = "ShiftRecallError";

		/// <summary>How far back the recent list reaches.</summary>
		public const int RecentDays = 30;

		/// <summary>The "answers close after" choices, in minutes (0: open until closed).</summary>
		public static readonly int[] ClosesInChoices = { 0, 15, 30, 60, 120, 240, 480, 720, 1440, 2880, 10080 };

		private readonly IRecallService _recalls;
		private readonly IShiftOutreachService _outreach;
		private readonly IDeploymentService _deployments;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentSettingsService _settings;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftRecall.ShiftRecall> _text;

		private RecallAccess _access;
		private Department _department;
		private Dictionary<string, string> _names;

		public ShiftRecallController(IRecallService recalls, IShiftOutreachService outreach, IDeploymentService deployments, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IDepartmentSettingsService settings,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftRecall.ShiftRecall> text)
		{
			_recalls = recalls;
			_outreach = outreach;
			_deployments = deployments;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_settings = settings;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _recalls.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _recalls.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new RecallShellView
			{
				CanStart = _access.CanStart,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};

			await next();
		}

		private string L(string key) => _text[key].Value;

		private string L(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text[key].Value, args);

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		private RecallActor Actor => new RecallActor { UserId = UserId, IpAddress = IpAddressHelper.GetRequestIP(Request, true), UserAgent = Request?.Headers["User-Agent"].ToString() };

		private async Task<Department> DepartmentAsync() => _department ??= await _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null)
				return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					_names.TryAdd(name.UserId, name.Name);
			return _names;
		}

		private string NameFor(string userId) =>
			string.IsNullOrWhiteSpace(userId) ? string.Empty : _names != null && _names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : L("UnknownMember");

		/// <summary>A refusal as the member reads it.</summary>
		public static string ErrorKeyFor(RecallErrors error) => "Error." + error;

		private string ErrorText(RecallErrors error)
		{
			var text = _text[ErrorKeyFor(error)];
			return text == null || text.ResourceNotFound ? L("Error.NotAllowed") : text.Value;
		}

		public static string FormatInstant(DateTime? utc, Department department)
		{
			if (!utc.HasValue || utc.Value == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentUICulture) + " " + local.ToString("d", CultureInfo.CurrentCulture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);
		}

		/// <summary>The channel flags requested by the form's boxes (push always included).</summary>
		public static int ChannelsFrom(bool push, bool sms, bool voice, bool email)
		{
			var channels = OutreachChannels.Push;
			if (sms) channels |= OutreachChannels.Sms;
			if (voice) channels |= OutreachChannels.Voice;
			if (email) channels |= OutreachChannels.Email;
			return (int)channels;
		}

		/// <summary>The answer pill's label class.</summary>
		public static string AnswerClass(int answer) => answer switch
		{
			(int)RecallAnswers.Coming => "label-primary",
			(int)RecallAnswers.Cant => "label-danger",
			(int)RecallAnswers.NoAnswer => "label-default",
			(int)RecallAnswers.Bounced => "label-warning",
			_ => "label-info"
		};

		/// <summary>The resx key of an answer; a poll's Coming reads "Available".</summary>
		public static string AnswerKey(int answer, bool isPoll)
		{
			var name = Enum.IsDefined(typeof(RecallAnswers), answer) ? ((RecallAnswers)answer).ToString() : RecallAnswers.Pending.ToString();
			return answer == (int)RecallAnswers.Coming && isPoll ? "Answer.Available" : "Answer." + name;
		}

		/// <summary>An ETA input: blank is null, 0–<see cref="RecallResponse.MaxEtaMinutes"/> minutes, anything else -1 (refused).</summary>
		public static int? ParseEta(string value)
		{
			var v = (value ?? string.Empty).Trim();
			if (v.Length == 0)
				return null;
			return int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes >= 0 && minutes <= RecallResponse.MaxEtaMinutes ? minutes : -1;
		}

		private string KindText(int kind) => L(kind == (int)RecallKinds.DeploymentPoll ? "Kind.DeploymentPoll" : "Kind.Emergency");

		private string ChannelsText(int channels)
		{
			var parts = new List<string>();
			if ((channels & (int)OutreachChannels.Push) != 0) parts.Add(L("Channel.Push"));
			if ((channels & (int)OutreachChannels.Sms) != 0) parts.Add(L("Channel.Sms"));
			if ((channels & (int)OutreachChannels.Voice) != 0) parts.Add(L("Channel.Voice"));
			if ((channels & (int)OutreachChannels.Email) != 0) parts.Add(L("Channel.Email"));
			return string.Join(", ", parts);
		}

		private string ResponseChannelText(int? channel) => channel switch
		{
			(int)OutreachResponseChannels.Push => L("Channel.Push"),
			(int)OutreachResponseChannels.Sms => L("Channel.Sms"),
			(int)OutreachResponseChannels.Voice => L("Channel.Voice"),
			(int)OutreachResponseChannels.Web => L("Via.Web"),
			(int)OutreachResponseChannels.Omni => L("Via.Omni"),
			(int)OutreachResponseChannels.Api => L("Via.Api"),
			_ => string.Empty
		};

		private RecallRowView Row(Recall recall, Department department) => new RecallRowView
		{
			Id = recall.RecallId,
			IsPoll = recall.Kind == (int)RecallKinds.DeploymentPoll,
			KindText = KindText(recall.Kind),
			Message = recall.Message,
			ReportTo = recall.ReportTo,
			Started = FormatInstant(recall.StartedOn, department),
			Closes = recall.IsOpen ? FormatInstant(recall.ClosesOn, department) : FormatInstant(recall.ClosedOn, department),
			IsOpen = recall.IsOpen,
			Recipients = recall.Recipients
		};

		// ---------------------------------------------------------------- list

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var department = await DepartmentAsync();
			var model = new RecallIndexView { CanStart = _access.CanStart };
			foreach (var mine in await _recalls.GetMyOpenRecallsAsync(DepartmentId, UserId))
			{
				var isPoll = mine.Recall.Kind == (int)RecallKinds.DeploymentPoll;
				model.Mine.Add(new MyRecallRowView
				{
					RecallId = mine.Recall.RecallId,
					KindText = KindText(mine.Recall.Kind),
					Message = mine.Recall.Message,
					ReportTo = mine.Recall.ReportTo,
					Started = FormatInstant(mine.Recall.StartedOn, department),
					Answer = mine.Response.Answer,
					AnswerText = L(AnswerKey(mine.Response.Answer, isPoll))
				});
			}

			if (_access.CanStart)
			{
				var now = DateTime.UtcNow;
				model.Open = (await _recalls.GetOpenRecallsAsync(DepartmentId)).Select(r => Row(r, department)).ToList();
				model.Recent = (await _recalls.GetRecallsAsync(DepartmentId, now.AddDays(-RecentDays), now)).Where(r => !r.IsOpen).Select(r => Row(r, department)).ToList();
			}
			return View(model);
		}

		// ---------------------------------------------------------------- start

		[HttpGet]
		public async Task<IActionResult> Start()
		{
			if (!_access.CanStart)
				return NotFound();
			var model = new RecallStartView { IsPoll = false, ClosesIn = 60 };
			await FillStartAsync(model);
			return View("Start", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Start(RecallStartView model, bool preview = false)
		{
			if (!_access.CanStart)
				return NotFound();
			model ??= new RecallStartView();
			model.IsPoll = false;
			return await StartOrPreviewAsync(model, preview);
		}

		[HttpGet]
		public async Task<IActionResult> DeploymentPoll(string deploymentId = null)
		{
			if (!_access.CanStart)
				return NotFound();
			var model = new RecallStartView { IsPoll = true, DeploymentId = deploymentId, IncludeOnDuty = true, ClosesIn = 1440 };
			await FillStartAsync(model);
			return View("Start", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeploymentPoll(RecallStartView model, bool preview = false)
		{
			if (!_access.CanStart)
				return NotFound();
			model ??= new RecallStartView();
			model.IsPoll = true;
			return await StartOrPreviewAsync(model, preview);
		}

		private StartRecallRequest RequestFrom(RecallStartView model) => new StartRecallRequest
		{
			DepartmentId = DepartmentId,
			Message = model.Message,
			ReportTo = model.ReportTo,
			DepartmentGroupId = model.GroupId > 0 ? model.GroupId : null,
			RoleIds = (model.RoleIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList(),
			NeededCount = model.Needed,
			Channels = ChannelsFrom(true, model.Sms, model.Voice, model.Email),
			IncludeOnDuty = model.IncludeOnDuty,
			ClosesInMinutes = model.ClosesIn > 0 ? model.ClosesIn : null,
			DeploymentId = model.IsPoll ? model.DeploymentId : null
		};

		private async Task<IActionResult> StartOrPreviewAsync(RecallStartView model, bool preview)
		{
			var request = RequestFrom(model);
			if (preview)
			{
				model.PreviewCount = await _recalls.CountRecipientsAsync(request, model.IsPoll ? RecallKinds.DeploymentPoll : RecallKinds.Emergency, DateTime.UtcNow);
				await FillStartAsync(model);
				return View("Start", model);
			}

			var outcome = model.IsPoll ? await _recalls.StartDeploymentPollAsync(request, Actor, CancellationToken.None)
				: await _recalls.StartRecallAsync(request, Actor, CancellationToken.None);
			if (!outcome.Success)
			{
				model.Errors.Add(ErrorText(outcome.Error));
				await FillStartAsync(model);
				return View("Start", model);
			}

			Flash(outcome.Sent >= outcome.Recipients
				? L(model.IsPoll ? "PollStarted" : "RecallStarted", outcome.Recipients)
				: L("RecallStartedSending", outcome.Sent, outcome.Recipients));
			return RedirectToAction("Console", new { id = outcome.Recall.RecallId });
		}

		private async Task FillStartAsync(RecallStartView model)
		{
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null)
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			model.Groups = new List<SelectListItem> { new SelectListItem(L("WholeDepartment"), string.Empty, !model.GroupId.HasValue) };
			model.Groups.AddRange(groups.Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), model.GroupId == g.DepartmentGroupId)));

			var chosen = new HashSet<int>(model.RoleIds ?? new List<int>());
			model.Roles = ((await _roles.GetRolesForDepartmentAsync(DepartmentId)) ?? new List<PersonnelRole>()).Where(r => r != null)
				.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(r => new SelectListItem(r.Name, r.PersonnelRoleId.ToString(CultureInfo.InvariantCulture), chosen.Contains(r.PersonnelRoleId))).ToList();

			model.ClosesChoices = ClosesInChoices.Select(m => new SelectListItem(
				m == 0 ? L("ClosesNever") : m % 60 == 0 ? L("Hours", m / 60) : L("Minutes", m),
				m.ToString(CultureInfo.InvariantCulture), (model.ClosesIn ?? 0) == m)).ToList();

			if (model.IsPoll)
			{
				var open = (await _deployments.GetDeploymentsForDepartmentAsync(DepartmentId, true, 0, 200) ?? new List<Deployment>()).Where(d => d != null && !d.IsDeleted).ToList();
				model.Deployments = open.Select(d => new SelectListItem(d.Name, d.DeploymentId, string.Equals(d.DeploymentId, model.DeploymentId, StringComparison.OrdinalIgnoreCase))).ToList();
			}

			try
			{
				var budget = await _outreach.GetBudgetAsync(DepartmentId, DateTime.UtcNow);
				var policy = (budget?.Policy ?? await _settings.GetVacancyDeliveryPolicyAsync(DepartmentId) ?? new VacancyDeliveryPolicy()).Normalized();
				model.AllowSms = policy.AllowSms;
				model.AllowVoice = policy.AllowVoice;
				model.MonthlySmsUsed = budget?.MonthlySmsUsed ?? 0;
				model.MonthlyVoiceUsed = budget?.MonthlyVoiceUsed ?? 0;
				model.QuietNow = budget?.QuietNow ?? false;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts recall: the delivery budget could not be read for the start form.");
			}
		}

		// ---------------------------------------------------------------- console

		[HttpGet]
		public async Task<IActionResult> Console(int id)
		{
			if (!_access.CanStart)
				return NotFound();
			var model = await ConsoleViewAsync(id);
			return model == null ? NotFound() : View(model);
		}

		/// <summary>The console's refresh: the same shape as the page, as JSON.</summary>
		[HttpGet]
		public async Task<IActionResult> ConsoleData(int id)
		{
			if (!_access.CanStart)
				return NotFound();
			var model = await ConsoleViewAsync(id);
			return model == null ? NotFound() : Json(model);
		}

		private async Task<RecallConsoleView> ConsoleViewAsync(int id)
		{
			var console = await _recalls.GetConsoleAsync(DepartmentId, id);
			if (console == null)
				return null;
			var department = await DepartmentAsync();
			await NamesAsync();
			var recall = console.Recall;
			var isPoll = recall.Kind == (int)RecallKinds.DeploymentPoll;
			var count = console.Headcount;

			var sentTo = new List<string> { console.GroupName ?? L("WholeDepartment") };
			if (console.RoleNames.Count > 0)
				sentTo.Add(string.Join(", ", console.RoleNames));
			if (recall.IncludeOnDuty)
				sentTo.Add(L("IncludesOnDuty"));

			var model = new RecallConsoleView
			{
				Id = recall.RecallId,
				IsPoll = isPoll,
				IsOpen = recall.IsOpen,
				CanClose = recall.IsOpen && _access.CanStart,
				KindText = KindText(recall.Kind),
				Message = recall.Message,
				ReportTo = recall.ReportTo,
				StatusText = L(recall.IsOpen ? "Status.Open" : "Status.Closed"),
				StartedText = L("StartedBy", FormatInstant(recall.StartedOn, department), NameFor(recall.StartedByUserId)),
				ClosesText = recall.IsOpen
					? recall.ClosesOn.HasValue ? L("ClosesAt", FormatInstant(recall.ClosesOn, department)) : L("ClosesNever")
					: L("ClosedAt", FormatInstant(recall.ClosedOn, department)),
				SentTo = string.Join(" · ", sentTo),
				ChannelsText = L("ChannelsUsed", ChannelsText(recall.Channels)),
				Needed = count.Needed,
				Coming = count.Coming,
				Cant = count.Cant,
				Pending = count.Pending,
				NoAnswer = count.NoAnswer + count.Bounced,
				NotReached = count.Bounced,
				Unsent = count.Unsent,
				Recipients = count.Recipients,
				TargetText = count.Needed.HasValue ? count.Short > 0 ? L("ShortOf", count.Short) : L("TargetMet") : string.Empty,
				UpdatedText = L("LastUpdated", FormatInstant(DateTime.UtcNow, department)),
				DeploymentId = recall.DeploymentId,
				DeploymentName = console.DeploymentName
			};

			foreach (var response in console.Responses
				         .OrderBy(r => AnswerOrder(r.Answer)).ThenBy(r => r.EtaMinutes ?? int.MaxValue).ThenBy(r => NameFor(r.UserId), StringComparer.CurrentCultureIgnoreCase))
			{
				model.Rows.Add(new RecallConsoleRowView
				{
					Name = NameFor(response.UserId),
					Answer = response.Answer,
					AnswerText = L(AnswerKey(response.Answer, isPoll)),
					AnswerClass = AnswerClass(response.Answer),
					Eta = response.Answer == (int)RecallAnswers.Coming && response.EtaMinutes.HasValue ? L("EtaMinutes", response.EtaMinutes.Value) : string.Empty,
					Delivered = response.SentOn.HasValue ? ChannelsText(response.ChannelsSent) : L("Sending"),
					Answered = response.RespondedOn.HasValue
						? FormatInstant(response.RespondedOn, department) + (response.ResponseChannel.HasValue ? " · " + ResponseChannelText(response.ResponseChannel) : string.Empty)
						: string.Empty,
					OnDeployment = console.OnDeploymentUserIds.Contains(response.UserId ?? string.Empty)
				});
			}
			return model;
		}

		/// <summary>Coming first, then Can't, pending, no answer and not reached.</summary>
		public static int AnswerOrder(int answer) => answer switch
		{
			(int)RecallAnswers.Coming => 0,
			(int)RecallAnswers.Cant => 1,
			(int)RecallAnswers.Pending => 2,
			(int)RecallAnswers.NoAnswer => 3,
			_ => 4
		};

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Close(int id, bool standDown = false)
		{
			if (!_access.CanStart)
				return NotFound();
			var outcome = await _recalls.CloseRecallAsync(DepartmentId, id, standDown, Actor, CancellationToken.None);
			if (outcome.Error == RecallErrors.NotFound)
				return NotFound();
			Flash(outcome.Success ? L("RecallClosedMessage") : null, outcome.Success ? null : ErrorText(outcome.Error));
			return RedirectToAction("Console", new { id });
		}

		// ---------------------------------------------------------------- member answer

		[HttpGet]
		public async Task<IActionResult> Respond(int id)
		{
			var model = await RespondViewAsync(id);
			return model == null ? NotFound() : View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Respond(int id, bool coming, string eta)
		{
			var minutes = coming ? ParseEta(eta) : null;
			if (minutes == -1)
			{
				var invalid = await RespondViewAsync(id);
				if (invalid == null)
					return NotFound();
				invalid.Errors.Add(ErrorText(RecallErrors.InvalidEta));
				return View(invalid);
			}

			var result = await _recalls.RespondAsync(DepartmentId, id, UserId, coming, minutes, OutreachResponseChannels.Web, CancellationToken.None);
			if (result.Outcome == RecallResponseOutcomes.NotFound)
				return NotFound();
			Flash(result.Outcome == RecallResponseOutcomes.Recorded ? L("AnswerRecorded") : null,
				result.Outcome == RecallResponseOutcomes.Closed ? L("RecallIsClosed") : null);
			return RedirectToAction("Respond", new { id });
		}

		private async Task<RecallRespondView> RespondViewAsync(int id)
		{
			var mine = await _recalls.GetMemberRecallAsync(DepartmentId, id, UserId);
			if (mine == null)
				return null;
			var department = await DepartmentAsync();
			var recall = mine.Recall;
			var isPoll = recall.Kind == (int)RecallKinds.DeploymentPoll;
			var open = recall.IsOpen && (!recall.ClosesOn.HasValue || recall.ClosesOn.Value > DateTime.UtcNow);
			return new RecallRespondView
			{
				RecallId = recall.RecallId,
				IsPoll = isPoll,
				KindText = KindText(recall.Kind),
				Message = recall.Message,
				ReportTo = recall.ReportTo,
				Started = FormatInstant(recall.StartedOn, department),
				Closes = recall.ClosesOn.HasValue ? FormatInstant(recall.ClosesOn, department) : string.Empty,
				IsOpen = open,
				Answer = mine.Response.Answer,
				AnswerText = L(AnswerKey(mine.Response.Answer, isPoll)),
				Eta = mine.Response.EtaMinutes
			};
		}

		// ---------------------------------------------------------------- deployment holds

		[HttpGet]
		public async Task<IActionResult> Holds(bool all = false)
		{
			if (!_access.CanStart)
				return NotFound();
			var department = await DepartmentAsync();
			await NamesAsync();
			var policy = (await _settings.GetVacancyDeliveryPolicyAsync(DepartmentId) ?? new VacancyDeliveryPolicy()).Normalized();
			var model = new RecallHoldsView { ShowReleased = all, BackfillOn = policy.BackfillDeployments };
			foreach (var row in await _recalls.GetHoldsAsync(DepartmentId, !all))
			{
				var hold = row.Hold;
				model.Rows.Add(new RecallHoldRowView
				{
					Member = NameFor(hold.UserId),
					DeploymentId = row.DeploymentName == null ? null : hold.DeploymentId,
					DeploymentName = row.DeploymentName ?? L("DeletedDeployment"),
					Window = FormatInstant(hold.StartsOnUtc, department) + " – " + (hold.EndsOnUtc.HasValue ? FormatInstant(hold.EndsOnUtc, department) : L("OpenEnded")),
					IsReleased = hold.ReleasedOn.HasValue,
					StateText = hold.ReleasedOn.HasValue ? L("Released", FormatInstant(hold.ReleasedOn, department)) : L("Held"),
					Vacancies = row.Vacancies.Select(v => new RecallHoldVacancyView
					{
						When = FormatInstant(v.StartsOnUtc, department),
						StatusText = L("VacancyStatus." + (Enum.IsDefined(typeof(VacancyStatuses), v.Status) ? ((VacancyStatuses)v.Status).ToString() : VacancyStatuses.Open.ToString())),
						StatusClass = v.Status switch
						{
							(int)VacancyStatuses.Filled => "label-primary",
							(int)VacancyStatuses.Cancelled => "label-default",
							(int)VacancyStatuses.Expired => "label-warning",
							_ => "label-info"
						},
						FilledBy = v.Status == (int)VacancyStatuses.Filled ? NameFor(v.FilledByUserId) : string.Empty
					}).ToList()
				});
			}
			return View(model);
		}
	}
}
