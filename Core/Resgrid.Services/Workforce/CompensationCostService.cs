using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.Workforce;
using Resgrid.Services.Invoicing;

namespace Resgrid.Services.Workforce
{
	/// <summary>
	/// Compensation profiles (employee, role default, department default), pay / employer-cost components and the
	/// loaded-cost estimate for an approved work quantity (plan E3 <c>ICompensationCostService</c>). Every amount and
	/// multiplier rides the ADP seam (catalog 28); the costing engine decrypts through the <c>workforce-costing</c>
	/// workload purpose and never returns a value it could not resolve — it flags the estimate for review instead.
	/// </summary>
	public class CompensationCostService : ICompensationCostService
	{
		private readonly IEmployeeCompensationProfileRepository _profiles;
		private readonly IEmployeePayComponentRepository _payComponents;
		private readonly IEmployeeCostComponentRepository _costComponents;
		private readonly IWorkforceEmploymentRepository _employments;
		private readonly IWorkforceJobAssignmentRepository _assignments;
		private readonly IEventAggregator _eventAggregator;
		private readonly IUnitOfWork _unitOfWork;
		private readonly WorkforceProtectionSeam _seam;
		private readonly IWorkforceWorkerRepository _workers;

		/// <summary>Domain error: separation of duties on compensation approval (own pay, or the last change to the profile).</summary>
		public const string SelfApprovalRefused = "workforce_self_approval";

		public CompensationCostService(IEmployeeCompensationProfileRepository profiles, IEmployeePayComponentRepository payComponents, IEmployeeCostComponentRepository costComponents,
			IWorkforceEmploymentRepository employments, IWorkforceJobAssignmentRepository assignments, IEventAggregator eventAggregator, IUnitOfWork unitOfWork,
			Lazy<IProtectedWriteService> protectedWrite = null, Lazy<IProtectedReadService> protectedRead = null, IProtectedGrantContext grant = null,
			IWorkforceWorkerRepository workers = null)
		{
			_workers = workers;
			_profiles = profiles;
			_payComponents = payComponents;
			_costComponents = costComponents;
			_employments = employments;
			_assignments = assignments;
			_eventAggregator = eventAggregator;
			_unitOfWork = unitOfWork;
			_seam = new WorkforceProtectionSeam(protectedWrite, protectedRead, grant);
		}

		#region Profiles

		public async Task<List<EmployeeCompensationProfile>> GetProfilesForEmploymentAsync(string employmentId, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(employmentId)) return new List<EmployeeCompensationProfile>();
			var rows = (await _profiles.GetByEmploymentAsync(employmentId))?.Where(p => p.DepartmentId == departmentId && !p.IsDeleted).OrderByDescending(p => p.EffectiveOn).ToList() ?? new List<EmployeeCompensationProfile>();
			await LoadComponentsAsync(rows, departmentId, null);
			return rows;
		}

		public async Task<List<EmployeeCompensationProfile>> GetDefaultProfilesAsync(int departmentId)
		{
			var rows = (await _profiles.GetDefaultsForDepartmentAsync(departmentId))?.Where(p => !p.IsDeleted).OrderBy(p => p.Scope).ThenBy(p => p.PersonnelRoleId).ThenByDescending(p => p.EffectiveOn).ToList() ?? new List<EmployeeCompensationProfile>();
			await LoadComponentsAsync(rows, departmentId, null);
			return rows;
		}

