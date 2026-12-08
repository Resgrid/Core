using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review (shifts-scheduling-modernization-plan.md §11.3, §11.5, §12). The gate contract is on
	/// <see cref="IChecklistReviewService"/>: reads need Workforce.Pro offered and Workforce.Reviews (fresh, fail closed) and an active member;
	/// writes need the add-on licensed; reviewing needs the policy's reviewer rule AND a seat held by the ACTING member (D33); configuring a
	/// policy needs Manage Checklists and a seat. Review rows live in the Workforce Pro side tables (ChecklistReviewPolicies, ChecklistReviews,
	/// ChecklistReviewActions): this service reads the free Checklists tables and never writes them, so a completion's answers, files, state and
	/// SubmissionHash stay exactly as submitted. A return asks the submitter for a correction run (a new run, started through
	/// <see cref="IChecklistsService"/>) that is linked both ways. Writes run in one transaction under the department lock with their append-only
	/// action rows and audit rows; F13 workflow events and notifications go out after commit. The reviewer's comment is the private Content of the
	/// action row, ADP-sealed for protected departments.
	/// </summary>
	public sealed partial class ChecklistReviewService : IChecklistReviewService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.Reviews.Reviews", typeof(SupportedLocales).Assembly);

		public const string SystemUserId = "system";
		public const int NoteMaxLength = 8000;
		public const int MaxDueMinutes = 30 * 24 * 60;
		public const int MaxBatch = 200;
		/// <summary>The most pending reviews a lane or a reviewer list reads in one go.</summary>
		public const int MemoryCap = 500;
		/// <summary>The signature subject a review approval binds to (SignatureSubjectKinds.ChecklistReview, 31).</summary>
		public const string SignatureSubjectKindName = nameof(SignatureSubjectKinds.ChecklistReview);
		public const string ApprovalStatementKey = "ApprovalStatement";
		public const string DefaultApprovalStatement = "I reviewed this checklist run and approve it as submitted.";

		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IChecklistRepository _checklists;
		private readonly IChecklistAuthorizationService _checklistAuthorization;
		private readonly Lazy<IChecklistsService> _runs;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentSettingsService _settings;
		private readonly ICommunicationService _communication;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly Lazy<ISignatureService> _signatures;
		private readonly ReviewInboxSources _sources;
		private readonly TimeProvider _clock;
		/// <summary>SM3 crews for CrewLead reviewers (lazy and optional: absent, a CrewLead review has no lead and only admins act on it).</summary>
		private readonly Lazy<IShiftRotationService> _rotations;

		public ChecklistReviewService(IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions, IChecklistRepository checklists,
			IChecklistAuthorizationService checklistAuthorization, Lazy<IChecklistsService> runs, IUserProfileService profiles, IDepartmentSettingsService settings,
			ICommunicationService communication, IUnitOfWork uow, IAuditLogsRepository audit, IEventAggregator events, Lazy<IProtectedReadService> read,
			Lazy<IProtectedWriteService> write, Lazy<ISignatureService> signatures, Lazy<IRecordsService> records, Lazy<IRecordsAuthorizationService> recordsAuthorization,
			Lazy<IRecordsCutoverService> recordsCutover, Lazy<IWorkOrdersService> workOrders, Lazy<IWorkOrderAuthorizationService> workOrderAuthorization,
			Lazy<IReadinessAccessService> readiness, Lazy<ITrainingSubmissionService> trainingSubmissions, Lazy<IEnumerable<IReviewInboxLaneSource>> laneSources,
			Lazy<IShiftsService> shifts, Lazy<IAuthorizationService> authorization, Lazy<IApprovalChainService> approvals, Lazy<IShiftLogService> shiftLogs,
			TimeProvider clock = null, Lazy<IShiftRotationService> rotations = null)
		{
			_rows = rows; _workforcePro = workforcePro; _flags = flags; _departments = departments; _groups = groups; _roles = roles; _permissions = permissions;
			_checklists = checklists; _checklistAuthorization = checklistAuthorization; _runs = runs; _profiles = profiles; _settings = settings;
			_communication = communication; _uow = uow; _audit = audit; _events = events; _read = read; _write = write; _signatures = signatures;
			_sources = new ReviewInboxSources
			{
				Records = records, RecordsAuthorization = recordsAuthorization, RecordsCutover = recordsCutover, WorkOrders = workOrders,
				WorkOrderAuthorization = workOrderAuthorization, Readiness = readiness, TrainingSubmissions = trainingSubmissions, LaneSources = laneSources,
				Shifts = shifts, Authorization = authorization, Approvals = approvals, ShiftLogs = shiftLogs
			};
			_clock = clock ?? TimeProvider.System;
			_rotations = rotations;
		}

		/// <summary>The inbox lanes' module sources, resolved only when a lane is built (never at construction).</summary>
		private sealed class ReviewInboxSources
		{
			public Lazy<IRecordsService> Records;
			public Lazy<IRecordsAuthorizationService> RecordsAuthorization;
			public Lazy<IRecordsCutoverService> RecordsCutover;
			public Lazy<IWorkOrdersService> WorkOrders;
			public Lazy<IWorkOrderAuthorizationService> WorkOrderAuthorization;
			public Lazy<IReadinessAccessService> Readiness;
			public Lazy<ITrainingSubmissionService> TrainingSubmissions;
			/// <summary>Lane parts other layers provide (the LMS grading queue): baseline code never takes LMS types (§17.3).</summary>
			public Lazy<IEnumerable<IReviewInboxLaneSource>> LaneSources;
			public Lazy<IShiftsService> Shifts;
			public Lazy<IAuthorizationService> Authorization;
			public Lazy<IApprovalChainService> Approvals;
			/// <summary>SM12 shift logs (its review queue keeps the shift log gate); lazy, as the shift log service reaches Records.</summary>
			public Lazy<IShiftLogService> ShiftLogs;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static DepartmentTaskException Fail(int status, string code) => new DepartmentTaskException(status, code);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 64;

		private static string EnumName<TEnum>(int? value) where TEnum : struct, Enum
		{
			if (!value.HasValue) return null;
			var typed = (TEnum)Enum.ToObject(typeof(TEnum), value.Value);
			return Enum.IsDefined(typeof(TEnum), typed) ? typed.ToString() : value.Value.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>The signature subject of a review approval (nullable for the callers that predate the value).</summary>
		public static SignatureSubjectKinds? ApprovalSignatureSubject => SignatureSubjectKinds.ChecklistReview;

		/// <summary>The canonical text an approval signature covers: the review, the run and its submission hash (operational values only).</summary>
		public static string ApprovalArtifact(ChecklistReview review, string submissionHash) => JsonConvert.SerializeObject(new
		{
			Kind = "checklist-review-approval/1", ReviewId = review?.Id, review?.CompletionId, review?.DefinitionId, review?.VersionId, SubmissionHash = submissionHash,
			review?.FailedItemCount, review?.SubmitterUserId
		});

		/// <summary>The id of the CorrectionLinked action of one correction run on one returned review: derived from the pair, so the link is recorded
		/// once however many times the run's submission is delivered (PR #596 R2-11).</summary>
		public static string CorrectionLinkActionId(string returnedReviewId, string correctionCompletionId) =>
			new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("checklist-review:correction-linked:" + returnedReviewId?.ToLowerInvariant() + ":" + correctionCompletionId?.ToLowerInvariant()))
				.Take(16).ToArray()).ToString("D");

		// ---------------------------------------------------------------- gate

		/// <summary>One gate evaluation for the acting member: the Workforce Pro access, admin and group-admin standing and the member's roles.</summary>
		private sealed class Ctx
		{
			public DepartmentTaskActor Actor { get; init; }
			public WorkforceProAccess Access { get; init; }
			public bool IsAdmin { get; init; }
			public DepartmentGroup Group { get; init; }
			public bool IsGroupAdmin { get; init; }
			public List<PersonnelRole> Roles { get; init; } = new List<PersonnelRole>();
			public HashSet<string> RoleIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
			public int DepartmentId => Actor.DepartmentId;
			public string UserId => Actor.UserId;
			public bool Licensed => Access.Licensed;
			public bool Seated => Access.HoldsSeat(Actor.UserId);
			public ChecklistActor Checklist => new ChecklistActor { DepartmentId = Actor.DepartmentId, UserId = Actor.UserId, GrantToken = Actor.GrantToken };
		}

		private async Task<WorkforceProAccess> WorkforceProAsync(int departmentId)
		{
			try { return await _workforcePro.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return WorkforceProAccess.NotOffered(departmentId); }
		}

		/// <summary>A child flag evaluated fresh (no flag cache); any failure reads as off.</summary>
		private async Task<bool> FlagAsync(string key, int departmentId)
		{
			try { return (await _flags.EvaluateFreshAsync(key, departmentId))?.IsEnabled == true; }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
		}

		private Task<bool> ReviewsFlagAsync(int departmentId) => FlagAsync(FeatureFlagKeys.WorkforceReviews, departmentId);

		/// <summary>Reads: Workforce.Pro offered, Workforce.Reviews on, an active member (404 ReviewsUnavailable / 403 MembershipRequired).</summary>
		private async Task<Ctx> ReadGateAsync(DepartmentTaskActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, "MembershipRequired");
			var access = await WorkforceProAsync(actor.DepartmentId);
			if (!access.Offered || !await ReviewsFlagAsync(actor.DepartmentId)) throw Fail(404, "ReviewsUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw Fail(403, "MembershipRequired");

			var departmentId = actor.DepartmentId;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId);
			var group = await _groups.GetGroupForUserAsync(actor.UserId, departmentId);
			if (group != null && group.DepartmentId != departmentId) group = null;
			var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, departmentId)) ?? new List<PersonnelRole>())
				.Where(r => r != null && r.DepartmentId == departmentId).ToList();
			return new Ctx
			{
				Actor = actor, Access = access, IsAdmin = isAdmin, Group = group, IsGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true, Roles = roles,
				RoleIds = new HashSet<string>(roles.Select(r => r.PersonnelRoleId.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal)
			};
		}

		/// <summary>Writes: the add-on licensed (402 WorkforceProRequired; read-only after a lapse, grace is licensed).</summary>
		private async Task<Ctx> WriteGateAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Licensed) throw Fail(402, "WorkforceProRequired");
			return ctx;
		}

		/// <summary>The ACTING member's seat (D33), mapped to the review codes.</summary>
		private static void RequireSeat(Ctx ctx)
		{
			try { ctx.Access.EnsureSeatedActor(ctx.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, "ReviewsUnavailable");
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, "WorkforceProRequired");
				throw Fail(403, "SeatRequired");
			}
		}

		/// <summary>The policy's reviewer rule (department admins always qualify): Role holds the role; GroupAdmins is an admin of that group; Person
		/// is that member; CrewLead is a lead of that crew (or of any crew on duty, for "*") at this moment.</summary>
		private async Task<bool> IsReviewerAsync(Ctx ctx, int reviewerKind, string reviewerId)
		{
			if (ctx.IsAdmin) return true;
			if (string.IsNullOrWhiteSpace(reviewerId)) return false;
			switch ((ChecklistReviewerKinds)reviewerKind)
			{
				case ChecklistReviewerKinds.Role:
					return ctx.RoleIds.Contains(reviewerId.Trim());
				case ChecklistReviewerKinds.GroupAdmins:
					if (!int.TryParse(reviewerId, NumberStyles.None, CultureInfo.InvariantCulture, out var groupId)) return false;
					if (ctx.Group != null && ctx.Group.DepartmentGroupId == groupId) return ctx.IsGroupAdmin;
					var group = await _groups.GetGroupByIdAsync(groupId, false);
					return group != null && group.DepartmentId == ctx.DepartmentId && group.IsUserGroupAdmin(ctx.UserId);
				case ChecklistReviewerKinds.Person:
					return Same(reviewerId, ctx.UserId);
				case ChecklistReviewerKinds.CrewLead:
					return (await CrewLeadsAsync(ctx.DepartmentId, reviewerId)).Contains(ctx.UserId);
				default:
					return false;
			}
		}

		/// <summary>Separation of duties (D30): the submitter never reviews their own run unless the policy allowed it when the run was submitted.</summary>
		private static bool SeparationAllows(Ctx ctx, ChecklistReview review) => review.AllowSubmitterReview || !Same(review.SubmitterUserId, ctx.UserId);

		/// <summary>Whether the actor can act on the review now (the same predicates the commands enforce).</summary>
		private async Task<bool> CanReviewAsync(Ctx ctx, ChecklistReview review) =>
			ctx.Licensed && ctx.Seated && ChecklistReviewRules.IsOpen(review) && SeparationAllows(ctx, review) && await IsReviewerAsync(ctx, review.ReviewerKind, review.ReviewerId);

		/// <summary>Reviewing: licensed (the write gate), the reviewer rule (403 PermissionRequired), the actor's seat (403 SeatRequired) and separation
		/// of duties (403 SeparationOfDuties).</summary>
		private async Task RequireReviewerAsync(Ctx ctx, ChecklistReview review)
		{
			if (!await IsReviewerAsync(ctx, review.ReviewerKind, review.ReviewerId)) throw Fail(403, "PermissionRequired");
			RequireSeat(ctx);
			if (!SeparationAllows(ctx, review)) throw Fail(403, "SeparationOfDuties");
		}

		private async Task<ChecklistReview> ReviewRowAsync(int departmentId, string reviewId)
		{
			if (!ValidId(reviewId)) throw Fail(404, "ReviewNotFound");
			var row = await _rows.GetAsync<ChecklistReview>(departmentId, reviewId);
			if (row == null || row.DepartmentId != departmentId) throw Fail(404, "ReviewNotFound");
			return row;
		}

		private async Task<ChecklistReview> ReviewForCompletionAsync(int departmentId, string completionId) =>
			(await _rows.ListAsync<ChecklistReview>(departmentId, new { CompletionId = completionId }, 0, 1))?.FirstOrDefault(r => r.DepartmentId == departmentId);

		private async Task<ChecklistReviewPolicy> PolicyRowAsync(int departmentId, string definitionId) =>
			(await _rows.ListAsync<ChecklistReviewPolicy>(departmentId, new { DefinitionId = definitionId }, 0, 1))?.FirstOrDefault(p => p.DepartmentId == departmentId);

		private async Task<ChecklistCompletion> CompletionAsync(int departmentId, string completionId)
		{
			if (!Guid.TryParseExact(completionId ?? string.Empty, "D", out _)) return null;
			var row = await _checklists.GetAsync<ChecklistCompletion>(departmentId, completionId);
			return row?.DepartmentId == departmentId ? row : null;
		}

		// ---------------------------------------------------------------- writes

		/// <summary>One transaction under the department's Workforce Pro lock; the after-commit steps (workflow, notifications) run once it commits.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<Func<Task>>, Task<T>> command)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Review commands own their transaction.");
			var after = new List<Func<Task>>();
			T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				await _rows.LockDepartmentAsync(departmentId);
				result = await command(after);
				_uow.CommitChanges();
			}
			catch
			{
				_uow.DiscardChanges();
				throw;
			}
			foreach (var step in after)
			{
				try { await step(); }
				catch (Exception ex) { Framework.Logging.LogException(ex); /* workflows and notices are not the record (§12.2 rule 7) */ }
			}
			return result;
		}

		/// <summary>Seals the wholly private Content through ADP (WorkOrdersService's non-split path): refused 403 ProtectedDataRequired when the
		/// department enforces protection and the text could not be enveloped.</summary>
		private async Task SealAsync(DepartmentTaskActor actor, ChecklistReviewAction row)
		{
			var fields = WorkforceTables.Fields<ChecklistReviewAction>();
			if (fields.Count == 0 || fields.Values.All(f => string.IsNullOrEmpty(f.Get(row)))) return;
			ProtectedWriteResult result;
			try
			{
				result = await _write.Value.PrepareRecordsEntityWriteAsync(row.DepartmentId, row, (ChecklistReviewAction)null, row.Id, fields, () => row.IsProtected = true,
					actor?.GrantToken, actor?.UserId, false);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				throw Fail(403, "ProtectedDataRequired");
			}
			if (result?.Success != true || result.IsProtected && fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(row)) && !ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(row))))
				throw Fail(403, "ProtectedDataRequired");
		}

		/// <summary>Appends a review action; a note goes in its private Content as {"Note": ...}, sealed. Actions are never updated or deleted.</summary>
		private async Task<ChecklistReviewAction> AppendActionAsync(DepartmentTaskActor actor, ChecklistReview review, ChecklistReviewActionKinds kind, string note = null,
			string subjectUserId = null, int step = 0, string id = null)
		{
			var row = new ChecklistReviewAction
			{
				Id = id ?? Guid.NewGuid().ToString("D"), DepartmentId = review.DepartmentId, CreatedOn = Now, CreatedBy = actor?.UserId, ReviewId = review.Id,
				CompletionId = review.CompletionId, Kind = (int)kind, Step = step, SubjectUserId = subjectUserId
			};
			if (!string.IsNullOrWhiteSpace(note))
			{
				row.Content = JsonConvert.SerializeObject(new DepartmentTaskEventContent { Note = note });
				await SealAsync(actor, row);
			}
			await _rows.InsertAsync(row);
			return row;
		}

		/// <summary>Bumps Revision and UpdatedOn and writes the row only when the stored revision is still the one read (409 Conflict otherwise).</summary>
		private async Task SaveReviewAsync(ChecklistReview row)
		{
			var expected = row.Revision;
			row.Revision = expected + 1;
			row.UpdatedOn = Now;
			if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
		}

		/// <summary>An audit row (§12.3): ids, states and counts only, never the comment; IP and user agent from the request.</summary>
		private async Task AuditAsync(DepartmentTaskActor actor, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId ?? SystemUserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = actor.IpAddress, UserAgent = actor.UserAgent
			}, CancellationToken.None);
		}

		private static string Note(string value, bool required)
		{
			var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (trimmed == null && required) throw Fail(400, "NoteRequired");
			if (trimmed != null && trimmed.Length > NoteMaxLength) throw Fail(400, "TextTooLong");
			return trimmed;
		}

		private static ChecklistReview Copy(ChecklistReview row) => JsonConvert.DeserializeObject<ChecklistReview>(JsonConvert.SerializeObject(row));

		// ---------------------------------------------------------------- policy

		public async Task<ChecklistReviewPolicy> GetPolicyAsync(DepartmentTaskActor actor, string definitionId)
		{
			var ctx = await ReadGateAsync(actor);
			var definition = await DefinitionAsync(ctx.DepartmentId, definitionId) ?? throw Fail(404, "ChecklistNotFound");
			return await PolicyRowAsync(ctx.DepartmentId, definition.Id) ?? new ChecklistReviewPolicy
			{
				DepartmentId = ctx.DepartmentId, DefinitionId = definition.Id, Policy = (int)ChecklistReviewPolicies.None, ReviewerKind = (int)ChecklistReviewerKinds.Role, Revision = 0
			};
		}

		private async Task<ChecklistDefinition> DefinitionAsync(int departmentId, string definitionId)
		{
			if (!Guid.TryParseExact(definitionId ?? string.Empty, "D", out _)) return null;
			var row = await _checklists.GetAsync<ChecklistDefinition>(departmentId, definitionId);
			return row == null || row.DepartmentId != departmentId || row.DeletedOn.HasValue ? null : row;
		}

		/// <summary>
		/// Saves a definition's review policy (Manage Checklists, licensed, the actor's seat). The reviewer must exist (a role or group of the
		/// department, or an active member; CrewLead a crew label bound now, or "*" for whichever crew is on duty). An approval signature level needs the ChecklistReview signature subject. The
		/// policy applies to runs submitted afterwards; open reviews keep the snapshot they were opened with, and a run submitted earlier whose
		/// review opens late (an outbox retry) is opened under the terms in force when it was submitted (<see cref="PolicyInForceAsync"/>).
		/// </summary>
		public async Task<ChecklistReviewPolicy> SavePolicyAsync(DepartmentTaskActor actor, string definitionId, ChecklistReviewPolicyInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			if (!await _checklistAuthorization.CanManageAsync(ctx.Checklist)) throw Fail(403, "PermissionRequired");
			if (input == null) throw Fail(400, "InvalidInput");
			var definition = await DefinitionAsync(ctx.DepartmentId, definitionId) ?? throw Fail(404, "ChecklistNotFound");
			if (!Enum.IsDefined(typeof(ChecklistReviewPolicies), input.Policy)) throw Fail(400, "InvalidInput");
			if (!Enum.IsDefined(typeof(ChecklistReviewerKinds), input.ReviewerKind)) throw Fail(400, "InvalidInput");
			if (input.DueMinutes < 0 || input.DueMinutes > MaxDueMinutes) throw Fail(400, "InvalidInput");
			if (input.ApprovalSignatureLevel.HasValue)
			{
				if (input.ApprovalSignatureLevel.Value != (int)SignatureLevels.Attest && input.ApprovalSignatureLevel.Value != (int)SignatureLevels.StepUp) throw Fail(400, "InvalidInput");
				if (ApprovalSignatureSubject == null) throw Fail(400, "SignatureUnavailable");
			}
			var reviewerId = input.Policy == (int)ChecklistReviewPolicies.None && string.IsNullOrWhiteSpace(input.ReviewerId)
				? null
				: await ReviewerAsync(ctx.DepartmentId, input.ReviewerKind, input.ReviewerId);

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var now = Now;
				var row = await PolicyRowAsync(ctx.DepartmentId, definition.Id);
				var created = row == null;
				if (created)
				{
					if (input.Revision != 0) throw Fail(409, "Conflict");
					row = new ChecklistReviewPolicy { Id = Guid.NewGuid().ToString("D"), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, DefinitionId = definition.Id, Revision = 1 };
				}
				else if (row.Revision != input.Revision) throw Fail(409, "Conflict");
				// The terms this save replaces: the audit row is the policy's history (PolicyInForceAsync reads it back for runs submitted earlier).
				var before = PolicyTerms.Of(row);
				row.Policy = input.Policy; row.ReviewerKind = input.ReviewerKind; row.ReviewerId = reviewerId; row.DueMinutes = input.DueMinutes;
				row.AllowSubmitterReview = input.AllowSubmitterReview; row.ApprovalSignatureLevel = input.ApprovalSignatureLevel; row.UpdatedOn = now; row.UpdatedBy = ctx.UserId;
				if (created) await _rows.InsertAsync(row);
				else
				{
					var expected = row.Revision; row.Revision = expected + 1;
					if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				}
				await AuditAsync(ctx.Actor, AuditLogTypes.ChecklistReviewPolicyChanged, row.Id, new
				{
					Action = created ? "Created" : "Updated", PolicyId = row.Id, DefinitionId = row.DefinitionId, Before = created ? null : before,
					After = new { Policy = EnumName<ChecklistReviewPolicies>(row.Policy), ReviewerKind = EnumName<ChecklistReviewerKinds>(row.ReviewerKind), row.ReviewerId, row.DueMinutes, row.AllowSubmitterReview, row.ApprovalSignatureLevel },
					row.Revision
				});
				return row;
			});
		}

		/// <summary>Validates and normalizes a reviewer: a role or group of the department (digits), or an active member.</summary>
		private async Task<string> ReviewerAsync(int departmentId, int kind, string id)
		{
			if (kind == (int)ChecklistReviewerKinds.CrewLead) return await CrewLeadReviewerAsync(departmentId, id);
			var trimmed = string.IsNullOrWhiteSpace(id) ? null : id.Trim();
			if (trimmed == null || trimmed.Length > 128) throw Fail(400, "ReviewerNotFound");
			if (kind == (int)ChecklistReviewerKinds.Person)
			{
				var member = await _departments.GetDepartmentMemberAsync(trimmed, departmentId, true);
				if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) throw Fail(400, "ReviewerNotFound");
				return member.UserId;
			}
			if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric <= 0) throw Fail(400, "ReviewerNotFound");
			if (kind == (int)ChecklistReviewerKinds.Role)
			{
				var role = await _roles.GetRoleByIdAsync(numeric);
				if (role == null || role.DepartmentId != departmentId) throw Fail(400, "ReviewerNotFound");
			}
			else
			{
				var group = await _groups.GetGroupByIdAsync(numeric, false);
				if (group == null || group.DepartmentId != departmentId) throw Fail(400, "ReviewerNotFound");
			}
			return numeric.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>A policy's terms as its ChecklistReviewPolicyChanged audit row records them Before each change (raw values; the JSON contract
		/// <see cref="PolicyInForceAsync"/> reads back).</summary>
		private sealed class PolicyTerms
		{
			public int Policy { get; set; }
			public int ReviewerKind { get; set; }
			public string ReviewerId { get; set; }
			public int DueMinutes { get; set; }
			public bool AllowSubmitterReview { get; set; }
			public int? ApprovalSignatureLevel { get; set; }

			public static PolicyTerms Of(ChecklistReviewPolicy row) => new PolicyTerms
			{
				Policy = row.Policy, ReviewerKind = row.ReviewerKind, ReviewerId = row.ReviewerId, DueMinutes = row.DueMinutes, AllowSubmitterReview = row.AllowSubmitterReview,
				ApprovalSignatureLevel = row.ApprovalSignatureLevel
			};
		}

		private sealed class PolicyChange
		{
			public string PolicyId { get; set; }
			public PolicyTerms Before { get; set; }
		}

		/// <summary>The audit rows (newest first) one page of a policy's history reads, and the most pages read before the history counts as unreadable.</summary>
		public const int PolicyHistoryPageSize = 100;
		public const int PolicyHistoryMaxPages = 50;

		/// <summary>
		/// The definition's review policy as it stood when the run became reviewable (PR #596 IN4735336911: a policy applies to runs submitted
		/// afterwards, so a save that commits between the submission and the opener, a delayed outbox retry above all, never re-routes the run).
		/// The row itself when it has not changed since; none when it was created afterwards (policies are never deleted); otherwise the terms its
		/// first later change replaced, read from that change's ChecklistReviewPolicyChanged audit row, which every save writes in its own
		/// transaction with the terms Before it. Throws when that history cannot be read, so the outbox retries rather than guess.
		/// </summary>
		private async Task<ChecklistReviewPolicy> PolicyInForceAsync(int departmentId, string definitionId, DateTime since)
		{
			var current = await PolicyRowAsync(departmentId, definitionId);
			if (current == null || current.UpdatedOn <= since) return current;
			if (current.CreatedOn > since) return null;

			AuditLog first = null;
			for (var page = 1; ; page++)
			{
				if (page > PolicyHistoryMaxPages)
					throw new InvalidOperationException($"The review policy history of department {departmentId} is too long to read.");
				var logs = (await _audit.GetAuditLogsForDepartmentPagedAsync(departmentId, since, Now.AddDays(1), (int)AuditLogTypes.ChecklistReviewPolicyChanged, page,
					PolicyHistoryPageSize))?.ToList() ?? new List<AuditLog>();
				foreach (var log in logs)
				{
					if (log?.DepartmentId != departmentId || !log.LoggedOn.HasValue || log.LoggedOn.Value <= since || !Same(log.ObjectId, current.Id)) continue;
					if (first == null || log.LoggedOn.Value < first.LoggedOn.Value || log.LoggedOn.Value == first.LoggedOn.Value && log.AuditLogId < first.AuditLogId) first = log;
				}
				if (logs.Count < PolicyHistoryPageSize) break;
			}
			var terms = first == null ? null : Decode<PolicyChange>(first.Data)?.Before;
			if (terms == null)
				throw new InvalidOperationException($"The review policy in force when a run became reviewable could not be read for department {departmentId}.");
			return new ChecklistReviewPolicy
			{
				Id = current.Id, DepartmentId = current.DepartmentId, CreatedOn = current.CreatedOn, CreatedBy = current.CreatedBy, DefinitionId = current.DefinitionId,
				Policy = terms.Policy, ReviewerKind = terms.ReviewerKind, ReviewerId = terms.ReviewerId, DueMinutes = terms.DueMinutes, AllowSubmitterReview = terms.AllowSubmitterReview,
				ApprovalSignatureLevel = terms.ApprovalSignatureLevel, UpdatedOn = since, Revision = current.Revision
			};
		}

		// ---------------------------------------------------------------- the submit hook

		/// <summary>
		/// Opens the review of a submitted run (after the Checklists commit). Nothing unless the add-on is licensed and Workforce.Reviews is on (no
		/// backfill: runs submitted while unlicensed never get a review), the run is Submitted (a run awaiting its witness is reviewed once witnessed)
		/// and the definition's policy applies to its failed item count. A correction run (its id recorded on a returned review by
		/// <see cref="StartCorrectionAsync"/>, or named by <paramref name="correctsCompletionId"/>) is linked to the returned review and reviewed while
		/// the policy is on. Idempotent per completion (unique index); never throws.
		/// </summary>
		public async Task OnRunSubmittedAsync(int departmentId, string completionId, string submitterUserId, string correctsCompletionId = null, CancellationToken cancellationToken = default)
		{
			try
			{
				await OpenReviewAsync(departmentId, completionId, submitterUserId, correctsCompletionId, null, cancellationToken);
			}
			catch (Exception ex)
			{
				// The submission stands whatever happens here: a review that could not be opened is logged, never surfaced to the submitter. The run's
				// ChecklistCompleted outbox row (written with the submission) retries it through EnsureReviewForRunAsync.
				Framework.Logging.LogException(ex, $"Checklist review could not be opened for department {departmentId}.");
			}
		}

		/// <summary>How long after a run became reviewable the outbox retry path still opens its review (the outbox's own retries end well
		/// inside it); older runs are never backfilled, so a late re-drive cannot open reviews for runs nobody was waiting on.</summary>
		public static readonly TimeSpan ReviewRecoveryWindow = TimeSpan.FromHours(24);

		/// <summary>
		/// The durable path of the submit hook (PR #596 CR31): the run's ChecklistCompleted outbox row, written in the same transaction that made it
		/// Submitted, is delivered here by <see cref="ChecklistReviewOutboxListener"/> (post-commit, then worker command 40's retries). Opens the
		/// review exactly as <see cref="OnRunSubmittedAsync"/> does (idempotent per completion, so the in-request hook and this path never open two),
		/// but throws on any failure, the add-on and flag reads included, so the outbox delivers it again. Returns whether a review was opened or a
		/// correction linked now; false when the run needs none, already has one, or became reviewable more than <see cref="ReviewRecoveryWindow"/> ago.
		/// The policy is the one in force when the run became reviewable (<see cref="PolicyInForceAsync"/>). The licence and Workforce.Reviews are
		/// read as they stand at delivery: neither keeps a history, so a redelivery after an activation inside the window can still open a review for
		/// a run submitted while unlicensed (PR #596 IN4735336903, deferred: needs a durable "licensed since" on the add-on state).
		/// </summary>
		public Task<bool> EnsureReviewForRunAsync(int departmentId, string completionId, CancellationToken cancellationToken = default) =>
			OpenReviewAsync(departmentId, completionId, null, null, ReviewRecoveryWindow, cancellationToken);

		/// <summary>The hook itself; throws on failure (each caller decides whether that is logged or retried). The add-on and Workforce.Reviews
		/// are read strictly here: a read that fails is a failure to retry, never "unlicensed".</summary>
		private async Task<bool> OpenReviewAsync(int departmentId, string completionId, string submitterUserId, string correctsCompletionId, TimeSpan? window,
			CancellationToken cancellationToken)
		{
			if (departmentId <= 0 || !Guid.TryParseExact(completionId ?? string.Empty, "D", out _)) return false;
			var access = await _workforcePro.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId);
			if (!access.Licensed || (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceReviews, departmentId))?.IsEnabled != true) return false;
			cancellationToken.ThrowIfCancellationRequested();

			var completion = await CompletionAsync(departmentId, completionId);
			if (completion == null || completion.State != (int)ChecklistRunState.Submitted || !completion.SubmittedOn.HasValue) return false;
			if (await ReviewForCompletionAsync(departmentId, completion.Id) != null) return false;
			// When the run became reviewable: submitted, or witnessed for a run that waited on its witness.
			var reviewableSince = completion.WitnessedOn ?? completion.SubmittedOn.Value;
			if (window.HasValue && Now - reviewableSince > window.Value) return false;

			// The returned review this run corrects: the one StartCorrectionAsync pointed at it, or the one named by the caller.
			var corrected = (await _rows.ListAsync<ChecklistReview>(departmentId, new { CorrectedByCompletionId = completion.Id }, 0, 1))?.FirstOrDefault();
			if (corrected == null && ValidId(correctsCompletionId) && !string.Equals(correctsCompletionId, completion.Id, StringComparison.OrdinalIgnoreCase))
			{
				var named = await ReviewForCompletionAsync(departmentId, correctsCompletionId);
				if (named?.State == (int)ChecklistReviewStates.Returned && string.IsNullOrWhiteSpace(named.CorrectedByCompletionId) && Same(named.SubmitterUserId, completion.CreatedBy))
					corrected = named;
			}
			if (corrected != null && (corrected.DepartmentId != departmentId || corrected.State != (int)ChecklistReviewStates.Returned)) corrected = null;

			// The policy in force when the run became reviewable, not one saved since (a retry can run hours later).
			var policy = await PolicyInForceAsync(departmentId, completion.ParentId, reviewableSince);
			// Every answer: ChecklistValidation.Evaluate refuses more than 250 answers on every save, and SaveRunAsync is the only writer of the items.
			var items = await _checklists.ListAsync<ChecklistCompletionItem>(departmentId, completion.Id, 0, 250) ?? new List<ChecklistCompletionItem>();
			var failed = items.Count(i => i?.IsFailure == true);
			var policyKind = (ChecklistReviewPolicies)(policy?.Policy ?? 0);
			var applies = policy != null && (ChecklistReviewRules.Applies(policyKind, failed) || corrected != null && policyKind != ChecklistReviewPolicies.None);
			if (!applies && corrected == null) return false;

			var submitter = !string.IsNullOrWhiteSpace(completion.CreatedBy) ? completion.CreatedBy : submitterUserId;
			var system = new DepartmentTaskActor { DepartmentId = departmentId, UserId = null };
			return await WriteAsync(departmentId, async after =>
			{
				if (await ReviewForCompletionAsync(departmentId, completion.Id) != null) return false;
				var now = Now;
				ChecklistReview opened = null;
				var linked = false;
				if (applies)
				{
					opened = new ChecklistReview
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = now, CreatedBy = SystemUserId, CompletionId = completion.Id,
						DefinitionId = completion.ParentId, VersionId = completion.VersionId, OccurrenceId = completion.OccurrenceId, SubmitterUserId = submitter,
						SubmittedOn = completion.SubmittedOn.Value, FailedItemCount = failed, Policy = policy.Policy, ReviewerKind = policy.ReviewerKind,
						ReviewerId = policy.ReviewerId, AllowSubmitterReview = policy.AllowSubmitterReview, ApprovalSignatureLevel = policy.ApprovalSignatureLevel,
						State = (int)ChecklistReviewStates.Pending, DueOn = policy.DueMinutes > 0 ? reviewableSince.AddMinutes(policy.DueMinutes) : null,
						CorrectsCompletionId = corrected?.CompletionId, UpdatedOn = now, Revision = 1
					};
					await _rows.InsertAsync(opened);
					await AppendActionAsync(system, opened, ChecklistReviewActionKinds.Requested, subjectUserId: submitter);
				}
				if (corrected != null)
				{
					var returned = await _rows.GetAsync<ChecklistReview>(departmentId, corrected.Id);
					if (returned != null && returned.State == (int)ChecklistReviewStates.Returned)
					{
						if (string.IsNullOrWhiteSpace(returned.CorrectedByCompletionId))
						{
							// A concurrent writer that moved the returned review wins; the link is still recorded by the action and the new review.
							returned.CorrectedByCompletionId = completion.Id;
							var expected = returned.Revision; returned.Revision = expected + 1; returned.UpdatedOn = now;
							await _rows.UpdateAsync(returned, expected);
						}
						// Once per (returned review, correction run): a correction that opens no review of its own (the policy turned None meanwhile)
						// has nothing else to deduplicate on, and the in-request hook, the outbox delivery and its retries all reach this point.
						var linkId = CorrectionLinkActionId(returned.Id, completion.Id);
						if (await _rows.GetAsync<ChecklistReviewAction>(departmentId, linkId) == null)
						{
							await AppendActionAsync(system, returned, ChecklistReviewActionKinds.CorrectionLinked, subjectUserId: submitter, id: linkId);
							linked = true;
						}
					}
				}
				if (opened == null && !linked) return false;
				if (opened != null)
				{
					var snapshot = Copy(opened);
					after.Add(async () =>
					{
						var reviewers = await ReviewerUsersAsync(access, snapshot);
						await NotifyAsync(departmentId, reviewers, NotifyRequestedKey, snapshot);
					});
					after.Add(() => { Publish(access, Workflow(snapshot, ChecklistReviewWorkflowChanges.Requested, ForReviewer(snapshot))); return Task.CompletedTask; });
				}
				return true;
			});
		}

		// ---------------------------------------------------------------- reviewer actions

		public Task<ChecklistReview> AcknowledgeAsync(DepartmentTaskActor actor, string reviewId, int revision, string note) =>
			DecideAsync(actor, reviewId, revision, note, ChecklistReviewStates.Acknowledged, null);

		public Task<ChecklistReview> ApproveAsync(DepartmentTaskActor actor, string reviewId, int revision, string note, string signatureId = null) =>
			DecideAsync(actor, reviewId, revision, note, ChecklistReviewStates.Approved, signatureId);

		public Task<ChecklistReview> ReturnAsync(DepartmentTaskActor actor, string reviewId, int revision, string note) =>
			DecideAsync(actor, reviewId, revision, note, ChecklistReviewStates.Returned, null);

		/// <summary>
		/// Approve with the signing step (the web panel and v4, as task completion signs): when the review's policy asks for a signature, the acting
		/// reviewer signs SignatureUse.ChecklistReview over <see cref="ApprovalArtifact"/> at the policy's level (L1 the session; L2 refused 403
		/// SignatureStepUpRequired without fresh step-up evidence), then the decision binds that record (re-checked as <see cref="ApproveAsync"/>
		/// checks a passed one). Everything is checked before anything is signed; a review without a level ignores the proof.
		/// </summary>
		public async Task<ChecklistReview> ApproveSignedAsync(DepartmentTaskActor actor, string reviewId, int revision, string note, SignatureProof proof, string statement = null,
			CancellationToken cancellationToken = default)
		{
			var ctx = await WriteGateAsync(actor);
			Note(note, false);
			var current = await ReviewRowAsync(ctx.DepartmentId, reviewId);
			await RequireReviewerAsync(ctx, current);
			if (!ChecklistReviewRules.IsOpen(current)) throw Fail(409, "ReviewClosed");
			if (current.Revision != revision) throw Fail(409, "Conflict");
			if (!current.ApprovalSignatureLevel.HasValue) return await DecideAsync(actor, reviewId, revision, note, ChecklistReviewStates.Approved, null);
			if (proof == null || !Same(proof.UserId, ctx.UserId)) throw Fail(409, "SignatureRequired");
			if (_signatures == null) throw Fail(503, "SignatureUnavailable");
			var completion = await CompletionAsync(ctx.DepartmentId, current.CompletionId) ?? throw Fail(404, "ReviewNotFound");
			var text = string.IsNullOrWhiteSpace(statement) ? Localized(ApprovalStatementKey, CultureInfo.CurrentUICulture) : statement.Trim();
			if (text.Length > SignatureRecord.StatementMaxLength) text = text.Substring(0, SignatureRecord.StatementMaxLength);
			var result = await _signatures.Value.SignAsync(new SignatureRequest
			{
				DepartmentId = ctx.DepartmentId, Use = SignatureUse.ChecklistReview, SubjectId = current.Id, RevisionId = revision.ToString(CultureInfo.InvariantCulture),
				ArtifactSha256 = SignaturePolicy.HashArtifact(ApprovalArtifact(current, completion.SubmissionHash)), StatementText = text,
				DepartmentLevel = current.ApprovalSignatureLevel
			}, proof, cancellationToken);
			if (result?.Succeeded != true || result.Record == null)
				throw Fail(403, result?.Outcome is SignatureOutcomes.StepUpRequired or SignatureOutcomes.PasskeyRequired ? "SignatureStepUpRequired" : "SignatureRefused");
			try
			{
				return await DecideAsync(actor, reviewId, revision, note, ChecklistReviewStates.Approved, result.Record.SignatureRecordId.ToString(CultureInfo.InvariantCulture));
			}
			catch (Exception)
			{
				// The signature is committed by the signing layer before the decision's own transaction: a decision that did not commit (a revision
				// that moved meanwhile, a closed review, an unprotectable comment, a database failure) must not leave an approval attestation behind.
				await VoidUnboundApprovalSignatureAsync(ctx, reviewId, result.Record.SignatureRecordId);
				throw;
			}
		}

		/// <summary>The void reason on an approval signature whose decision was never recorded (PR #596 CR69).</summary>
		public const string ApprovalNotRecordedVoidReason = "review_decision_not_recorded";

		/// <summary>Voids an approval signature the review does not bind (best effort: a failure is logged, and the refusal the reviewer sees stands).
		/// A review that did bind it (the decision committed before an error surfaced) keeps it.</summary>
		private async Task VoidUnboundApprovalSignatureAsync(Ctx ctx, string reviewId, int signatureRecordId)
		{
			try
			{
				var stored = await _rows.GetAsync<ChecklistReview>(ctx.DepartmentId, reviewId);
				if (stored != null && string.Equals(stored.SignatureId, signatureRecordId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return;
				await _signatures.Value.VoidAsync(ctx.DepartmentId, signatureRecordId, ctx.UserId, ApprovalNotRecordedVoidReason, CancellationToken.None);
				// A normal return does not prove the void was stored (the save reports the record it was given, whatever the row count): read it back.
				// A record that is gone leaves no attestation; one still active is a failure to log.
				var after = await _signatures.Value.GetByIdAsync(ctx.DepartmentId, signatureRecordId);
				if (after != null && !after.VoidedOn.HasValue)
					throw new InvalidOperationException($"Approval signature {signatureRecordId} is still active after its void.");
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"An approval signature without its review decision could not be voided for department {ctx.DepartmentId}.");
			}
		}

		/// <summary>
		/// One reviewer decision: Acknowledge (any pending run, the reviewer's own call), Approve (with the policy's signature when it asks for one) or
		/// Return (a comment is required; the submitter is told and starts a correction run). Each appends its action (the note sealed), moves the
		/// review with its revision, writes the audit row and raises F13 after commit.
		/// </summary>
		private async Task<ChecklistReview> DecideAsync(DepartmentTaskActor actor, string reviewId, int revision, string note, ChecklistReviewStates to, string signatureId)
		{
			var ctx = await WriteGateAsync(actor);
			var text = Note(note, to == ChecklistReviewStates.Returned);
			var current = await ReviewRowAsync(ctx.DepartmentId, reviewId);
			await RequireReviewerAsync(ctx, current);
			if (!ChecklistReviewRules.IsOpen(current)) throw Fail(409, "ReviewClosed");
			if (current.Revision != revision) throw Fail(409, "Conflict");
			SignatureRecord signature = null;
			if (to == ChecklistReviewStates.Approved && current.ApprovalSignatureLevel.HasValue)
				signature = await RequireApprovalSignatureAsync(ctx, current, signatureId);

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await ReviewRowAsync(ctx.DepartmentId, reviewId);
				if (!ChecklistReviewRules.IsOpen(row)) throw Fail(409, "ReviewClosed");
				if (row.Revision != revision) throw Fail(409, "Conflict");
				var from = row.State;
				var kind = to switch
				{
					ChecklistReviewStates.Approved => ChecklistReviewActionKinds.Approved,
					ChecklistReviewStates.Returned => ChecklistReviewActionKinds.Returned,
					_ => ChecklistReviewActionKinds.Acknowledged
				};
				// The action (its comment sealed) first: a comment that cannot be protected refuses the decision before anything is written.
				await AppendActionAsync(ctx.Actor, row, kind, text, row.SubmitterUserId);
				row.State = (int)to; row.ReviewedByUserId = ctx.UserId; row.ReviewedOn = Now;
				if (signature != null) row.SignatureId = signature.SignatureRecordId.ToString(CultureInfo.InvariantCulture);
				await SaveReviewAsync(row);
				var auditType = to switch
				{
					ChecklistReviewStates.Approved => AuditLogTypes.ChecklistReviewApproved,
					ChecklistReviewStates.Returned => AuditLogTypes.ChecklistReviewReturned,
					_ => AuditLogTypes.ChecklistReviewsBatchAcknowledged
				};
				await AuditAsync(ctx.Actor, auditType, row.Id, new
				{
					ReviewId = row.Id, row.CompletionId, row.DefinitionId, FromState = EnumName<ChecklistReviewStates>(from), ToState = EnumName<ChecklistReviewStates>(row.State),
					TargetUserId = row.SubmitterUserId, row.FailedItemCount, SignatureId = row.SignatureId, SignatureLevel = signature?.Level, HasNote = text != null,
					Count = to == ChecklistReviewStates.Acknowledged ? 1 : (int?)null, row.Revision
				});
				var snapshot = Copy(row);
				var change = to switch
				{
					ChecklistReviewStates.Approved => ChecklistReviewWorkflowChanges.Approved,
					ChecklistReviewStates.Returned => ChecklistReviewWorkflowChanges.Returned,
					_ => ChecklistReviewWorkflowChanges.Acknowledged
				};
				var level = signature?.Level ?? 0;
				after.Add(() => { Publish(ctx.Access, Workflow(snapshot, change, snapshot.SubmitterUserId, level)); return Task.CompletedTask; });
				if (to == ChecklistReviewStates.Returned)
					after.Add(async () =>
					{
						var active = await ActiveMembersAsync(ctx.DepartmentId);
						if (!string.IsNullOrWhiteSpace(snapshot.SubmitterUserId) && active.Contains(snapshot.SubmitterUserId))
							await NotifyAsync(ctx.DepartmentId, new[] { snapshot.SubmitterUserId }, NotifyReturnedKey, snapshot);
					});
				return row;
			});
		}

		/// <summary>
		/// The approval signature (the policy's level): a signature record the shared signing layer made for this review — subject
		/// <see cref="SignatureSubjectKindName"/> with this review's id, signed by the acting reviewer, not voided, at the level asked (L2 never by
		/// the session alone) and over <see cref="ApprovalArtifact"/> as the run stands now. 409 SignatureRequired without one, 403 SignatureInvalid
		/// when it does not match, 409 SignatureUnavailable while the subject kind does not exist.
		/// </summary>
		private async Task<SignatureRecord> RequireApprovalSignatureAsync(Ctx ctx, ChecklistReview review, string signatureId)
		{
			var subject = ApprovalSignatureSubject;
			if (subject == null) throw Fail(409, "SignatureUnavailable");
			if (string.IsNullOrWhiteSpace(signatureId)) throw Fail(409, "SignatureRequired");
			if (!int.TryParse(signatureId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) || recordId <= 0) throw Fail(403, "SignatureInvalid");
			var record = await _signatures.Value.GetByIdAsync(ctx.DepartmentId, recordId);
			var completion = await CompletionAsync(ctx.DepartmentId, review.CompletionId);
			var required = (SignatureLevels)review.ApprovalSignatureLevel.Value;
			if (record == null || record.DepartmentId != ctx.DepartmentId || record.SubjectKind != (int)subject.Value || !string.Equals(record.SubjectId, review.Id, StringComparison.OrdinalIgnoreCase)
				|| !Same(record.SignerUserId, ctx.UserId) || record.VoidedOn.HasValue || completion == null
				|| !SignaturePolicy.Satisfies(required, false, (SignatureLevels)record.Level, (SignatureMethods)record.Method)
				|| !string.Equals(record.ArtifactSha256, SignaturePolicy.HashArtifact(ApprovalArtifact(review, completion.SubmissionHash)), StringComparison.OrdinalIgnoreCase))
				throw Fail(403, "SignatureInvalid");
			return record;
		}

		/// <summary>Acknowledges every listed pending review the actor may review that has no failed item (a run with a failed item is skipped, §11.5).
		/// One transaction, one audit row with the count and ids; F13 Acknowledged per review after commit.</summary>
		public async Task<int> BatchAcknowledgeAsync(DepartmentTaskActor actor, IReadOnlyCollection<string> reviewIds)
		{
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			var ids = (reviewIds ?? Array.Empty<string>()).Where(ValidId).Select(i => i.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (ids.Count == 0) return 0;
			if (ids.Count > MaxBatch) throw Fail(400, "TooMany");

			var eligible = new List<string>();
			foreach (var review in await _rows.GetManyAsync<ChecklistReview>(ctx.DepartmentId, ids) ?? new List<ChecklistReview>())
				if (review?.DepartmentId == ctx.DepartmentId && ChecklistReviewRules.CanBatchAcknowledge(review) && await CanReviewAsync(ctx, review))
					eligible.Add(review.Id);
			if (eligible.Count == 0) return 0;

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var done = new List<ChecklistReview>();
				foreach (var id in eligible)
				{
					var row = await _rows.GetAsync<ChecklistReview>(ctx.DepartmentId, id);
					// Re-checked under the lock: a review another reviewer closed meanwhile is skipped, not failed.
					if (row == null || !ChecklistReviewRules.CanBatchAcknowledge(row)) continue;
					row.State = (int)ChecklistReviewStates.Acknowledged; row.ReviewedByUserId = ctx.UserId; row.ReviewedOn = Now;
					var expected = row.Revision; row.Revision = expected + 1; row.UpdatedOn = Now;
					if (!await _rows.UpdateAsync(row, expected)) continue;
					await AppendActionAsync(ctx.Actor, row, ChecklistReviewActionKinds.Acknowledged, subjectUserId: row.SubmitterUserId, step: 1);
					done.Add(Copy(row));
				}
				if (done.Count == 0) return 0;
				await AuditAsync(ctx.Actor, AuditLogTypes.ChecklistReviewsBatchAcknowledged, done[0].Id, new
				{
					Count = done.Count, ReviewIds = done.Select(r => r.Id).ToList(), CompletionIds = done.Select(r => r.CompletionId).ToList(), ToState = nameof(ChecklistReviewStates.Acknowledged)
				});
				foreach (var snapshot in done)
					after.Add(() => { Publish(ctx.Access, Workflow(snapshot, ChecklistReviewWorkflowChanges.Acknowledged, snapshot.SubmitterUserId)); return Task.CompletedTask; });
				return done.Count;
			});
		}

		// ---------------------------------------------------------------- correction run

		/// <summary>
		/// The submitter of a returned run starts its correction: a new run of the same checklist and target, started through
		/// <see cref="IChecklistsService.StartAsync"/> as the submitter (the current published version) and pre-filled with the returned run's
		/// answers where the items still exist. The new completion id is recorded on the returned review first, so a retry opens the same run; the
		/// returned run and its submission hash never change. Licensed only (the member's own work, like a self task, D35).
		/// </summary>
		public async Task<string> StartCorrectionAsync(DepartmentTaskActor actor, string reviewId)
		{
			var ctx = await WriteGateAsync(actor);
			var review = await ReviewRowAsync(ctx.DepartmentId, reviewId);
			if (!Same(review.SubmitterUserId, ctx.UserId)) throw Fail(403, "SubmitterOnly");
			if (review.State != (int)ChecklistReviewStates.Returned) throw Fail(409, "ReviewNotReturned");
			var returned = await CompletionAsync(ctx.DepartmentId, review.CompletionId) ?? throw Fail(404, "ChecklistNotFound");

			var completionId = review.CorrectedByCompletionId;
			if (string.IsNullOrWhiteSpace(completionId))
				completionId = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var row = await ReviewRowAsync(ctx.DepartmentId, reviewId);
					if (row.State != (int)ChecklistReviewStates.Returned) throw Fail(409, "ReviewNotReturned");
					if (!string.IsNullOrWhiteSpace(row.CorrectedByCompletionId)) return row.CorrectedByCompletionId;
					row.CorrectedByCompletionId = Guid.NewGuid().ToString("D");
					await SaveReviewAsync(row);
					return row.CorrectedByCompletionId;
				});

			string started;
			try
			{
				// Idempotent in the Checklists service: the same id, submitter, checklist and target return the existing run.
				started = await _runs.Value.StartAsync(ctx.Checklist, returned.ParentId, returned.TargetId, completionId);
			}
			catch (ChecklistException ex)
			{
				Framework.Logging.LogError($"A correction run could not be started for department {ctx.DepartmentId}: {ex.StatusCode}.");
				throw Fail(ex.StatusCode is 403 or 404 or 409 ? ex.StatusCode : 409, "CorrectionUnavailable");
			}
			await PrefillAsync(ctx, returned.Id, started);
			return started;
		}

		/// <summary>Copies the returned run's answers into a correction run nobody has saved yet (items the current form still has). Best effort.</summary>
		private async Task PrefillAsync(Ctx ctx, string returnedId, string correctionId)
		{
			try
			{
				var correction = await _runs.Value.GetRunAsync(ctx.Checklist, correctionId);
				if (correction?.Completion == null || correction.Completion.State != (int)ChecklistRunState.InProgress || correction.Completion.Revision != 1
					|| correction.Input?.Answers?.Count > 0) return;
				var source = await _runs.Value.GetRunAsync(ctx.Checklist, returnedId);
				var items = new HashSet<string>((correction.Form?.Sections ?? new List<ChecklistSection>()).SelectMany(s => s.Items ?? new List<ChecklistItem>())
					.Where(i => i?.Id != null).Select(i => i.Id), StringComparer.OrdinalIgnoreCase);
				var answers = (source?.Input?.Answers ?? new List<ChecklistAnswer>()).Where(a => a?.ItemId != null && items.Contains(a.ItemId)).ToList();
				if (answers.Count == 0) return;
				await _runs.Value.SaveRunAsync(ctx.Checklist, correctionId, new ChecklistRunInput
				{
					Revision = correction.Completion.Revision, Answers = answers, LocationDescription = source.Input.LocationDescription,
					Latitude = source.Input.Latitude, Longitude = source.Input.Longitude
				}, false);
			}
			catch (Exception ex)
			{
				// The run still opens; the member answers it from scratch.
				Framework.Logging.LogException(ex, $"A correction run could not be pre-filled for department {ctx.DepartmentId}.");
			}
		}

		// ---------------------------------------------------------------- the completion page

		/// <summary>
		/// The review of a completion with its timeline (notes revealed through the grant, or the redaction placeholder) and what the actor may do.
		/// Null when the run has no review. Visible to the submitter, the reviewers, department admins and members who can read the run.
		/// </summary>
		public async Task<ChecklistReviewView> GetForCompletionAsync(DepartmentTaskActor actor, string completionId)
		{
			var ctx = await ReadGateAsync(actor);
			if (!Guid.TryParseExact(completionId ?? string.Empty, "D", out _)) throw Fail(404, "ReviewNotFound");
			var review = await ReviewForCompletionAsync(ctx.DepartmentId, completionId);
			if (review == null) return null;
			if (!ctx.IsAdmin && !Same(review.SubmitterUserId, ctx.UserId) && !await IsReviewerAsync(ctx, review.ReviewerKind, review.ReviewerId))
			{
				var completion = await CompletionAsync(ctx.DepartmentId, review.CompletionId);
				var readable = false;
				try { readable = completion != null && await _checklistAuthorization.CanReadAsync(ctx.Checklist, completion); }
				catch (ChecklistException) { readable = false; }
				if (!readable) throw Fail(404, "ReviewNotFound");
			}

			var actions = (await _rows.ListAsync<ChecklistReviewAction>(ctx.DepartmentId, new { ReviewId = review.Id }, 0, 1000) ?? new List<ChecklistReviewAction>())
				.OrderBy(a => a.CreatedOn).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
			var names = await NamesAsync(ctx.DepartmentId, actions.Select(a => a.CreatedBy).Append(review.ReviewedByUserId));
			var view = new ChecklistReviewView
			{
				Review = review,
				ReviewedByName = review.ReviewedByUserId != null && names.TryGetValue(review.ReviewedByUserId, out var reviewer) ? reviewer : null
			};
			var withNotes = actions.Where(a => !string.IsNullOrEmpty(a.Content)).ToList();
			var redacted = withNotes.Count == 0 ? new HashSet<ChecklistReviewAction>() : await RevealForDisplayAsync(ctx.Actor, withNotes);
			if (redacted.Count > 0) view.PrivateRedacted = true;
			foreach (var row in actions)
			{
				var entry = new DepartmentTaskTimelineEntry
				{
					Id = row.Id, Kind = row.Kind, Step = row.Step, ActorUserId = row.CreatedBy,
					ActorName = row.CreatedBy != null && names.TryGetValue(row.CreatedBy, out var name) ? name : null, SubjectUserId = row.SubjectUserId, On = row.CreatedOn
				};
				if (!string.IsNullOrEmpty(row.Content))
				{
					if (redacted.Contains(row)) { entry.Note = ProtectedDataEnvelope.RedactionValue; entry.NoteRedacted = true; }
					else entry.Note = Decode<DepartmentTaskEventContent>(row.Content)?.Note;
				}
				view.Actions.Add(entry);
			}

			var can = await CanReviewAsync(ctx, review);
			view.CanAcknowledge = can;
			view.CanReturn = can;
			view.CanApprove = can && (!review.ApprovalSignatureLevel.HasValue || ApprovalSignatureSubject != null);
			return view;
		}

		private static T Decode<T>(string json) where T : class
		{
			if (string.IsNullOrWhiteSpace(json)) return null;
			try { return JsonConvert.DeserializeObject<T>(json); }
			catch (JsonException) { return null; }
		}

		/// <summary>Resolves a batch for display; returns the rows that stay redacted (no grant, a broker failure, or protected text stored outside an
		/// envelope, which only the reveal path may show).</summary>
		private async Task<HashSet<ChecklistReviewAction>> RevealForDisplayAsync(DepartmentTaskActor actor, IReadOnlyList<ChecklistReviewAction> rows)
		{
			var fields = WorkforceTables.Fields<ChecklistReviewAction>();
			var redacted = new HashSet<ChecklistReviewAction>();
			if (rows.Count == 0 || fields.Count == 0) return redacted;
			var unsealed = rows.Where(r => fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(r)) && !ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(r)))).ToHashSet();
			ProtectedReadResult result = null;
			try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(actor.DepartmentId, rows.Select(r => (r, r.Id)).ToList(), fields, actor.GrantToken, actor.UserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			foreach (var row in rows)
			{
				var values = fields.Values.Select(f => f.Get(row)).Where(v => !string.IsNullOrEmpty(v)).ToList();
				if (result == null || result.IsProtected && unsealed.Contains(row) || values.Any(v => v == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(v)))
					redacted.Add(row);
			}
			return redacted;
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId, IEnumerable<string> userIds)
		{
			var ids = new HashSet<string>((userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (ids.Count == 0) return names;
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>();
			foreach (var id in ids)
				names[id] = profiles.TryGetValue(id, out var profile) && profile != null ? profile.FullName?.AsFirstNameLastName?.Trim() ?? string.Empty : string.Empty;
			return names;
		}

		// ---------------------------------------------------------------- reviewers, notifications and workflow

		private async Task<HashSet<string>> ActiveMembersAsync(int departmentId) =>
			new HashSet<string>((await _departments.GetActiveMemberUserIdsAsync(departmentId)) ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);

		/// <summary>The members a review is waiting on: the policy's reviewers who are active (not deleted, disabled or hidden) and hold a seat, never
		/// the submitter unless the policy allows it. Department admins are not told (they qualify, but the review is not theirs to watch).</summary>
		private async Task<HashSet<string>> ReviewerUsersAsync(WorkforceProAccess access, ChecklistReview review)
		{
			var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var departmentId = review.DepartmentId;
			if (string.IsNullOrWhiteSpace(review.ReviewerId)) return users;
			switch ((ChecklistReviewerKinds)review.ReviewerKind)
			{
				case ChecklistReviewerKinds.Person:
					users.Add(review.ReviewerId);
					break;
				case ChecklistReviewerKinds.Role when int.TryParse(review.ReviewerId, NumberStyles.None, CultureInfo.InvariantCulture, out var roleId):
					var role = await _roles.GetRoleByIdAsync(roleId);
					if (role?.DepartmentId == departmentId)
						foreach (var member in (await _roles.GetAllMembersOfRoleAsync(roleId)) ?? new List<PersonnelRoleUser>())
							if (!string.IsNullOrWhiteSpace(member?.UserId)) users.Add(member.UserId);
					break;
				case ChecklistReviewerKinds.GroupAdmins when int.TryParse(review.ReviewerId, NumberStyles.None, CultureInfo.InvariantCulture, out var groupId):
					var group = await _groups.GetGroupByIdAsync(groupId, false);
					if (group?.DepartmentId == departmentId)
						foreach (var admin in (await _groups.GetAllAdminsForGroupAsync(groupId)) ?? new List<DepartmentGroupMember>())
							if (!string.IsNullOrWhiteSpace(admin?.UserId)) users.Add(admin.UserId);
					break;
				case ChecklistReviewerKinds.CrewLead:
					// The leads on duty when the review opens (or falls overdue): a later crew finds it in its inbox, as a role's new members do.
					users.UnionWith(await CrewLeadsAsync(departmentId, review.ReviewerId));
					break;
			}
			users.IntersectWith(await ActiveMembersAsync(departmentId));
			users.RemoveWhere(u => access?.HoldsSeat(u) != true || !review.AllowSubmitterReview && Same(u, review.SubmitterUserId));
			return users;
		}

		/// <summary>The F13 ForUserId while a review waits: the Person reviewer (a role or group has no one member).</summary>
		private static string ForReviewer(ChecklistReview review) =>
			review.ReviewerKind == (int)ChecklistReviewerKinds.Person ? review.ReviewerId : null;

		public const string NotifyRequestedKey = "NotifyRequestedTitle";
		public const string NotifyOverdueKey = "NotifyOverdueTitle";
		public const string NotifyReturnedKey = "NotifyReturnedTitle";
		public const string ChecklistFallbackKey = "NotifyChecklistFallback";

		private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>
		{
			[NotifyRequestedKey] = "Checklist run to review: {0}",
			[NotifyOverdueKey] = "Checklist review overdue: {0}",
			[NotifyReturnedKey] = "Checklist run returned for correction: {0}",
			[ChecklistFallbackKey] = "Checklist",
			[ApprovalStatementKey] = DefaultApprovalStatement
		};

		/// <summary>A Reviews string in the member's language; the English fallback while the resource (or the key) is missing.</summary>
		public static string Localized(string key, CultureInfo culture)
		{
			var fallback = English.TryGetValue(key ?? string.Empty, out var english) ? english : "{0}";
			try { return Strings.GetString(key, culture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
			catch (MissingSatelliteAssemblyException) { return fallback; }
		}

		private static CultureInfo CultureFor(UserProfile profile)
		{
			try
			{
				var culture = CultureInfo.GetCultureInfo(profile?.Language ?? "en");
				return SupportedLocales.GetSupportedCultures().Contains(culture.TwoLetterISOLanguageName) ? culture : CultureInfo.GetCultureInfo("en");
			}
			catch (CultureNotFoundException) { return CultureInfo.GetCultureInfo("en"); }
		}

		public static string CompletionLink(string completionId) =>
			(Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/Checklists/CompletionDetail/" + completionId;

		/// <summary>A notice title in the member's language with the checklist's operational name (never a comment or an answer).</summary>
		public static string NoticeTitle(string key, string checklistName, CultureInfo culture)
		{
			var format = Localized(key, culture);
			var name = string.IsNullOrWhiteSpace(checklistName) ? Localized(ChecklistFallbackKey, culture) : checklistName;
			try { return string.Format(culture, format, name); }
			catch (FormatException) { return string.Format(culture, English.TryGetValue(key, out var english) ? english : "{0}", name); }
		}

		/// <summary>The checklist's operational name from its published version (definitions are configuration, never protected).</summary>
		private async Task<string> ChecklistNameAsync(int departmentId, string versionId, string definitionId)
		{
			try
			{
				ChecklistRow row = Guid.TryParseExact(versionId ?? string.Empty, "D", out _) ? await _checklists.GetAsync<ChecklistDefinitionVersion>(departmentId, versionId) : null;
				if (row == null && Guid.TryParseExact(definitionId ?? string.Empty, "D", out _)) row = await _checklists.GetAsync<ChecklistDefinition>(departmentId, definitionId);
				if (row == null || row.DepartmentId != departmentId || string.IsNullOrEmpty(row.Content) || ProtectedDataEnvelope.HasEnvelopePrefix(row.Content)) return null;
				var name = Decode<ChecklistForm>(row.Content)?.Name;
				return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}

		/// <summary>One notice per member over the paths they have on: the checklist's name and a link to the run, nothing else. Returns how many
		/// members could be sent to; one member's failure never stops the rest.</summary>
		private async Task<int> NotifyAsync(int departmentId, IEnumerable<string> userIds, string key, ChecklistReview review)
		{
			var recipients = (userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (recipients.Count == 0) return 0;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null) return 0;
			var number = await _settings.GetTextToCallNumberForDepartmentAsync(departmentId);
			var checklistName = await ChecklistNameAsync(departmentId, review.VersionId, review.DefinitionId);
			var sent = 0;
			foreach (var userId in recipients)
			{
				try
				{
					var profile = await _profiles.GetProfileByUserIdAsync(userId);
					var title = NoticeTitle(key, checklistName, CultureFor(profile));
					if (await _communication.SendNotificationAsync(userId, departmentId, title + " " + CompletionLink(review.CompletionId), number, department, title, profile))
						sent++;
				}
				catch (Exception ex)
				{
					// Provider errors can carry content or credentials; only routing and the exception type leave this boundary.
					Framework.Logging.LogError($"Checklist review notice failed for department {departmentId}: {ex.GetType().FullName}.");
				}
			}
			return sent;
		}

		/// <summary>The F13 payload (§12.2): ids, enum names, people, instants and counts. Never a comment, an answer or a name.</summary>
		private ChecklistReviewWorkflowEvent Workflow(ChecklistReview review, ChecklistReviewWorkflowChanges change, string forUserId, int signatureLevel = 0) => new ChecklistReviewWorkflowEvent
		{
			DepartmentId = review.DepartmentId, Change = change, ReviewId = review.Id, CompletionId = review.CompletionId, DefinitionId = review.DefinitionId,
			VersionId = review.VersionId, OccurrenceId = review.OccurrenceId, ReviewState = EnumName<ChecklistReviewStates>(review.State),
			ReviewPolicy = EnumName<ChecklistReviewPolicies>(review.Policy), ForUserId = forUserId, ReviewerUserId = review.ReviewedByUserId,
			SubmitterUserId = review.SubmitterUserId, ReviewDueOn = review.DueOn, FailedItemCount = review.FailedItemCount, CorrectsCompletionId = review.CorrectsCompletionId,
			SignatureLevel = signatureLevel, OccurredOn = Now
		};

		/// <summary>Raised after commit, only while the add-on is licensed (§12.2 rule 5); never fatal.</summary>
		private void Publish(WorkforceProAccess access, ChecklistReviewWorkflowEvent workflowEvent)
		{
			if (access?.Licensed != true) return;
			ContentWorkflowContext.Publish(_events, workflowEvent);
		}
	}
}
