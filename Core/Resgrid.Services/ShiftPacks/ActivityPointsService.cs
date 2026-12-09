using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ActivityPoints;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 volunteer activity points (see <see cref="IActivityPointsService"/>): the program through <see cref="IShiftPacksService"/>,
	/// the append-only ledger in the generic Workforce store (<see cref="ActivityCreditEntry"/>, <see cref="ActivityCreditCorrection"/>), and
	/// the annual report from <see cref="ActivityPointsEngine"/>. Credits are derived from data Resgrid already keeps and reuse its own rules:
	/// a call response is what SM7 per-call pay counts as "responded" (<see cref="IWorkforcePaySources.GetCallActivityAsync"/>: a status toward
	/// the call or a check-in on it); on scene is a status toward the call whose meaning is on scene (custom statuses through their base type)
	/// or a check-in on it; training is a verified record on the member's transcript; drills, stand-by, meetings and events are calendar
	/// check-ins on items of the category's types; duty shifts are shift days the SM1 roster resolver puts the member on duty for.
	/// </summary>
	public sealed partial class ActivityPointsService : IActivityPointsService
	{
		/// <summary>The Workforce store's largest page.</summary>
		internal const int Page = 5000;

		/// <summary>Source references per existence read (one IN list).</summary>
		internal const int RefChunk = 100;

		private const string SyncCooldownPrefix = "ActivityPointsSync:";
		private static readonly TimeSpan SyncCooldown = TimeSpan.FromMinutes(10);
		private const string SystemUserId = "system";

		/// <summary>The transcript sources that are training (calendar attendance is credited by the calendar categories; certification credits,
		/// protocol acknowledgments and Academy lessons are not training sessions).</summary>
		internal static readonly int[] TrainingSourceKinds =
		{
			(int)LearningRecordSourceKinds.CourseCompletion, (int)LearningRecordSourceKinds.ClassSession, (int)LearningRecordSourceKinds.TrainingRecord,
			(int)LearningRecordSourceKinds.ExternalSubmission, (int)LearningRecordSourceKinds.SkillEvaluation, (int)LearningRecordSourceKinds.TaskBookSignoff,
			(int)LearningRecordSourceKinds.Import, (int)LearningRecordSourceKinds.LmsCourseCompletion, (int)LearningRecordSourceKinds.BuildingFamiliarization
		};

		/// <summary>Personnel status meanings that put the member on scene (the unit kind map's on-scene group, CallStatusLinkage).</summary>
		internal static readonly HashSet<int> OnSceneBaseTypes = new HashSet<int>
		{
			(int)ActionBaseTypes.OnScene, (int)ActionBaseTypes.MadeContact, (int)ActionBaseTypes.Investigating, (int)ActionBaseTypes.AtPatient,
			(int)ActionBaseTypes.Searching
		};

		private readonly IShiftPacksService _packs;
		private readonly IWorkforceRowRepository _rows;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly IAuditLogsRepository _audit;
		private readonly IWorkforcePaySources _paySources;
		private readonly IActionLogsService _actionLogs;
		private readonly ICustomStateService _customStates;
		private readonly ICallsRepository _calls;
		private readonly ILearningRecordService _learning;
		private readonly ICalendarService _calendar;
		private readonly IRosterService _roster;
		private readonly ICacheProvider _cache;
		private readonly TimeProvider _clock;
		private readonly IUnitOfWork _uow;
		private readonly IDepartmentLockService _departmentLocks;

		/// <param name="unitOfWork">The request's unit of work: manual reversals and correction decisions commit with their ledger rows in one
		/// transaction. Autofac always supplies it; a test double without one writes without a transaction.</param>
		/// <param name="departmentLocks">The department operation lock: the credit sync writes nothing while a maintenance operation has paused data
		/// entry (reports stay read-only). Autofac always supplies it; without one the department reads as unlocked.</param>
		public ActivityPointsService(IShiftPacksService packs, IWorkforceRowRepository rows, IDepartmentsService departments, IUserProfileService profiles,
			IAuditLogsRepository audit, IWorkforcePaySources paySources, IActionLogsService actionLogs, ICustomStateService customStates, ICallsRepository calls,
			ILearningRecordService learning, ICalendarService calendar, IRosterService roster, ICacheProvider cache, TimeProvider clock = null,
			IUnitOfWork unitOfWork = null, IDepartmentLockService departmentLocks = null)
		{
			_uow = unitOfWork;
			_departmentLocks = departmentLocks;
			_packs = packs;
			_rows = rows;
			_departments = departments;
			_profiles = profiles;
			_audit = audit;
			_paySources = paySources;
			_actionLogs = actionLogs;
			_customStates = customStates;
			_calls = calls;
			_learning = learning;
			_calendar = calendar;
			_roster = roster;
			_cache = cache;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		/// <summary>One call's view of the department, the caller and the program.</summary>
		private sealed class Ctx
		{
			public int DepartmentId { get; init; }
			public string UserId { get; init; }
			public Department Department { get; init; }
			public ShiftPackAccess Access { get; init; }
			public ActivityPointsProgram Program { get; init; }
			public int Revision { get; init; }
			public DateTime TodayLocal { get; init; }
			public bool IsSystem { get; init; }
			public bool CanManage => IsSystem || Access?.CanManageActivityPoints == true;
			public bool CanSeeOwn => CanManage || Program?.MembersSeeOwnPoints == true;
		}

		private static ShiftPackException Fail(int status, string code, IReadOnlyList<string> errors = null) => new ShiftPackException(status, code, errors);

		private async Task<Ctx> CtxAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || !await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.ActivityPoints))
				throw Fail(404, "PackDisabled");
			var access = await _packs.GetAccessAsync(departmentId, userId);
			if (access == null || !access.IsMember || !access.ActivityPoints)
				throw Fail(403, "MembershipRequired");
			var (program, revision) = await _packs.GetSettingsAsync<ActivityPointsProgram>(departmentId, ShiftPackKeys.ActivityPoints);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return new Ctx
			{
				DepartmentId = departmentId, UserId = userId, Department = department, Access = access, Program = program, Revision = revision,
				TodayLocal = Local(department, Now).Date
			};
		}

		/// <summary>The system's view (scheduled delivery): no member, every right, the pack must still be on.</summary>
		private async Task<Ctx> SystemCtxAsync(int departmentId)
		{
			if (departmentId <= 0 || !await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.ActivityPoints))
				throw Fail(404, "PackDisabled");
			var (program, revision) = await _packs.GetSettingsAsync<ActivityPointsProgram>(departmentId, ShiftPackKeys.ActivityPoints);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return new Ctx
			{
				DepartmentId = departmentId, UserId = SystemUserId, Department = department, Access = new ShiftPackAccess(), Program = program,
				Revision = revision, TodayLocal = Local(department, Now).Date, IsSystem = true
			};
		}

		private static void RequireManage(Ctx ctx)
		{
			if (!ctx.CanManage) throw Fail(403, "PermissionRequired");
		}

		private static void RequireProgram(Ctx ctx)
		{
			if (ctx.Program == null) throw Fail(400, "NoProgram");
		}

		private static void ValidateYear(int year)
		{
			if (year < ActivityPointsLimits.MinYear || year > ActivityPointsLimits.MaxYear) throw Fail(400, "InvalidYear");
		}

		internal static DateTime Local(Department department, DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);

		internal static DateTime ToUtc(Department department, DateTime local) =>
			DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc);

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string Trim(string value, int max)
		{
			if (string.IsNullOrWhiteSpace(value)) return null;
			var text = value.Trim();
			return text.Length > max ? text.Substring(0, max) : text;
		}

		// ---------------------------------------------------------------- context, presets and program

		public async Task<ActivityPointsContext> GetContextAsync(int departmentId, string userId)
		{
			Ctx ctx;
			try { ctx = await CtxAsync(departmentId, userId); }
			catch (ShiftPackException) { return new ActivityPointsContext { Enabled = false }; }
			return new ActivityPointsContext
			{
				Enabled = true, CanManage = ctx.CanManage, CanSeeOwn = ctx.CanSeeOwn, Program = ctx.Program, Revision = ctx.Revision, TodayLocal = ctx.TodayLocal,
				CurrentYear = ActivityPointsYears.YearOf(ctx.TodayLocal, ctx.Program?.YearStartMonth ?? 1)
			};
		}

		public ActivityPointsProgram BuildPreset(string presetKey, string name, CultureInfo culture = null)
		{
			var program = ActivityPointsPresets.Build(presetKey, name);
			if (string.IsNullOrWhiteSpace(name))
				program.Name = ActivityPointsText.Get("Preset.DefaultName", culture, program.Name);
			foreach (var category in program.Categories.Where(c => c != null))
				category.Name = ActivityPointsText.Get("Preset." + program.PresetKey + "." + category.Key, culture, category.Name);
			return program;
		}

		/// <summary>Trims keys and names, drops empty tier and type lists' duplicates, orders tiers (the stored program is what the report reads).</summary>
		public static ActivityPointsProgram Normalize(ActivityPointsProgram program)
		{
			if (program == null) return null;
			program.Name = program.Name?.Trim();
			program.PresetKey = ActivityPointsPresets.All.Contains(program.PresetKey) ? program.PresetKey : ActivityPointsPresets.Custom;
			program.Categories = (program.Categories ?? new List<ActivityPointsCategory>()).Where(c => c != null).ToList();
			foreach (var category in program.Categories)
			{
				category.Key = category.Key?.Trim().ToLowerInvariant();
				category.Name = category.Name?.Trim();
				category.CalendarTypeIds = (category.CalendarTypeIds ?? new List<int>()).Where(t => t > 0).Distinct().OrderBy(t => t).ToList();
				category.PercentTiers = (category.PercentTiers ?? new List<ActivityPointsTier>()).Where(t => t != null)
					.OrderBy(t => t.MinDepartmentCalls).ThenBy(t => t.MinPercent).ToList();
				if (category.Mode != (int)ActivityPointsModes.PercentOfCalls) category.PercentTiers = new List<ActivityPointsTier>();
			}
			return program;
		}

		/// <summary>Checks beyond <see cref="ActivityPointsProgram.Validate"/>: calls are counted, so a call category cannot be priced per hour.</summary>
		public static List<string> ExtraValidation(ActivityPointsProgram program)
		{
			var errors = new List<string>();
			foreach (var category in program?.Categories ?? new List<ActivityPointsCategory>())
			{
				if (category == null) continue;
				if ((category.Kind == (int)ActivityKinds.CallResponse || category.Kind == (int)ActivityKinds.OnScene) && category.Unit == (int)ActivityCreditUnits.Hour)
					errors.Add("CategoryUnitKind:" + category.Key);
				if (category.Key != null && !System.Text.RegularExpressions.Regex.IsMatch(category.Key, "^[a-z0-9][a-z0-9-_]*$"))
					errors.Add("CategoryKeyFormat:" + category.Key);
			}
			return errors;
		}

		public async Task<int> SaveProgramAsync(int departmentId, string userId, ActivityPointsProgram program, int? expectedRevision, string ipAddress = null,
			string userAgent = null)
		{
			var ctx = await CtxAsync(departmentId, userId);
			RequireManage(ctx);
			if (program == null) throw Fail(400, "InvalidSettings", new[] { "Settings" });
			Normalize(program);
			var errors = program.Validate().Concat(ExtraValidation(program)).Distinct().ToList();
			if (errors.Count > 0) throw Fail(400, "InvalidSettings", errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.ActivityPoints, program, expectedRevision, ipAddress, userAgent);
		}

		// ---------------------------------------------------------------- ledger

		/// <summary>Every row matching <paramref name="filter"/>, page by page, up to <paramref name="max"/>.</summary>
		private async Task<List<T>> ListAllAsync<T>(int departmentId, object filter, int max = int.MaxValue) where T : Model.DepartmentTasks.WorkforceRow
		{
			var rows = new List<T>();
			for (var skip = 0; rows.Count < max; skip += Page)
			{
				var page = await _rows.ListAsync<T>(departmentId, filter, skip, Page) ?? new List<T>();
				rows.AddRange(page);
				if (page.Count < Page) break;
			}
			return rows.Count > max ? rows.Take(max).ToList() : rows;
		}

		/// <summary>The credits dated in the program year [<paramref name="start"/>, <paramref name="end"/>) matching <paramref name="filter"/>, page by
		/// page, up to <paramref name="max"/>: the year is applied in the database before the pages, so older years never fill the limit.</summary>
		private async Task<List<ActivityCreditEntry>> ListYearAsync(int departmentId, object filter, DateTime start, DateTime end, int max,
			CancellationToken cancellationToken = default)
		{
			var rows = new List<ActivityCreditEntry>();
			for (var skip = 0; rows.Count < max; skip += Page)
			{
				var page = await _rows.ListInRangeAsync<ActivityCreditEntry>(departmentId, filter, nameof(ActivityCreditEntry.OccurredOn), start, end, skip, Page,
					cancellationToken) ?? new List<ActivityCreditEntry>();
				rows.AddRange(page);
				if (page.Count < Page) break;
			}
			return rows.Count > max ? rows.Take(max).ToList() : rows;
		}

		/// <summary>
		/// A ledger write as one transaction under the department's Workforce lock: manual reversals and correction decisions are serialized, and a
		/// failure leaves nothing written (the request stays pending, the credit unreversed). Joins a transaction the caller already opened.
		/// </summary>
		private async Task<T> InTransactionAsync<T>(int departmentId, Func<Task<T>> write)
		{
			if (_uow == null) return await write();
			var owns = _uow.Transaction == null;
			try
			{
				if (owns) await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				await _rows.LockDepartmentAsync(departmentId);
				var result = await write();
				if (owns) _uow.CommitChanges();
				return result;
			}
			catch
			{
				if (owns) _uow.DiscardChanges();
				throw;
			}
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var pair in (await _profiles.GetAllProfilesForDepartmentIncDisabledDeletedAsync(departmentId)) ?? new Dictionary<string, UserProfile>())
					if (pair.Value != null && !string.IsNullOrWhiteSpace(pair.Key))
						names[pair.Key] = (pair.Value.FullName?.AsFirstNameLastName ?? string.Empty).Trim() is { Length: > 0 } full ? full : pair.Key;
			}
			catch (Exception ex) { Logging.LogException(ex, "Activity points: member names could not be read."); }
			return names;
		}

		private static string NameOf(Dictionary<string, string> names, string userId) =>
			userId != null && names.TryGetValue(userId, out var name) ? name : userId;

		/// <summary>The department's current members (deleted, disabled and import-dormant left out; hidden members kept), by id.</summary>
		private async Task<Dictionary<string, string>> MembersAsync(int departmentId)
		{
			var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in (await _departments.GetAllMembersForDepartmentAsync(departmentId)) ?? new List<DepartmentMember>())
				if (DepartmentMemberStateHelper.IsCurrentMember(member, departmentId) && !members.ContainsKey(member.UserId))
					members[member.UserId] = member.UserId;
			return members;
		}

		private static string CategoryName(ActivityPointsProgram program, string key) => program?.Category(key)?.Name ?? key;

		public async Task<ActivityCreditPage> GetCreditsAsync(int departmentId, string userId, int year, string memberUserId, string categoryKey, int skip, int take)
		{
			var ctx = await CtxAsync(departmentId, userId);
			ValidateYear(year);
			if (!ctx.CanManage)
			{
				if (!ctx.CanSeeOwn) throw Fail(403, "PermissionRequired");
				memberUserId = ctx.UserId;
			}
			var (start, end) = ActivityPointsYears.Range(year, ctx.Program?.YearStartMonth ?? 1);
			var member = string.IsNullOrWhiteSpace(memberUserId) ? null : memberUserId.Trim();
			var category = string.IsNullOrWhiteSpace(categoryKey) ? null : categoryKey.Trim();
			object filter = member != null && category != null ? new { UserId = member, CategoryKey = category }
				: member != null ? new { UserId = member }
				: category != null ? (object)new { CategoryKey = category } : null;
			var entries = (await ListYearAsync(departmentId, filter, start, end, ActivityPointsLimits.MaxLedgerRows))
				.Where(e => e.OccurredOn.Date >= start && e.OccurredOn.Date < end).ToList();
			var reversed = new HashSet<string>(entries.Where(e => !string.IsNullOrWhiteSpace(e.ReversesEntryId)).Select(e => e.ReversesEntryId), StringComparer.OrdinalIgnoreCase);
			var pending = new HashSet<string>((await ListAllAsync<ActivityCreditCorrection>(departmentId,
					member != null ? new { UserId = member, State = (int)ActivityCorrectionStates.Pending } : (object)new { State = (int)ActivityCorrectionStates.Pending }, Page))
				.Where(c => !string.IsNullOrWhiteSpace(c.EntryId)).Select(c => c.EntryId), StringComparer.OrdinalIgnoreCase);
			var names = await NamesAsync(departmentId);
			var size = Math.Clamp(take <= 0 ? 100 : take, 1, 500);
			var from = Math.Max(0, skip);
			return new ActivityCreditPage
			{
				Year = year, Start = start, End = end, Total = entries.Count, Skip = from, Take = size,
				Items = entries.OrderByDescending(e => e.OccurredOn).ThenByDescending(e => e.CreatedOn).ThenBy(e => e.Id, StringComparer.Ordinal).Skip(from).Take(size)
					.Select(e => new ActivityCreditView
					{
						Entry = e, MemberName = NameOf(names, e.UserId), CategoryName = CategoryName(ctx.Program, e.CategoryKey), IsReversed = reversed.Contains(e.Id),
						HasPendingCorrection = pending.Contains(e.Id)
					}).ToList()
			};
		}

		public async Task<ActivityCreditEntry> AddManualCreditAsync(int departmentId, string userId, ActivityManualCreditInput input, string ipAddress = null,
			string userAgent = null)
		{
			var ctx = await CtxAsync(departmentId, userId);
			RequireManage(ctx);
			RequireProgram(ctx);
			if (input == null) throw Fail(400, "InvalidInput");
			var category = ctx.Program.Category(input.CategoryKey);
			if (category == null) throw Fail(400, "CategoryNotFound");
			// The stored quantity (two places) must still be a credit: 0.001 would be written as 0.00.
			var quantity = ShiftPackMath.Round(input.Quantity, 2);
			if (quantity <= 0m || quantity > ActivityPointsLimits.MaxQuantity) throw Fail(400, "InvalidQuantity");
			ValidateDate(ctx, input.OccurredOn);
			var members = await MembersAsync(departmentId);
			if (string.IsNullOrWhiteSpace(input.UserId) || !members.TryGetValue(input.UserId.Trim(), out var memberId)) throw Fail(400, "MemberNotFound");

			var now = Now;
			var entry = new ActivityCreditEntry
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = departmentId, CreatedOn = now, CreatedBy = userId, UserId = memberId, CategoryKey = category.Key,
				OccurredOn = input.OccurredOn.Date, Quantity = quantity, SourceKind = (int)ActivityCreditSourceKinds.Manual,
				Label = Trim(input.Label, ActivityPointsLimits.MaxLabelLength)
			};
			await _rows.InsertAsync(entry);
			await AuditAsync(ctx, AuditLogTypes.ActivityPointsManualCredit, entry.Id,
				new { Entry = entry.Id, Member = entry.UserId, Category = entry.CategoryKey, entry.Quantity, OccurredOn = entry.OccurredOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
				ipAddress, userAgent);
			return entry;
		}

		/// <summary>A department-local activity date: a real day, not after today.</summary>
		private static void ValidateDate(Ctx ctx, DateTime date)
		{
			if (date.Year < ActivityPointsLimits.MinYear || date.Year > ActivityPointsLimits.MaxYear || date.Date > ctx.TodayLocal) throw Fail(400, "InvalidDate");
		}

		private async Task<bool> IsReversedAsync(int departmentId, string entryId) =>
			(await _rows.ListAsync<ActivityCreditEntry>(departmentId, new { ReversesEntryId = entryId }, 0, 1))?.Count > 0;

		public async Task<ActivityCreditEntry> ReverseEntryAsync(int departmentId, string userId, string entryId, string ipAddress = null, string userAgent = null)
		{
			var ctx = await CtxAsync(departmentId, userId);
			RequireManage(ctx);
			var entry = string.IsNullOrWhiteSpace(entryId) ? null : await _rows.GetAsync<ActivityCreditEntry>(departmentId, entryId.Trim());
			if (entry == null) throw Fail(404, "EntryNotFound");
			if (!string.IsNullOrWhiteSpace(entry.ReversesEntryId)) throw Fail(400, "CannotReverseReversal");
			if (await IsReversedAsync(departmentId, entry.Id)) throw Fail(409, "AlreadyReversed");

			var reversal = Reversal(entry, userId, Now, (int)ActivityCreditSourceKinds.Manual, "reversal:" + entry.Id);
			try
			{
				// Under the department lock a correction approval cannot reverse the same credit meanwhile; check again inside it.
				await InTransactionAsync(departmentId, async () =>
				{
					if (await IsReversedAsync(departmentId, entry.Id)) throw Fail(409, "AlreadyReversed");
					await _rows.InsertAsync(reversal);
					return reversal;
				});
			}
			catch (DbException ex)
			{
				// The unique (department, reversed entry) index keeps one reversal per credit. Only a reversal that is really there is a conflict; any
				// other failure is the caller's error to see, not a reversal that happened.
				bool reversed;
				try { reversed = await IsReversedAsync(departmentId, entry.Id); }
				catch (Exception readEx) { Logging.LogException(readEx, "Activity points: a failed reversal could not be checked."); reversed = false; }
				if (!reversed) throw;
				Logging.LogException(ex, "Activity points: a concurrent reversal lost the race.");
				throw Fail(409, "AlreadyReversed");
			}
			await AuditAsync(ctx, AuditLogTypes.ActivityPointsManualCredit, reversal.Id,
				new { Entry = reversal.Id, Reverses = entry.Id, Member = entry.UserId, Category = entry.CategoryKey, reversal.Quantity }, ipAddress, userAgent);
			return reversal;
		}

		private static ActivityCreditEntry Reversal(ActivityCreditEntry entry, string userId, DateTime now, int sourceKind, string sourceRef) => new ActivityCreditEntry
		{
			Id = Guid.NewGuid().ToString(), DepartmentId = entry.DepartmentId, CreatedOn = now, CreatedBy = userId, UserId = entry.UserId, CategoryKey = entry.CategoryKey,
			// Dated as the entry it reverses, so the two net in the same program year.
			OccurredOn = entry.OccurredOn.Date, Quantity = -entry.Quantity, SourceKind = sourceKind, SourceRef = sourceRef, ReversesEntryId = entry.Id, Label = entry.Label
		};

		// ---------------------------------------------------------------- corrections

		public async Task<ActivityCreditCorrection> RequestCorrectionAsync(int departmentId, string userId, ActivityCorrectionInput input)
		{
			var ctx = await CtxAsync(departmentId, userId);
			if (!ctx.CanSeeOwn) throw Fail(403, "PermissionRequired");
			RequireProgram(ctx);
			if (input == null) throw Fail(400, "InvalidInput");
			var reason = input.Reason?.Trim();
			if (string.IsNullOrWhiteSpace(reason)) throw Fail(400, "ReasonRequired");
			if (reason.Length > ActivityCreditCorrection.MaxReasonLength) throw Fail(400, "ReasonTooLong");
			if (input.Quantity < 0m || input.Quantity > ActivityPointsLimits.MaxQuantity) throw Fail(400, "InvalidQuantity");
			// Stored to two places: only an explicit zero removes a disputed credit; a positive quantity that rounds to zero (0.001) is refused.
			var quantity = ShiftPackMath.Round(input.Quantity, 2);
			if (input.Quantity > 0m && quantity <= 0m) throw Fail(400, "InvalidQuantity");
			if (await _rows.CountAsync<ActivityCreditCorrection>(departmentId, new { UserId = userId, State = (int)ActivityCorrectionStates.Pending })
				>= ActivityPointsLimits.MaxPendingCorrectionsPerMember)
				throw Fail(400, "TooManyPending");

			ActivityCreditEntry entry = null;
			string categoryKey;
			DateTime occurredOn;
			if (!string.IsNullOrWhiteSpace(input.EntryId))
			{
				entry = await _rows.GetAsync<ActivityCreditEntry>(departmentId, input.EntryId.Trim());
				if (entry == null || !Same(entry.UserId, userId)) throw Fail(404, "EntryNotFound");
				if (!string.IsNullOrWhiteSpace(entry.ReversesEntryId)) throw Fail(400, "CannotCorrectReversal");
				if (await IsReversedAsync(departmentId, entry.Id)) throw Fail(400, "AlreadyReversed");
				if (await _rows.CountAsync<ActivityCreditCorrection>(departmentId, new { EntryId = entry.Id, State = (int)ActivityCorrectionStates.Pending }) > 0)
					throw Fail(409, "CorrectionPending");
				var category = string.IsNullOrWhiteSpace(input.CategoryKey) ? null : ctx.Program.Category(input.CategoryKey);
				if (!string.IsNullOrWhiteSpace(input.CategoryKey) && category == null) throw Fail(400, "CategoryNotFound");
				// The disputed credit's own category may since have been disabled; moving the credit to another category needs an enabled one.
				if (category != null && !category.Enabled && !Same(category.Key, entry.CategoryKey)) throw Fail(400, "CategoryNotFound");
				categoryKey = category?.Key ?? entry.CategoryKey;
				occurredOn = input.OccurredOn == default ? entry.OccurredOn.Date : input.OccurredOn.Date;
			}
			else
			{
				var category = ctx.Program.Category(input.CategoryKey);
				// A missing credit is asked for in a category the program still credits.
				if (category == null || !category.Enabled) throw Fail(400, "CategoryNotFound");
				if (quantity <= 0m) throw Fail(400, "InvalidQuantity");
				categoryKey = category.Key;
				occurredOn = input.OccurredOn.Date;
			}
			ValidateDate(ctx, occurredOn);

			var now = Now;
			var row = new ActivityCreditCorrection
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = departmentId, CreatedOn = now, CreatedBy = userId, UserId = userId, EntryId = entry?.Id,
				CategoryKey = categoryKey, OccurredOn = occurredOn, Quantity = quantity, Reason = reason,
				State = (int)ActivityCorrectionStates.Pending, Revision = 1, UpdatedOn = now, UpdatedBy = userId
			};
			await _rows.InsertAsync(row);
			return row;
		}

		public async Task<ActivityCreditCorrection> WithdrawCorrectionAsync(int departmentId, string userId, string correctionId, int expectedRevision)
		{
			await CtxAsync(departmentId, userId);
			var row = string.IsNullOrWhiteSpace(correctionId) ? null : await _rows.GetAsync<ActivityCreditCorrection>(departmentId, correctionId.Trim());
			if (row == null || !Same(row.UserId, userId)) throw Fail(404, "CorrectionNotFound");
			if (row.State != (int)ActivityCorrectionStates.Pending) throw Fail(409, "NotPending");
			if (row.Revision != expectedRevision) throw Fail(409, "Conflict");
			row.State = (int)ActivityCorrectionStates.Withdrawn;
			row.Revision = expectedRevision + 1;
			row.UpdatedOn = Now;
			row.UpdatedBy = userId;
			if (!await _rows.UpdateAsync(row, expectedRevision)) throw Fail(409, "Conflict");
			return row;
		}

		public async Task<ActivityCreditCorrection> DecideCorrectionAsync(int departmentId, string userId, string correctionId, bool approve, int expectedRevision,
			string ipAddress = null, string userAgent = null)
		{
			var ctx = await CtxAsync(departmentId, userId);
			RequireManage(ctx);
			var row = string.IsNullOrWhiteSpace(correctionId) ? null : await _rows.GetAsync<ActivityCreditCorrection>(departmentId, correctionId.Trim());
			if (row == null) throw Fail(404, "CorrectionNotFound");
			if (row.State != (int)ActivityCorrectionStates.Pending) throw Fail(409, "NotPending");
			if (row.Revision != expectedRevision) throw Fail(409, "Conflict");
			if (approve)
			{
				RequireProgram(ctx);
				if (row.Quantity > 0m && ctx.Program.Category(row.CategoryKey) == null) throw Fail(400, "CategoryNotFound");
			}

			// The decision and its ledger rows commit together: if a ledger write fails nothing is kept, so the request stays pending and the disputed
			// credit unreversed (a denial or withdrawal afterwards can never leave a stray reversal). The revision-checked update makes a concurrent
			// decision or withdrawal lose.
			var now = Now;
			row.State = approve ? (int)ActivityCorrectionStates.Approved : (int)ActivityCorrectionStates.Denied;
			row.DecidedByUserId = userId;
			row.DecidedOn = now;
			row.Revision = expectedRevision + 1;
			row.UpdatedOn = now;
			row.UpdatedBy = userId;
			try
			{
				await InTransactionAsync(departmentId, async () =>
				{
					if (approve) row.ResultEntryId = await ApplyCorrectionAsync(row, userId, now);
					if (!await _rows.UpdateAsync(row, expectedRevision)) throw Fail(409, "Conflict");
					return row;
				});
			}
			catch (Exception ex) when (ex is not ShiftPackException)
			{
				Logging.LogException(ex, "Activity points: a correction decision could not be written; the request is still pending.");
				throw;
			}

			await AuditAsync(ctx, AuditLogTypes.ActivityPointsCorrectionDecided, row.Id,
				new { Correction = row.Id, Member = row.UserId, State = ((ActivityCorrectionStates)row.State).ToString(), Entry = row.EntryId, Result = row.ResultEntryId },
				ipAddress, userAgent);
			return row;
		}

		/// <summary>The approved request's ledger rows: a reversal of the disputed entry (unless already reversed) and the corrected credit (quantity above
		/// zero). Returns the corrected credit's id, else the reversal's.</summary>
		private async Task<string> ApplyCorrectionAsync(ActivityCreditCorrection row, string userId, DateTime now)
		{
			string result = null;
			ActivityCreditEntry disputed = null;
			if (!string.IsNullOrWhiteSpace(row.EntryId))
			{
				disputed = await _rows.GetAsync<ActivityCreditEntry>(row.DepartmentId, row.EntryId);
				if (disputed != null && Same(disputed.UserId, row.UserId) && string.IsNullOrWhiteSpace(disputed.ReversesEntryId))
				{
					// A credit already reversed (by hand or by an earlier decision) is not reversed twice: InsertOnceAsync finds it by the reversed entry.
					var reference = "correction:" + row.Id + ":r";
					result = await InsertOnceAsync(Reversal(disputed, userId, now, (int)ActivityCreditSourceKinds.Correction, reference));
				}
			}
			if (row.Quantity > 0m)
			{
				result = await InsertOnceAsync(new ActivityCreditEntry
				{
					Id = Guid.NewGuid().ToString(), DepartmentId = row.DepartmentId, CreatedOn = now, CreatedBy = userId, UserId = row.UserId, CategoryKey = row.CategoryKey,
					OccurredOn = row.OccurredOn.Date, Quantity = row.Quantity, SourceKind = (int)ActivityCreditSourceKinds.Correction, SourceRef = "correction:" + row.Id,
					Label = disputed?.Label
				});
			}
			return result;
		}

		/// <summary>Inserts a referenced entry, or returns the id of the one already written with that reference (for a reversal: any reversal of the
		/// same credit, whoever wrote it; the unique (department, reversed entry) index keeps one).</summary>
		private async Task<string> InsertOnceAsync(ActivityCreditEntry entry)
		{
			async Task<ActivityCreditEntry> ExistingAsync()
			{
				if (!string.IsNullOrWhiteSpace(entry.ReversesEntryId))
				{
					var reversal = (await _rows.ListAsync<ActivityCreditEntry>(entry.DepartmentId, new { ReversesEntryId = entry.ReversesEntryId }, 0, 1))?.FirstOrDefault();
					if (reversal != null) return reversal;
				}
				return (await _rows.ListAsync<ActivityCreditEntry>(entry.DepartmentId, new { UserId = entry.UserId, CategoryKey = entry.CategoryKey, SourceRef = entry.SourceRef }, 0, 1))
					?.FirstOrDefault();
			}

			var existing = await ExistingAsync();
			if (existing != null) return existing.Id;
			try { await _rows.InsertAsync(entry); }
			catch (DbException)
			{
				// Outside a transaction a concurrent writer's row can be read back; inside one the failure rolls the whole decision back instead.
				if (_uow?.Transaction != null) throw;
				existing = await ExistingAsync();
				if (existing != null) return existing.Id;
				throw;
			}
			return entry.Id;
		}

		public async Task<List<ActivityCorrectionView>> GetCorrectionsAsync(int departmentId, string userId, bool pendingOnly, string memberUserId = null)
		{
			var ctx = await CtxAsync(departmentId, userId);
			if (!ctx.CanManage)
			{
				if (!ctx.CanSeeOwn) throw Fail(403, "PermissionRequired");
				memberUserId = userId;
			}
			var member = string.IsNullOrWhiteSpace(memberUserId) ? null : memberUserId.Trim();
			object filter = member != null && pendingOnly ? new { UserId = member, State = (int)ActivityCorrectionStates.Pending }
				: member != null ? new { UserId = member }
				: pendingOnly ? (object)new { State = (int)ActivityCorrectionStates.Pending } : null;
			var rows = (await ListAllAsync<ActivityCreditCorrection>(departmentId, filter, Page))
				.OrderBy(c => c.State == (int)ActivityCorrectionStates.Pending ? 0 : 1).ThenByDescending(c => c.UpdatedOn).ThenBy(c => c.Id, StringComparer.Ordinal)
				.Take(500).ToList();
			var entries = (await _rows.GetManyAsync<ActivityCreditEntry>(departmentId, rows.Where(r => !string.IsNullOrWhiteSpace(r.EntryId)).Select(r => r.EntryId).Distinct().ToList())
				?? new List<ActivityCreditEntry>()).ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
			var names = await NamesAsync(departmentId);
			return rows.Select(r => new ActivityCorrectionView
			{
				Correction = r, MemberName = NameOf(names, r.UserId), CategoryName = CategoryName(ctx.Program, r.CategoryKey),
				DecidedByName = string.IsNullOrWhiteSpace(r.DecidedByUserId) ? null : NameOf(names, r.DecidedByUserId),
				Entry = r.EntryId != null && entries.TryGetValue(r.EntryId, out var entry) ? entry : null
			}).ToList();
		}

		// ---------------------------------------------------------------- report

		public async Task<ActivityPointsReport> GetReportAsync(int departmentId, string userId, int year, bool sync = true, CancellationToken cancellationToken = default)
		{
			var ctx = await CtxAsync(departmentId, userId);
			ValidateYear(year);
			if (!ctx.CanManage && !ctx.CanSeeOwn) throw Fail(403, "PermissionRequired");
			ActivityPointsSyncResult synced = null;
			if (ctx.CanManage && sync && ctx.Program != null)
				synced = await AutoSyncAsync(ctx, year, cancellationToken);
			var report = await BuildReportAsync(ctx, year, ctx.CanManage ? null : userId, cancellationToken);
			report.Sync = synced;
			return report;
		}

		public async Task<ActivityPointsReport> GetReportForDeliveryAsync(int departmentId, int year, CancellationToken cancellationToken = default)
		{
			var ctx = await SystemCtxAsync(departmentId);
			ValidateYear(year);
			ActivityPointsSyncResult synced = null;
			if (ctx.Program != null)
				synced = await AutoSyncAsync(ctx, year, cancellationToken);
			var report = await BuildReportAsync(ctx, year, null, cancellationToken);
			report.Sync = synced;
			return report;
		}

		/// <summary>The marker of a complete sync for the year under one program revision: a saved program (a new derived category) syncs again at
		/// once, and a run that started under an older revision never marks the new one done.</summary>
		private static string SyncMarkerKey(Ctx ctx, int year) =>
			SyncCooldownPrefix + ctx.DepartmentId.ToString(CultureInfo.InvariantCulture) + ":" + year.ToString(CultureInfo.InvariantCulture) + ":r"
			+ ctx.Revision.ToString(CultureInfo.InvariantCulture);

		/// <summary>The sync before a report, skipped when a complete one ran for the year in the last minutes (a page reload or CSV download).</summary>
		private async Task<ActivityPointsSyncResult> AutoSyncAsync(Ctx ctx, int year, CancellationToken cancellationToken)
		{
			var key = SyncMarkerKey(ctx, year);
			try
			{
				if (_cache != null && !string.IsNullOrEmpty(await _cache.GetStringAsync(key)))
					return new ActivityPointsSyncResult { Year = year, Skipped = true };
			}
			catch (Exception ex) { Logging.LogException(ex, "Activity points: the sync marker could not be read."); }

			var result = await SyncCoreAsync(ctx, year, cancellationToken);
			if (result.Complete)
			{
				try { if (_cache != null) await _cache.SetStringAsync(key, "1", SyncCooldown); }
				catch (Exception ex) { Logging.LogException(ex, "Activity points: the sync marker could not be written."); }
			}
			return result;
		}

		private async Task<ActivityPointsReport> BuildReportAsync(Ctx ctx, int year, string ownUserId, CancellationToken cancellationToken)
		{
			var program = ctx.Program;
			var (start, end) = ActivityPointsYears.Range(year, program?.YearStartMonth ?? 1);
			var report = new ActivityPointsReport
			{
				Year = year, Start = start, End = end, ProgramName = program?.Name, PresetKey = program?.PresetKey, Threshold = program?.AnnualThreshold ?? 0m,
				Categories = (program?.Categories ?? new List<ActivityPointsCategory>()).Where(c => c != null && c.Enabled).ToList(), OwnOnly = ownUserId != null,
				YearInProgress = ctx.TodayLocal < end
			};
			if (program == null) return report;

			if (report.Categories.Any(c => c.Mode == (int)ActivityPointsModes.PercentOfCalls))
				report.DepartmentCalls = await DepartmentCallsAsync(ctx, start, end);
			cancellationToken.ThrowIfCancellationRequested();

			// Only the program year's rows are read (older years never fill the limit); one row past the limit tells a full year from a cut one.
			var entries = await ListYearAsync(ctx.DepartmentId, ownUserId != null ? new { UserId = ownUserId } : null, start, end, ActivityPointsLimits.MaxLedgerRows + 1,
				cancellationToken);
			report.Truncated = entries.Count > ActivityPointsLimits.MaxLedgerRows;
			if (report.Truncated) entries = entries.Take(ActivityPointsLimits.MaxLedgerRows).ToList();
			var byUser = entries.Where(e => e != null && !string.IsNullOrWhiteSpace(e.UserId) && e.OccurredOn.Date >= start && e.OccurredOn.Date < end)
				.GroupBy(e => e.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

			var users = new List<string>();
			if (ownUserId != null) users.Add(ownUserId);
			else
			{
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var id in (await MembersAsync(ctx.DepartmentId)).Keys.Concat(byUser.Keys))
					if (seen.Add(id)) users.Add(id);
			}
			var names = await NamesAsync(ctx.DepartmentId);
			foreach (var id in users)
			{
				var quantities = ActivityPointsEngine.NetQuantities(byUser.TryGetValue(id, out var mine) ? mine : new List<ActivityCreditEntry>(), start, end);
				report.Members.Add(ActivityPointsEngine.Calculate(program, quantities, report.DepartmentCalls, id, NameOf(names, id)));
			}
			report.Members = report.Members.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.UserId, StringComparer.Ordinal).ToList();
			report.MetCount = report.Members.Count(m => m.MeetsThreshold);
			return report;
		}

		/// <summary>The department's calls in the program year so far (deleted calls left out): the percent-of-calls denominator.</summary>
		private async Task<int> DepartmentCallsAsync(Ctx ctx, DateTime startLocal, DateTime endLocal)
		{
			var fromUtc = ToUtc(ctx.Department, startLocal);
			var untilUtc = ToUtc(ctx.Department, endLocal);
			if (untilUtc > Now) untilUtc = Now;
			if (untilUtc <= fromUtc) return 0;
			var calls = (await _calls.GetAllCallsByDepartmentDateRangeAsync(ctx.DepartmentId, fromUtc, untilUtc)) ?? new List<Call>();
			return calls.Count(c => c != null && c.DepartmentId == ctx.DepartmentId && !c.IsDeleted && c.LoggedOn >= fromUtc && c.LoggedOn < untilUtc);
		}

		// ---------------------------------------------------------------- audit

		private Task AuditAsync(Ctx ctx, AuditLogTypes type, string objectId, object data, string ipAddress, string userAgent) =>
			_audit.InsertAsync(new AuditLog
			{
				DepartmentId = ctx.DepartmentId, ObjectDepartmentId = ctx.DepartmentId, UserId = ctx.UserId, ObjectId = objectId, LogType = (int)type, LoggedOn = Now,
				Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName, IpAddress = ipAddress,
				UserAgent = userAgent
			}, CancellationToken.None);

		/// <summary>
		/// A stable reference for a transcript record. Records the transcript links as one real-world session (their session key) share one
		/// reference, so a class session and the training record it produced count once; otherwise the source, source instance and component, so
		/// a record the source replaced (void and supersede) is not credited a second time.
		/// </summary>
		public static string TrainingRef(LearningRecord record)
		{
			if (!string.IsNullOrWhiteSpace(record.SessionKey))
				return "training:s:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.SessionKey.Trim())), 0, 12).ToLowerInvariant();
			var basis = (string.IsNullOrWhiteSpace(record.SourceRefId) ? "id" + record.LearningRecordId.ToString(CultureInfo.InvariantCulture) : record.SourceRefId) + "|" +
			            (record.ComponentKey ?? string.Empty);
			var hash = SHA256.HashData(Encoding.UTF8.GetBytes(basis));
			return "training:" + record.SourceKind.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
		}
	}
}