		public async Task<EmployeeCompensationProfile> GetProfileAsync(string profileId, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(profileId)) return null;
			var row = await _profiles.GetByIdForDepartmentAsync(profileId, departmentId);
			if (row == null || row.IsDeleted) return null;
			await LoadComponentsAsync(new[] { row }, departmentId, null);
			return row;
		}

		/// <summary>Loads components and resolves protected values: a user read honours the grant, a workload read (purpose supplied) decrypts for the engine.</summary>
		private async Task<bool> LoadComponentsAsync(IReadOnlyList<EmployeeCompensationProfile> rows, int departmentId, string workloadPurpose)
		{
			if (rows.Count == 0) return true;
			var ids = rows.Select(r => r.EmployeeCompensationProfileId).ToList();
			var pay = (await _payComponents.GetByProfilesAsync(ids))?.Where(c => !c.IsDeleted).ToList() ?? new List<EmployeePayComponent>();
			var cost = (await _costComponents.GetByProfilesAsync(ids))?.Where(c => !c.IsDeleted).ToList() ?? new List<EmployeeCostComponent>();
			var ok = true;
			if (workloadPurpose == null)
			{
				await _seam.ResolveForReadAsync(rows, departmentId, WorkforceProtectedFields.Compensation);
				await _seam.ResolveForReadAsync(pay, departmentId, WorkforceProtectedFields.PayComponent);
				await _seam.ResolveForReadAsync(cost, departmentId, WorkforceProtectedFields.CostComponent);
			}
			else
			{
				ok &= await _seam.ResolveForWorkloadAsync(rows, departmentId, workloadPurpose, WorkforceProtectedFields.Compensation);
				ok &= await _seam.ResolveForWorkloadAsync(pay, departmentId, workloadPurpose, WorkforceProtectedFields.PayComponent);
				ok &= await _seam.ResolveForWorkloadAsync(cost, departmentId, workloadPurpose, WorkforceProtectedFields.CostComponent);
			}
			foreach (var row in rows)
			{
				row.PayComponents = pay.Where(c => c.EmployeeCompensationProfileId == row.EmployeeCompensationProfileId).OrderBy(c => c.Category).ThenBy(c => c.Name).ToList();
				row.CostComponents = cost.Where(c => c.EmployeeCompensationProfileId == row.EmployeeCompensationProfileId).OrderBy(c => c.Category).ThenBy(c => c.Name).ToList();
			}
			return ok;
		}

		public async Task<EmployeeCompensationProfile> SaveProfileAsync(EmployeeCompensationProfile profile, string userId, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
		{
			if (profile == null) throw new ArgumentNullException(nameof(profile));
			var audits = new List<AuditEvent>();
			var saved = await WriteProfileAsync(profile, userId, ipAddress, userAgent, audits, cancellationToken);
			Publish(audits);
			return await GetProfileAsync(saved.EmployeeCompensationProfileId, profile.DepartmentId);
		}

		public async Task<EmployeeCompensationProfile> SaveProfileForTransactionAsync(EmployeeCompensationProfile profile, string userId, string ipAddress, string userAgent, ICollection<AuditEvent> audits,
			CancellationToken cancellationToken = default)
		{
			if (profile == null) throw new ArgumentNullException(nameof(profile));
			if (audits == null) throw new ArgumentNullException(nameof(audits));
			var collected = new List<AuditEvent>();
			var saved = await WriteProfileAsync(profile, userId, ipAddress, userAgent, collected, cancellationToken);
			foreach (var audit in collected) audits.Add(audit);
			return saved;
		}

		public async Task<EmployeeCompensationProfile> SaveProfileWithComponentsAsync(EmployeeCompensationProfile profile, List<EmployeePayComponent> payComponents, List<EmployeeCostComponent> costComponents,
			string userId, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
		{
			if (profile == null) throw new ArgumentNullException(nameof(profile));
			// One transaction: a failed component write must not leave the profile (or a partial component set) behind.
			// The audit events are the same two the separate calls raise, published only once the writes have committed.
			var audits = new List<AuditEvent>();
			var saved = await TransactionAsync(async () =>
			{
				var row = await WriteProfileAsync(profile, userId, ipAddress, userAgent, audits, cancellationToken);
				return await WriteComponentsAsync(row.EmployeeCompensationProfileId, profile.DepartmentId, payComponents, costComponents, userId, ipAddress, userAgent, audits, cancellationToken);
			}, cancellationToken);
			Publish(audits);
			return await GetProfileAsync(saved.EmployeeCompensationProfileId, profile.DepartmentId);
		}

		private async Task<EmployeeCompensationProfile> WriteProfileAsync(EmployeeCompensationProfile profile, string userId, string ipAddress, string userAgent, List<AuditEvent> audits, CancellationToken cancellationToken)
		{
			if (!Enum.IsDefined(typeof(CompensationScopes), profile.Scope)) throw new InvalidOperationException("workforce_scope_invalid");
			if (!Enum.IsDefined(typeof(PayBases), profile.PayBasis)) throw new InvalidOperationException("workforce_pay_basis_invalid");
			if (profile.ExpiresOn.HasValue && profile.ExpiresOn < profile.EffectiveOn) throw new InvalidOperationException("workforce_dates_invalid");
			var scope = (CompensationScopes)profile.Scope;
			if (scope == CompensationScopes.Employee)
			{
				var employment = await _employments.GetByIdForDepartmentAsync(profile.WorkforceEmploymentId ?? string.Empty, profile.DepartmentId);
				if (employment == null || employment.IsDeleted) throw new InvalidOperationException("workforce_employment_not_found");
				profile.PersonnelRoleId = null; profile.UserId = null;
			}
			else if (scope == CompensationScopes.RoleDefault) { if (!profile.PersonnelRoleId.HasValue) throw new InvalidOperationException("workforce_role_required"); profile.WorkforceEmploymentId = null; profile.UserId = null; }
			else if (scope == CompensationScopes.Member)
			{
				// Workforce Pro pay setup's own rate for a member (the caller checks the member belongs to the department).
				if (string.IsNullOrWhiteSpace(profile.UserId)) throw new InvalidOperationException("workforce_member_required");
				profile.UserId = profile.UserId.Trim(); profile.WorkforceEmploymentId = null; profile.PersonnelRoleId = null;
			}
			else { profile.WorkforceEmploymentId = null; profile.PersonnelRoleId = null; profile.UserId = null; }
			var existing = string.IsNullOrWhiteSpace(profile.EmployeeCompensationProfileId) ? null : await _profiles.GetByIdForDepartmentAsync(profile.EmployeeCompensationProfileId, profile.DepartmentId);
			if (existing != null && existing.IsDeleted) throw new InvalidOperationException("workforce_not_found");
			// A profile's period never overlaps another of the same scope / subject.
			var siblings = scope == CompensationScopes.Employee
				? (await _profiles.GetByEmploymentAsync(profile.WorkforceEmploymentId))?.ToList() ?? new List<EmployeeCompensationProfile>()
				: scope == CompensationScopes.Member
				? (await _profiles.GetMemberProfilesAsync(profile.DepartmentId, profile.UserId))?.Where(p => string.Equals(p.UserId, profile.UserId, StringComparison.OrdinalIgnoreCase)).ToList() ?? new List<EmployeeCompensationProfile>()
				: (await _profiles.GetDefaultsForDepartmentAsync(profile.DepartmentId))?.Where(p => p.Scope == profile.Scope && p.PersonnelRoleId == profile.PersonnelRoleId).ToList() ?? new List<EmployeeCompensationProfile>();
			if (siblings.Any(s => !s.IsDeleted && s.EmployeeCompensationProfileId != profile.EmployeeCompensationProfileId && Overlaps(s, profile))) throw new InvalidOperationException("workforce_profile_overlap");
			var before = existing == null ? null : Snapshot(existing);
			var now = DateTime.UtcNow;
			var target = existing ?? new EmployeeCompensationProfile { DepartmentId = profile.DepartmentId, AddedOn = now, AddedByUserId = userId };
			var priorRates = existing == null ? null : (existing.BaseAmount, existing.RegularHourlyEquivalent, existing.RateMultipliersJson, existing.PayBasis).ToString();
			target.Scope = profile.Scope; target.WorkforceEmploymentId = profile.WorkforceEmploymentId; target.PersonnelRoleId = profile.PersonnelRoleId; target.UserId = profile.UserId;
			target.EffectiveOn = profile.EffectiveOn.Date; target.ExpiresOn = profile.ExpiresOn?.Date; target.Currency = string.IsNullOrWhiteSpace(profile.Currency) ? "USD" : profile.Currency.Trim().ToUpperInvariant();
			target.PayBasis = profile.PayBasis; target.StandardHoursPerDay = profile.StandardHoursPerDay; target.StandardHoursPerWeek = profile.StandardHoursPerWeek; target.StandardHoursPerYear = profile.StandardHoursPerYear;
			target.Source = Trim(profile.Source) ?? "manual"; target.ImportBatchId = Trim(profile.ImportBatchId); target.SourceChecksum = Trim(profile.SourceChecksum);
			foreach (var accessor in WorkforceProtectedFields.Compensation) Keep(existing, target, profile, accessor.Value);
			// Any change to the rates un-approves the profile; approval is an explicit step.
			if (priorRates != null && priorRates != (target.BaseAmount, target.RegularHourlyEquivalent, target.RateMultipliersJson, target.PayBasis).ToString()) { target.IsApproved = false; target.ApprovedByUserId = null; target.ApprovedOn = null; }
			if (existing != null) { target.RowVersion = existing.RowVersion + 1; target.EditedOn = now; target.EditedByUserId = userId; }
			var saved = await _seam.SaveAsync(_profiles, target, existing, profile.DepartmentId, WorkforceProtectedFields.Compensation, cancellationToken);
			audits.Add(BuildAudit(profile.DepartmentId, userId, AuditLogTypes.WorkforceCompensationChanged, ipAddress, userAgent, before, saved));
			return saved;
		}

		private static bool Overlaps(EmployeeCompensationProfile a, EmployeeCompensationProfile b) => a.EffectiveOn.Date <= (b.ExpiresOn ?? DateTime.MaxValue).Date && (a.ExpiresOn ?? DateTime.MaxValue).Date >= b.EffectiveOn.Date;

		public async Task<EmployeeCompensationProfile> SaveComponentsAsync(string profileId, int departmentId, List<EmployeePayComponent> payComponents, List<EmployeeCostComponent> costComponents, string userId, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
		{
			var audits = new List<AuditEvent>();
			var profile = await WriteComponentsAsync(profileId, departmentId, payComponents, costComponents, userId, ipAddress, userAgent, audits, cancellationToken);
			Publish(audits);
			return await GetProfileAsync(profile.EmployeeCompensationProfileId, departmentId);
		}

		private async Task<EmployeeCompensationProfile> WriteComponentsAsync(string profileId, int departmentId, List<EmployeePayComponent> payComponents, List<EmployeeCostComponent> costComponents, string userId, string ipAddress, string userAgent,
			List<AuditEvent> audits, CancellationToken cancellationToken)
		{
			var profile = await _profiles.GetByIdForDepartmentAsync(profileId ?? string.Empty, departmentId);
			if (profile == null || profile.IsDeleted) throw new InvalidOperationException("workforce_not_found");
			var now = DateTime.UtcNow;
			var existingPay = (await _payComponents.GetByProfileAsync(profile.EmployeeCompensationProfileId))?.Where(c => !c.IsDeleted).ToList() ?? new List<EmployeePayComponent>();
			var existingCost = (await _costComponents.GetByProfileAsync(profile.EmployeeCompensationProfileId))?.Where(c => !c.IsDeleted).ToList() ?? new List<EmployeeCostComponent>();
			var before = Snapshot(profile);
			foreach (var input in payComponents ?? new List<EmployeePayComponent>())
			{
				if (!Enum.IsDefined(typeof(PayComponentCategories), input.Category) || !Enum.IsDefined(typeof(PayComponentBases), input.Basis)) throw new InvalidOperationException("workforce_component_invalid");
				var existing = string.IsNullOrWhiteSpace(input.EmployeePayComponentId) ? null : existingPay.FirstOrDefault(c => c.EmployeePayComponentId == input.EmployeePayComponentId);
				var target = existing ?? new EmployeePayComponent { DepartmentId = departmentId, EmployeeCompensationProfileId = profile.EmployeeCompensationProfileId, AddedOn = now, AddedByUserId = userId };
				target.EffectiveOn = input.EffectiveOn?.Date; target.ExpiresOn = input.ExpiresOn?.Date; target.Category = input.Category; target.Name = Trim(input.Name); target.Basis = input.Basis;
				target.EligiblePayCodesCsv = Trim(input.EligiblePayCodesCsv); target.PaidForEachOvertimeHour = input.PaidForEachOvertimeHour; target.SourceAgreement = Trim(input.SourceAgreement);
				foreach (var accessor in WorkforceProtectedFields.PayComponent) Keep(existing, target, input, accessor.Value);
				if (existing != null) { target.RowVersion = existing.RowVersion + 1; target.EditedOn = now; target.EditedByUserId = userId; }
				await _seam.SaveAsync(_payComponents, target, existing, departmentId, WorkforceProtectedFields.PayComponent, cancellationToken);
			}
			foreach (var stale in existingPay.Where(c => (payComponents ?? new List<EmployeePayComponent>()).All(i => i.EmployeePayComponentId != c.EmployeePayComponentId)))
			{
				stale.IsDeleted = true; stale.EditedOn = now; stale.EditedByUserId = userId;
				await _payComponents.SaveOrUpdateAsync(stale, cancellationToken);
			}
			foreach (var input in costComponents ?? new List<EmployeeCostComponent>())
			{
				if (!Enum.IsDefined(typeof(CostComponentCategories), input.Category) || !Enum.IsDefined(typeof(CostComponentBases), input.Basis)) throw new InvalidOperationException("workforce_component_invalid");
				var existing = string.IsNullOrWhiteSpace(input.EmployeeCostComponentId) ? null : existingCost.FirstOrDefault(c => c.EmployeeCostComponentId == input.EmployeeCostComponentId);
				var target = existing ?? new EmployeeCostComponent { DepartmentId = departmentId, EmployeeCompensationProfileId = profile.EmployeeCompensationProfileId, AddedOn = now, AddedByUserId = userId };
				target.EffectiveOn = input.EffectiveOn?.Date; target.ExpiresOn = input.ExpiresOn?.Date; target.Category = input.Category; target.Name = Trim(input.Name); target.Basis = input.Basis;
				target.EligiblePayCodesCsv = Trim(input.EligiblePayCodesCsv); target.Source = Trim(input.Source);
				foreach (var accessor in WorkforceProtectedFields.CostComponent) Keep(existing, target, input, accessor.Value);
				if (existing != null) { target.RowVersion = existing.RowVersion + 1; target.EditedOn = now; target.EditedByUserId = userId; }
				await _seam.SaveAsync(_costComponents, target, existing, departmentId, WorkforceProtectedFields.CostComponent, cancellationToken);
			}
			foreach (var stale in existingCost.Where(c => (costComponents ?? new List<EmployeeCostComponent>()).All(i => i.EmployeeCostComponentId != c.EmployeeCostComponentId)))
			{
				stale.IsDeleted = true; stale.EditedOn = now; stale.EditedByUserId = userId;
				await _costComponents.SaveOrUpdateAsync(stale, cancellationToken);
			}
			profile.IsApproved = false; profile.ApprovedByUserId = null; profile.ApprovedOn = null; profile.RowVersion++; profile.EditedOn = now; profile.EditedByUserId = userId;
			await _profiles.SaveOrUpdateAsync(profile, cancellationToken);
			audits.Add(BuildAudit(departmentId, userId, AuditLogTypes.WorkforceCompensationChanged, ipAddress, userAgent, before, profile));
			return profile;
		}

		public async Task<EmployeeCompensationProfile> ApproveProfileAsync(string profileId, int departmentId, string userId, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
		{
			var profile = await _profiles.GetByIdForDepartmentAsync(profileId ?? string.Empty, departmentId);
			if (profile == null || profile.IsDeleted) throw new InvalidOperationException("workforce_not_found");
			if (profile.IsApproved) return await GetProfileAsync(profile.EmployeeCompensationProfileId, departmentId);
			// Separation of duties, the TimeReportApproval rule for pay: nobody approves their own compensation, nor the rates
			// they entered or last changed (the profile's last edit, components included, is its maker).
			if (await IsOwnCompensationAsync(profile, departmentId, userId)) throw new InvalidOperationException(SelfApprovalRefused);
			var before = Snapshot(profile);
			profile.IsApproved = true; profile.ApprovedByUserId = userId; profile.ApprovedOn = DateTime.UtcNow; profile.RowVersion++; profile.EditedOn = profile.ApprovedOn; profile.EditedByUserId = userId;
			await _profiles.SaveOrUpdateAsync(profile, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.WorkforceCompensationChanged, ipAddress, userAgent, before, profile);
			return await GetProfileAsync(profile.EmployeeCompensationProfileId, departmentId);
		}

		/// <summary>The approver made the pending change, or the profile is an employee profile for the approver's own employment.</summary>
		private async Task<bool> IsOwnCompensationAsync(EmployeeCompensationProfile profile, int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId)) return false;
			var maker = string.IsNullOrWhiteSpace(profile.EditedByUserId) ? profile.AddedByUserId : profile.EditedByUserId;
			if (string.Equals(maker, userId, StringComparison.OrdinalIgnoreCase)) return true;
			if (profile.Scope == (int)CompensationScopes.Member) return string.Equals(profile.UserId, userId, StringComparison.OrdinalIgnoreCase);
			if (profile.Scope != (int)CompensationScopes.Employee || string.IsNullOrWhiteSpace(profile.WorkforceEmploymentId)) return false;
			var employment = await _employments.GetByIdForDepartmentAsync(profile.WorkforceEmploymentId, departmentId);
			if (employment == null || string.IsNullOrWhiteSpace(employment.WorkforceWorkerId)) return false;
			// Fails closed: a profile whose worker cannot be checked is not approvable here.
			if (_workers == null) return true;
			var worker = await _workers.GetByIdForDepartmentAsync(employment.WorkforceWorkerId, departmentId);
			return worker != null && string.Equals(worker.UserId, userId, StringComparison.OrdinalIgnoreCase);
		}

		public async Task<bool> DeleteProfileAsync(string profileId, int departmentId, string userId, string ipAddress, string userAgent, CancellationToken cancellationToken = default)
		{
			var profile = await _profiles.GetByIdForDepartmentAsync(profileId ?? string.Empty, departmentId);
			if (profile == null || profile.IsDeleted) return false;
			var before = Snapshot(profile);
			profile.IsDeleted = true; profile.EditedOn = DateTime.UtcNow; profile.EditedByUserId = userId;
			await _profiles.SaveOrUpdateAsync(profile, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.WorkforceCompensationChanged, ipAddress, userAgent, before, profile);
			return true;
		}

		#endregion

		#region Costing

		public async Task<(EmployeeCompensationProfile Profile, bool IsFallback)> ResolveProfileAsync(string employmentId, int? personnelRoleId, int departmentId, DateTime asOf)
		{
			var candidates = new List<(EmployeeCompensationProfile Profile, bool IsFallback)>();
			if (!string.IsNullOrWhiteSpace(employmentId))
			{
				// The member's own rate from Workforce Pro pay setup comes first: a department with both add-ons enters a rate once.
				var member = await MemberProfileForEmploymentAsync(employmentId, departmentId, asOf);
				if (member != null) candidates.Add((member, false));
				else
				{
					// The employee profile is only the fallback: no query when the member's own rate already covers the date.
					var employee = (await _profiles.GetByEmploymentAsync(employmentId))?.Where(p => p.DepartmentId == departmentId && !p.IsDeleted && p.Scope == (int)CompensationScopes.Employee && p.Covers(asOf)).OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
					if (employee != null) candidates.Add((employee, false));
				}
				if (!personnelRoleId.HasValue)
				{
					var employment = await _employments.GetByIdForDepartmentAsync(employmentId, departmentId);
					personnelRoleId = employment?.PersonnelRoleId;
				}
			}
			if (candidates.Count == 0)
			{
				var defaults = (await _profiles.GetDefaultsForDepartmentAsync(departmentId))?.Where(p => !p.IsDeleted && p.Covers(asOf)).ToList() ?? new List<EmployeeCompensationProfile>();
				var role = personnelRoleId.HasValue ? defaults.Where(p => p.Scope == (int)CompensationScopes.RoleDefault && p.PersonnelRoleId == personnelRoleId).OrderByDescending(p => p.EffectiveOn).FirstOrDefault() : null;
				if (role != null) candidates.Add((role, true));
				else
				{
					var department = defaults.Where(p => p.Scope == (int)CompensationScopes.DepartmentDefault).OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
					if (department != null) candidates.Add((department, true));
				}
			}
			if (candidates.Count == 0) return (null, false);
			var chosen = candidates[0];
			var resolved = await LoadComponentsAsync(new[] { chosen.Profile }, departmentId, WorkforceProtectedFields.CostingWorkloadPurpose);
			if (!resolved || WorkforceProtectionSeam.IsUnavailable(chosen.Profile.BaseAmount) || WorkforceProtectionSeam.IsUnavailable(chosen.Profile.RegularHourlyEquivalent))
			{
				// The workload could not decrypt: the engine must not guess. Blank the rates so the calculator flags NoRate.
				chosen.Profile.BaseAmount = null; chosen.Profile.RegularHourlyEquivalent = null; chosen.Profile.RateMultipliersJson = null;
				foreach (var c in chosen.Profile.PayComponents) c.Amount = null;
				foreach (var c in chosen.Profile.CostComponents) { c.RateAmount = null; c.Cap = null; }
			}
			return chosen;
		}

		/// <summary>The member-scope profile covering <paramref name="asOf"/> for the employment's worker (null when the worker is not a member).</summary>
		private async Task<EmployeeCompensationProfile> MemberProfileForEmploymentAsync(string employmentId, int departmentId, DateTime asOf)
		{
			if (_workers == null) return null;
			var employment = await _employments.GetByIdForDepartmentAsync(employmentId, departmentId);
			if (employment == null || string.IsNullOrWhiteSpace(employment.WorkforceWorkerId)) return null;
			var worker = await _workers.GetByIdForDepartmentAsync(employment.WorkforceWorkerId, departmentId);
			if (worker == null || string.IsNullOrWhiteSpace(worker.UserId)) return null;
			return (await _profiles.GetMemberProfilesAsync(departmentId, worker.UserId))?
				.Where(p => !p.IsDeleted && p.DepartmentId == departmentId && string.Equals(p.UserId, worker.UserId, StringComparison.OrdinalIgnoreCase) && p.Covers(asOf))
				.OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
		}

		public async Task<List<EmployeeCompensationProfile>> GetMemberProfilesAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId)) return new List<EmployeeCompensationProfile>();
			var rows = (await _profiles.GetMemberProfilesAsync(departmentId, userId))?
				.Where(p => !p.IsDeleted && p.DepartmentId == departmentId && string.Equals(p.UserId, userId, StringComparison.OrdinalIgnoreCase))
				.OrderByDescending(p => p.EffectiveOn).ToList() ?? new List<EmployeeCompensationProfile>();
			await LoadComponentsAsync(rows, departmentId, null);
			return rows;
		}

		public Task<Dictionary<string, MemberCompensation>> ResolveMemberProfilesAsync(int departmentId, IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)> members, DateTime asOf) =>
			ResolveMembersAsync(departmentId, members, asOf, WorkforceProtectedFields.CostingWorkloadPurpose);

		public Task<Dictionary<string, MemberCompensation>> ResolveMemberProfilesForReadAsync(int departmentId, IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)> members, DateTime asOf) =>
			ResolveMembersAsync(departmentId, members, asOf, null);

		/// <summary>Picks each member's rate (own, else the highest role default, else the department default). <paramref name="workloadPurpose"/> decrypts for
		/// the engine and blanks what stays sealed; null resolves under the reader's grant and leaves withheld values for the caller to detect.</summary>
		private async Task<Dictionary<string, MemberCompensation>> ResolveMembersAsync(int departmentId, IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)> members, DateTime asOf, string workloadPurpose)
		{
			var result = new Dictionary<string, MemberCompensation>(StringComparer.OrdinalIgnoreCase);
			var list = (members ?? Enumerable.Empty<(string UserId, IReadOnlyCollection<int> RoleIds)>()).Where(m => !string.IsNullOrWhiteSpace(m.UserId))
				.GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
			if (list.Count == 0) return result;
			var own = (await _profiles.GetMemberProfilesAsync(departmentId))?.Where(p => !p.IsDeleted && p.DepartmentId == departmentId && p.Covers(asOf)).ToList() ?? new List<EmployeeCompensationProfile>();
			var defaults = (await _profiles.GetDefaultsForDepartmentAsync(departmentId))?.Where(p => !p.IsDeleted && p.DepartmentId == departmentId && p.Covers(asOf)).ToList() ?? new List<EmployeeCompensationProfile>();
			var department = defaults.Where(p => p.Scope == (int)CompensationScopes.DepartmentDefault).OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
			var picks = new Dictionary<string, (EmployeeCompensationProfile Member, List<EmployeeCompensationProfile> Roles)>(StringComparer.OrdinalIgnoreCase);
			foreach (var (userId, roleIds) in list)
			{
				var member = own.Where(p => string.Equals(p.UserId, userId, StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
				var role = member == null && roleIds?.Count > 0
					? defaults.Where(p => p.Scope == (int)CompensationScopes.RoleDefault && p.PersonnelRoleId.HasValue && roleIds.Contains(p.PersonnelRoleId.Value))
						.GroupBy(p => p.PersonnelRoleId).Select(g => g.OrderByDescending(p => p.EffectiveOn).First()).ToList()
					: new List<EmployeeCompensationProfile>();
				picks[userId] = (member, role);
			}
			// One decrypt for every profile that can be picked: the role candidates too, so the tie-break below compares resolved rates, not envelopes.
			var candidates = picks.Values.SelectMany(p => p.Member != null ? new[] { p.Member } : p.Roles.Count > 0 ? p.Roles.ToArray() : department != null ? new[] { department } : Array.Empty<EmployeeCompensationProfile>())
				.GroupBy(p => p.EmployeeCompensationProfileId).Select(g => g.First()).ToList();
			await LoadComponentsAsync(candidates, departmentId, workloadPurpose);
			var chosen = new Dictionary<string, (EmployeeCompensationProfile Profile, string Source)>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in picks)
			{
				if (pair.Value.Member != null) chosen[pair.Key] = (pair.Value.Member, MemberCompensation.SourceMember);
				else if (pair.Value.Roles.Count > 0)
				{
					// A role pick the rates cannot settle leaves the member without one (no profile): the member's own rate is the explicit choice.
					var role = HighestRoleRate(pair.Value.Roles);
					if (role != null) chosen[pair.Key] = (role, MemberCompensation.SourceRole);
				}
				else if (department != null) chosen[pair.Key] = (department, MemberCompensation.SourceDepartment);
			}
			if (workloadPurpose != null)
			{
				// The engine never guesses: an unresolvable rate is blanked and flagged NoRate. Judged per profile: one member's sealed rate never
				// blanks a rate another member's pick resolved.
				foreach (var profile in chosen.Values.Select(v => v.Profile).Distinct())
				{
					if (!Unresolved(profile)) continue;
					profile.BaseAmount = null; profile.RegularHourlyEquivalent = null; profile.RateMultipliersJson = null;
					foreach (var c in profile.PayComponents) c.Amount = null;
					foreach (var c in profile.CostComponents) { c.RateAmount = null; c.Cap = null; }
				}
			}
			foreach (var pair in chosen)
				result[pair.Key] = new MemberCompensation { Profile = pair.Value.Profile, Source = pair.Value.Source, IsFallback = pair.Value.Source != MemberCompensation.SourceMember };
			return result;
		}

		public async Task<LaborCostResult> CalculateLoadedCostAsync(int departmentId, LaborWorkQuantity work, int? personnelRoleId, DateTime asOf, string currency = "USD")
		{
			if (work == null) throw new ArgumentNullException(nameof(work));
			var (profile, isFallback) = await ResolveProfileAsync(work.WorkforceEmploymentId, personnelRoleId, departmentId, asOf);
			return FieldCostCalculator.CalculateLabor(new LaborCostInput { Work = work, Profile = profile, IsFallback = isFallback, AsOf = asOf, Currency = currency });
		}

		public async Task<List<(string ClassificationCode, int Count, decimal MeanRate, decimal MeanOvertimeAdder)>> GetClassificationRateAggregateAsync(int departmentId, DateTime asOf, string calOesAuthorityProfileCode)
		{
			var result = new List<(string, int, decimal, decimal)>();
			var employments = (await _employments.GetActiveInWindowAsync(departmentId, asOf, asOf))?.Where(e => !e.IsDeleted).ToList() ?? new List<WorkforceEmployment>();
			if (employments.Count == 0) return result;
			var assignments = (await _assignments.GetByEmploymentsAsync(employments.Select(e => e.WorkforceEmploymentId)))?.Where(a => !a.IsDeleted && a.Covers(asOf) && !string.IsNullOrWhiteSpace(a.CalOesMarsClassificationCode) && (string.IsNullOrWhiteSpace(calOesAuthorityProfileCode) || string.Equals(a.CalOesMarsAuthorityProfileCode, calOesAuthorityProfileCode, StringComparison.OrdinalIgnoreCase))).ToList() ?? new List<WorkforceJobAssignment>();
			if (assignments.Count == 0) return result;
			var profiles = (await _profiles.GetByEmploymentsAsync(assignments.Select(a => a.WorkforceEmploymentId).Distinct()))?.Where(p => !p.IsDeleted && p.IsApproved && p.Scope == (int)CompensationScopes.Employee && p.Covers(asOf)).ToList() ?? new List<EmployeeCompensationProfile>();
			var current = profiles.GroupBy(p => p.WorkforceEmploymentId).Select(g => g.OrderByDescending(p => p.EffectiveOn).First()).ToList();
			if (current.Count == 0) return result;
			var resolved = await LoadComponentsAsync(current, departmentId, WorkforceProtectedFields.CostingWorkloadPurpose);
			if (!resolved) return result;
			var samples = new List<(string Code, decimal Rate, decimal OvertimeAdder)>();
			foreach (var profile in current)
			{
				var rate = FieldCostCalculator.HourlyRate(profile);
				if (!rate.HasValue) continue;
				var classification = assignments.First(a => a.WorkforceEmploymentId == profile.WorkforceEmploymentId).CalOesMarsClassificationCode;
				var adder = profile.PayComponents.Where(c => c.PaidForEachOvertimeHour && c.Basis == (int)PayComponentBases.PerHour && c.Covers(asOf) && c.AmountValue.HasValue).Sum(c => c.AmountValue.Value);
				samples.Add((classification, rate.Value, adder));
			}
			foreach (var group in samples.GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
				result.Add((group.Key, group.Count(), FieldCostCalculator.Round(group.Average(s => s.Rate)), FieldCostCalculator.Round(group.Average(s => s.OvertimeAdder))));
			return result;
		}

		#endregion

		#region Helpers

		/// <summary>
		/// The role default a member without their own rate is costed at: the highest rate among the member's roles (a member in two roles is costed at
		/// the senior one). A role rate that stayed sealed could be the highest, so a withheld candidate is the pick (the costing engine blanks it and
		/// flags NoRate; a reader sees the rate withheld) rather than a readable rate that may not be the senior one. Rates in different currencies
		/// do not compare: null, no role pick (the member's own rate is the explicit choice).
		/// </summary>
		private static EmployeeCompensationProfile HighestRoleRate(IReadOnlyList<EmployeeCompensationProfile> roles)
		{
			if (roles == null || roles.Count == 0) return null;
			var withheld = roles.Where(RateWithheld).OrderBy(p => p.EmployeeCompensationProfileId, StringComparer.Ordinal).FirstOrDefault();
			if (withheld != null) return withheld;
			if (roles.Select(p => string.IsNullOrWhiteSpace(p.Currency) ? "USD" : p.Currency.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).Count() > 1) return null;
			return roles.OrderByDescending(p => FieldCostCalculator.HourlyRate(p) ?? 0m).First();
		}

		/// <summary>The profile's rate stayed sealed (an envelope, or REDACTED for a reader without the grant).</summary>
		private static bool RateWithheld(EmployeeCompensationProfile profile) =>
			WorkforceProtectionSeam.IsUnavailable(profile.BaseAmount) || WorkforceProtectionSeam.IsUnavailable(profile.RegularHourlyEquivalent);

		/// <summary>Any protected value of the profile or of its components stayed sealed after the read.</summary>
		private static bool Unresolved(EmployeeCompensationProfile profile) =>
			WorkforceProtectedFields.Compensation.Values.Any(a => WorkforceProtectionSeam.IsUnavailable(a.Get(profile)))
			|| (profile.PayComponents ?? new List<EmployeePayComponent>()).Any(c => WorkforceProtectedFields.PayComponent.Values.Any(a => WorkforceProtectionSeam.IsUnavailable(a.Get(c))))
			|| (profile.CostComponents ?? new List<EmployeeCostComponent>()).Any(c => WorkforceProtectedFields.CostComponent.Values.Any(a => WorkforceProtectionSeam.IsUnavailable(a.Get(c))));

		private static void Keep<T>(T existing, T target, T input, (Func<T, string> Get, Action<T, string> Set) accessor)
		{
			var value = accessor.Get(input);
			if (existing != null && value == ProtectedDataEnvelope.RedactionValue) { accessor.Set(target, accessor.Get(existing)); return; }
			accessor.Set(target, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
		}

		private static string Trim(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

		internal static string Snapshot(EmployeeCompensationProfile profile)
		{
			var clone = profile.CloneJson();
			clone.PayComponents = null; clone.CostComponents = null;
			foreach (var a in WorkforceProtectedFields.Compensation) a.Value.Set(clone, WorkforceService.Marker(a.Value.Get(clone)));
			return clone.CloneJsonToString();
		}

		private void Audit(int departmentId, string userId, AuditLogTypes type, string ipAddress, string userAgent, string before, EmployeeCompensationProfile after)
			=> _eventAggregator.SendMessage<AuditEvent>(BuildAudit(departmentId, userId, type, ipAddress, userAgent, before, after));

		private static AuditEvent BuildAudit(int departmentId, string userId, AuditLogTypes type, string ipAddress, string userAgent, string before, EmployeeCompensationProfile after)
		{
			var audit = DeploymentService.NewAuditEvent(departmentId, userId, type, ipAddress, userAgent);
			audit.Before = before;
			audit.After = after == null ? null : Snapshot(after);
			return audit;
		}

		private void Publish(IEnumerable<AuditEvent> audits)
		{
			foreach (var audit in audits) _eventAggregator.SendMessage<AuditEvent>(audit);
		}

		/// <summary>TimeTrackingService pattern: joins an ambient transaction when one is open, otherwise owns commit / discard.</summary>
		private async Task<T> TransactionAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
		{
			if (_unitOfWork == null || _unitOfWork.Transaction != null)
				return await action();
			try
			{
				await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
				var result = await action();
				_unitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				_unitOfWork.DiscardChanges();
				throw;
			}
		}

		#endregion
	}
}
