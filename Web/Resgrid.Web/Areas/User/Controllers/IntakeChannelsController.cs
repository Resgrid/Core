using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.IntakeChannels;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Department → Intake Channels (call-intake-and-ai-destinations-plan.md, M0323): the addresses whose messages become pending
	/// calls (SMS / voice on the dedicated number, an intake email address, a linked Slack / Teams / Telegram / Discord / Google Chat
	/// chat, a WhatsApp sender, a signed webhook). Department administrators manage them; anyone who can see calls can read where a
	/// pending call came from (CallSources). Channels can be set up before the Intake.Channels rollout reaches the department.
	/// </summary>
	[Area("User")]
	[Authorize]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public class IntakeChannelsController : SecureBaseController
	{
		private readonly IIntakeChannelsService _channels;
		private readonly IIntakeService _intake;
		private readonly ICallsService _calls;
		private readonly IFeatureToggleService _flags;
		private readonly IEventAggregator _events;
		private readonly IIntakeScreeningService _screening;
		private readonly Resgrid.Model.Services.IAuthorizationService _authorization;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Department.IntakeChannels> _localizer;
		private readonly IDepartmentSettingsService _departmentSettings;

		public IntakeChannelsController(IIntakeChannelsService channels, IIntakeService intake, ICallsService calls, IFeatureToggleService flags,
			IEventAggregator events, IIntakeScreeningService screening, Resgrid.Model.Services.IAuthorizationService authorization,
			IStringLocalizer<Resgrid.Localization.Areas.User.Department.IntakeChannels> localizer, IDepartmentSettingsService departmentSettings)
		{
			_departmentSettings = departmentSettings;
			_screening = screening;
			_authorization = authorization;
			_channels = channels;
			_intake = intake;
			_calls = calls;
			_flags = flags;
			_events = events;
			_localizer = localizer;
		}

		/// <summary>Channel types an admin creates here, in display order (voice and SMS come from the dedicated number too).</summary>
		public static readonly IntakeChannelTypes[] CreatableTypes =
		{
			IntakeChannelTypes.Email, IntakeChannelTypes.Webhook, IntakeChannelTypes.Slack, IntakeChannelTypes.Teams, IntakeChannelTypes.Telegram,
			IntakeChannelTypes.Discord, IntakeChannelTypes.GoogleChat, IntakeChannelTypes.WhatsApp, IntakeChannelTypes.Sms, IntakeChannelTypes.Voice
		};

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Index()
		{
			var now = DateTime.UtcNow;
			var counts = await _intake.GetMonthlyChannelCountsAsync(DepartmentId, now) ?? new Dictionary<string, int>();
			var voiceCount = 0;
			var channels = await _channels.GetChannelsForDepartmentAsync(DepartmentId);
			if (channels.Any(c => c.ChannelType == (int)IntakeChannelTypes.Voice))
				voiceCount = await _intake.GetMonthlyCountAsync(DepartmentId, IntakeChannelTypes.Voice, now);

			var model = new IntakeChannelsIndexView
			{
				FeatureEnabled = await _flags.IsEnabledAsync(FeatureFlagKeys.IntakeChannels, DepartmentId),
				Message = TempData?["IntakeChannelsMessage"] as string,
				ErrorMessage = TempData?["IntakeChannelsError"] as string
			};

			foreach (var channel in channels)
			{
				model.Channels.Add(new IntakeChannelRow
				{
					IntakeChannelId = channel.IntakeChannelId,
					Name = channel.Name,
					Description = channel.Description,
					ChannelType = (IntakeChannelTypes)channel.ChannelType,
					Address = channel.ChannelType == (int)IntakeChannelTypes.Webhook ? null
						: channel.ChannelType == (int)IntakeChannelTypes.Email ? channel.Address + "@" + Config.InboundEmailConfig.DispatchDomain
						: channel.Address,
					ProcessingMode = (IntakeProcessingModes)channel.ProcessingMode,
					IsEnabled = channel.IsEnabled,
					ThisMonth = channel.ChannelType == (int)IntakeChannelTypes.Voice ? voiceCount : counts.GetValueOrDefault(channel.IntakeChannelId)
				});
			}

			// The block list is its own read: when it fails the channels still render and can be managed, and the page says the list is
			// unavailable instead of showing it empty.
			List<IntakeBlockedSender> blocks;
			try
			{
				blocks = await _screening.GetBlockedSendersAsync(DepartmentId) ?? new List<IntakeBlockedSender>();
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, $"Intake Channels: the blocked senders of department {DepartmentId} could not be read.");
				blocks = new List<IntakeBlockedSender>();
				model.BlockedSendersUnavailable = true;
			}

			// One name lookup per dispatcher, however many senders they blocked.
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var block in blocks)
			{
				string blockedByName = null;
				if (!string.IsNullOrWhiteSpace(block.BlockedByUserId) && !names.TryGetValue(block.BlockedByUserId, out blockedByName))
				{
					blockedByName = await UserHelper.GetFullNameForUser(block.BlockedByUserId);
					names[block.BlockedByUserId] = blockedByName;
				}

				model.BlockedSenders.Add(new IntakeBlockedSenderRow
				{
					IntakeBlockedSenderId = block.IntakeBlockedSenderId,
					Sender = block.Sender,
					ChannelType = (IntakeChannelTypes)block.ChannelType,
					CallId = block.CallId,
					BlockedByName = blockedByName,
					BlockedOn = block.BlockedOn,
					ExpiresOn = block.ExpiresOn,
					Expired = !block.IsInForce(now)
				});
			}

			return View(model);
		}

		/// <summary>
		/// "Dismiss as spam" on a pending intake call (M0326): cancels it without notifying anyone, ends its SMS conversation silently and,
		/// when <paramref name="blockSender"/>, blocks the sender for IntakeConfig.SpamBlockDays. Needs the right to close the call.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Call_Update)]
		public async Task<IActionResult> DismissAsSpam(int callId, bool blockSender, CancellationToken cancellationToken)
		{
			if (callId <= 0)
				return BadRequest();

			if (!await _authorization.CanUserCloseCallAsync(UserId, callId, DepartmentId))
				return Unauthorized();

			var outcome = await _screening.DismissAsSpamAsync(DepartmentId, callId, UserId, blockSender, cancellationToken);
			switch (outcome.Result)
			{
				case IntakeDismissResults.Dismissed:
					AuditDismissal(callId, outcome);
					TempData["IntakeDismissMessage"] = outcome.Block != null ? _localizer["DismissedAndBlocked"].Value
						: outcome.SenderNotBlockable ? _localizer["DismissedNotBlockable"].Value
						: _localizer["Dismissed"].Value;
					break;
				case IntakeDismissResults.NotPending:
					TempData["IntakeDismissError"] = _localizer["DismissNotPending"].Value;
					break;
				case IntakeDismissResults.Failed:
					TempData["IntakeDismissError"] = _localizer["DismissFailed"].Value;
					break;
				default:
					return NotFound();
			}

			return RedirectToAction("ViewCall", "Dispatch", new { area = "User", callId });
		}

		/// <summary>Lifts a blocked sender early (M0326).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Unblock(string id, CancellationToken cancellationToken)
		{
			var block = (await _screening.GetBlockedSendersAsync(DepartmentId)).FirstOrDefault(b => string.Equals(b.IntakeBlockedSenderId, id, StringComparison.OrdinalIgnoreCase));
			if (block == null || !await _screening.UnblockAsync(DepartmentId, block.IntakeBlockedSenderId, UserId, cancellationToken))
				return NotFound();

			AuditBlock(new { IntakeBlockedSender = BlockSnapshot(block) }, new { IntakeBlockedSender = BlockSnapshot(block), Change = "Unblocked" });
			TempData["IntakeChannelsMessage"] = _localizer["Unblocked"].Value;
			return RedirectToAction(nameof(Index));
		}

		/// <summary>The label for a screened intake call ("Enhanced AI: likely not an incident"), or null when it is not screened.</summary>
		public static string ScreeningLabel(IStringLocalizer localizer, int screening) =>
			screening > 0 && Enum.IsDefined(typeof(IntakeScreenings), screening) ? localizer["Screening." + (IntakeScreenings)screening].Value : null;

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Edit(string id, int? type)
		{
			var model = new IntakeChannelEditView();
			if (!string.IsNullOrWhiteSpace(id))
			{
				var channel = await _channels.GetChannelByIdAsync(DepartmentId, id);
				if (channel == null)
					return NotFound();

				model = ToView(channel);
			}
			else
			{
				model.ChannelType = type.HasValue && CreatableTypes.Contains((IntakeChannelTypes)type.Value) ? type.Value : (int)IntakeChannelTypes.Email;
			}

			return View(await WithLookupsAsync(model));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Edit(IntakeChannelEditView model, CancellationToken cancellationToken)
		{
			if (model == null)
				return BadRequest();

			string before = null;
			if (!model.IsNew)
			{
				var existing = await _channels.GetChannelByIdAsync(DepartmentId, model.IntakeChannelId);
				if (existing == null)
					return NotFound();
				before = IntakeChannelAudit.Snapshot(existing);
			}

			IntakeChannel saved;
			try
			{
				saved = await _channels.SaveChannelAsync(new IntakeChannel
				{
					IntakeChannelId = model.IsNew ? null : model.IntakeChannelId,
					DepartmentId = DepartmentId,
					Name = model.Name,
					Description = model.Description,
					ChannelType = model.ChannelType,
					Address = model.Address,
					ProcessingMode = model.ProcessingMode,
					TemplateFormat = model.TemplateFormat,
					AllowedSenders = model.AllowedSenders,
					DefaultPriority = model.DefaultPriority,
					DefaultCallTypeId = model.DefaultCallTypeId,
					SendAcknowledgement = model.SendAcknowledgement,
					CadUpdates = model.CadUpdates,
					IsEnabled = model.IsEnabled
				}, UserId, cancellationToken);
			}
			catch (IntakeChannelValidationException ex)
			{
				model.ErrorMessage = ErrorText(ex.Code);
				return View(await WithLookupsAsync(model));
			}

			Audit(before, IntakeChannelAudit.Snapshot(saved));

			// A new webhook gets its secret now, shown on this response only (never through a redirect or TempData cookie).
			if (model.IsNew && saved.ChannelType == (int)IntakeChannelTypes.Webhook)
			{
				var secret = await _channels.RotateWebhookSecretAsync(DepartmentId, saved.IntakeChannelId, UserId, cancellationToken);
				return View("Webhook", await WebhookViewAsync(saved.IntakeChannelId, secret));
			}

			TempData["IntakeChannelsMessage"] = _localizer["Saved"].Value;
			return RedirectToAction(nameof(Index));
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Webhook(string id)
		{
			var model = await WebhookViewAsync(id, null);
			return model == null ? NotFound() : View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> RotateSecret(string id, CancellationToken cancellationToken)
		{
			var channel = await _channels.GetChannelByIdAsync(DepartmentId, id);
			if (channel == null || channel.ChannelType != (int)IntakeChannelTypes.Webhook)
				return NotFound();

			var before = IntakeChannelAudit.Snapshot(channel);
			var secret = await _channels.RotateWebhookSecretAsync(DepartmentId, id, UserId, cancellationToken);
			if (secret == null)
				return NotFound();

			Audit(before, IntakeChannelAudit.Snapshot(await _channels.GetChannelByIdAsync(DepartmentId, id) ?? channel, "WebhookSecretRotated"));
			return View("Webhook", await WebhookViewAsync(id, secret));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> SetEnabled(string id, bool enabled, CancellationToken cancellationToken)
		{
			var existing = await _channels.GetChannelByIdAsync(DepartmentId, id);
			if (existing == null)
				return NotFound();

			var before = IntakeChannelAudit.Snapshot(existing);
			try
			{
				var saved = await _channels.SetEnabledAsync(DepartmentId, id, enabled, UserId, cancellationToken);
				if (saved == null)
					return NotFound();

				Audit(before, IntakeChannelAudit.Snapshot(saved));
				TempData["IntakeChannelsMessage"] = _localizer["Saved"].Value;
			}
			catch (IntakeChannelValidationException ex)
			{
				TempData["IntakeChannelsError"] = ErrorText(ex.Code);
			}

			return RedirectToAction(nameof(Index));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
		{
			var existing = await _channels.GetChannelByIdAsync(DepartmentId, id);
			if (existing == null)
				return NotFound();

			var before = IntakeChannelAudit.Snapshot(existing);
			if (await _channels.DeleteChannelAsync(DepartmentId, id, UserId, cancellationToken))
			{
				Audit(before, null);
				TempData["IntakeChannelsMessage"] = _localizer["Deleted"].Value;
			}

			return RedirectToAction(nameof(Index));
		}

		/// <summary>
		/// Where these calls came from, for the pending calls list: { "callId": "via Text message (SMS): Hospital line" }. Calls of other
		/// departments and calls that did not come from intake are left out.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> CallSources(string callIds)
		{
			var ids = (callIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
				.Select(v => int.TryParse(v.Trim(), out var id) ? id : 0).Where(id => id > 0).Distinct().Take(200).ToList();
			var sources = await _intake.GetCallSourcesAsync(DepartmentId, ids);
			// A screened call says why after its source: "via Text message (SMS): Hospital line · Enhanced AI: likely not an incident".
			return Json(sources.ToDictionary(s => s.Key.ToString(), s =>
			{
				var label = SourceLabel(_localizer, s.Value);
				var screening = ScreeningLabel(_localizer, s.Value?.Screening ?? 0);
				return screening == null ? label : label + " · " + screening;
			}));
		}

		/// <summary>"via Text message (SMS): Hospital line" (or "via …" when the channel has no name).</summary>
		public static string SourceLabel(IStringLocalizer localizer, IntakeCallSource source)
		{
			if (source == null)
				return null;

			var type = localizer["Type." + ((IntakeChannelTypes)source.ChannelType)].Value;
			return string.IsNullOrWhiteSpace(source.ChannelName) ? localizer["ViaType", type].Value : localizer["Via", type, source.ChannelName].Value;
		}

		/// <summary>The public webhook URL for a channel token (the API host serves it).</summary>
		public static string WebhookUrl(string token) =>
			(Config.SystemBehaviorConfig.ResgridApiBaseUrl ?? string.Empty).TrimEnd('/') + "/api/v4/Intake/Webhook/" + token;

		private async Task<IntakeWebhookView> WebhookViewAsync(string id, string secret)
		{
			var channel = await _channels.GetChannelByIdAsync(DepartmentId, id);
			if (channel == null || channel.ChannelType != (int)IntakeChannelTypes.Webhook)
				return null;

			return new IntakeWebhookView
			{
				IntakeChannelId = channel.IntakeChannelId,
				Name = channel.Name,
				Url = WebhookUrl(channel.Address),
				Secret = secret,
				HasSecret = !string.IsNullOrWhiteSpace(channel.WebhookSecretProtected),
				ToleranceSeconds = Config.IntakeConfig.WebhookTimestampToleranceSeconds
			};
		}

		private async Task<IntakeChannelEditView> WithLookupsAsync(IntakeChannelEditView model)
		{
			model.EmailDomain = Config.InboundEmailConfig.DispatchDomain;
			model.ProvisionedNumbers = await _channels.GetProvisionedNumbersAsync(DepartmentId, (IntakeChannelTypes)model.ChannelType) ?? new List<string>();
			// A number takes one channel of each kind: the ones another channel of this kind has are shown with its name, not offered.
			if (model.ProvisionedNumbers.Count > 0)
				model.NumbersInUse = (await _channels.GetChannelsForDepartmentAsync(DepartmentId))
					.Where(c => c.ChannelType == model.ChannelType && !string.Equals(c.IntakeChannelId, model.IntakeChannelId, StringComparison.OrdinalIgnoreCase) &&
						model.ProvisionedNumbers.Contains(c.Address))
					.GroupBy(c => c.Address).ToDictionary(g => g.Key, g => g.First().Name);
			model.Priorities = (await _calls.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId) ?? new List<DepartmentCallPriority>())
				.Where(p => p != null && !p.IsDeleted).OrderBy(p => p.Sort)
				.Select(p => new KeyValuePair<int, string>(p.DepartmentCallPriorityId, p.Name)).ToList();
			model.CallTypes = (await _calls.GetCallTypesForDepartmentAsync(DepartmentId) ?? new List<CallType>())
				.Where(t => t != null && !string.IsNullOrWhiteSpace(t.Type)).OrderBy(t => t.Type)
				.Select(t => new KeyValuePair<int, string>(t.CallTypeId, t.Type)).ToList();
			model.TemplateFormats = Enum.GetValues(typeof(CallEmailTypes)).Cast<CallEmailTypes>()
				.Where(f => f != CallEmailTypes.AI)
				.Select(f => new KeyValuePair<int, string>((int)f, f.ToString())).ToList();

			// The channel uses the department's CAD update settings (saved, or the built-in behaviour of the channel's format), so whether it
			// may accept CAD updates follows the format picked on the page: the formats it is on for go to the page, which re-checks on a change.
			var cadFormat = model.ProcessingMode == (int)IntakeProcessingModes.Template ? model.TemplateFormat ?? (int)CallEmailTypes.Generic : (int)CallEmailTypes.Generic;
			var storedCad = await _departmentSettings.GetStoredEmailCallUpdateConfigAsync(DepartmentId);
			model.CadUpdateFormats = model.TemplateFormats.Select(f => f.Key).Append((int)CallEmailTypes.Generic).Distinct()
				.Where(f => CadUpdatesOn(storedCad, f)).ToList();
			model.CadUpdatesAvailable = model.CadUpdateFormats.Contains(cadFormat);
			return model;
		}

		/// <summary>As IDepartmentSettingsService.GetEmailCallUpdateConfigAsync reads it: the saved settings, else the format's built-in behaviour.</summary>
		public static bool CadUpdatesOn(EmailCallUpdateConfig stored, int formatType) =>
			(stored ?? EmailCallUpdatePresets.ForFormat(formatType) ?? new EmailCallUpdateConfig()).Enabled;

		private static IntakeChannelEditView ToView(IntakeChannel channel) => new IntakeChannelEditView
		{
			IntakeChannelId = channel.IntakeChannelId,
			Name = channel.Name,
			Description = channel.Description,
			ChannelType = channel.ChannelType,
			Address = channel.ChannelType == (int)IntakeChannelTypes.Webhook ? null : channel.Address,
			ProcessingMode = channel.ProcessingMode,
			TemplateFormat = channel.TemplateFormat,
			AllowedSenders = channel.AllowedSenders?.Replace(",", ", "),
			DefaultPriority = channel.DefaultPriority,
			DefaultCallTypeId = channel.DefaultCallTypeId,
			SendAcknowledgement = channel.SendAcknowledgement,
			CadUpdates = channel.CadUpdates,
			IsEnabled = channel.IsEnabled
		};

		private string ErrorText(string code)
		{
			switch (code)
			{
				case "InvalidAddress":
					return _localizer["Error.InvalidAddress"].Value;
				case "AddressInUse":
					return _localizer["Error.AddressInUse"].Value;
				case "EmailDomainNotResgrid":
					return _localizer["Error.EmailDomainNotResgrid", Config.InboundEmailConfig.DispatchDomain].Value;
				case "NumberNotProvisioned":
					return _localizer["Error.NumberNotProvisioned"].Value;
				case "NameInUse":
					return _localizer["Error.NameInUse"].Value;
				case "NameRequired":
					return _localizer["Error.NameRequired"].Value;
				case "InvalidSenders":
					return _localizer["Error.InvalidSenders"].Value;
				default:
					return _localizer["Error.Invalid"].Value;
			}
		}

		private static object BlockSnapshot(IntakeBlockedSender block) => new
		{
			block.IntakeBlockedSenderId, block.Sender, block.ChannelType, block.Reason, block.CallId, block.BlockedByUserId, block.BlockedOn, block.ExpiresOn
		};

		private void AuditDismissal(int callId, IntakeDismissResult outcome)
		{
			AuditBlock(null, new
			{
				IntakeCallDismissedAsSpam = callId,
				IntakeBlockedSender = outcome.Block == null ? null : BlockSnapshot(outcome.Block),
				outcome.SenderNotBlockable
			});
		}

		private void AuditBlock(object before, object after)
		{
			_events.SendMessage(new AuditEvent
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Type = AuditLogTypes.DepartmentSettingsChanged,
				Before = before == null ? null : JsonConvert.SerializeObject(before),
				After = after == null ? null : JsonConvert.SerializeObject(after),
				Successful = true,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}"
			});
		}

		/// <summary>One change to a channel (IntakeChannelAudit snapshots), with the request behind it; nothing when nothing changed.</summary>
		private void Audit(string before, string after)
		{
			if (before == after)
				return;

			var audit = IntakeChannelAudit.Event(DepartmentId, UserId, before, after);
			audit.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			audit.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_events.SendMessage(audit);
		}
	}
}
