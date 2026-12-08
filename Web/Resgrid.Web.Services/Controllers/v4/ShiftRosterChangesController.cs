using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftRosterChanges;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using LaborRuleApi = Resgrid.Web.Services.Controllers.v4.LaborRulesController;
using ShiftsApi = Resgrid.Web.Services.Controllers.v4.ShiftsController;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM2 roster changes (VS9 / VS10): bulk one-time and permanent ("From this day on") changes, copy day / week, day roster and
	/// shift definition templates, and shift day waitlists. Every change has a preview (nothing written). Changes are limited to the groups
	/// the caller supervises (another group's change comes back as not_allowed); a permanent change edits the standing roster and needs
	/// Shift_Update, as Edit Shift does. Behind the Shifts.Workspace flag (staged rollout).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class ShiftRosterChangesController : V4AuthenticatedApiControllerbase
	{
		private readonly IShiftRosterChangesService _rosterChangesService;
		private readonly IShiftsService _shiftsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly Resgrid.Model.Providers.IEventAggregator _eventAggregator;

		public ShiftRosterChangesController(IShiftRosterChangesService rosterChangesService, IShiftsService shiftsService, IDepartmentsService departmentsService,
			IDepartmentGroupsService departmentGroupsService, IPersonnelRolesService personnelRolesService, IDepartmentSettingsService departmentSettingsService,
			IAuthorizationService authorizationService, IFeatureToggleService featureToggleService, Resgrid.Model.Providers.IEventAggregator eventAggregator)
		{
			_rosterChangesService = rosterChangesService;
			_shiftsService = shiftsService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_departmentSettingsService = departmentSettingsService;
			_authorizationService = authorizationService;
			_featureToggleService = featureToggleService;
			_eventAggregator = eventAggregator;
		}

		#region Bulk and copy

		/// <summary>Plans a bulk change (nothing written): every change on every day with its state, warnings and labor rule findings.</summary>
		[HttpPost("PreviewBulk")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> PreviewBulk(RosterBulkInput input, CancellationToken cancellationToken) =>
			BulkAsync(input, false, cancellationToken);

		/// <summary>Applies a bulk change: one-time (Scope 0, the dates given) or permanent from one day (Scope 1, needs Shift_Update).</summary>
		[HttpPost("ApplyBulk")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> ApplyBulk(RosterBulkInput input, CancellationToken cancellationToken) =>
			BulkAsync(input, true, cancellationToken);

		/// <summary>Plans copying a day or week of a shift's roster onto other days (nothing written).</summary>
		[HttpPost("PreviewCopy")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> PreviewCopy(RosterCopyInput input, CancellationToken cancellationToken) =>
			CopyAsync(input, false, cancellationToken);

		/// <summary>Copies a day or week of a shift's roster onto other days (day-only changes).</summary>
		[HttpPost("ApplyCopy")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> ApplyCopy(RosterCopyInput input, CancellationToken cancellationToken) =>
			CopyAsync(input, true, cancellationToken);

		private async Task<ActionResult<RosterChangeResult>> BulkAsync(RosterBulkInput input, bool apply, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!Enum.IsDefined(typeof(RosterChangeScopes), input.Scope))
				return Reply("invalid_scope");

			if (!TryParseDates(input.Dates, out var dates))
				return Reply("invalid_request");

			var scope = (RosterChangeScopes)input.Scope;
			if (scope == RosterChangeScopes.FromThisDayOn && !CanEditStandingRoster)
				return Reply("not_allowed");

			var request = new RosterChangeRequest
			{
				ShiftId = input.ShiftId,
				Scope = scope,
				Dates = dates,
				Changes = (input.Changes ?? new List<RosterChangeInput>()).Select(x => x == null
					? null
					: new RosterChange { Kind = (RosterChangeKinds)x.Kind, UserId = x.UserId, FromGroupId = x.FromGroupId, ToGroupId = x.ToGroupId }).ToList(),
				LaborRuleReason = input.LaborRuleReason,
				Note = input.Note
			};

			var actor = await ActorAsync();
			var outcome = apply
				? await _rosterChangesService.ApplyBulkAsync(actor, request, cancellationToken)
				: await _rosterChangesService.PreviewBulkAsync(actor, request, cancellationToken);

			return await OutcomeAsync(outcome, true);
		}

		private async Task<ActionResult<RosterChangeResult>> CopyAsync(RosterCopyInput input, bool apply, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!TryParseDate(input.SourceStart, out var sourceStart) || !TryParseDate(input.TargetStart, out var targetStart) ||
			    !Enum.IsDefined(typeof(RosterApplyModes), input.Mode))
				return Reply("invalid_request");

			var request = new RosterCopyRequest
			{
				SourceShiftId = input.SourceShiftId,
				SourceStart = sourceStart,
				Days = input.Days,
				TargetShiftId = input.TargetShiftId ?? 0,
				TargetStart = targetStart,
				Mode = (RosterApplyModes)input.Mode,
				GroupId = input.GroupId,
				LaborRuleReason = input.LaborRuleReason,
				Note = input.Note
			};

			var actor = await ActorAsync();
			var outcome = apply
				? await _rosterChangesService.ApplyCopyAsync(actor, request, cancellationToken)
				: await _rosterChangesService.PreviewCopyAsync(actor, request, cancellationToken);

			return await OutcomeAsync(outcome, true);
		}

		#endregion Bulk and copy

		#region Templates

		/// <summary>The department's templates (kind 1 day roster, 2 shift definition; shiftId: day rosters saved from that shift).</summary>
		[HttpGet("GetTemplates")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftTemplatesResult>> GetTemplates(int? kind = null, int? shiftId = null)
		{
			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var result = new ShiftTemplatesResult();
			var templates = await _rosterChangesService.GetTemplatesAsync(DepartmentId, kind > 0 ? kind : null, shiftId > 0 ? shiftId : null);
			var lookups = await LookupsAsync(false);

			result.Data = templates.Select(x => TemplateData(x, lookups)).ToList();
			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>One template with its members (day roster) or definition.</summary>
		[HttpGet("GetTemplate")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftTemplateResult>> GetTemplate(int id)
		{
			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var result = new ShiftTemplateResult();
			var template = await _rosterChangesService.GetTemplateAsync(DepartmentId, id);
			if (template == null)
			{
				result.Status = ResponseHelper.Failure;
				ResponseHelper.PopulateV4ResponseData(result);
				return result;
			}

			var lookups = await LookupsAsync(true);
			var data = TemplateData(template, lookups);

			if (template.Kind == (int)ShiftTemplateKinds.DayRoster)
			{
				data.Entries = ShiftTemplatePayloads.ReadDayRoster(template).Entries.Where(x => x != null).Select(x => new ShiftTemplateEntryData
				{
					UserId = x.UserId,
					Name = lookups.NameOf(x.UserId) ?? "",
					GroupId = x.GroupId,
					GroupName = lookups.GroupOf(x.GroupId) ?? ""
				}).ToList();
			}
			else
			{
				var definition = ShiftTemplatePayloads.ReadDefinition(template);
				data.Definition = new ShiftTemplateDefinitionData
				{
					StartMinuteOfDay = definition.StartMinuteOfDay,
					DurationMinutes = definition.DurationMinutes,
					Color = definition.Color,
					Code = definition.Code,
					AssignmentType = definition.AssignmentType,
					RequireApproval = definition.RequireApproval,
					Groups = definition.Groups.Where(x => x != null).Select(x => new ShiftTemplateGroupData
					{
						GroupId = x.GroupId,
						Name = lookups.GroupOf(x.GroupId) ?? "",
						Roles = (x.Roles ?? new List<ShiftDefinitionTemplateRole>()).Where(r => r != null).Select(r => new ShiftTemplateRoleData
						{
							RoleId = r.RoleId,
							Name = lookups.Roles.TryGetValue(r.RoleId, out var roleName) ? roleName : "",
							Required = r.Required,
							Optional = r.Optional
						}).ToList()
					}).ToList(),
					Positions = definition.Positions.Where(x => x != null).Select(x => new ShiftTemplatePositionData
					{
						Name = x.Name,
						GroupId = x.GroupId,
						RoleId = x.RoleId,
						UnitId = x.UnitId,
						MinimumCount = x.MinimumCount,
						IsRequired = x.IsRequired
					}).ToList()
				};
			}

			result.Data = data;
			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>Saves a day's roster (one group, or the whole shift) as a template. Id = the template id.</summary>
		[HttpPost("SaveDayTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<RosterChangeResult>> SaveDayTemplate(SaveDayTemplateInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			return await OutcomeAsync(await _rosterChangesService.SaveDayTemplateAsync(await ActorAsync(), input.ShiftDayId, input.Name, input.GroupId, cancellationToken),
				false);
		}

		/// <summary>Saves a shift's times, groups with role needs and positions as a template. Id = the template id.</summary>
		[HttpPost("SaveShiftTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<RosterChangeResult>> SaveShiftTemplate(SaveShiftTemplateInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			return await OutcomeAsync(await _rosterChangesService.SaveDefinitionTemplateAsync(await ActorAsync(), input.ShiftId, input.Name, cancellationToken), false);
		}

		/// <summary>Renames a template.</summary>
		[HttpPost("RenameTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<RosterChangeResult>> RenameTemplate(RenameTemplateInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			return await OutcomeAsync(await _rosterChangesService.RenameTemplateAsync(await ActorAsync(), input.ShiftTemplateId, input.Name, cancellationToken), false);
		}

		/// <summary>Deletes a template (soft).</summary>
		[HttpPost("DeleteTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<RosterChangeResult>> DeleteTemplate(DeleteTemplateInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			return await OutcomeAsync(await _rosterChangesService.DeleteTemplateAsync(await ActorAsync(), input.ShiftTemplateId, cancellationToken), false);
		}

		/// <summary>Plans applying a day roster template (nothing written).</summary>
		[HttpPost("PreviewApplyTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> PreviewApplyTemplate(ApplyTemplateInput input, CancellationToken cancellationToken) =>
			ApplyTemplateCoreAsync(input, false, cancellationToken);

		/// <summary>Applies a day roster template to days (Scope 0) or to the standing roster from a day (Scope 1, needs Shift_Update).</summary>
		[HttpPost("ApplyTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public Task<ActionResult<RosterChangeResult>> ApplyTemplate(ApplyTemplateInput input, CancellationToken cancellationToken) =>
			ApplyTemplateCoreAsync(input, true, cancellationToken);

		private async Task<ActionResult<RosterChangeResult>> ApplyTemplateCoreAsync(ApplyTemplateInput input, bool apply, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!Enum.IsDefined(typeof(RosterChangeScopes), input.Scope))
				return Reply("invalid_scope");

			if (!TryParseDates(input.Dates, out var dates) || !Enum.IsDefined(typeof(RosterApplyModes), input.Mode))
				return Reply("invalid_request");

			var scope = (RosterChangeScopes)input.Scope;
			if (scope == RosterChangeScopes.FromThisDayOn && !CanEditStandingRoster)
				return Reply("not_allowed");

			var request = new RosterTemplateApplyRequest
			{
				ShiftTemplateId = input.ShiftTemplateId,
				ShiftId = input.ShiftId ?? 0,
				Dates = dates,
				Scope = scope,
				Mode = (RosterApplyModes)input.Mode,
				LaborRuleReason = input.LaborRuleReason,
				Note = input.Note
			};

			var actor = await ActorAsync();
			var outcome = apply
				? await _rosterChangesService.ApplyTemplateAsync(actor, request, cancellationToken)
				: await _rosterChangesService.PreviewApplyTemplateAsync(actor, request, cancellationToken);

			return await OutcomeAsync(outcome, true);
		}

		/// <summary>Creates a shift from a shift definition template with the given days. Id = the new shift id.</summary>
		[HttpPost("CreateShiftFromTemplate")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<ActionResult<RosterChangeResult>> CreateShiftFromTemplate(CreateShiftFromTemplateInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!TryParseDates(input.Days, out var days, allowEmpty: true))
				return Reply("invalid_request");

			var outcome = await _rosterChangesService.CreateShiftFromTemplateAsync(await ActorAsync(), input.ShiftTemplateId, input.Name, days, cancellationToken);
			if (outcome.Success && outcome.Id.HasValue)
			{
				try
				{
					var saved = await _shiftsService.GetShiftByIdAsync(outcome.Id.Value);
					var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
					_eventAggregator.SendMessage<ShiftCreatedEvent>(new ShiftCreatedEvent { DepartmentId = DepartmentId, DepartmentNumber = number, Item = saved });
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"ShiftId:{outcome.Id} created from a template: ShiftCreatedEvent");
				}
			}

			return await OutcomeAsync(outcome, false);
		}

		#endregion Templates

		#region Waitlist

		/// <summary>A shift day's waitlist in promotion order: everyone for supervisors of the group, the caller's own rows otherwise.</summary>
		[HttpGet("GetWaitlist")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<WaitlistResult>> GetWaitlist(int shiftDayId)
		{
			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var result = new WaitlistResult();
			var shift = await DepartmentShiftOfDayAsync(shiftDayId);
			if (shift == null)
			{
				result.Status = ResponseHelper.Failure;
				ResponseHelper.PopulateV4ResponseData(result);
				return result;
			}

			var scope = await ScopeAsync();
			var entries = (await _shiftsService.GetShiftDayWaitlistAsync(shiftDayId) ?? new List<ShiftWaitlistEntry>())
				.Where(x => SameUser(x.UserId, UserId) || scope.CanManageShiftGroup(shift, x.GroupId)).ToList();
			var lookups = await LookupsAsync(false);

			result.Data = entries.Select(x => new WaitlistEntryData
			{
				ShiftSignupId = x.ShiftSignupId,
				UserId = x.UserId,
				Name = lookups.NameOf(x.UserId) ?? "",
				GroupId = x.GroupId,
				GroupName = lookups.GroupOf(x.GroupId) ?? "",
				Position = x.Position,
				SignedUpOnUtc = x.SignedUpOnUtc.ToString("o", CultureInfo.InvariantCulture),
				IsMe = SameUser(x.UserId, UserId)
			}).ToList();
			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>Puts the caller on a full group's waitlist for the day. Id = the waitlist row; Data.Position = their place.</summary>
		[HttpPost("JoinWaitlist")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<WaitlistWriteResult>> JoinWaitlist(WaitlistInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (await DepartmentShiftOfDayAsync(input.ShiftDayId) == null)
				return WaitlistReply("not_found");

			var joined = await _shiftsService.JoinShiftDayWaitlistAsync(input.ShiftDayId, input.GroupId, UserId, cancellationToken);
			if (!joined.Success)
				return WaitlistReply(WaitlistErrorCode(joined.Error));

			var id = joined.Item?.ShiftSignupId ?? 0;
			var position = (await _shiftsService.GetShiftDayWaitlistAsync(input.ShiftDayId) ?? new List<ShiftWaitlistEntry>())
				.FirstOrDefault(x => x.ShiftSignupId == id)?.Position ?? 0;

			return WaitlistReply(null, id, position);
		}

		/// <summary>Takes the caller off the day's waitlist (one group, or every group when none is given).</summary>
		[HttpPost("LeaveWaitlist")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<WaitlistWriteResult>> LeaveWaitlist(WaitlistInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (await DepartmentShiftOfDayAsync(input.ShiftDayId) == null)
				return WaitlistReply("not_found");

			var left = await _shiftsService.LeaveShiftDayWaitlistAsync(input.ShiftDayId, input.GroupId, UserId, cancellationToken);
			return WaitlistReply(left.Success ? null : WaitlistErrorCode(left.Error));
		}

		/// <summary>The v4 Shifts codes plus the waitlist ones.</summary>
		public static string WaitlistErrorCode(ShiftActionErrors error)
		{
			switch (error)
			{
				case ShiftActionErrors.AlreadyWaitlisted: return "already_waitlisted";
				case ShiftActionErrors.SeatAvailable: return "seat_available";
				case ShiftActionErrors.NotOnWaitlist: return "not_on_waitlist";
				default: return ShiftsApi.ToErrorCode(error);
			}
		}

		private ActionResult<WaitlistWriteResult> WaitlistReply(string error, int id = 0, int position = 0)
		{
			var result = new WaitlistWriteResult
			{
				Id = id > 0 ? id.ToString(CultureInfo.InvariantCulture) : "",
				ErrorCode = error ?? "",
				Data = String.IsNullOrEmpty(error) && id > 0 ? new WaitlistPositionData { Position = position } : null,
				Status = String.IsNullOrEmpty(error) ? ResponseHelper.Success : ResponseHelper.Failure
			};

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		#endregion Waitlist

		#region Helpers

		/// <summary>A permanent change edits the standing roster: the Shift_Update right, as Edit Shift.</summary>
		private bool CanEditStandingRoster => User.HasClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update);

		private async Task<ShiftManagementScope> ScopeAsync() =>
			await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();

		private async Task<RosterChangeActor> ActorAsync() => new RosterChangeActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			Scope = await ScopeAsync(),
			IpAddress = RequestIp(),
			UserAgent = HttpContext?.Request?.Headers["User-Agent"].ToString()
		};

		/// <summary>The caller's IP for the audit, or null when it cannot be told (the helper throws; a roster change never fails for it).</summary>
		private string RequestIp()
		{
			try
			{
				return HttpContext?.Request == null ? null : IpAddressHelper.GetRequestIP(HttpContext.Request, true);
			}
			catch (Exception)
			{
				return null;
			}
		}

		private async Task<bool> IsWorkspaceOnAsync()
		{
			try
			{
				return await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "The Shifts.Workspace flag could not be read for roster changes.");
				return false;
			}
		}

		private async Task<Shift> DepartmentShiftOfDayAsync(int shiftDayId)
		{
			if (shiftDayId <= 0)
				return null;

			var day = await _shiftsService.GetShiftDayByIdAsync(shiftDayId);
			if (day == null)
				return null;

			var shift = day.Shift != null && day.Shift.Groups != null ? day.Shift : await _shiftsService.GetShiftByIdAsync(day.ShiftId);
			return shift != null && shift.DepartmentId == DepartmentId ? shift : null;
		}

		private ActionResult<RosterChangeResult> Reply(string error)
		{
			var result = new RosterChangeResult { ErrorCode = error ?? "", Status = String.IsNullOrEmpty(error) ? ResponseHelper.Success : ResponseHelper.Failure };
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		private async Task<ActionResult<RosterChangeResult>> OutcomeAsync(RosterChangeOutcome outcome, bool withItems)
		{
			outcome = outcome ?? RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);
			var result = new RosterChangeResult
			{
				Id = outcome.Id.HasValue ? outcome.Id.Value.ToString(CultureInfo.InvariantCulture) : "",
				ErrorCode = outcome.Error ?? "",
				RequiresReason = outcome.RequiresReason,
				Status = outcome.Success ? ResponseHelper.Success : ResponseHelper.Failure
			};

			if (outcome.LaborGate != null && outcome.LaborGate.HasFindings)
				result.LaborRuleFindings = LaborRuleApi.FindingsData(outcome.LaborGate);

			if (withItems && (outcome.Success || outcome.Items.Any()))
			{
				var names = outcome.Items.Any() ? (await LookupsAsync(false)) : null;
				var counts = outcome.Counts;
				result.Data = new RosterChangeOutcomeData
				{
					Applied = outcome.Applied,
					RequiresReason = outcome.RequiresReason,
					Blocked = outcome.Blocked,
					Counts = new RosterChangeCountsData
					{
						Apply = counts.Apply,
						NoChange = counts.NoChange,
						Skipped = counts.Skipped,
						Blocked = counts.Blocked,
						Applied = counts.Applied,
						Failed = counts.Failed,
						Added = counts.Added,
						Removed = counts.Removed,
						Moved = counts.Moved
					},
					Items = outcome.Items.Select(x => new RosterChangeItemData
					{
						ShiftId = x.ShiftId,
						ShiftDayId = x.ShiftDayId,
						Date = x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
						Scope = (int)x.Scope,
						Kind = (int)x.Kind,
						UserId = x.UserId,
						Name = names?.NameOf(x.UserId) ?? "",
						FromGroupId = x.FromGroupId,
						ToGroupId = x.ToGroupId,
						State = (int)x.State,
						Reason = x.Reason ?? "",
						Warnings = x.Warnings ?? new List<string>()
					}).ToList()
				};
				result.PageSize = result.Data.Items.Count;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		private sealed class Lookups
		{
			public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			public Dictionary<int, string> Groups { get; set; } = new Dictionary<int, string>();

			public Dictionary<int, string> Shifts { get; set; } = new Dictionary<int, string>();

			public Dictionary<int, string> Roles { get; set; } = new Dictionary<int, string>();

			public ShiftManagementScope Scope { get; set; } = ShiftManagementScope.None();

			public string NameOf(string userId) => userId != null && Names.TryGetValue(userId, out var name) ? name : null;

			public string GroupOf(int? groupId) => groupId.HasValue && Groups.TryGetValue(groupId.Value, out var name) ? name : null;
		}

		private async Task<Lookups> LookupsAsync(bool withRoles)
		{
			var lookups = new Lookups { Scope = await ScopeAsync() };

			foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !String.IsNullOrWhiteSpace(name.UserId) && !lookups.Names.ContainsKey(name.UserId))
					lookups.Names[name.UserId] = name.Name;

			foreach (var group in await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				if (group != null)
					lookups.Groups[group.DepartmentGroupId] = group.Name;

			foreach (var shift in await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				if (shift != null)
					lookups.Shifts[shift.ShiftId] = shift.Name;

			if (withRoles)
				foreach (var role in await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
					if (role != null)
						lookups.Roles[role.PersonnelRoleId] = role.Name;

			return lookups;
		}

		private ShiftTemplateData TemplateData(ShiftTemplate template, Lookups lookups)
		{
			var day = template.Kind == (int)ShiftTemplateKinds.DayRoster ? ShiftTemplatePayloads.ReadDayRoster(template) : null;
			var definition = template.Kind == (int)ShiftTemplateKinds.ShiftDefinition ? ShiftTemplatePayloads.ReadDefinition(template) : null;

			return new ShiftTemplateData
			{
				ShiftTemplateId = template.ShiftTemplateId,
				Kind = template.Kind,
				Name = template.Name,
				ShiftId = template.ShiftId,
				ShiftName = template.ShiftId.HasValue && lookups.Shifts.TryGetValue(template.ShiftId.Value, out var shiftName) ? shiftName : "",
				GroupId = template.DepartmentGroupId,
				GroupName = lookups.GroupOf(template.DepartmentGroupId) ?? "",
				EntryCount = day?.Entries?.Count ?? 0,
				GroupCount = definition?.Groups?.Count ?? 0,
				CreatedOnUtc = template.CreatedOnUtc.ToString("o", CultureInfo.InvariantCulture),
				UpdatedOnUtc = template.UpdatedOnUtc.ToString("o", CultureInfo.InvariantCulture),
				CanManage = ShiftTemplatePayloads.CanManage(lookups.Scope, template, UserId)
			};
		}

		private static bool TryParseDate(string value, out DateTime date) =>
			DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		private static bool TryParseDates(IEnumerable<string> values, out List<DateTime> dates, bool allowEmpty = false)
		{
			dates = new List<DateTime>();
			foreach (var value in values ?? Enumerable.Empty<string>())
			{
				if (!TryParseDate(value, out var date))
					return false;

				if (!dates.Contains(date))
					dates.Add(date);
			}

			return allowEmpty || dates.Count > 0;
		}

		private static bool SameUser(string a, string b) => a != null && b != null && String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		#endregion Helpers
	}
}
