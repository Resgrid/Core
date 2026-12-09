using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 EOC pack (see <see cref="IEocPackService"/>): the activation levels and period templates the department keeps (the NIMS-style
	/// preset until it saves its own), and the planner: qualified people per role counted over active members only (not deleted, disabled or
	/// hidden), into <see cref="EocPlanner.Plan"/>.
	/// </summary>
	public class EocPackService : IEocPackService
	{
		public const int MaxPeriods = 60;

		private readonly IShiftPacksService _packs;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentsService _departments;

		public EocPackService(IShiftPacksService packs, IPersonnelRolesService roles, IDepartmentsService departments)
		{
			_packs = packs;
			_roles = roles;
			_departments = departments;
		}

		public async Task<EocPackView> GetAsync(int departmentId, string userId)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Eoc);
			var (settings, revision) = await _packs.GetSettingsAsync<EocPackSettings>(departmentId, ShiftPackKeys.Eoc);
			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
			return new EocPackView
			{
				Settings = settings ?? EocPresets.NimsStyle(), Revision = revision, IsPreset = settings == null, Source = EocPresets.Source,
				Roles = (await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId)
					.GroupBy(r => r.PersonnelRoleId).ToDictionary(g => g.Key, g => g.First().Name),
				ActiveMembers = active.Count
			};
		}

		public async Task<int> SaveSettingsAsync(int departmentId, string userId, EocPackSettings settings, int? expectedRevision, string ipAddress = null,
			string userAgent = null)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Eoc);
			if (settings == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Settings" });
			settings = Normalize(settings);
			var errors = settings.Validate();
			var roleIds = new HashSet<int>((await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>())
				.Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId));
			if (settings.Levels.SelectMany(l => l?.Positions ?? new List<EocPositionRequirement>()).Any(p => p?.RoleId != null && !roleIds.Contains(p.RoleId.Value)))
				errors.Add("RoleIds");
			if (settings.PeriodTemplates.Select(t => t?.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.PeriodTemplates.Count)
				errors.Add("PeriodTemplateKeys");
			OperationalPackGate.ThrowIfInvalid(errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.Eoc, settings, expectedRevision, ipAddress, userAgent);
		}

		public async Task<EocActivationPlan> PlanAsync(int departmentId, string userId, int level, string templateKey, DateTime startDayLocal, int periodCount)
		{
			var view = await GetAsync(departmentId, userId);
			var activation = (view.Settings.Levels ?? new List<EocActivationLevel>()).FirstOrDefault(l => l != null && l.Level == level);
			if (activation == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Level" });
			var templates = view.Settings.PeriodTemplates ?? new List<EocPeriodTemplate>();
			var template = string.IsNullOrWhiteSpace(templateKey)
				? templates.FirstOrDefault()
				: templates.FirstOrDefault(t => t != null && string.Equals(t.Key, templateKey, StringComparison.OrdinalIgnoreCase));
			if (template == null && !string.IsNullOrWhiteSpace(templateKey))
				throw new ShiftPackException(400, "InvalidSettings", new[] { "PeriodTemplate" });
			if (periodCount < 1 || periodCount > MaxPeriods)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Periods" });
			// A start day so late that the last period would end past the calendar is refused, not thrown as a date overflow.
			if (!EocPlanner.Fits(template, startDayLocal, periodCount))
				throw new ShiftPackException(400, "InvalidSettings", new[] { "StartDay" });

			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
			var byRole = QualifiedByRole(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId), active, departmentId);
			return EocPlanner.Plan(activation, template, startDayLocal.Date, periodCount, byRole, active.Count);
		}

		// ---------------------------------------------------------------- helpers (public static so the tests reach them)

		public static EocPackSettings Normalize(EocPackSettings settings)
		{
			settings ??= new EocPackSettings();
			settings.Levels = (settings.Levels ?? new List<EocActivationLevel>()).Where(l => l != null).ToList();
			foreach (var level in settings.Levels)
			{
				level.Name = level.Name?.Trim();
				level.Positions = (level.Positions ?? new List<EocPositionRequirement>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name)).ToList();
				foreach (var position in level.Positions)
				{
					position.Name = position.Name.Trim();
					if (position.RoleId.HasValue && position.RoleId.Value <= 0)
						position.RoleId = null;
				}
			}
			settings.PeriodTemplates = (settings.PeriodTemplates ?? new List<EocPeriodTemplate>()).Where(t => t != null && !string.IsNullOrWhiteSpace(t.Name)).ToList();
			foreach (var template in settings.PeriodTemplates)
			{
				template.Name = template.Name.Trim();
				template.Key = string.IsNullOrWhiteSpace(template.Key) ? KeyFor(template) : template.Key.Trim();
			}
			return settings;
		}

		/// <summary>A template's generated key ("12h-0700").</summary>
		public static string KeyFor(EocPeriodTemplate template) =>
			template == null ? null : $"{template.Hours}h-{template.StartMinute / 60:00}{template.StartMinute % 60:00}";

		/// <summary>Active members per role id (each member counted once per role).</summary>
		public static Dictionary<int, int> QualifiedByRole(IReadOnlyDictionary<string, List<PersonnelRole>> rolesByUser, ISet<string> activeUserIds, int departmentId)
		{
			var active = new HashSet<string>(activeUserIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
			var members = new Dictionary<int, HashSet<string>>();
			foreach (var pair in rolesByUser ?? new Dictionary<string, List<PersonnelRole>>())
			{
				if (string.IsNullOrWhiteSpace(pair.Key) || !active.Contains(pair.Key))
					continue;
				foreach (var role in pair.Value ?? new List<PersonnelRole>())
				{
					if (role == null || role.DepartmentId != departmentId)
						continue;
					if (!members.TryGetValue(role.PersonnelRoleId, out var set))
						members[role.PersonnelRoleId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					set.Add(pair.Key);
				}
			}
			return members.ToDictionary(p => p.Key, p => p.Value.Count);
		}
	}
}
