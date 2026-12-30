using Resgrid.Model.Services;
using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using System.Linq;
using System.Collections.Generic;
using Resgrid.Model.Providers;
using Resgrid.Workers.Framework.Workers.Security;

namespace Resgrid.Workers.Framework.Logic
{
	public class SecurityLogic
	{
		/// <summary>
		/// The matrix is a snapshot of units, groups, roles and memberships at build time; anything
		/// created afterwards is missing from it. It is rebuilt on every input change now, so this is
		/// only the backstop for a dropped queue message -- a day, not a month.
		/// </summary>
		private static TimeSpan MatrixCacheLength = TimeSpan.FromHours(24);
		private static string WhoCanViewUnitsCacheKey = "ViewUnitsSecurityMaxtix_{0}";
		private static string WhoCanViewUnitLocationsCacheKey = "ViewUnitLocationsSecurityMaxtix_{0}";
		private static string WhoCanViewPersonnelCacheKey = "ViewUsersSecurityMaxtix_{0}";
		private static string WhoCanViewPersonnelLocationsCacheKey = "ViewUserLocationsSecurityMaxtix_{0}";

		/// <summary>
		/// A rebuild that throws must not take the caller down with it. The all-departments sweep would
		/// abandon every department after the failing one, and the queue handler has no catch of its
		/// own -- a single department with unparsable permission data would stall the rest.
		/// </summary>
		public async Task<Tuple<bool, string>> Process(SecurityQueueItem item)
		{
			try
			{
				return await ProcessInternalAsync(item);
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);

				return new Tuple<bool, string>(false, ex.Message);
			}
		}

