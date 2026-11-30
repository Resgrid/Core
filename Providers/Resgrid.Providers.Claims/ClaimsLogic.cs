using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using Resgrid.Model;
using Resgrid.Model.Identity;

namespace Resgrid.Providers.Claims
{
	public static class ClaimsLogic
	{
		public static void AddSystemAdminClaims(ClaimsIdentity identity, string username, string userId, string fullName)
		{
			identity.AddClaim(new Claim(ClaimTypes.Name, username));
			identity.AddClaim(new Claim(ClaimTypes.PrimarySid, userId.ToString()));
			identity.AddClaim(new Claim(ClaimTypes.GivenName, fullName));
			identity.AddClaim(new Claim(ClaimTypes.Role, "Admins"));
			//Role = "Admins";
		}

		public static void AddAffiliteClaims(ClaimsIdentity identity, string username, string userId, string fullName)
		{
			identity.AddClaim(new Claim(ClaimTypes.Name, username));
			identity.AddClaim(new Claim(ClaimTypes.PrimarySid, userId.ToString()));
			identity.AddClaim(new Claim(ClaimTypes.GivenName, fullName));
			identity.AddClaim(new Claim(ClaimTypes.Role, "Affilites"));
			//Role = "Affilites";
		}

		public static void AddGeneralClaims(ClaimsIdentity identity, string username, string userId, string fullName, int departmentId, string departmentName, string emailAddress, DateTime createdOn)
		{
			identity.AddClaim(new Claim(ClaimTypes.Name, username));
			identity.AddClaim(new Claim(ClaimTypes.PrimarySid, userId.ToString()));
			identity.AddClaim(new Claim(ClaimTypes.GivenName, fullName));
			identity.AddClaim(new Claim(ClaimTypes.Actor, departmentName));
			identity.AddClaim(new Claim(ClaimTypes.PrimaryGroupSid, departmentId.ToString()));
			identity.AddClaim(new Claim(ClaimTypes.Email, emailAddress));
			identity.AddClaim(new Claim(ClaimTypes.OtherPhone, createdOn.ToString()));
			identity.AddClaim(new Claim(ClaimTypes.Role, "Users"));
			//Role = "Users";
		}

		public static void AddDepartmentClaim(ClaimsIdentity identity, int departmentId, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Memberships.Departments, departmentId.ToString()));
			identity.AddClaim(new Claim(ResgridClaimTypes.CreateDepartmentClaimTypeString(departmentId), ResgridClaimTypes.Actions.View));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateDepartmentClaimTypeString(departmentId), ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateDepartmentClaimTypeString(departmentId), ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateDepartmentClaimTypeString(departmentId), ResgridClaimTypes.Actions.Delete));

				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddGroupClaim(ClaimsIdentity identity, int groupId, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Memberships.Groups, groupId.ToString()));
			identity.AddClaim(new Claim(string.Format("{0}/{1}", ResgridClaimTypes.Resources.Group, groupId), ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateGroupClaimTypeString(groupId), ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateGroupClaimTypeString(groupId), ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.CreateGroupClaimTypeString(groupId), ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddCallClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateCall))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateCall);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddActionClaims(ClaimsIdentity identity)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.View));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Update));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Create));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Delete));
		}

		public static void AddLogClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateLog))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateLog);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
			}
		}

		public static void AddDeleteLogClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.DeleteLog))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.DeleteLog);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
						}
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
				}
			}
			else
			{
				// Default: everyone can delete logs
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddShiftClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateShift))
			{
				var permission = permissions.FirstOrDefault(x => x.PermissionType == (int)PermissionTypes.CreateShift);

				if (permission != null)
				{
					if (permission.Action == (int) PermissionActions.DepartmentAdminsOnly && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int) PermissionActions.DepartmentAdminsOnly && !isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int) PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int) PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int) PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int) PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
					{
						if (!String.IsNullOrWhiteSpace(permission.Data))
						{
							var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
							var role = from r in roles
								where roleIds.Contains(r.PersonnelRoleId)
								select r;

							if (role.Any())
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
							}
							else
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
							}
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
						}
					}
					else if (permission.Action == (int) PermissionActions.Everyone)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
					}
				}
				else if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
				}
				else
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));

				if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));
				}
			}
		}

		public static void AddStaffingClaims(ClaimsIdentity identity)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Staffing, ResgridClaimTypes.Actions.View));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Staffing, ResgridClaimTypes.Actions.Update));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Staffing, ResgridClaimTypes.Actions.Create));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Staffing, ResgridClaimTypes.Actions.Delete));
		}

		public static void AddPersonnelClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.View));

			var permission = permissions.FirstOrDefault(x => x.PermissionType == (int)PermissionTypes.AddPersonnel);

			if (permission != null)
			{
				if (permission.Action == (int) PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int) PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Delete));
				}
			}
			else if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddRoleClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddUnitClaims(ClaimsIdentity identity, bool isAdmin)
		{
			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Delete));
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.View));
			}
		}

		public static void AddUnitLogClaims(ClaimsIdentity identity)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.View));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Update));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Create));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Delete));
		}

		public static void AddMessageClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateMessage))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateMessage);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddProfileClaims(ClaimsIdentity identity)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Profile, ResgridClaimTypes.Actions.View));
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Profile, ResgridClaimTypes.Actions.Update));
		}

		public static void AddReportsClaims(ClaimsIdentity identity)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Reports, ResgridClaimTypes.Actions.View));
		}

		public static void AddGenericGroupClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddRoleClaims(ClaimsIdentity identity, IEnumerable<IdentityRole> roles)
		{
			foreach (var role in roles)
			{
				identity.AddClaim(new Claim(ClaimTypes.Role, role.Name));
			}
		}

		public static void AddDocumentsClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateDocument))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateDocument);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddNotesClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateNote))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateNote);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddScheduleClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateCalendarEntry))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.CreateCalendarEntry);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));
			}
		}

		/// <summary>
		/// Training claims from the three training permissions (T0 item 1b): Create Training (author: Training:Create),
		/// Assign Training (126, assign and report: Training:Update) and Delete Training (127, archive and delete:
		/// Training:Delete). Assign and Delete with no row of their own follow the Create Training row. Every member reads
		/// (Training:View). A claim admits the member to the pages; which trainings they act on is decided per training by
		/// IAuthorizationService.GetTrainingManagementScopeAsync (a group admin only their own group's, under Everyone a
		/// member only their own).
		/// </summary>
		public static void AddTrainingClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			var create = permissions?.FirstOrDefault(x => x != null && x.PermissionType == (int)PermissionTypes.CreateTraining);
			var assign = permissions?.FirstOrDefault(x => x != null && x.PermissionType == (int)PermissionTypes.AssignTraining) ?? create;
			var delete = permissions?.FirstOrDefault(x => x != null && x.PermissionType == (int)PermissionTypes.DeleteTraining) ?? create;

			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.View));

			if (HoldsTrainingRight(create, isAdmin, isGroupAdmin, roles))
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Create));

			if (HoldsTrainingRight(assign, isAdmin, isGroupAdmin, roles))
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Update));

			if (HoldsTrainingRight(delete, isAdmin, isGroupAdmin, roles))
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Delete));

			// Round 7B: Record Training Completions (135) has its own row; with none only department admins hold it (it never follows Create).
			var record = permissions?.FirstOrDefault(x => x != null && x.PermissionType == (int)PermissionTypes.RecordTrainingCompletions);
			if (isAdmin || (record?.Action != (int)PermissionActions.Everyone && HoldsTrainingRight(record, false, isGroupAdmin, roles)))
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.RecordCompletions));
		}

		/// <summary>Whether a member holds one training permission at all (no row: department admins only).</summary>
		public static bool HoldsTrainingRight(Permission permission, bool isAdmin, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (isAdmin)
				return true;

			if (permission == null)
				return false;

			switch ((PermissionActions)permission.Action)
			{
				case PermissionActions.DepartmentAndGroupAdmins:
					return isGroupAdmin;
				case PermissionActions.DepartmentAdminsAndSelectRoles:
					if (string.IsNullOrWhiteSpace(permission.Data) || roles == null)
						return false;
					var roleIds = permission.Data.Split(',').Select(x => int.TryParse(x.Trim(), out var id) ? id : 0).Where(id => id > 0).ToHashSet();
					return roles.Any(r => r != null && roleIds.Contains(r.PersonnelRoleId));
				case PermissionActions.Everyone:
					return true;
				default:
					return false;
			}
		}

		//public List<int> GroupMemberships
		//{
		//	get
		//	{
		//		int outValue = 0;
		//		return (from claim in FindAll(ResgridClaimTypes.Memberships.Groups)
		//						where int.TryParse(claim.Value, out outValue)
		//						select outValue).ToList();
		//	}
		//}

		//public List<int> DepartmentMemberships
		//{
		//	get
		//	{
		//		int outValue = 0;
		//		return (from claim in FindAll(ResgridClaimTypes.Memberships.Departments)
		//						where int.TryParse(claim.Value, out outValue)
		//						select outValue).ToList();
		//	}
		//}

		public static void AddPIIClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ViewPersonalInfo))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ViewPersonalInfo);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin && !String.IsNullOrWhiteSpace(permission.Data))
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
						}
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddInventoryClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.AdjustInventory))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.AdjustInventory);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
											 where roleIds.Contains(r.PersonnelRoleId)
											 select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
						}
					}
					else
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
				}

			}
			else
			{
				if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));
				}

				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
			}
		}

		public static void AddCommandClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddConnectClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Delete));
			}
		}

		/// <summary>Admins only (the pre-P1 behaviour): kept for callers without the department's permission rows.</summary>
		public static void AddProtocolClaims(ClaimsIdentity identity, bool isAdmin) => AddProtocolClaims(identity, isAdmin, null, false, null);

		/// <summary>
		/// Protocol claims from the P1 permissions (configurable by role or group like the others; department admins keep all):
		/// every member reads (Protocols:View; which protocols is the library's audience rule); Author Protocols (128) gives
		/// Protocols:Create and Protocols:Update; Approve Protocols (129) gives Protocols:Approve and Protocols:Delete (retire,
		/// delete); Manage Protocol Acknowledgments (130) gives Protocols:Assign (P2). No row: department admins only.
		/// </summary>
		public static void AddProtocolClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.View));

			var roleIds = (roles ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId).ToList();
			Permission Row(PermissionTypes type) => permissions?.FirstOrDefault(x => x != null && x.PermissionType == (int)type);

			if (PermissionRights.Holds(Row(PermissionTypes.AuthorProtocols), isAdmin, isGroupAdmin, roleIds))
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Create));
			}

			if (PermissionRights.Holds(Row(PermissionTypes.ApproveProtocols), isAdmin, isGroupAdmin, roleIds))
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Approve));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Delete));
			}

			if (PermissionRights.Holds(Row(PermissionTypes.ManageProtocolAcknowledgments), isAdmin, isGroupAdmin, roleIds))
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Assign));
		}

		public static void AddFormsClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddVoiceClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddCustomStateClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddContactsClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ContactView))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ContactView);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
								   where roleIds.Contains(r.PersonnelRoleId)
								   select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
						}
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
			}

			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ContactEdit))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ContactEdit);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
								   where roleIds.Contains(r.PersonnelRoleId)
								   select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
						}
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
				}

			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
			}

			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ContactDelete))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ContactDelete);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
								   where roleIds.Contains(r.PersonnelRoleId)
								   select r;

						if (role.Any())
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
						}
					}
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));
			}
		}

		public static void AddWorkflowClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.CreateWorkflow))
			{
				var permission = permissions.FirstOrDefault(x => x.PermissionType == (int)PermissionTypes.CreateWorkflow);

				if (permission != null)
				{
					if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
					{
						if (!String.IsNullOrWhiteSpace(permission.Data))
						{
							var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
							var role = from r in roles where roleIds.Contains(r.PersonnelRoleId) select r;
							if (role.Any())
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
							}
							else
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
							}
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
						}
					}
					else if (permission.Action == (int)PermissionActions.Everyone)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
					}
				}
				else if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
				}
				else
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
				if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));
				}
			}
		}

		public static void AddWorkflowCredentialClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ManageWorkflowCredentials))
			{
				var permission = permissions.FirstOrDefault(x => x.PermissionType == (int)PermissionTypes.ManageWorkflowCredentials);

				if (permission != null)
				{
					if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
					{
						if (!String.IsNullOrWhiteSpace(permission.Data))
						{
							var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
							var role = from r in roles where roleIds.Contains(r.PersonnelRoleId) select r;
							if (role.Any())
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
							}
							else
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
							}
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
						}
					}
					else if (permission.Action == (int)PermissionActions.Everyone)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
					}
				}
				else if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
				}
				else
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
				if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));
				}
			}
		}

		public static void AddWorkflowRunClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ViewWorkflowRuns))
			{
				var permission = permissions.FirstOrDefault(x => x.PermissionType == (int)PermissionTypes.ViewWorkflowRuns);

				if (permission != null)
				{
					if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && !isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && (isAdmin || isGroupAdmin))
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && !isAdmin && !isGroupAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && isAdmin)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
					}
					else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !isAdmin)
					{
						if (!String.IsNullOrWhiteSpace(permission.Data))
						{
							var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
							var role = from r in roles where roleIds.Contains(r.PersonnelRoleId) select r;
							if (role.Any())
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
							}
							else
							{
								identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
							}
						}
						else
						{
							identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
						}
					}
					else if (permission.Action == (int)PermissionActions.Everyone)
					{
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
						identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
					}
				}
				else if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
				}
				else
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
				}
			}
			else
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
				if (isAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));
				}
			}
		}

		/// <summary>
		/// Grants Udf resource claims based on the department's ViewUdfFields permission setting.
		/// Department admins always receive full access (View + Update + Create + Delete).
		/// Group admins receive View + Update when the permission is DepartmentAndGroupAdmins or Everyone.
		/// Regular users receive View + Update only when the permission is Everyone.
		/// Default (no permission record): Everyone — backwards compatible.
		/// </summary>
		public static void AddUdfClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			// Department admins always get full UDF management access.
			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Delete));
				return;
			}

			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ViewUdfFields))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ViewUdfFields);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
				{
					// Non-admins get no UDF claims — all fields are hidden.
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Update));
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Update));
				}
			}
			else
			{
				// Default: everyone can view and fill UDF fields.
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Update));
			}
		}

		/// <summary>
		/// Adds Route claims based on department role.
		/// Department admins always receive full access (View + Update + Create + Delete).
		/// DepartmentAdminsOnly: non-admins receive no claims.
		/// DepartmentAndGroupAdmins: group admins receive View + Update + Create; regular users receive no claims.
		/// Everyone: all users receive View + Update + Create.
		/// Default (no permission record): all users receive View; group admins additionally receive Update + Create.
		/// </summary>
		public static void AddRouteClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Delete));
				return;
			}

			if (permissions != null && permissions.Any(x => x.PermissionType == (int)PermissionTypes.ManageRoutes))
			{
				var permission = permissions.First(x => x.PermissionType == (int)PermissionTypes.ManageRoutes);

				if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly)
				{
					// Non-admins get no route claims.
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Create));
				}
				else if (permission.Action == (int)PermissionActions.Everyone)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Create));
				}
			}
			else
			{
				// Default: everyone can view routes, admins and group admins can manage.
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View));

				if (isGroupAdmin)
				{
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Update));
					identity.AddClaim(new Claim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Create));
				}
			}
		}

		/// <summary>
		/// Communication test management is restricted to department admins only.
		/// </summary>
		public static void AddCommunicationTestClaims(ClaimsIdentity identity, bool isAdmin)
		{
			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.View));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Delete));
			}
		}

		/// <summary>
		/// Weather alert viewing is available to all users. Management (create/update/delete) is admin-only.
		/// </summary>
		public static void AddWeatherAlertClaims(ClaimsIdentity identity, bool isAdmin)
		{
			identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.View));

			if (isAdmin)
			{
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Update));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Create));
				identity.AddClaim(new Claim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Delete));
			}
		}

		#region Records (RMS) - PermissionTypes 50-67, Identifier Allocation Registry section 4

		/// <summary>
		/// Derives every Records claim from the department's Permission rows. A missing row evaluates as
		/// the descriptor's documented no-row default (RecordPermissionCatalog), which equals today's Logs
		/// behavior for the parity types, so activation changes nobody's effective access by accident.
		/// Record_View is issued to every department member exactly as Log:View is today; ViewGroupRecords
		/// (61) issues no claim because cross-group visibility is evaluated per Record at the service layer.
		/// </summary>
		public static void AddRecordClaims(ClaimsIdentity identity, bool isAdmin, List<Permission> permissions, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			AddClaimOnce(identity, ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.View);

			foreach (var descriptor in RecordPermissionCatalog.All.Concat(ChecklistPermissionCatalog.All).Concat(WorkOrderPermissionCatalog.All).Concat(InvoicingPermissionCatalog.All).Concat(CertificationPermissionCatalog.All).Concat(DeploymentPermissionCatalog.All).Concat(WorkforcePermissionCatalog.All).Concat(Model.Onboarding.DepartmentImportPermissionCatalog.All).Concat(Model.IncidentLogistics.IncidentBackOfficePermissionCatalog.All).Concat(WorkforceProPermissionCatalog.All))
			{
				var grants = RecordClaimGrants(descriptor.Type);
				if (grants.Length == 0)
					continue;

				var permission = permissions?.FirstOrDefault(x => x.PermissionType == (int)descriptor.Type);
				var action = permission != null ? permission.Action : (int)descriptor.NoRowDefault;
				var roleIdCsv = permission != null ? permission.Data : null;

				if (!IsPermissionActionSatisfied(action, roleIdCsv, isAdmin, isGroupAdmin, roles))
					continue;

				foreach (var grant in grants)
					AddClaimOnce(identity, grant.Resource, grant.Action);
			}
		}

		/// <summary>
		/// The PermissionActions ladder as one function, including value 4
		/// (DepartmentAndGroupAdminsAndSelectRoles). Department administrators pass every value, an
		/// unrecognised future value denies (fail closed), and a malformed role CSV is treated as empty.
		/// </summary>
		public static bool IsPermissionActionSatisfied(int action, string roleIdCsv, bool isAdmin, bool isGroupAdmin, List<PersonnelRole> roles)
		{
			return RecordPermissionEvaluation.IsSatisfied(action, roleIdCsv, isAdmin, isGroupAdmin, roles);
		}

		public readonly struct RecordClaimGrant
		{
			public RecordClaimGrant(string resource, string action)
			{
				Resource = resource;
				Action = action;
			}

			public string Resource { get; }
			public string Action { get; }
		}

		private static readonly RecordClaimGrant[] NoGrants = new RecordClaimGrant[0];

		/// <summary>Claim(s) a satisfied PermissionTypes row issues. Registry section 4.1, "Grants" column.</summary>
		public static RecordClaimGrant[] RecordClaimGrants(PermissionTypes type)
		{
			switch (type)
			{
				case PermissionTypes.CreateRecord:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Create) };
				case PermissionTypes.DeleteRecord:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Void) };
				case PermissionTypes.ReviewRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Review) };
				case PermissionTypes.ApproveRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Approve) };
				case PermissionTypes.FinalizeRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Finalize) };
				case PermissionTypes.AmendRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Amend) };
				case PermissionTypes.SubmitRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Submit) };
				case PermissionTypes.ExportRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Export) };
				case PermissionTypes.ShareRecordsExternally:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Share) };
				case PermissionTypes.ViewRestrictedRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordRestricted, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ViewLegacyRecords:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordLegacy, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ViewGroupRecords:
					return NoGrants;
				case PermissionTypes.ManageWorkOrders:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.WorkOrder, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ViewAllWorkOrders:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.WorkOrder, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageInvoicing:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Delete),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.View)
					};
				case PermissionTypes.ViewInvoicing:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageCertifications:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Delete),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.View)
					};
				case PermissionTypes.ViewCertifications:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.View) };
				// Setup (types, role requirements, settings) does not read members' records: Certifications:View comes from 42/43 only.
				case PermissionTypes.ManageCertificationSetup:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Setup) };
				case PermissionTypes.ManageDeployments:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Deployments, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Deployments, ResgridClaimTypes.Actions.View)
					};
				case PermissionTypes.ApproveTimeReports:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.TimeReports, ResgridClaimTypes.Actions.Approve) };
				case PermissionTypes.ManageBids:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Delete),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.View)
					};
				case PermissionTypes.ManageContracts:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.ServiceContracts, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.ServiceContracts, ResgridClaimTypes.Actions.View)
					};
				case PermissionTypes.ManageMutualAidReimbursement:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Submit),
						new RecordClaimGrant(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Reconcile)
					};
				// Incident Back Office (registry §4C, plan §15.1): ledger, catalog, dashboard and board claims. Reading the desks needs
				// IncidentBackOffice:View; each Manage* permission adds its resource's write verbs. Record authorization stays RMS 50-67.
				case PermissionTypes.ViewIncidentBackOffice:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageIncidentActivation:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Approve)
					};
				case PermissionTypes.ManageIncidentPeriods:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentPositions:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentParticipants:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewParticipantSensitive:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentParticipantSensitive, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.CreateIncidentRequest:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Create)
					};
				case PermissionTypes.ApproveIncidentRequest:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Approve)
					};
				case PermissionTypes.OrderIncidentRequest:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Order)
					};
				case PermissionTypes.ReceiveIncidentRequest:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentFacilities:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentFacility, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentFacility, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentLodging:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentLodging, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentLodging, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewLodgingAssignmentDetail:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentLodgingDetail, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageIncidentFeeding:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentFeeding, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentFeeding, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentServices:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentService, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentService, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentGroundSupport:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentGroundSupport, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentGroundSupport, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageIncidentComms:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentComms, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentComms, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ManageVendorCatalog:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewVendorProtected:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.VendorProtected, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.EngageVendor:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Order)
					};
				case PermissionTypes.ManageIncidentProcurement:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.CommitIncidentPurchase:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Commit)
					};
				case PermissionTypes.AcceptVendorInvoice:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Approve)
					};
				case PermissionTypes.ManageIncidentBudget:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.AuthorizeIncidentFunding:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.Approve)
					};
				case PermissionTypes.EnterIncidentTime:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Create)
					};
				case PermissionTypes.CertifyIncidentTime:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Certify)
					};
				case PermissionTypes.ApproveIncidentTime:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Approve)
					};
				case PermissionTypes.ViewIncidentCost:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageIncidentCost:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.Export)
					};
				case PermissionTypes.ManageIncidentClaims:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentClaim, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentClaim, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewClaimProtected:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentClaimProtected, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.AssembleIncidentIap:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentIap, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.IncidentIap, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewCoordinationBoards:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageCoordinationBoards:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Create),
						new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ShareCoordinationBoards:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Share)
					};
				// Department Import (registry 72-73): department administrators only, never offered on the Security screen.
				case PermissionTypes.ManageDepartmentImport:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.DepartmentImport, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ManageRecordImports:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordImports, ResgridClaimTypes.Actions.Update) };
				// Workforce & Business Operations plan, Phase E (registry 74-78).
				case PermissionTypes.ViewInternalCosts:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.InternalCosts, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageWorkforceCompensation:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.Update),
						new RecordClaimGrant(ResgridClaimTypes.Resources.WorkforceCompensation, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.WorkforceCompensation, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ViewWorkforceCompensation:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.WorkforceCompensation, ResgridClaimTypes.Actions.View)
					};
				// The report wizard reads the workforce roster (workers, establishments, contractors); editing it is permission 75.
				case PermissionTypes.ManagePayDataReporting:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.Update)
					};
				case PermissionTypes.ExportPayDataReporting:
					return new[]
					{
						new RecordClaimGrant(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.View),
						new RecordClaimGrant(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.Export)
					};
				// Workforce Pro SM10 (139, shifts plan §12.4): a navigation-level claim only. DepartmentTasksService decides each action with
				// the permission row (its group lock included), the add-on gate and the actor's Workforce Pro seat.
				case PermissionTypes.ManageTasks:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.DepartmentTasks, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ManageChecklists:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Checklist, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ViewChecklistResults:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.ChecklistResults, ResgridClaimTypes.Actions.View) };
				case PermissionTypes.ManageRecordDefinitions:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordDefinition, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.PublishRecordDefinitions:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordDefinition, ResgridClaimTypes.Actions.Publish) };
				case PermissionTypes.ManageRecordReports:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordReport, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ManageRecordDisclosures:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordDisclosure, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ManageRecordLegalHold:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.RecordLegalHold, ResgridClaimTypes.Actions.Update) };
				case PermissionTypes.ReassignRecordDrafts:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Reassign) };
				case PermissionTypes.RecordsPreventionAdmin:
					return new[] { new RecordClaimGrant(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.PreventionAdmin) };
				default:
					return NoGrants;
			}
		}

		private static void AddClaimOnce(ClaimsIdentity identity, string type, string value)
		{
			if (!identity.HasClaim(type, value))
				identity.AddClaim(new Claim(type, value));
		}

		#endregion Records (RMS)
	}
}