		private async Task<Tuple<bool, string>> ProcessInternalAsync(SecurityQueueItem item)
		{
			bool success = true;
			string result = String.Empty;

			// Own scope per rebuild. This logic is long-lived in the queue processor, and services cached from the
			// root scope would share the process-wide root unit of work with every other job.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			var _departmentMembersRepository = scope.Resolve<IDepartmentMembersRepository>();
			var _departmentsService = scope.Resolve<IDepartmentsService>();
			var _permissionsService = scope.Resolve<IPermissionsService>();
			var _unitsService = scope.Resolve<IUnitsService>();
			var _departmentGroupsService = scope.Resolve<IDepartmentGroupsService>();
			var _personnelRolesService = scope.Resolve<IPersonnelRolesService>();
			var _cacheProvider = scope.Resolve<ICacheProvider>();

			var department = await _departmentsService.GetDepartmentByIdAsync(item.DepartmentId);

			if (item.Type == SecurityCacheTypes.WhoCanViewUnits)
			{
				async Task<VisibilityPayloadUnits> getWhoCanViewUnits()
				{
					var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(item.DepartmentId, PermissionTypes.ViewGroupUnits);
					var unitsPayload = new VisibilityPayloadUnits() { GeneratedOn = DateTime.UtcNow };
					var units = await _unitsService.GetUnitsForDepartmentAsync(item.DepartmentId);

					if (permission == null || (permission.Action == (int)PermissionActions.Everyone && !permission.LockToGroup))
					{
						unitsPayload.EveryoneNoGroupLock = true;
					}
					else
					{
						unitsPayload.Units = new Dictionary<int, List<string>>();

						if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
						{ // Department Admins only
							foreach (var unit in units)
							{
								unitsPayload.Units.Add(unit.UnitId, department.AdminUsers);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !permission.LockToGroup)
						{ // Department and group Admins (not locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);
								users.AddRange((await _departmentGroupsService.GetAllGroupAdminsByDepartmentIdAsync(item.DepartmentId)).Select(x => x.UserId));

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && permission.LockToGroup)
						{ // Department admins plus admins of the owning group or any group above it (locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									users.AddRange((await _departmentGroupsService.GetAllAdminsForGroupAndAncestorsAsync(unit.StationGroupId.Value)).Select(x => x.UserId));
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !permission.LockToGroup)
						{ // Department admins selected roles (not locked to group)
							List<string> users = new List<string>();
							users.AddRange(department.AdminUsers);

							if (!String.IsNullOrWhiteSpace(permission.Data))
							{
								var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

								if (roleIds != null && roleIds.Any())
								{
									foreach (var roleId in roleIds)
									{
										var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

										if (rolePersons != null && rolePersons.Any())
											users.AddRange(rolePersons.Select(x => x.UserId));
									}
								}
							}

							foreach (var unit in units)
							{
								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && permission.LockToGroup)
						{
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAndAncestorsAsync(unit.StationGroupId.Value);

									if (usersInGroup != null && usersInGroup.Any())
									{
										if (!String.IsNullOrWhiteSpace(permission.Data))
										{
											var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

											if (roleIds != null && roleIds.Any())
											{
												foreach (var roleId in roleIds)
												{
													var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

													if (rolePersons != null && rolePersons.Any())
													{
														foreach (var rolePerson in rolePersons)
														{
															if (usersInGroup.Any(x => x.UserId == rolePerson.UserId))
																users.Add(rolePerson.UserId);
														}
													}
												}
											}
										}
									}
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.Everyone && permission.LockToGroup)
						{ // Everyone in the unit's station, or in a group above it, has access (locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									users.AddRange((await _departmentGroupsService.GetAllMembersForGroupAndAncestorsAsync(unit.StationGroupId.Value)).Select(x => x.UserId));
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
					}

					return unitsPayload;
				}

				if (Config.SystemBehaviorConfig.CacheEnabled)
				{
					await _cacheProvider.RemoveAsync(string.Format(WhoCanViewUnitsCacheKey, item.DepartmentId));
					await _cacheProvider.RetrieveAsync(string.Format(WhoCanViewUnitsCacheKey, item.DepartmentId), getWhoCanViewUnits, MatrixCacheLength);
				}
			}
			else if (item.Type == SecurityCacheTypes.WhoCanViewUnitLocations)
			{
				async Task<VisibilityPayloadUnits> getWhoCanViewUnitLocations()
				{
					var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(item.DepartmentId, PermissionTypes.CanSeeUnitLocations);
					var unitsPayload = new VisibilityPayloadUnits() { GeneratedOn = DateTime.UtcNow };
					var units = await _unitsService.GetUnitsForDepartmentAsync(item.DepartmentId);

					if (permission == null || (permission.Action == (int)PermissionActions.Everyone && !permission.LockToGroup))
					{
						unitsPayload.EveryoneNoGroupLock = true;
					}
					else
					{
						unitsPayload.Units = new Dictionary<int, List<string>>();

						if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
						{ // Department Admins only
							foreach (var unit in units)
							{
								unitsPayload.Units.Add(unit.UnitId, department.AdminUsers);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !permission.LockToGroup)
						{ // Department and group Admins (not locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);
								users.AddRange((await _departmentGroupsService.GetAllGroupAdminsByDepartmentIdAsync(item.DepartmentId)).Select(x => x.UserId));

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && permission.LockToGroup)
						{ // Department admins plus admins of the owning group or any group above it (locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									users.AddRange((await _departmentGroupsService.GetAllAdminsForGroupAndAncestorsAsync(unit.StationGroupId.Value)).Select(x => x.UserId));
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !permission.LockToGroup)
						{ // Department admins selected roles (not locked to group)
							List<string> users = new List<string>();
							users.AddRange(department.AdminUsers);

							if (!String.IsNullOrWhiteSpace(permission.Data))
							{
								var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

								if (roleIds != null && roleIds.Any())
								{
									foreach (var roleId in roleIds)
									{
										var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

										if (rolePersons != null && rolePersons.Any())
											users.AddRange(rolePersons.Select(x => x.UserId));
									}
								}
							}

							foreach (var unit in units)
							{
								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && permission.LockToGroup)
						{
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAndAncestorsAsync(unit.StationGroupId.Value);

									if (usersInGroup != null && usersInGroup.Any())
									{
										if (!String.IsNullOrWhiteSpace(permission.Data))
										{
											var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

											if (roleIds != null && roleIds.Any())
											{
												foreach (var roleId in roleIds)
												{
													var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

													if (rolePersons != null && rolePersons.Any())
													{
														foreach (var rolePerson in rolePersons)
														{
															if (usersInGroup.Any(x => x.UserId == rolePerson.UserId))
																users.Add(rolePerson.UserId);
														}
													}
												}
											}
										}
									}
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.Everyone && permission.LockToGroup)
						{ // Everyone in the unit's station, or in a group above it, has access (locked to group)
							foreach (var unit in units)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								if (unit.StationGroupId.HasValue)
								{
									users.AddRange((await _departmentGroupsService.GetAllMembersForGroupAndAncestorsAsync(unit.StationGroupId.Value)).Select(x => x.UserId));
								}

								unitsPayload.Units.Add(unit.UnitId, users);
							}
						}
					}

					return unitsPayload;
				}

				if (Config.SystemBehaviorConfig.CacheEnabled)
				{
					await _cacheProvider.RemoveAsync(string.Format(WhoCanViewUnitLocationsCacheKey, item.DepartmentId));
					await _cacheProvider.RetrieveAsync(string.Format(WhoCanViewUnitLocationsCacheKey, item.DepartmentId), getWhoCanViewUnitLocations, MatrixCacheLength);
				}
			}
			else if (item.Type == SecurityCacheTypes.WhoCanViewPersonnel)
			{
				async Task<VisibilityPayloadUsers> getWhoCanViewUsers()
				{
					var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(item.DepartmentId, PermissionTypes.ViewGroupUsers);
					var usersPayload = new VisibilityPayloadUsers() { GeneratedOn = DateTime.UtcNow };
					var allUsers = await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedAsync(item.DepartmentId);

					if (permission == null || (permission.Action == (int)PermissionActions.Everyone && !permission.LockToGroup))
					{
						usersPayload.EveryoneNoGroupLock = true;
					}
					else
					{
						usersPayload.Users = new Dictionary<string, List<string>>();

						if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
						{ // Department Admins only
							foreach (var user in allUsers)
							{
								usersPayload.Users.Add(user.UserId, department.AdminUsers);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !permission.LockToGroup)
						{ // Department and group Admins (not locked to group)
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);
								users.AddRange((await _departmentGroupsService.GetAllGroupAdminsByDepartmentIdAsync(item.DepartmentId)).Select(x => x.UserId));

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && permission.LockToGroup)
						{ // Department admins plus admins of the owning group or any group above it (locked to group)
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									users.AddRange((await _departmentGroupsService.GetAllAdminsForGroupAndAncestorsAsync(group.DepartmentGroupId)).Select(x => x.UserId));
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !permission.LockToGroup)
						{ // Department admins selected roles (not locked to group)
							List<string> users = new List<string>();
							users.AddRange(department.AdminUsers);

							if (!String.IsNullOrWhiteSpace(permission.Data))
							{
								var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

								if (roleIds != null && roleIds.Any())
								{
									foreach (var roleId in roleIds)
									{
										var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

										if (rolePersons != null && rolePersons.Any())
											users.AddRange(rolePersons.Select(x => x.UserId));
									}
								}
							}

							foreach (var user in allUsers)
							{
								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && permission.LockToGroup)
						{
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAsync(group.DepartmentGroupId);

									if (usersInGroup != null && usersInGroup.Any())
									{
										if (!String.IsNullOrWhiteSpace(permission.Data))
										{
											var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

											if (roleIds != null && roleIds.Any())
											{
												foreach (var roleId in roleIds)
												{
													var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

													if (rolePersons != null && rolePersons.Any())
													{
														foreach (var rolePerson in rolePersons)
														{
															if (usersInGroup.Any(x => x.UserId == rolePerson.UserId))
																users.Add(rolePerson.UserId);
														}
													}
												}
											}
										}
									}
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.Everyone && permission.LockToGroup)
						{ // Everyone in the same group have access to locked to group
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									users.AddRange((await _departmentGroupsService.GetAllMembersForGroupAsync(group.DepartmentGroupId)).Select(x => x.UserId));
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
					}

					return usersPayload;
				}

				if (Config.SystemBehaviorConfig.CacheEnabled)
				{
					await _cacheProvider.RemoveAsync(string.Format(WhoCanViewPersonnelCacheKey, item.DepartmentId));
					await _cacheProvider.RetrieveAsync(string.Format(WhoCanViewPersonnelCacheKey, item.DepartmentId), getWhoCanViewUsers, MatrixCacheLength);
				}
			}
			else if (item.Type == SecurityCacheTypes.WhoCanViewPersonnelLocations)
			{
				async Task<VisibilityPayloadUsers> getWhoCanViewUserLocations()
				{
					var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(item.DepartmentId, PermissionTypes.CanSeePersonnelLocations);
					var usersPayload = new VisibilityPayloadUsers() { GeneratedOn = DateTime.UtcNow };
					var allUsers = await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedAsync(item.DepartmentId);

					if (permission == null || (permission.Action == (int)PermissionActions.Everyone && !permission.LockToGroup))
					{
						usersPayload.EveryoneNoGroupLock = true;
					}
					else
					{
						usersPayload.Users = new Dictionary<string, List<string>>();

						if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
						{ // Department Admins only
							foreach (var user in allUsers)
							{
								usersPayload.Users.Add(user.UserId, department.AdminUsers);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !permission.LockToGroup)
						{ // Department and group Admins (not locked to group)
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);
								users.AddRange((await _departmentGroupsService.GetAllGroupAdminsByDepartmentIdAsync(item.DepartmentId)).Select(x => x.UserId));

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && permission.LockToGroup)
						{ // Department admins plus admins of the owning group or any group above it (locked to group)
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									users.AddRange((await _departmentGroupsService.GetAllAdminsForGroupAndAncestorsAsync(group.DepartmentGroupId)).Select(x => x.UserId));
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !permission.LockToGroup)
						{ // Department admins selected roles (not locked to group)
							List<string> users = new List<string>();
							users.AddRange(department.AdminUsers);

							if (!String.IsNullOrWhiteSpace(permission.Data))
							{
								var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

								if (roleIds != null && roleIds.Any())
								{
									foreach (var roleId in roleIds)
									{
										var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

										if (rolePersons != null && rolePersons.Any())
											users.AddRange(rolePersons.Select(x => x.UserId));
									}
								}
							}

							foreach (var user in allUsers)
							{
								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && permission.LockToGroup)
						{
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAsync(group.DepartmentGroupId);

									if (usersInGroup != null && usersInGroup.Any())
									{
										if (!String.IsNullOrWhiteSpace(permission.Data))
										{
											var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);

											if (roleIds != null && roleIds.Any())
											{
												foreach (var roleId in roleIds)
												{
													var rolePersons = await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

													if (rolePersons != null && rolePersons.Any())
													{
														foreach (var rolePerson in rolePersons)
														{
															if (usersInGroup.Any(x => x.UserId == rolePerson.UserId))
																users.Add(rolePerson.UserId);
														}
													}
												}
											}
										}
									}
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
						else if (permission.Action == (int)PermissionActions.Everyone && permission.LockToGroup)
						{ // Everyone in the same group have access to locked to group
							foreach (var user in allUsers)
							{
								List<string> users = new List<string>();
								users.AddRange(department.AdminUsers);

								var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, item.DepartmentId);

								if (group != null)
								{
									users.AddRange((await _departmentGroupsService.GetAllMembersForGroupAsync(group.DepartmentGroupId)).Select(x => x.UserId));
								}

								usersPayload.Users.Add(user.UserId, users);
							}
						}
					}

					return usersPayload;
				}

				if (Config.SystemBehaviorConfig.CacheEnabled)
				{
					await _cacheProvider.RemoveAsync(string.Format(WhoCanViewPersonnelLocationsCacheKey, item.DepartmentId));
					await _cacheProvider.RetrieveAsync(string.Format(WhoCanViewPersonnelLocationsCacheKey, item.DepartmentId), getWhoCanViewUserLocations, MatrixCacheLength);
				}
			}

			return new Tuple<bool, string>(success, result);
		}

		/// <summary>
		/// Every department is still attempted when one fails -- a single department with unusable
		/// permission data must not cost the rest of the system its rebuild. The result reports whether
		/// anything failed, so a caller can tell a clean sweep from a partial one; without that the
		/// sweep looks successful no matter how many matrices were left stale.
		/// </summary>
		/// <param name="progress">Optional: called after each department with (departments done, departments total).</param>
		/// <param name="cancellationToken">Stops the sweep between departments.</param>
		public async Task<Tuple<bool, string>> UpdatedCachedSecurityForAllDepartments(Func<int, int, Task> progress = null,
			CancellationToken cancellationToken = default)
		{
			List<Department> departments;
			using (var scope = Bootstrapper.GetKernel().BeginLifetimeScope())
				departments = await scope.Resolve<IDepartmentsService>().GetAllAsync();
			var failures = new List<string>();
			var done = 0;

			foreach (var department in departments)
			{
				cancellationToken.ThrowIfCancellationRequested();

				await RebuildDepartmentAsync(department.DepartmentId, failures);

				done++;
				if (progress != null)
					await progress(done, departments.Count);
			}

			return Summarize(failures);
		}

		/// <summary>The four matrices of one department, for an on-demand rebuild (BackOffice -> System Operations).</summary>
		public async Task<Tuple<bool, string>> UpdateCachedSecurityForDepartment(int departmentId)
		{
			var failures = new List<string>();

			await RebuildDepartmentAsync(departmentId, failures);

			return Summarize(failures);
		}

		private async Task RebuildDepartmentAsync(int departmentId, List<string> failures)
		{
			async Task rebuild(SecurityCacheTypes type)
			{
				var processed = await Process(new SecurityQueueItem() { DepartmentId = departmentId, Type = type });

				if (processed == null || !processed.Item1)
					failures.Add($"{departmentId}/{type}: {processed?.Item2}".Trim());
			}

			await rebuild(SecurityCacheTypes.WhoCanViewUnits);
			await rebuild(SecurityCacheTypes.WhoCanViewUnitLocations);
			await rebuild(SecurityCacheTypes.WhoCanViewPersonnel);
			await rebuild(SecurityCacheTypes.WhoCanViewPersonnelLocations);
		}

		private static Tuple<bool, string> Summarize(List<string> failures)
		{
			if (!failures.Any())
				return new Tuple<bool, string>(true, String.Empty);

			// Capped: a system-wide outage would otherwise build a result string per department.
			return new Tuple<bool, string>(false,
				$"{failures.Count} security matrix rebuild(s) failed: {String.Join("; ", failures.Take(10))}");
		}
	}
}
