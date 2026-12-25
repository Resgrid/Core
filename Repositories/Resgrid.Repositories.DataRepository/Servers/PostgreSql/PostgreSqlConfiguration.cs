using Resgrid.Config;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.Calendar;
using Resgrid.Repositories.DataRepository.Queries.Calls;
using Resgrid.Repositories.DataRepository.Queries.DepartmentGroups;
using Resgrid.Repositories.DataRepository.Queries.Departments;
using Resgrid.Repositories.DataRepository.Queries.Logs;
using Resgrid.Repositories.DataRepository.Queries.Mapping;
using Resgrid.Repositories.DataRepository.Queries.Notes;
using Resgrid.Repositories.DataRepository.Queries.Plans;
using Resgrid.Repositories.DataRepository.Queries.Shifts;
using Resgrid.Repositories.DataRepository.Queries.Trainings;
using Resgrid.Repositories.DataRepository.Queries.Units;
using Resgrid.Repositories.DataRepository.Queries.UserProfiles;
using Resgrid.Repositories.DataRepository.Queries.UserStates;

namespace Resgrid.Repositories.DataRepository.Servers.SqlServer
{
	public class PostgreSqlConfiguration : SqlConfiguration
	{
		public PostgreSqlConfiguration()
		{
			ParameterNotation = "@";
			SchemaName = "public";
			TableColumnStartNotation = "\"";
			TableColumnEndNotation = "\"";
			//InsertGetReturnIdCommand =
			//	"; SELECT lastval();"; // For Postgresql INSERT INTO persons (lastname,firstname) VALUES ('Smith', 'John') RETURNING id; https://stackoverflow.com/questions/2944297/postgresql-function-for-last-inserted-id/2944481
			InsertGetReturnIdCommand = "";
			QueryPrefix = DataConfig.QueryPrefix;
			#region Common Queries

			InsertQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)%RETURNID%";
			DeleteQuery = "DELETE FROM %SCHEMA%.%TABLENAME% WHERE %IDCOLUMN% = %ID%";
			DeleteMultipleQuery =
				"DELETE FROM %SCHEMA%.%BASETABLENAME% WHERE %PARENTKEYNAME% = %PARENTID% AND %IDCOLUMN% NOT IN (%IDS%)";
			UpdateQuery = "UPDATE %SCHEMA%.%TABLENAME% %SETVALUES% WHERE %IDCOLUMN% = %ID%";
			SelectByIdQuery = "SELECT * FROM %SCHEMA%.%BASETABLENAME% WHERE %IDCOLUMN% = %ID%";
			SelectAllQuery = "SELECT * FROM %SCHEMA%.%TABLENAME%";
			SelectByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID%";
			SelectByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %ID%";

			#endregion Common Queries

			#region Action Logs

			ActionLogsTable = "ActionLogs";
			// Only each member's newest status: with auto-available off the window is a year of rows.
			SelectLastActionLogsForDepartmentQuery = @"
							SELECT al.*, u.*
							FROM (
								SELECT MAX(l.ActionLogId) AS LatestId
								FROM %SCHEMA%.%ACTIONLOGSTABLE% l
								INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.UserId = l.UserId AND dm.DepartmentId = l.DepartmentId
								WHERE l.DepartmentId = %DID% AND dm.IsDeleted = false AND
								(%DAA% = true OR l.Timestamp >= %TS%) AND
								dm.IsDisabled = false AND dm.IsHidden = false AND l.Timestamp >= %LTS%
								GROUP BY l.UserId
							) latest
							INNER JOIN %SCHEMA%.%ACTIONLOGSTABLE% al ON al.ActionLogId = latest.LatestId
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = al.UserId";
			SelectLastActionLogsForDepartmentIncHiddenQuery = @"
							SELECT al.*, u.*
							FROM (
								SELECT MAX(l.ActionLogId) AS LatestId
								FROM %SCHEMA%.%ACTIONLOGSTABLE% l
								INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.UserId = l.UserId AND dm.DepartmentId = l.DepartmentId
								WHERE l.DepartmentId = %DID% AND dm.IsDeleted = false AND
								(%DAA% = true OR l.Timestamp >= %TS%) AND
								l.Timestamp >= %LTS%
								GROUP BY l.UserId
							) latest
							INNER JOIN %SCHEMA%.%ACTIONLOGSTABLE% al ON al.ActionLogId = latest.LatestId
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = al.UserId";
			SelectActionLogsByUserIdQuery = @"
					SELECT %SCHEMA%.%ACTIONLOGSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%ACTIONLOGSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%ACTIONLOGSTABLE%.UserId
					WHERE UserId = %USERID%";
			SelectALogsByUserInDateRangQuery = @"
					SELECT %SCHEMA%.%ACTIONLOGSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%ACTIONLOGSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%ACTIONLOGSTABLE%.UserId
					WHERE UserId = %USERID% AND Timestamp >= %STARTDATE% AND Timestamp <= %ENDDATE%";
			SelectALogsByDateRangeQuery = @"
					SELECT %SCHEMA%.%ACTIONLOGSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%ACTIONLOGSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%ACTIONLOGSTABLE%.UserId
					WHERE DepartmentId = %DID% AND Timestamp >= %STARTDATE% AND Timestamp <= %ENDDATE%";
			SelectALogsByDidQuery = @"
					SELECT al.*, u.*
					FROM %SCHEMA%.%ACTIONLOGSTABLE% al
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = al.UserId
					WHERE al.DepartmentId = %DID%";
			SelectLastActionLogForUserQuery = @"
							SELECT al.*, u.*
							FROM %SCHEMA%.%ACTIONLOGSTABLE% al
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = al.UserId
							WHERE al.UserId = %USERID% AND (%DAA% = true OR al.Timestamp >= %TS%)
							ORDER BY ActionLogId DESC limit 1";
			SelectPreviousActionLogsByUserQuery = @"
							SELECT a1.*, u.*
							FROM %SCHEMA%.%ACTIONLOGSTABLE% a1
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = a1.UserId
							WHERE a1.UserId = %USERID% AND a1.ActionLogId < %ACTIONLOGID%
							ORDER BY a1.ActionLogId DESC LIMIT 1";
			SelectLastActionLogByUserIdQuery = @"
							SELECT a1.*, u.*
							FROM %SCHEMA%.%ACTIONLOGSTABLE% a1
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = a1.UserId
							WHERE a1.UserId = %USERID%
							ORDER BY a1.ActionLogId DESC limit 1";
			SelectActionLogsByCallIdQuery = @"
					SELECT al.*, u.*
					FROM %SCHEMA%.%ACTIONLOGSTABLE% al
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = al.UserId
					WHERE al.DestinationId = %CALLID%
						AND al.DepartmentId = %DID%
						AND (al.DestinationType IS NULL OR al.DestinationType = 2)";

			#endregion ActionLogs

			#region Department Members

			DepartmentMembersTable = "DepartmentMembers";
			DepartmentCallPruningTable = "DepartmentCallPruning";

			SelectMembersUnlimitedQuery = @"
					SELECT %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId
					WHERE DepartmentId = %ID% AND IsDeleted = false";

			SelectMembersUnlimitedInclDelQuery = @"
					SELECT %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId
					WHERE DepartmentId = %ID%";

			//SelectMembersWithinLimitsQuery = @"DECLARE @limit INT
			//				SET @limit = (SELECT TOP 1 (pl.LimitValue * p.Quantity) FROM Payments p
			//				INNER JOIN PlanLimits pl ON pl.PlanId = p.PlanId
			//				WHERE DepartmentId = %ID% AND pl.LimitType = true AND p.EffectiveOn <= GETUTCDATE() AND p.EndingOn >= GETUTCDATE()
			//				ORDER BY PaymentId DESC)


			//				SELECT TOP (@limit) %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as 'MembershipEmail', %SCHEMA%.%ASPNETUSERSTABLE%.*
			//				FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE%
			//				INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId
			//				WHERE DepartmentId = %ID% AND IsDeleted = false";

			SelectMembersWithinLimitsQuery = @"
							SELECT %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
							FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE%
							INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId
							WHERE DepartmentId = %ID% AND IsDeleted = false";


			SelectMembersByDidUserIdQuery = @"
					SELECT %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId
					WHERE UserId = %USERID% AND DepartmentId = %DID%";

			SelectMembersByUserIdQuery = @"
					SELECT dm.*, d.*
					FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm
					INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON d.DepartmentId = dm.DepartmentId
					WHERE dm.UserId = %USERID%";

			#endregion Department Members

			#region Department Settings

			DepartmentSettingsTable = "DepartmentSettings";
			SelectDepartmentSettingByDepartmentIdTypeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND SettingType = %SETTINGTYPE%";
			SelectDepartmentSettingByTypeUserIdQuery = @"SELECT ds.* FROM %SCHEMA%.%DEPARTMENTSETTINGSTABLE% ds
						INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON ds.DepartmentId = dm.DepartmentId
						WHERE dm.UserId = %USERID% AND ds.SettingType = %SETTINGTYPE%";
			SelectDepartmentSettingBySettingAndTypeQuery = @"SELECT ds.* FROM %SCHEMA%.%TABLENAME% ds
						WHERE ds.Setting = %SETTING%::citext AND ds.SettingType = %SETTINGTYPE%";
			SelectAllDepartmentManagerInfoQuery = @"SELECT d.DepartmentId, d.Name, up.FirstName, up.LastName, u.Email
						FROM %SCHEMA%.%DEPARTMENTSTABLE% d
						INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = d.ManagingUserId
						LEFT OUTER JOIN UserProfiles up ON up.UserId = d.ManagingUserId";
			SelectDepartmentManagerInfoByEmailQuery =
				@"SELECT d.DepartmentId, d.Name, up.FirstName, up.LastName, u.Email
						FROM %SCHEMA%.%DEPARTMENTSTABLE% d
						INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON u.Id = d.ManagingUserId
						LEFT OUTER JOIN %SCHEMA%.%USERPROFILESTABLE% up ON up.UserId = d.ManagingUserId
						WHERE u.Email = %EMAILADDRESS%::citext";

			#endregion Department Settings

			#region Invites

			InvitesTable = "Invites";
			SelectInviteByCodeQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Code = %CODE%";
			SelectInviteByEmailQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE EmailAddress = %EMAIL%::citext";

			#endregion Invites

			#region Queues

			QueueItemsTable = "QueueItems";
			SelectQueueItemByTypeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE QueueType = %TYPE% AND PickedUp IS NULL AND CompletedOn IS NULL";

			#endregion Queues

			#region Certifications

			CertificationsTable = "PersonnelCertifications";

			SelectCertsByUserQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";

			#endregion Certifications

			#region Permissions

			PermissionsTable = "Permissions";

			SelectPermissionByDepartmentTypeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND PermissionType = %TYPE%";

			// Column-scoped writes for the Permissions screen: the action dropdown and the roles picker each change only their own
			// column, so neither save can put back a stale value of the other.
			UpdatePermissionActionQuery =
				"UPDATE %SCHEMA%.%TABLENAME% SET Action = %ACTION%, LockToGroup = COALESCE(%LOCK%, LockToGroup), UpdatedBy = %USER%, UpdatedOn = %ON% WHERE DepartmentId = %DID% AND PermissionType = %TYPE%";
			UpdatePermissionDataQuery =
				"UPDATE %SCHEMA%.%TABLENAME% SET Data = %DATA%, LockToGroup = COALESCE(%LOCK%, LockToGroup), UpdatedBy = %USER%, UpdatedOn = %ON% WHERE DepartmentId = %DID% AND PermissionType = %TYPE%";

			#endregion Permissions

			#region Department Links

			DepartmentLinksTable = "DepartmentLinks";

			SelectAllLinksForDepartmentQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% OR LinkedDepartmentId = %DID%";
			SelectAllLinkForDepartmentIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% OR DepartmentLinkId = %ID%";

			#endregion Department Links

			#region Departments

			DepartmentsTable = "Departments";
			SelectDepartmentByLinkCodeQuery = @"
					SELECT %SCHEMA%.%DEPARTMENTSTABLE%.*, %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*
						FROM %SCHEMA%.%DEPARTMENTSTABLE%
						LEFT JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% ON %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.DepartmentId =  %SCHEMA%.%DEPARTMENTSTABLE%.DepartmentId
					WHERE LinkCode = %CODE%::citext";
			SelectDepartmentByIdQuery = @"
					SELECT d.*, dt.*
					FROM %SCHEMA%.%DEPARTMENTSTABLE% d
					LEFT JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dt ON dt.DepartmentId =  d.DepartmentId
					WHERE d.DepartmentId = %DID%";
			SelectCallPruningByDidQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID%";
			SelectDepartmentReportByDidQuery = @"SELECT
							d.DepartmentId,
							d.Name,
							d.CreatedOn,
							(SELECT COUNT (*) FROM DepartmentGroups dg WHERE dg.DepartmentId = d.DepartmentId) AS Groups,
							(SELECT COUNT (*) -1 FROM DepartmentMembers dm WHERE dm.DepartmentId = d.DepartmentId) AS Users,
							(SELECT COUNT (*) FROM Units u WHERE u.DepartmentId = d.DepartmentId AND u.IsDeleted = false) AS Units,
							(SELECT COUNT (*) FROM Calls c WHERE c.DepartmentId = d.DepartmentId) AS Calls,
							(SELECT COUNT (*) FROM PersonnelRoles pr WHERE pr.DepartmentId = d.DepartmentId) AS Roles,
							(SELECT COUNT (*) FROM DepartmentNotifications dn WHERE dn.DepartmentId = d.DepartmentId) AS Notifications,
							(SELECT COUNT (*) FROM UnitTypes ut WHERE ut.DepartmentId = d.DepartmentId) AS UnitTypes,
							(SELECT COUNT (*) FROM CallTypes ct WHERE ct.DepartmentId = d.DepartmentId) AS CallTypes,
							(SELECT COUNT (*) FROM DepartmentCertificationTypes dct WHERE dct.DepartmentId = d.DepartmentId) AS CertTypes,
								CASE
									WHEN d.TimeZone IS NOT NULL OR d.Use24HourTime IS NOT NULL OR d.AddressId IS NOT NULL
										THEN 1
									ELSE 0
										END AS Settings
						FROM Departments d
						WHERE d.DepartmentId = %DID%";
			SelectDepartmentByNameQuery = @"
					SELECT %SCHEMA%.%DEPARTMENTSTABLE%.*, %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.*
						FROM %SCHEMA%.%DEPARTMENTSTABLE%
						LEFT JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% ON %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.DepartmentId =  %SCHEMA%.%DEPARTMENTSTABLE%.DepartmentId
					WHERE Name = %NAME%::citext";
			// dm1 is the user's own membership and decides the department: active first, then default, then any they still hold
			// (as GetActiveSmsDepartmentForUserAsync). dm fills Department.Members.
			SelectDepartmentByUsernameQuery = @"SELECT d.*, dm.*
							FROM %SCHEMA%.%USERSTABLE% u
							INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm1 ON dm1.UserId = u.Id
							INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON d.DepartmentId = dm1.DepartmentId
							INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.DepartmentId = d.DepartmentId
							WHERE u.UserName = %USERNAME%::citext AND dm1.IsDeleted = false
							AND dm.IsDeleted = false AND (dm.IsActive = true OR dm.IsDefault = true)
							ORDER BY dm1.IsActive DESC, dm1.IsDefault DESC, dm1.DepartmentMemberId";
			SelectDepartmentByUserIdQuery = @"SELECT d.*, dm.*
							FROM %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm
							INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON d.DepartmentId = dm.DepartmentId
							WHERE dm.UserId = %USERID% AND dm.IsDeleted = false AND (dm.IsActive = true OR dm.IsDefault = true)
							ORDER BY dm.IsActive DESC, dm.IsDefault DESC, dm.DepartmentMemberId";
			SelectValidDepartmentByUsernameQuery =
				@"SELECT dm.UserId as UserId, dm.IsDisabled as IsDisabled, dm.IsDeleted as IsDeleted, d.DepartmentId as DepartmentId, d.Code as Code
							FROM %SCHEMA%.%USERSTABLE% u
							INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.UserId = u.Id
							INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON dm.DepartmentId = d.DepartmentId
							WHERE u.UserName = %USERNAME%::citext AND dm.IsActive = true";
			SelectDepartmentStatsByUserDidQuery = @"
					SELECT
					(SELECT COUNT(*) FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT OUTER JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON m.MessageId = mr.MessageId
					WHERE mr.UserId = %USERID% AND mr.IsDeleted = false AND mr.ReadOn IS NULL
					AND m.IsDeleted = false AND (m.ExpireOn IS NULL OR m.ExpireOn > %CURRENTDATE%)) AS UnreadMessageCount,

					(SELECT COUNT(*) FROM %SCHEMA%.%CALLTABLENAME% c WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.State = 0) AS OpenCallsCount";

			#endregion Departments

			#region Personnel Roles

			PersonnelRolesTable = "PersonnelRoles";
			PersonnelRoleUsersTable = "PersonnelRoleUsers";
			SelectRoleByDidAndNameQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND Name = %NAME%::citext";
			SelectRolesByDidAndUserQuery = @"
					SELECT * FROM %SCHEMA%.%PERSONNELROLESTABLE% pr
					INNER JOIN %SCHEMA%.%PERSONNELROLEUSERSTABLE% pru ON pr.PersonnelRoleId = pru.PersonnelRoleId
					WHERE pru.UserId = %USERID% AND pr.DepartmentId = %DID%";
			//SelectRoleUsersByRoleQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE PersonnelRoleId = %ROLEID%";
			SelectRoleUsersByRoleQuery = @"
					SELECT * FROM %SCHEMA%.%PERSONNELROLEUSERSTABLE% pru
					INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.UserId = pru.UserId AND dm.DepartmentId = pru.DepartmentId
					WHERE pru.PersonnelRoleId = %ROLEID% AND dm.IsDisabled = false AND dm.IsDeleted = false";

			SelectRoleUsersByUserQuery = @"
					SELECT * FROM %SCHEMA%.%PERSONNELROLEUSERSTABLE% pru
					INNER JOIN %SCHEMA%.%PERSONNELROLESTABLE% pr ON pru.PersonnelRoleId = pr.PersonnelRoleId
					WHERE pru.UserId = %USERID% AND pr.DepartmentId = %DID%";
			SelectRoleUsersByDidQuery = @"
					SELECT * FROM %SCHEMA%.%PERSONNELROLEUSERSTABLE% pru
					INNER JOIN %SCHEMA%.%PERSONNELROLESTABLE% pr ON pru.PersonnelRoleId = pr.PersonnelRoleId
					WHERE pr.DepartmentId = %DID%";
			SelectRolesByDidQuery = @"
					SELECT pr.*, pru.*
					FROM %SCHEMA%.%ROLESTABLE% pr
					LEFT JOIN %SCHEMA%.%ROLEUSERSTABLE% pru ON pr.PersonnelRoleId = pru.PersonnelRoleId
					WHERE pr.DepartmentId = %DID%";
			SelectRolesByRoleIdQuery = @"
					SELECT pr.*, pru.*
					FROM %SCHEMA%.%ROLESTABLE% pr
					LEFT JOIN %SCHEMA%.%ROLEUSERSTABLE% pru ON pr.PersonnelRoleId = pru.PersonnelRoleId
					WHERE pr.PersonnelRoleId = %ROLEID%";

			#endregion Personnel Roles

			#region Inventory

			InventoryTable = "Inventories";
			InventoryTypesTable = "InventoryTypes";
			SelectInventoryByTypeIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE TypeId = %TYPEID%";
			SelectInventoryByDIdQuery = @"
					SELECT i.*, it.*
					FROM %SCHEMA%.%INVENTORYTABLE% i
					INNER JOIN %SCHEMA%.%INVENTORYTYPESTABE% it ON it.InventoryTypeId = i.TypeId
					WHERE i.DepartmentId = %DID%";
			SelectInventoryByInventoryIdQuery = @"
					SELECT i.*, it.*
					FROM %SCHEMA%.%INVENTORYTABLE% i
					INNER JOIN %SCHEMA%.%INVENTORYTYPESTABE% it ON it.InventoryTypeId = i.TypeId
					WHERE i.InventoryId = %INVENTORYID%";
			DeleteInventoryByGroupIdQuery = @"
					DELETE FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND GroupId = %ID%";
			#endregion Inventory

			#region Messages

			MessagesTable = "Messages";
			MessageRecipientsTable = "MessageRecipients";
			SelectInboxMessagesByUserQuery = @"
					SELECT m.*, mr.*
					FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON mr.MessageId = m.MessageId
					WHERE mr.UserId = %USERID% AND mr.IsDeleted = false";
			SelectUnreadMessageCountQuery = @"
					SELECT COUNT(*) FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT OUTER JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON m.MessageId = mr.MessageId
					WHERE mr.UserId = %USERID% AND mr.IsDeleted = false AND mr.ReadOn IS NULL
						AND m.IsDeleted = false AND (m.ExpireOn IS NULL OR m.ExpireOn > %CURRENTDATE%)";
			SelectMessageRecpByMessageUsQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE MessageId = %MESSAGEID% AND UserId = %USERID%";
			SelectMessagesByUserQuery = @"
					SELECT %SCHEMA%.%MESSAGESTABLE%.*, %SCHEMA%.%MESSAGERECIPIENTSTABLE%.*
					FROM %SCHEMA%.%MESSAGESTABLE%
					LEFT JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% ON %SCHEMA%.%MESSAGERECIPIENTSTABLE%.MessageId =  %SCHEMA%.%MESSAGESTABLE%.MessageId
					WHERE ReceivingUserId = %USERID% OR SendingUserId = %USERID%";
			SelectMessageRecpsByUserQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";
			SelectMessageByIdQuery = @"
					SELECT m.*, mr.*
					FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON mr.MessageId =  m.MessageId
					WHERE m.MessageId = %MESSAGEID%";
			SelectSentMessagesByUserQuery = @"
					SELECT m.*, mr.*
					FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON mr.MessageId =  m.MessageId
					WHERE m.SendingUserId = %USERID% AND m.IsDeleted = false";
			SelectMessagesByDIdQuery = @"
					SELECT m.*, mr.*
					FROM %SCHEMA%.%MESSAGESTABLE% m
					LEFT JOIN %SCHEMA%.%MESSAGERECIPIENTSTABLE% mr ON mr.MessageId =  m.MessageId
					WHERE m.DepartmentId = %DID% AND m.IsDeleted = false";
			UpdateRecievedMessagesAsDeletedQuery = @"
					UPDATE %SCHEMA%.%TABLENAME%
					SET IsDeleted = true
					WHERE MessageId IN (%MESSAGEIDS%) AND UserId = %USERID%";
			UpdateRecievedMessagesAsReadQuery = @"
					UPDATE %SCHEMA%.%TABLENAME%
					SET ReadOn = %READON%
					WHERE MessageId IN (%MESSAGEIDS%) AND UserId = %USERID%";

			#endregion Messages

			#region Identity

			InsertRoleQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)";
			DeleteRoleQuery = "DELETE FROM %SCHEMA%.%TABLENAME% WHERE Id = %ID%";
			UpdateRoleQuery = "UPDATE %SCHEMA%.%TABLENAME% %SETVALUES% WHERE Id = %ID%";
			SelectRoleByNameQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Name = %NAME%::citext";
			SelectRoleByIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Id = %ID%";
			InsertUserQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%) RETURNING id;";
			DeleteUserQuery = "DELETE FROM %SCHEMA%.%TABLENAME% WHERE Id = %ID%";
			UpdateUserQuery = "UPDATE %SCHEMA%.%TABLENAME% %SETVALUES% WHERE Id = %ID%";
			SelectUserByUserNameQuery =
				"SELECT %SCHEMA%.%USERTABLE%.*, %SCHEMA%.%USERROLETABLE%.* FROM %SCHEMA%.%USERTABLE% LEFT JOIN %SCHEMA%.%USERROLETABLE% ON %SCHEMA%.%USERROLETABLE%.UserId =  %SCHEMA%.%USERTABLE%.Id WHERE UserName = %USERNAME%::citext";
			SelectUserByEmailQuery =
				"SELECT %SCHEMA%.%USERTABLE%.*, %SCHEMA%.%USERROLETABLE%.* FROM %SCHEMA%.%USERTABLE% LEFT JOIN %SCHEMA%.%USERROLETABLE% ON %SCHEMA%.%USERROLETABLE%.UserId =  %SCHEMA%.%USERTABLE%.Id WHERE Email = %EMAIL%::citext";
			SelectUserByIdQuery =
				"SELECT %SCHEMA%.%USERTABLE%.*, %SCHEMA%.%USERROLETABLE%.* FROM %SCHEMA%.%USERTABLE% LEFT JOIN %SCHEMA%.%USERROLETABLE% ON %SCHEMA%.%USERROLETABLE%.UserId =  %SCHEMA%.%USERTABLE%.Id WHERE %SCHEMA%.%USERTABLE%.Id = %ID%";
			InsertUserClaimQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)";
			InsertUserLoginQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)";
			InsertUserRoleQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)";
			GetUserLoginByLoginProviderAndProviderKeyQuery =
				"SELECT %USERFILTER%, %SCHEMA%.%USERROLETABLE%.* FROM %SCHEMA%.%USERTABLE% LEFT JOIN %SCHEMA%.%USERROLETABLE% ON %SCHEMA%.%USERROLETABLE%.UserId = %SCHEMA%.%USERTABLE%.Id INNER JOIN %SCHEMA%.%USERLOGINTABLE% ON %SCHEMA%.%USERTABLE%.Id = %SCHEMA%.%USERLOGINTABLE%.UserId WHERE LoginProvider = @LoginProvider AND ProviderKey = @ProviderKey limit 1";
			GetClaimsByUserIdQuery = "SELECT ClaimType, ClaimValue FROM %SCHEMA%.%TABLENAME% WHERE UserId = %ID%";
			GetRolesByUserIdQuery =
				"SELECT Name FROM %SCHEMA%.%ROLETABLE%, %SCHEMA%.%USERROLETABLE% WHERE UserId = %ID% AND %SCHEMA%.%ROLETABLE%.Id = %SCHEMA%.%USERROLETABLE%.RoleId";
			GetUserLoginInfoByIdQuery =
				"SELECT LoginProvider, LoginProvider AS Name, ProviderKey FROM %SCHEMA%.%TABLENAME% WHERE UserId = %ID%";
			GetUsersByClaimQuery =
				"SELECT %USERFILTER% FROM %SCHEMA%.%USERTABLE%, %SCHEMA%.%USERCLAIMTABLE% WHERE ClaimValue = %CLAIMVALUE% AND ClaimType = %CLAIMTYPE%";
			GetUsersInRoleQuery =
				"SELECT %USERFILTER% FROM %SCHEMA%.%USERTABLE%, %SCHEMA%.%USERROLETABLE%, %SCHEMA%.%ROLETABLE% WHERE %SCHEMA%.%ROLETABLE%.Name = %ROLENAME%::citext AND %SCHEMA%.%USERROLETABLE%.RoleId = %SCHEMA%.%ROLETABLE%.Id AND %SCHEMA%.%USERROLETABLE%.UserId = %SCHEMA%.%USERTABLE%.Id";
			IsInRoleQuery =
				"SELECT 1 FROM %SCHEMA%.%USERTABLE%, %SCHEMA%.%USERROLETABLE%, %SCHEMA%.%ROLETABLE% WHERE %SCHEMA%.%ROLETABLE%.Name = %ROLENAME%::citext AND %SCHEMA%.%USERTABLE%.Id = %USERID% AND %SCHEMA%.%USERROLETABLE%.RoleId = %SCHEMA%.%ROLETABLE%.Id AND %SCHEMA%.%USERROLETABLE%.UserId = %SCHEMA%.%USERTABLE%.Id";
			RemoveClaimsQuery =
				"DELETE FROM %SCHEMA%.%TABLENAME% WHERE UserId = %ID% AND ClaimType = %CLAIMTYPE% AND ClaimValue = %CLAIMVALUE%";
			RemoveUserFromRoleQuery =
				"DELETE FROM %SCHEMA%.%USERROLETABLE% WHERE UserId = %USERID% AND RoleId = (SELECT Id FROM %SCHEMA%.%ROLETABLE% WHERE Name = %ROLENAME%::citext)";
			RemoveLoginForUserQuery =
				"DELETE FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID% AND LoginProvider = %LOGINPROVIDER% AND ProviderKey = %PROVIDERKEY%";
			UpdateClaimForUserQuery =
				"UPDATE %SCHEMA%.%TABLENAME% SET ClaimType = %NEWCLAIMTYPE%, ClaimValue = %NEWCLAIMVALUE% WHERE UserId = %USERID% AND ClaimType = %CLAIMTYPE% AND ClaimValue = %CLAIMVALUE%";
			SelectClaimByRoleQuery =
				"SELECT %SCHEMA%.%ROLECLAIMTABLE%.* FROM %SCHEMA%.%ROLETABLE%, %SCHEMA%.%ROLECLAIMTABLE% WHERE RoleId = %ROLEID% AND %SCHEMA%.%ROLECLAIMTABLE%.RoleId = %SCHEMA%.%ROLETABLE%.Id";
			InsertRoleClaimQuery = "INSERT INTO %SCHEMA%.%TABLENAME% %COLUMNS% VALUES(%VALUES%)";
			DeleteRoleClaimQuery =
				"DELETE FROM %SCHEMA%.%TABLENAME% WHERE RoleId = %ROLEID% AND ClaimType = %CLAIMTYPE% AND ClaimValue = %CLAIMVALUE%";
			RoleTable = "AspNetRoles";
			UserTable = "AspNetUsers";
			UserClaimTable = "AspNetUserClaims";
			UserRoleTable = "AspNetUserRoles";
			UserLoginTable = "AspNetUserLogins";
			RoleClaimTable = "AspNetRoleClaims";

			#endregion Identity

			#region Resource Orders

			ResourceOrdersTable = "ResourceOrders";
			ResourceOrderFillsTable = "ResourceOrderFills";
			ResourceOrderItemsTable = "ResourceOrderItems";
			ResourceOrderSettingsTable = "ResourceOrderSettings";
			ResourceOrderFillUnitsTable = "ResourceOrderFillUnits";
			SelectAllOpenOrdersQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CloseDate IS NULL";
			UpdateOrderFillStatusQuery = "UPDATE %SCHEMA%.%TABLENAME% %SETVALUES% WHERE ResourceOrderFillId = %ID%";
			SelectAllOpenNonDVisibleOrdersQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CloseDate IS NULL AND Visibility = 0 AND DepartmentId != %DID% AND NeededBy > %DATE%";
			SelectAllItemsByOrderIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ResourceOrderId = %ID%";
			SelectItemsByResourceOrderIdQuery = @"
					SELECT roi.*, rof.*
					FROM %SCHEMA%.%RESOURCEORDERITEMSTABLE% roi
					LEFT JOIN %SCHEMA%.%RESOURCEORDERFILLSTABLE% rof ON roi.ResourceOrderItemId = rof.ResourceOrderItemId
					WHERE roi.ResourceOrderId = %RESOURCEORDERID%";
			SelectOrderFillUnitsByFillIdQuery = @"
					SELECT rofu.*, u.*
					FROM %SCHEMA%.%RESOURCEORDERFILLUNIT% rofu
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = rofu.UnitId
					WHERE rofu.ResourceOrderFillId = %FILLID%";
			#endregion Resource Orders

			#region Distribution Lists

			DistributionListsTable = "DistributionLists";
			DistributionListMembersTable = "DistributionListMembers";
			SelectDListByEmailQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE EmailAddress = %EMAIL%::citext";
			SelectAllEnabledDListsQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE IsDisabled = false";
			SelectDListMembersByListIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DistributionListId = %LISTID%";
			SelectDListMembersByUserQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";
			SelectDListByIdQuery = @"
					SELECT dl.*, dlm.*
					FROM %SCHEMA%.%DISTRIBUTIONLISTSTABLE% dl
					LEFT JOIN %SCHEMA%.%DISTRIBUTIONLISTMEMBERSTABLE% dlm ON dlm.DistributionListId = dl.DistributionListId
					WHERE dl.DistributionListId = %LISTID%";
			SelectDListsByDIdQuery = @"
					SELECT dl.*, dlm.*
					FROM %SCHEMA%.%DISTRIBUTIONLISTSTABLE% dl
					LEFT JOIN %SCHEMA%.%DISTRIBUTIONLISTMEMBERSTABLE% dlm ON dlm.DistributionListId = dl.DistributionListId
					WHERE dl.DepartmentId = %DID%";

			#endregion Distribution Lists

			#region Custom States

			CustomStatesTable = "CustomStates";
			CustomStateDetailsTable = "CustomStateDetails";
			SelectStatesByDidUserQuery = @"
					SELECT %SCHEMA%.%CUSTOMSTATESTABLE%.*, %SCHEMA%.%CUSTOMSTATEDETAILSTABLE%.*
					FROM %SCHEMA%.%CUSTOMSTATESTABLE%
					LEFT JOIN %SCHEMA%.%CUSTOMSTATEDETAILSTABLE% ON %SCHEMA%.%CUSTOMSTATEDETAILSTABLE%.CustomStateId = %SCHEMA%.%CUSTOMSTATESTABLE%.CustomStateId
					WHERE DepartmentId = %DID%";
			SelectStatesByIdQuery = @"
					SELECT cs.*, csd.*
					FROM %SCHEMA%.%CUSTOMSTATESTABLE% cs
					LEFT JOIN %SCHEMA%.%MCUSTOMSTATEDETAILSTABLE% csd ON csd.CustomStateId = cs.CustomStateId
					WHERE cs.CustomStateId = %CUSTOMSTATEID%";

			#endregion Custom States

			#region Training

			TrainingsTable = "Trainings";
			TrainingAttachmentsTable = "TrainingAttachments";
			TrainingUsersTable = "TrainingUsers";
			TrainingQuestionsTable = "TrainingQuestions";
			TrainingQuestionAnswersTable = "TrainingQuestionAnswers";
			SelectTrainingUserByTandUIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE TrainingId = %TRAININGID% AND UserId = %USERID%";
			SelectTrainingsByDIdQuery = @"
					SELECT t.*, tu.*
					FROM %SCHEMA%.%TRAININGSTABLE% t
					LEFT OUTER JOIN %SCHEMA%.%TRAININGUSERSTABLE% tu ON tu.TrainingId = t.TrainingId
					WHERE t.DepartmentId = %DID%";
			SelectTrainingQuestionsByTrainIdQuery = @"
					SELECT tq.*, tqa.*
					FROM %SCHEMA%.%TRAININGQUESTIONSTABLE% tq
					LEFT OUTER JOIN %SCHEMA%.%TRAININGQUESTIONANSWERSTABLE% tqa ON tqa.TrainingQuestionId = tq.TrainingQuestionId
					WHERE tq.TrainingId = %TRAININGID%";
			SelectTrainingByIdQuery = @"
					SELECT t.*, tu.*
					FROM %SCHEMA%.%TRAININGSTABLE% t
					LEFT OUTER JOIN %SCHEMA%.%TRAININGUSERSTABLE% tu ON tu.TrainingId = t.TrainingId
					WHERE t.TrainingId = %TRAININGID%";
			SelectTrainingAttachmentsBytIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE TrainingId = %TRAININGID%";

			#endregion Training

			#region User Profile

			UserProfilesTable = "UserProfiles";
			SelectProfileByUserIdQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE UserId = %USERID%";
			SelectProfileByMobileQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE MobileNumber IS NOT NULL AND MobileNumber <> ''
						AND MobileNumber IN (%MOBILENUMBER%, '+' || %MOBILENUMBER%)
					ORDER BY
						CASE
							WHEN %SCHEMA%.%USERPROFILESTABLE%.MobileNumberVerified = true THEN 0
							WHEN %SCHEMA%.%USERPROFILESTABLE%.MobileNumberVerified IS NULL THEN 1
							ELSE 2
						END,
						%SCHEMA%.%USERPROFILESTABLE%.LastUpdated DESC NULLS LAST,
						%SCHEMA%.%USERPROFILESTABLE%.UserProfileId DESC";
			SelectProfileByHomeQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE HomeNumber IS NOT NULL AND HomeNumber <> ''
						AND HomeNumber IN (%HOMENUMBER%, '+' || %HOMENUMBER%)
					ORDER BY
						CASE
							WHEN %SCHEMA%.%USERPROFILESTABLE%.HomeNumberVerified = true THEN 0
							WHEN %SCHEMA%.%USERPROFILESTABLE%.HomeNumberVerified IS NULL THEN 1
							ELSE 2
						END,
						%SCHEMA%.%USERPROFILESTABLE%.LastUpdated DESC NULLS LAST,
						%SCHEMA%.%USERPROFILESTABLE%.UserProfileId DESC";
			SelectProfilesByIdsQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE UserId = ANY(%USERIDS%::citext[])";
			SelectAllProfilesByDIdQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% ON %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId = %SCHEMA%.%USERPROFILESTABLE%.UserId
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE DepartmentId = %DID%";
			SelectAllNonDeletedProfilesByDIdQuery = @"
					SELECT %SCHEMA%.%USERPROFILESTABLE%.*, %SCHEMA%.%ASPNETUSERSTABLE%.Email as MembershipEmail, %SCHEMA%.%ASPNETUSERSTABLE%.*
					FROM %SCHEMA%.%USERPROFILESTABLE%
					INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% ON %SCHEMA%.%DEPARTMENTMEMBERSTABLE%.UserId = %SCHEMA%.%USERPROFILESTABLE%.UserId
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% ON %SCHEMA%.%ASPNETUSERSTABLE%.Id = %SCHEMA%.%USERPROFILESTABLE%.UserId
					WHERE DepartmentId = %DID% AND IsDeleted = false";

			#endregion User Profile

			#region Calendar

			CalendarItemsTable = "CalendarItems";
			CalendarItemAttendeesTable = "CalendarItemAttendees";
			CalendarItemTypesTable = "CalendarItemTypes";
			SelectCalendarItemByRecurrenceIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE RecurrenceId = %ID%";
			DeleteCalendarItemQuery =
				"DELETE FROM %SCHEMA%.%TABLENAME% WHERE CalendarItemId = %ID% OR RecurrenceId = CAST(%ID% AS citext)";
			SelectCalendarItemAttendeeByUserQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CalendarItemId = %ID% AND UserId = %USERID%";
			SelectCalendarItemsByDateQuery = @"SELECT * FROM %SCHEMA%.%TABLENAME%
					WHERE IsV2Schedule = true AND ReminderSent = false AND Reminder > 0
					AND (Start >= @startDate OR (RecurrenceType > 0 AND (RecurrenceEnd IS NULL OR RecurrenceEnd > %STARTDATE%)))";
			SelectCalendarItemByIdQuery = @"
					SELECT ci.*, cia.*
					FROM %SCHEMA%.%CALENDARITEMSTABLE% ci
					LEFT OUTER JOIN %SCHEMA%.%CALITEMATTENDEESTABLE% cia ON cia.CalendarItemId = ci.CalendarItemId
					WHERE ci.CalendarItemId = %CALENDARITEMID%";
			SelectCalendarItemByDIdQuery = @"
					SELECT ci.*, cia.*
					FROM %SCHEMA%.%CALENDARITEMSTABLE% ci
					LEFT OUTER JOIN %SCHEMA%.%CALITEMATTENDEESTABLE% cia ON cia.CalendarItemId = ci.CalendarItemId
					WHERE ci.DepartmentId = %DID%";
			#endregion Calendar

			#region Logs

			LogsTable = "Logs";
			LogUsersTable = "LogUsers";
			LogUnitsTable = "LogUnits";
			CallLogsTable = "CallLogs";
			LogAttachmentsTable = "LogAttachments";
			// Without the file bytes: the pages that list attachments only link to them.
			SelectLogAttachmentByLogIdQuery = "SELECT LogAttachmentId, LogId, FileName, Type, UserId, Timestamp, Size FROM %SCHEMA%.%TABLENAME% WHERE LogId = %LOGID% ORDER BY LogAttachmentId";
			SelectLogUsersByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";
			SelectLogsByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE LoggedByUserId = %USERID%";
			SelectCallLogsByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE LoggedByUserId = %USERID%";
			SelectLogsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectLogsByGroupIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE StationGroupId = %GROUPID%";
			SelectCallLogsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectLogUsersByLogIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE LogId = %LOGID%";
			SelectLogUnitsByLogIdQuery = @"
					SELECT lu.*, u.*
					FROM %SCHEMA%.%LOGUNITSTABLE% lu
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = lu.UnitId
					WHERE lu.LogId = %LOGID%";
			SelectLogYearsByDeptQuery = @"
					SELECT extract(year from l.LoggedOn)
					FROM Logs l WHERE l.DepartmentId = %DID%
					group by 1
					ORDER BY 1 DESC";
			SelecAllLogsByDidYearQuery = @"
					SELECT * FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND extract(year from LoggedOn) = %YEAR%
					ORDER BY LoggedOn DESC";

			#endregion Logs

			#region Units

			UnitsTable = "Units";
			UnitLogsTable = "UnitLogs";
			UnitRolesTable = "UnitRoles";
			UnitTypesTable = "UnitTypes";
			UnitStatesTable = "UnitStates";
			UnitStateRolesTable = "UnitStateRoles";
			UnitLocationsTable = "UnitLocations";
			UnitActiveRolesTable = "UnitActiveRoles";
			SelectUnitStatesByUnitIdQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.UnitId = %UNITID%";
			SelectLastUnitStateByUnitIdQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.UnitId = %UNITID%
					ORDER BY us.UnitStateId DESC LIMIT 1";
			SelectLastUnitStateByUnitIdTimeQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.UnitId = %UNITID% AND us.UnitStateId < %UNITSTATEID%
					ORDER BY us.UnitStateId DESC LIMIT 1";
			SelectUnitByDIdNameQuery = @"
					SELECT * FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND Name = %UNITNAME%::citext AND IsDeleted = false";
			SelectUnitTypeByDIdNameQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND Type = %TYPENAME%::citext";
			SelectUnitLogsByUnitIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID% ORDER BY Timestamp DESC";
			SelectUnitRolesByUnitIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID%";
			SelectUnitRolesByDepartmentIdQuery = @"
					SELECT ur.*
					FROM %SCHEMA%.%TABLENAME% ur
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = ur.UnitId
					WHERE u.DepartmentId = %DID% AND u.IsDeleted = false";
			SelectUnitsByGroupIdQuery = @"
					SELECT u.*, dg.*
					FROM %SCHEMA%.%UNITSTABLE% u
					INNER JOIN %SCHEMA%.%DEPARTMENTGROUPSTABLE% dg ON dg.DepartmentGroupId = u.StationGroupId
					WHERE u.StationGroupId = %GROUPID% AND (u.IsDeleted = false OR %INCLUDEDELETED% = true)";
			SelectCurrentRolesByUnitIdQuery = @"
					SELECT * FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTATEROLESSTABLE% ON %SCHEMA%.%UNITSTATEROLESSTABLE%.UnitStateId = us.UnitStateId
					WHERE us.UnitId = @unitId AND Timestamp >= (SELECT timezone('utc', now()) + INTERVAL '-2 day')";
			SelectLatestUnitLocationByUnitId =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID% ORDER BY UnitLocationId DESC limit 1";
			SelectLatestUnitLocationByUnitIdTimeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID% AND Timestamp > %TIMESTAMP% ORDER BY UnitLocationId DESC limit 1";
			SelectUnitStatesByCallIdQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.DestinationId = %CALLID%
						AND u.DepartmentId = %DID%
						AND (us.DestinationType IS NULL OR us.DestinationType = 2)";
			SelectUnitByDIdTypeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND Type = %TYPE%::citext AND IsDeleted = false";
			SelectLastUnitStatesByDidQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTABLE% u
					CROSS JOIN LATERAL (
							SELECT *
							FROM %SCHEMA%.%UNITSTATESTABLE% s
							WHERE s.UnitId = u.UnitId
							ORDER BY s.UnitStateId DESC
							LIMIT 1
							) us
					WHERE u.DepartmentId = %DID% AND u.IsDeleted = false";
			SelectUnitStateByUnitStateIdQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.UnitStateId = %UNITSTATEID%";
			SelectUnitActiveRolesByUnitIdQuery = @"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID%";
			DeleteUnitActiveRolesByUnitIdQuery = @"DELETE FROM %SCHEMA%.%TABLENAME% WHERE UnitId = %UNITID%";
			SelectActiveRolesForUnitsByDidQuery = @"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID%";
			SelectUnitsByDIdQuery = @"
					SELECT u.*, ur.*
					FROM %SCHEMA%.%UNITSTABLE% u
					LEFT JOIN %SCHEMA%.%UNITROLESTABLE% ur ON ur.UnitId = u.UnitId
					WHERE u.DepartmentId = %DID% AND (u.IsDeleted = false OR %INCLUDEDELETED% = true)";

			#endregion Units

			#region Shifts

			ShiftsTable = "Shifts";
			ShiftPersonsTable = "ShiftPersons";
			ShiftDaysTable = "ShiftDays";
			ShiftGroupsTable = "ShiftGroups";
			ShiftSignupsTable = "ShiftSignups";
			ShiftSignupTradesTable = "ShiftSignupTrades";
			ShiftSignupTradeUsersTable = "ShiftSignupTradeUsers";
			ShiftSignupTradeUserShiftsTable = "ShiftSignupTradeUserShifts";
			ShiftStaffingsTable = "ShiftStaffings";
			ShiftStaffingPersonsTable = "ShiftStaffingPersons";
			ShiftGroupRolesTable = "ShiftGroupRoles";
			ShiftGroupAssignmentsTable = "ShiftGroupAssignments";
			SelectShiftStaffingByDayQuery = @"
					SELECT %SCHEMA%.%SHIFTSTAFFINGSTABLE%.*, %SCHEMA%.%SHIFTSTAFFINGPERSONSTABLE%.*
					FROM %SCHEMA%.%SHIFTSTAFFINGSTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTSTAFFINGPERSONSTABLE% ON %SCHEMA%.%SHIFTSTAFFINGPERSONSTABLE%.ShiftStaffingId =  %SCHEMA%.%SHIFTSTAFFINGSTABLE%.ShiftStaffingId
					WHERE ShiftId = %SHIFTID% AND ShiftDay = %SHIFTDAY%";
			SelectShiftStaffingsByDepartmentIdAndDateRangeQuery = @"
					SELECT ss.*, ssp.*
					FROM %SCHEMA%.%SHIFTSTAFFINGSTABLE% ss
					LEFT JOIN %SCHEMA%.%SHIFTSTAFFINGPERSONSTABLE% ssp ON ssp.ShiftStaffingId = ss.ShiftStaffingId
					WHERE ss.DepartmentId = %DID% AND ss.ShiftDay >= %STARTDATE% AND ss.ShiftDay < %ENDDATE%";
			SelectShiftGroupByGroupQuery = @"
					SELECT %SCHEMA%.%SHIFTGROUPSTABLE%.*, %SCHEMA%.%SHIFTGROUPROLESTABLE%.*
					FROM %SCHEMA%.%SHIFTGROUPSTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTGROUPROLESTABLE% ON %SCHEMA%.%SHIFTGROUPROLESTABLE%.ShiftGroupId =  %SCHEMA%.%SHIFTGROUPSTABLE%.ShiftGroupId
					WHERE DepartmentGroupId = %GROUPID%";
			SelectShiftAssignmentByGroupQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftGroupId = %SHIFTGROUPID%";
			SelectShiftSignupTradeUsersByTradeIdQuery = @"
					SELECT %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.*, %SCHEMA%.%SHIFTSIGNUPTRADEUSERSHIFTSTABLE%.*
					FROM %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPTRADEUSERSHIFTSTABLE% ON %SCHEMA%.%SHIFTSIGNUPTRADEUSERSHIFTSTABLE%.ShiftSignupTradeUserId =  %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.ShiftSignupTradeUserId
					WHERE ShiftSignupTradeId = %SHIFTSIGNUPTRADEID%";
			SelectShiftSignupByShiftIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftId = %SHIFTID%";
			SelectShiftSignupTradeBySourceIdQuery = @"
					SELECT %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%.*, %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.*
					FROM %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE% ON %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.ShiftSignupTradeId =  %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%.ShiftSignupTradeId
					WHERE SourceShiftSignupId = %SHIFTSIGNUPID%";
			SelectShiftSignupTradeByTargetIdQuery = @"
					SELECT %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%.*, %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.*
					FROM %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE% ON %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE%.ShiftSignupTradeId =  %SCHEMA%.%SHIFTSIGNUPTRADESTABLE%.ShiftSignupTradeId
					WHERE TargetShiftSignupId = %SHIFTSIGNUPID%";
			SelectShiftDaysByShiftIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftId = %SHIFTID%";
			SelectShiftAndDaysByShiftIdQuery = @"
					SELECT s.*, sd.*
					FROM %SCHEMA%.%SHIFTSTABLE% s
					LEFT JOIN %SCHEMA%.%SHIFTDAYSTABLE% sd ON sd.ShiftId = s.ShiftId
					WHERE s.ShiftId = %SHIFTID%";
			SelectShiftAndDaysQuery = @"
					SELECT %SCHEMA%.%SHIFTSTABLE%.*, %SCHEMA%.%SHIFTDAYSTABLE%.*
					FROM %SCHEMA%.%SHIFTSTABLE%
					LEFT JOIN %SCHEMA%.%SHIFTDAYSTABLE% ON %SCHEMA%.%SHIFTDAYSTABLE%.ShiftId = %SCHEMA%.%SHIFTSTABLE%.ShiftId";
			SelectShiftAndDaysJSONQuery = @"
					select json_agg(row_to_json(j)) as JsonResult
						from (
							select *, (
								select row_to_json(d) from departments d where d.departmentid = sh.departmentid
							) department, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftGroupId', sg.shiftgroupid,
													'ShiftId', sg.shiftid,
													'DepartmentGroupId', sg.departmentgroupid,
													'shift', (SELECT row_to_json(s1) from shifts s1 where s1.shiftid = sg.shiftid),
													'departmentgroup', (SELECT row_to_json(dg1) from departmentgroups dg1 WHERE dg1.departmentgroupid = sg.departmentgroupid),
													'roles', (SELECT json_agg(row_to_json(sgr1)) from shiftgrouproles sgr1 WHERE sgr1.shiftgroupid = sg.shiftgroupid)
												)
											)
										from shiftgroups sg
												  where sg.shiftid = sh.shiftid
							) groups, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftDayId', sd.shiftdayid,
											  'ShiftId', sd.shiftid,
											  'Day', sd.day,
											  'shift', (SELECT row_to_json(s2) from shifts s2 where s2.shiftid = sd.shiftid)
										  )
									  )
									  from shiftdays sd
												WHERE sd.shiftid = sh.shiftid
							) days, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftPersonId', sp.shiftpersonid,
											  'ShiftId', sp.shiftid,
											  'UserId', sp.userid,
											  'GroupId', sp.groupid,
											  'EffectiveFrom', sp.effectivefrom,
											  'EffectiveTo', sp.effectiveto,
											  'shift', (SELECT row_to_json(s3) from shifts s3 where s3.shiftid = sp.shiftid)
										  )
									  )
									  FROM shiftpersons sp
												WHERE sp.shiftid = sh.shiftid
							) personnel, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftAdminId', sa.shiftadminid,
											  'ShiftId', sa.shiftid,
											  'UserId', sa.userid,
											  'shift', (SELECT row_to_json(s4) from shifts s4 where s4.shiftid = sa.shiftid)
										  )
									  )
									  FROM shiftadmins sa
												WHERE sa.shiftid = sh.shiftid
							) admins, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftSignupId', ss.shiftsignupid,
													'ShiftId', ss.shiftid,
													'DepartmentGroupId', ss.departmentgroupid,
													'UserId', ss.userid,
													'SignupTimestamp', ss.signuptimestamp,
													'ShiftDay', ss.shiftday,
													'Denied', ss.denied,
													'Kind', ss.kind,
													'ApprovalPending', ss.approvalpending,
													'AssignedByUserId', ss.assignedbyuserid,
													'ReviewedByUserId', ss.reviewedbyuserid,
													'ReviewedOn', ss.reviewedon,
													'ReviewNote', ss.reviewnote,
													'shift', (SELECT row_to_json(s5) from shifts s5 where s5.shiftid = ss.shiftid),
													'departmentgroup', (SELECT row_to_json(dg2) from departmentgroups dg2 WHERE dg2.departmentgroupid = ss.departmentgroupid)
												)
											)
										from shiftsignups ss
												  where ss.shiftid = sh.shiftid
							) signups

					from shifts sh
				) j";
			// Filtered variant: only shifts with at least one ShiftDay in the next 2 days.
			// Used by GetUpcomingShiftAndDaysAsync to avoid loading the entire Shifts table
			// for the GetShiftsStartingNextDayAsync worker, which only needs near-term shifts.
			SelectUpcomingShiftAndDaysJSONQuery = @"
					select json_agg(row_to_json(j)) as JsonResult
						from (
							select *, (
								select row_to_json(d) from departments d where d.departmentid = sh.departmentid
							) department, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftGroupId', sg.shiftgroupid,
													'ShiftId', sg.shiftid,
													'DepartmentGroupId', sg.departmentgroupid,
													'shift', (SELECT row_to_json(s1) from shifts s1 where s1.shiftid = sg.shiftid),
													'departmentgroup', (SELECT row_to_json(dg1) from departmentgroups dg1 WHERE dg1.departmentgroupid = sg.departmentgroupid),
													'roles', (SELECT json_agg(row_to_json(sgr1)) from shiftgrouproles sgr1 WHERE sgr1.shiftgroupid = sg.shiftgroupid)
												)
											)
										from shiftgroups sg
												  where sg.shiftid = sh.shiftid
							) groups, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftDayId', sd.shiftdayid,
											  'ShiftId', sd.shiftid,
											  'Day', sd.day,
											  'shift', (SELECT row_to_json(s2) from shifts s2 where s2.shiftid = sd.shiftid)
										  )
									  )
									  from shiftdays sd
												WHERE sd.shiftid = sh.shiftid
							) days, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftPersonId', sp.shiftpersonid,
											  'ShiftId', sp.shiftid,
											  'UserId', sp.userid,
											  'GroupId', sp.groupid,
											  'EffectiveFrom', sp.effectivefrom,
											  'EffectiveTo', sp.effectiveto,
											  'shift', (SELECT row_to_json(s3) from shifts s3 where s3.shiftid = sp.shiftid)
										  )
									  )
									  FROM shiftpersons sp
												WHERE sp.shiftid = sh.shiftid
							) personnel, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftAdminId', sa.shiftadminid,
											  'ShiftId', sa.shiftid,
											  'UserId', sa.userid,
											  'shift', (SELECT row_to_json(s4) from shifts s4 where s4.shiftid = sa.shiftid)
										  )
									  )
									  FROM shiftadmins sa
												WHERE sa.shiftid = sh.shiftid
							) admins, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftSignupId', ss.shiftsignupid,
													'ShiftId', ss.shiftid,
													'DepartmentGroupId', ss.departmentgroupid,
													'UserId', ss.userid,
													'SignupTimestamp', ss.signuptimestamp,
													'ShiftDay', ss.shiftday,
													'Denied', ss.denied,
													'Kind', ss.kind,
													'ApprovalPending', ss.approvalpending,
													'AssignedByUserId', ss.assignedbyuserid,
													'ReviewedByUserId', ss.reviewedbyuserid,
													'ReviewedOn', ss.reviewedon,
													'ReviewNote', ss.reviewnote,
													'shift', (SELECT row_to_json(s5) from shifts s5 where s5.shiftid = ss.shiftid),
													'departmentgroup', (SELECT row_to_json(dg2) from departmentgroups dg2 WHERE dg2.departmentgroupid = ss.departmentgroupid)
												)
											)
										from shiftsignups ss
												  where ss.shiftid = sh.shiftid
							) signups

					from shifts sh
						where exists (select 1 from shiftdays sd where sd.shiftid = sh.shiftid and sd.day >= %startdate% and sd.day < %enddate%)
				) j";
			SelectShiftSignupByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";
			// Trades the user has been asked to take, whose source shift day is not long over (see SQL Server).
			SelectOpenShiftSignupTradesByUserIdQuery = @"
					SELECT sst.*
					FROM %SCHEMA%.%SHIFTSIGNUPTRADESTABLE% sst
					INNER JOIN %SCHEMA%.%SHIFTSIGNUPTRADEUSERSTABLE% sstu ON sstu.ShiftSignupTradeId = sst.ShiftSignupTradeId
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPSTABLE% ss ON ss.ShiftSignupId = sst.SourceShiftSignupId
					WHERE sstu.UserId = %USERID% AND (ss.ShiftDay >= (now() at time zone 'utc') - interval '1 day'
						OR (sst.SourceShiftSignupId IS NULL AND sst.SourceDay >= (now() at time zone 'utc') - interval '1 day'))";
			SelectShiftAndDaysByDIdQuery = @"
					SELECT s.*, sd.*
					FROM %SCHEMA%.%SHIFTSTABLE% s
					LEFT JOIN %SCHEMA%.%SHIFTDAYSTABLE% sd ON sd.ShiftId = s.ShiftId
					WHERE s.DepartmentId = %DID%";
			SelectShiftByShiftIdQuery = @"
					SELECT s.*, sp.*
					FROM %SCHEMA%.%SHIFTSTABLE% s
					LEFT JOIN %SCHEMA%.%SHIFTPERSONSTABLE% sp ON sp.ShiftId = s.ShiftId
					WHERE s.ShiftId = %SHIFTID%";
			SelectShiftPersonByShiftIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftId = %SHIFTID%";
			SelectShiftGroupByShiftIdQuery = @"
					SELECT sg.*, sgr.*
					FROM %SCHEMA%.%SHIFTGROUPSTABLE% sg
					LEFT JOIN %SCHEMA%.%SHIFTGROUPROLESTABLE% sgr ON sgr.ShiftGroupId = sg.ShiftGroupId
					WHERE sg.ShiftId = %SHIFTID%";
			SelectShiftDayByIdQuery = @"
					SELECT sd.*, s.*
					FROM %SCHEMA%.%SHIFTDAYSTABLE% sd
					INNER JOIN %SCHEMA%.%SHIFTSTABLE% s ON s.ShiftId = sd.ShiftId
					WHERE sd.ShiftDayId = %SHIFTDAYID%";
			SelectShiftSignupByShiftIdDateQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftId = %SHIFTID% AND CAST(ShiftDay AS DATE) = CAST(%SHIFTDAYDATE% AS DATE)";
			SelectShiftGroupRolesByGroupIdQuery = @"
					SELECT sgr.*, pr.*
					FROM %SCHEMA%.%SHIFTGROUPROLESTABLE% sgr
					INNER JOIN %SCHEMA%.%PERSONNELROLESTABLE% pr ON pr.PersonnelRoleId = sgr.PersonnelRoleId
					WHERE sgr.ShiftGroupId = %SHIFTGROUPID%";
			SelectShiftTradeAndSourceByUserIdQuery = @"
					SELECT st.*, ss.*
					FROM %SCHEMA%.%SHIFTTRADESTABLE% st
					INNER JOIN %SCHEMA%.%SHIFTSIGNUPSTABLE% ss ON ss.ShiftSignupId = st.SourceShiftSignupId
					WHERE st.UserId = %USERID%";
			SelectShiftByShiftIdJSONQuery = @"
					select json_agg(row_to_json(j)) as JsonResult
						from (
							select *, (
								select row_to_json(d) from departments d where d.departmentid = sh.departmentid
							) department, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftGroupId', sg.shiftgroupid,
													'ShiftId', sg.shiftid,
													'DepartmentGroupId', sg.departmentgroupid,
													'shift', (SELECT row_to_json(s1) from shifts s1 where s1.shiftid = sg.shiftid),
													'departmentgroup', (SELECT row_to_json(dg1) from departmentgroups dg1 WHERE dg1.departmentgroupid = sg.departmentgroupid),
													'roles', (SELECT json_agg(row_to_json(sgr1)) from shiftgrouproles sgr1 WHERE sgr1.shiftgroupid = sg.shiftgroupid)
												)
											)
										from shiftgroups sg
												  where sg.shiftid = sh.shiftid
							) groups, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftDayId', sd.shiftdayid,
											  'ShiftId', sd.shiftid,
											  'Day', sd.day,
											  'shift', (SELECT row_to_json(s2) from shifts s2 where s2.shiftid = sd.shiftid)
										  )
									  )
									  from shiftdays sd
												WHERE sd.shiftid = sh.shiftid
							) days, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftPersonId', sp.shiftpersonid,
											  'ShiftId', sp.shiftid,
											  'UserId', sp.userid,
											  'GroupId', sp.groupid,
											  'EffectiveFrom', sp.effectivefrom,
											  'EffectiveTo', sp.effectiveto,
											  'shift', (SELECT row_to_json(s3) from shifts s3 where s3.shiftid = sp.shiftid)
										  )
									  )
									  FROM shiftpersons sp
												WHERE sp.shiftid = sh.shiftid
							) personnel, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftAdminId', sa.shiftadminid,
											  'ShiftId', sa.shiftid,
											  'UserId', sa.userid,
											  'shift', (SELECT row_to_json(s4) from shifts s4 where s4.shiftid = sa.shiftid)
										  )
									  )
									  FROM shiftadmins sa
												WHERE sa.shiftid = sh.shiftid
							) admins, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftSignupId', ss.shiftsignupid,
													'ShiftId', ss.shiftid,
													'DepartmentGroupId', ss.departmentgroupid,
													'UserId', ss.userid,
													'SignupTimestamp', ss.signuptimestamp,
													'ShiftDay', ss.shiftday,
													'Denied', ss.denied,
													'Kind', ss.kind,
													'ApprovalPending', ss.approvalpending,
													'AssignedByUserId', ss.assignedbyuserid,
													'ReviewedByUserId', ss.reviewedbyuserid,
													'ReviewedOn', ss.reviewedon,
													'ReviewNote', ss.reviewnote,
													'shift', (SELECT row_to_json(s5) from shifts s5 where s5.shiftid = ss.shiftid),
													'departmentgroup', (SELECT row_to_json(dg2) from departmentgroups dg2 WHERE dg2.departmentgroupid = ss.departmentgroupid)
												)
											)
										from shiftsignups ss
												  where ss.shiftid = sh.shiftid
							) signups

						from shifts sh
					    where sh.shiftid = %SHIFTID%
					) j";
			SelectShiftsByDidJSONQuery = @"
                   select json_agg(row_to_json(j)) as JsonResult
						from (
							select *, (
								select row_to_json(d) from departments d where d.departmentid = sh.departmentid
							) department, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftGroupId', sg.shiftgroupid,
													'ShiftId', sg.shiftid,
													'DepartmentGroupId', sg.departmentgroupid,
													'shift', (SELECT row_to_json(s1) from shifts s1 where s1.shiftid = sg.shiftid),
													'departmentgroup', (SELECT row_to_json(dg1) from departmentgroups dg1 WHERE dg1.departmentgroupid = sg.departmentgroupid),
													'roles', (SELECT json_agg(row_to_json(sgr1)) from shiftgrouproles sgr1 WHERE sgr1.shiftgroupid = sg.shiftgroupid)
												)
											)
										from shiftgroups sg
												  where sg.shiftid = sh.shiftid
							) groups, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftDayId', sd.shiftdayid,
											  'ShiftId', sd.shiftid,
											  'Day', sd.day,
											  'shift', (SELECT row_to_json(s2) from shifts s2 where s2.shiftid = sd.shiftid)
										  )
									  )
									  from shiftdays sd
												WHERE sd.shiftid = sh.shiftid
							) days, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftPersonId', sp.shiftpersonid,
											  'ShiftId', sp.shiftid,
											  'UserId', sp.userid,
											  'GroupId', sp.groupid,
											  'EffectiveFrom', sp.effectivefrom,
											  'EffectiveTo', sp.effectiveto,
											  'shift', (SELECT row_to_json(s3) from shifts s3 where s3.shiftid = sp.shiftid)
										  )
									  )
									  FROM shiftpersons sp
												WHERE sp.shiftid = sh.shiftid
							) personnel, (
							SELECT
									  jsonb_agg(
										  jsonb_build_object(
											  'ShiftAdminId', sa.shiftadminid,
											  'ShiftId', sa.shiftid,
											  'UserId', sa.userid,
											  'shift', (SELECT row_to_json(s4) from shifts s4 where s4.shiftid = sa.shiftid)
										  )
									  )
									  FROM shiftadmins sa
												WHERE sa.shiftid = sh.shiftid
							) admins, (
								SELECT
									  jsonb_agg(
												jsonb_build_object(
													'ShiftSignupId', ss.shiftsignupid,
													'ShiftId', ss.shiftid,
													'DepartmentGroupId', ss.departmentgroupid,
													'UserId', ss.userid,
													'SignupTimestamp', ss.signuptimestamp,
													'ShiftDay', ss.shiftday,
													'Denied', ss.denied,
													'Kind', ss.kind,
													'ApprovalPending', ss.approvalpending,
													'AssignedByUserId', ss.assignedbyuserid,
													'ReviewedByUserId', ss.reviewedbyuserid,
													'ReviewedOn', ss.reviewedon,
													'ReviewNote', ss.reviewnote,
													'shift', (SELECT row_to_json(s5) from shifts s5 where s5.shiftid = ss.shiftid),
													'departmentgroup', (SELECT row_to_json(dg2) from departmentgroups dg2 WHERE dg2.departmentgroupid = ss.departmentgroupid)
												)
											)
										from shiftsignups ss
												  where ss.shiftid = sh.shiftid
							) signups

						from shifts sh
					    where sh.departmentid = %DID%
					) j";
			SelectShiftSignupsByGroupIdAndDateQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentGroupId = %GROUPID% AND CAST(ShiftDay AS DATE) = CAST(%SHIFTDAYDATE% AS DATE)";
			// Department trades with source and target signups joined (see SQL Server).
			SelectShiftSignupTradesByDepartmentIdQuery = @"
					SELECT sst.*, ss.*, ts.*
					FROM %SCHEMA%.%SHIFTSIGNUPTRADESTABLE% sst
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPSTABLE% ss ON ss.ShiftSignupId = sst.SourceShiftSignupId
					LEFT JOIN %SCHEMA%.%SHIFTSTABLE% s ON s.ShiftId = ss.ShiftId
					LEFT JOIN %SCHEMA%.%SHIFTSIGNUPSTABLE% ts ON ts.ShiftSignupId = sst.TargetShiftSignupId
					WHERE (s.DepartmentId = %DID% AND (ss.ShiftDay >= %STARTDATE% OR ts.ShiftDay >= %STARTDATE%))
						OR (sst.SourceShiftSignupId IS NULL AND sst.DepartmentId = %DID% AND sst.SourceDay >= %STARTDATE%)";
			SelectShiftSignupsByDepartmentIdAndDateRangeQuery = @"
					SELECT ss.*
					FROM %SCHEMA%.%SHIFTSIGNUPSTABLE% ss
					INNER JOIN %SCHEMA%.%SHIFTSTABLE% s ON s.ShiftId = ss.ShiftId
					WHERE s.DepartmentId = %DID% AND ss.ShiftDay >= %STARTDATE% AND ss.ShiftDay < %ENDDATE%";
			SelectShiftSignupTradeUserShiftsBySignupIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ShiftSignupId = %SHIFTSIGNUPID%";

			#endregion Shifts

			#region Dispatch Protocols

			DispatchProtocolsTable = "DispatchProtocols";
			DispatchProtocolTriggersTable = "DispatchProtocolTriggers";
			DispatchProtocolAttachmentsTable = "DispatchProtocolAttachments";
			DispatchProtocolQuestionsTable = "DispatchProtocolQuestions";
			DispatchProtocolQuestionAnswersTable = "DispatchProtocolQuestionAnswers";
			SelectProtocolByIdQuery = @"
					SELECT p.*, pt.*
					FROM %SCHEMA%.%PROTOCOLSTABLE% p
					LEFT OUTER JOIN %SCHEMA%.%PROTOCOLTRIGGERSSTABLE% pt ON pt.DispatchProtocolId = p.DispatchProtocolId
					WHERE p.DispatchProtocolId = %PROTOCOLID%";
			SelectProtocolsByDIdQuery = @"
					SELECT p.*, pt.*
					FROM %SCHEMA%.%PROTOCOLSTABLE% p
					LEFT OUTER JOIN %SCHEMA%.%PROTOCOLTRIGGERSSTABLE% pt ON pt.DispatchProtocolId = p.DispatchProtocolId
					WHERE p.DepartmentId = %DID%";
			SelectProtocolQuestionsByProIdQuery = @"
					SELECT pq.*, pqa.*
					FROM %SCHEMA%.%PROTOCOLQUESTIONSTABLE% pq
					LEFT OUTER JOIN %SCHEMA%.%PROTOCOLQUESTIONANSWERSTABLE% pqa ON pqa.DispatchProtocolQuestionId = pq.DispatchProtocolQuestionId
					WHERE pq.DispatchProtocolId = %PROTOCOLID%";
			SelectProtocolAttachmentsByProIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DispatchProtocolId = %PROTOCOLID%";
			SelectProtocolTriggersByProIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%PROTOCOLTRIGGERSTABLE% pt
					WHERE pt.DispatchProtocolId = %PROTOCOLID%";

			#endregion Dispatch Protocols

			#region Calls

			CallsTable = "Calls";
			CallDispatchesTable = "CallDispatches";
			CallDispatchGroupsTable = "CallDispatchGroups";
			CallDispatchUnitsTable = "CallDispatchUnits";
			CallDispatchRolesTable = "CallDispatchRoles";
			CallTypesTable = "CallTypes";
			CallNotesTable = "CallNotes";
			CallAttachmentsTable = "CallAttachments";
			DepartmentCallPrioritiesTable = "DepartmentCallPriorities";
			CallProtocolsTable = "CallProtocols";
			CallContactsTable = "CallContacts";
			SelectAllCallsByDidDateQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE%";
			SelectCallsCountByDidDateQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE%";
			SelectAllClosedCallsByDidDateQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND IsDeleted = false AND State > 0 AND State <> 8";
			SelectAllCallDispatchesByGroupIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentGroupId = %GROUPID%";
			SelectCallAttachmentByCallIdTypeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID% AND CallAttachmentType = %TYPE%";
			SelectAllOpenCallsByDidDateQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND IsDeleted = false AND State = 0";
			SelectActiveCallsCountByDidQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND IsDeleted = false AND State = 0";
			// The "calls I'm on" rule, once: read as a count (the badge) and as ids (the highlight on the call lists).
			const string activeCallsDispatchedToUser = @"FROM %SCHEMA%.%TABLENAME% c
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.State = 0
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%) AND (
						c.CallId = %STATUSCALLID%
						OR EXISTS (SELECT 1 FROM %SCHEMA%.%CALLDISPATCHESTABLE% d WHERE d.CallId = c.CallId AND d.UserId = %USERID%)
						OR EXISTS (SELECT 1 FROM %SCHEMA%.%CALLDISPATCHGROUPSTABLE% g INNER JOIN %SCHEMA%.%GROUPMEMBERSTABLE% m ON m.DepartmentGroupId = g.DepartmentGroupId WHERE g.CallId = c.CallId AND m.UserId = %USERID% AND m.DepartmentId = %DID%)
						OR EXISTS (SELECT 1 FROM %SCHEMA%.%CALLDISPATCHROLESTABLE% r INNER JOIN %SCHEMA%.%ROLEUSERSTABLE% u ON u.PersonnelRoleId = r.RoleId WHERE r.CallId = c.CallId AND u.UserId = %USERID% AND u.DepartmentId = %DID%)
						OR EXISTS (SELECT 1 FROM %SCHEMA%.%CALLDISPATCHUNITSTABLE% du INNER JOIN %SCHEMA%.%UNITACTIVEROLESTABLE% ar ON ar.UnitId = du.UnitId WHERE du.CallId = c.CallId AND du.ReleasedOn IS NULL AND ar.UserId = %USERID%))
						AND NOT EXISTS (SELECT 1 FROM %SCHEMA%.CallPersonnelReleases pr WHERE pr.CallId = c.CallId AND pr.UserId = %USERID%)";
			SelectActiveCallsCountDispatchedToUserQuery = "SELECT COUNT(*) " + activeCallsDispatchedToUser;
			SelectActiveCallIdsDispatchedToUserQuery = "SELECT c.CallId " + activeCallsDispatchedToUser;
			SelectAllCallsByDidLoggedOnQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND LoggedOn >= %DATE%";

			// ----- Platform reporting / analytics (set-based; %ALLDEPTS% = 1 means system-wide) -----
			SelectReportCallsCountQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE%";
			SelectReportCallsCountAllTimeQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false";
			SelectReportActiveCallsCountQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND State = 0";
			SelectReportPersonnelCountQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND (IsDisabled IS NULL OR IsDisabled = false)";
			SelectReportUnitsCountQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false";
			SelectReportCallsByDayQuery =
				"SELECT date_trunc('day', LoggedOn) AS Bucket, COUNT(*) AS Total FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE% GROUP BY date_trunc('day', LoggedOn)";
			SelectReportCallsByMonthQuery =
				"SELECT date_trunc('month', LoggedOn) AS Bucket, COUNT(*) AS Total FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE% GROUP BY date_trunc('month', LoggedOn)";
			SelectReportCallsByTypeQuery =
				"SELECT Type AS GroupKey, COUNT(*) AS Total FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE% GROUP BY Type";
			SelectReportCallsByPriorityQuery =
				"SELECT Priority AS GroupKey, COUNT(*) AS Total FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE% GROUP BY Priority";
			SelectReportCallsByStateQuery =
				"SELECT State AS GroupKey, COUNT(*) AS Total FROM %SCHEMA%.%TABLENAME% WHERE (%ALLDEPTS% = 1 OR DepartmentId = %DID%) AND IsDeleted = false AND LoggedOn >= %STARTDATE% AND LoggedOn <= %ENDDATE% GROUP BY State";
			// Latest-state-per-entity counts grouped by raw status id (built-in enum OR CustomStateDetailId).
			SelectReportLatestPersonnelStatesQuery =
				"SELECT latest.ActionTypeId AS GroupKey, COUNT(*) AS Total FROM (SELECT al.ActionTypeId, ROW_NUMBER() OVER (PARTITION BY al.UserId ORDER BY al.Timestamp DESC) AS rn FROM %SCHEMA%.%TABLENAME% al WHERE (%ALLDEPTS% = 1 OR al.DepartmentId = %DID%)) latest WHERE latest.rn = 1 GROUP BY latest.ActionTypeId";
			SelectReportLatestUnitStatesQuery =
				"SELECT latest.State AS GroupKey, COUNT(*) AS Total FROM (SELECT us.State, ROW_NUMBER() OVER (PARTITION BY us.UnitId ORDER BY us.Timestamp DESC) AS rn FROM %SCHEMA%.%TABLENAME% us INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId WHERE (%ALLDEPTS% = 1 OR u.DepartmentId = %DID%) AND u.IsDeleted = false) latest WHERE latest.rn = 1 GROUP BY latest.State";
			ReportingDailyRollupTable = "ReportingDailyRollup";
			SelectReportRollupsQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE BucketDateUtc >= %STARTDATE% AND BucketDateUtc <= %ENDDATE% AND Metric = %METRIC% AND ((%HASDEPT% = 0 AND DepartmentId IS NULL) OR (%HASDEPT% = 1 AND DepartmentId = %DID%))";
			DeleteReportRollupForDateQuery =
				"DELETE FROM %SCHEMA%.%TABLENAME% WHERE BucketDateUtc = %BUCKETDATE% AND ((%HASDEPT% = 0 AND DepartmentId IS NULL) OR (%HASDEPT% = 1 AND DepartmentId = %DID%))";
			InsertReportRollupQuery =
				"INSERT INTO %SCHEMA%.%TABLENAME% (DepartmentId,BucketDateUtc,Metric,Dimension,ItemCount,SumValue,MinValue,MaxValue,P50,P90,CreatedOnUtc) VALUES (@DepartmentId,@BucketDateUtc,@Metric,@Dimension,@ItemCount,@SumValue,@MinValue,@MaxValue,@P50,@P90,@CreatedOnUtc)";
			// Messages have no DepartmentId; scope via a LEFT JOIN to DepartmentMembers on the sender, and
			// COUNT(DISTINCT MessageId) so system-wide (%ALLDEPTS%=1) counts each message once.
			SelectReportMessagesCountQuery =
				"SELECT COUNT(DISTINCT m.MessageId) FROM %SCHEMA%.%TABLENAME% m LEFT JOIN %SCHEMA%.%MEMBERSTABLE% dm ON dm.UserId = m.SendingUserId WHERE (%ALLDEPTS% = 1 OR dm.DepartmentId = %DID%) AND m.IsDeleted = false AND m.SentOn >= %STARTDATE% AND m.SentOn <= %ENDDATE%";
			SelectReportMessagesByDayQuery =
				"SELECT date_trunc('day', m.SentOn) AS Bucket, COUNT(DISTINCT m.MessageId) AS Total FROM %SCHEMA%.%TABLENAME% m LEFT JOIN %SCHEMA%.%MEMBERSTABLE% dm ON dm.UserId = m.SendingUserId WHERE (%ALLDEPTS% = 1 OR dm.DepartmentId = %DID%) AND m.IsDeleted = false AND m.SentOn >= %STARTDATE% AND m.SentOn <= %ENDDATE% GROUP BY date_trunc('day', m.SentOn)";
			SelectReportMessagesByMonthQuery =
				"SELECT date_trunc('month', m.SentOn) AS Bucket, COUNT(DISTINCT m.MessageId) AS Total FROM %SCHEMA%.%TABLENAME% m LEFT JOIN %SCHEMA%.%MEMBERSTABLE% dm ON dm.UserId = m.SendingUserId WHERE (%ALLDEPTS% = 1 OR dm.DepartmentId = %DID%) AND m.IsDeleted = false AND m.SentOn >= %STARTDATE% AND m.SentOn <= %ENDDATE% GROUP BY date_trunc('month', m.SentOn)";
			SelectReportDepartmentsTotalQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME%";
			SelectReportNewDepartmentsQuery =
				"SELECT COUNT(*) FROM %SCHEMA%.%TABLENAME% WHERE CreatedOn >= %STARTDATE% AND CreatedOn <= %ENDDATE%";
			UpdateUserDispatchesAsSentQuery = @"
					UPDATE Calls
					SET DispatchCount = (DispatchCount + 1),
						  LastDispatchedOn = timezone('utc', now())
					WHERE CallId = %CALLID%;

					UPDATE CallDispatches
					SET DispatchCount = (DispatchCount + 1),
						  LastDispatchedOn = timezone('utc', now())
					WHERE CallId = %CALLID% AND %USERIDS% LIKE '%|' || UserId || '|%'";
			SelectCallProtocolsByCallIdQuery = @"
					SELECT %SCHEMA%.%CALLPROTOCOLSTABLE%.*, %SCHEMA%.%DISPATCHPROTOCOLSTABLE%.*
					FROM  %SCHEMA%.%CALLPROTOCOLSTABLE%
					INNER JOIN %SCHEMA%.%DISPATCHPROTOCOLSTABLE% ON %SCHEMA%.%DISPATCHPROTOCOLSTABLE%.DispatchProtocolId = %SCHEMA%.%CALLPROTOCOLSTABLE%.DispatchProtocolId
					WHERE CallId = %CALLID%";
			SelectAllCallDispatchesByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectCallAttachmentByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectAllCallGroupDispsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectAllCallUnitDispsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectOpenCallUnitDispatchesForUnitQuery = @"
					SELECT cdu.*
					FROM %SCHEMA%.%CALLDISPATCHUNITSTABLE% cdu
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cdu.CallId
					WHERE c.DepartmentId = %DID% AND c.State = 0 AND c.IsDeleted = false
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%)
						AND cdu.UnitId = %UNITID% AND cdu.ReleasedOn IS NULL";
			SelectOpenCallUnitDispatchesForDepartmentQuery = @"
					SELECT cdu.*
					FROM %SCHEMA%.%CALLDISPATCHUNITSTABLE% cdu
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cdu.CallId
					WHERE c.DepartmentId = %DID% AND c.State = 0 AND c.IsDeleted = false
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%)
						AND cdu.ReleasedOn IS NULL";
			SelectOpenCallDispatchesForUserQuery = @"
					SELECT cd.CallId, COALESCE(cd.LastDispatchedOn, cd.DispatchedOn) AS DispatchedOn, false AS Paged
					FROM %SCHEMA%.%CALLDISPATCHESTABLE% cd
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cd.CallId
					WHERE c.DepartmentId = %DID% AND c.State = 0 AND c.IsDeleted = false
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%)
						AND cd.UserId = %USERID% AND NOT EXISTS (SELECT 1 FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = c.CallId AND CAST(r.UserId AS citext) = CAST(cd.UserId AS citext))
					UNION ALL
					SELECT cg.CallId, COALESCE(cg.LastDispatchedOn, cg.DispatchedOn), true
					FROM %SCHEMA%.%CALLDISPATCHGROUPSTABLE% cg
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cg.CallId
					INNER JOIN %SCHEMA%.%DEPARTMENTGROUPMEMBERSTABLE% gm ON gm.DepartmentGroupId = cg.DepartmentGroupId
					WHERE c.DepartmentId = %DID% AND c.State = 0 AND c.IsDeleted = false
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%)
						AND gm.UserId = %USERID% AND NOT EXISTS (SELECT 1 FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = c.CallId AND CAST(r.UserId AS citext) = CAST(gm.UserId AS citext))
					UNION ALL
					SELECT cr.CallId, COALESCE(cr.LastDispatchedOn, cr.DispatchedOn), true
					FROM %SCHEMA%.%CALLDISPATCHROLESTABLE% cr
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cr.CallId
					INNER JOIN %SCHEMA%.%PERSONNELROLEUSERSTABLE% ru ON ru.PersonnelRoleId = cr.RoleId
					WHERE c.DepartmentId = %DID% AND c.State = 0 AND c.IsDeleted = false
						AND (c.HasBeenDispatched = true OR c.DispatchOn IS NULL OR c.DispatchOn <= %NOW%)
						AND ru.UserId = %USERID% AND NOT EXISTS (SELECT 1 FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = c.CallId AND CAST(r.UserId AS citext) = CAST(ru.UserId AS citext))";
			SelectCallUnitDispatchesForCallsInRangeQuery = @"
					SELECT cdu.*
					FROM %SCHEMA%.%CALLDISPATCHUNITSTABLE% cdu
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cdu.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %STARTDATE% AND c.LoggedOn <= %ENDDATE%";
			SelectCallDispatchesForCallsInRangeQuery = @"
					SELECT cd.*
					FROM %SCHEMA%.%CALLDISPATCHESTABLE% cd
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cd.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %STARTDATE% AND c.LoggedOn <= %ENDDATE%";
			SelectCallDispatchGroupsForCallsInRangeQuery = @"
					SELECT cg.*
					FROM %SCHEMA%.%CALLDISPATCHGROUPSTABLE% cg
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cg.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %STARTDATE% AND c.LoggedOn <= %ENDDATE%";
			SelectCallDispatchRolesForCallsInRangeQuery = @"
					SELECT cr.*
					FROM %SCHEMA%.%CALLDISPATCHROLESTABLE% cr
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cr.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %STARTDATE% AND c.LoggedOn <= %ENDDATE%";
			SelectUnitDispatchWindowsQuery = @"
					SELECT cdu.CallId, cdu.UnitId, cdu.DispatchedOn, c.LoggedOn, c.ClosedOn, cdu.ReleasedOn
					FROM %SCHEMA%.%CALLDISPATCHUNITSTABLE% cdu
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cdu.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %LOGGEDFROM% AND c.LoggedOn <= %ENDDATE%
						AND cdu.DispatchedOn >= %STARTDATE% AND cdu.DispatchedOn <= %ENDDATE%";
			SelectPersonnelDispatchWindowsQuery = @"
					SELECT cd.CallId, CAST(cd.UserId AS text) AS UserId, cd.DispatchedOn, c.LoggedOn, c.ClosedOn, false AS Paged, (SELECT MAX(r.ReleasedOn) FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = cd.CallId AND CAST(r.UserId AS citext) = CAST(cd.UserId AS citext)) AS ReleasedOn
					FROM %SCHEMA%.%CALLDISPATCHESTABLE% cd
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cd.CallId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %LOGGEDFROM% AND c.LoggedOn <= %ENDDATE%
						AND cd.DispatchedOn >= %STARTDATE% AND cd.DispatchedOn <= %ENDDATE%
					UNION ALL
					SELECT cg.CallId, CAST(gm.UserId AS text), cg.DispatchedOn, c.LoggedOn, c.ClosedOn, true, (SELECT MAX(r.ReleasedOn) FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = cg.CallId AND CAST(r.UserId AS citext) = CAST(gm.UserId AS citext))
					FROM %SCHEMA%.%CALLDISPATCHGROUPSTABLE% cg
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cg.CallId
					INNER JOIN %SCHEMA%.%DEPARTMENTGROUPMEMBERSTABLE% gm ON gm.DepartmentGroupId = cg.DepartmentGroupId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %LOGGEDFROM% AND c.LoggedOn <= %ENDDATE%
						AND cg.DispatchedOn >= %STARTDATE% AND cg.DispatchedOn <= %ENDDATE%
					UNION ALL
					SELECT cr.CallId, CAST(ru.UserId AS text), cr.DispatchedOn, c.LoggedOn, c.ClosedOn, true, (SELECT MAX(r.ReleasedOn) FROM %SCHEMA%.CallPersonnelReleases r WHERE r.CallId = cr.CallId AND CAST(r.UserId AS citext) = CAST(ru.UserId AS citext))
					FROM %SCHEMA%.%CALLDISPATCHROLESTABLE% cr
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cr.CallId
					INNER JOIN %SCHEMA%.%PERSONNELROLEUSERSTABLE% ru ON ru.PersonnelRoleId = cr.RoleId
					WHERE c.DepartmentId = %DID% AND c.IsDeleted = false AND c.LoggedOn >= %LOGGEDFROM% AND c.LoggedOn <= %ENDDATE%
						AND cr.DispatchedOn >= %STARTDATE% AND cr.DispatchedOn <= %ENDDATE%";
			SelectAllCallRoleDispsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			SelectCallNotesByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID%";
			CallVideoFeedsTable = "CallVideoFeeds";
			SelectCallVideoFeedsByCallIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CallId = %CALLID% AND IsDeleted = false";
			SelectCallVideoFeedsByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND IsDeleted = false";
			SelectCallYearsByDeptQuery = @"
					SELECT extract(year from c.LoggedOn)
					FROM Calls c WHERE c.DepartmentId = %DID%
					group by 1
					ORDER BY 1 DESC";
			SelectAllClosedCallsByDidYearQuery = @"
					SELECT * FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND IsDeleted = false AND State > 0 AND State <> 8 AND LoggedOn >= %YEARSTART% AND LoggedOn < %YEAREND%
					ORDER BY LoggedOn DESC";
			SelectNonDispatchedScheduledCallsByDateQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE (HasBeenDispatched = false OR (HasBeenDispatched = true AND DispatchClaimedOn < %STALEBEFORE%)) AND IsDeleted = false AND DispatchOn IS NOT NULL AND DispatchOn >= %STARTDATE% AND DispatchOn <= %ENDDATE%";
			SelectNonDispatchedScheduledCallsByDidQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE HasBeenDispatched = false AND IsDeleted = false AND State = 0 AND DepartmentId = %DID%";
			SelectPendingCallsByDidQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE IsDeleted = false AND State = 8 AND DepartmentId = %DID%";
			SelectActiveCallsWithCheckInTimersForUserQuery = @"
					SELECT DISTINCT c.*
					FROM %SCHEMA%.%TABLENAME% c
					INNER JOIN %SCHEMA%.%CALLDISPATCHTABLE% cd ON cd.CallId = c.CallId
					WHERE cd.UserId = %USERID%
					  AND c.DepartmentId = %DID%
					  AND c.CheckInTimersEnabled = true
					  AND c.State = 0
					  AND NOT EXISTS (SELECT 1 FROM %SCHEMA%.CallPersonnelReleases pr WHERE pr.CallId = c.CallId AND CAST(pr.UserId AS citext) = CAST(cd.UserId AS citext))";
			SelectCallsByContactQuery= @"
					SELECT %SCHEMA%.%CALLSTABLE%.*
					FROM %SCHEMA%.%CALLSTABLE%
					INNER JOIN %SCHEMA%.%CALLCONTACTSTABLE% ON %SCHEMA%.%CALLCONTACTSTABLE%.CallId = %SCHEMA%.%CALLSTABLE%.CallId
					WHERE %SCHEMA%.%CALLCONTACTSTABLE%.ContactId = %CONTACTID% AND %SCHEMA%.%CALLSTABLE%.IsDeleted = false AND %SCHEMA%.%CALLSTABLE%.DepartmentId = %DID%";
			SelectFlaggedCallNotesByDepartmentIdQuery = @"
					SELECT cn.*
					FROM %SCHEMA%.%CALLNOTESTABLE% cn
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = cn.CallId
					WHERE cn.IsFlagged = true AND c.DepartmentId = %DID%
					ORDER BY cn.FlaggedOn DESC";
			SelectFlaggedCallImagesByDepartmentIdQuery = @"
					SELECT ca.*
					FROM %SCHEMA%.%CALLATTACHMENTSTABLE% ca
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = ca.CallId
					WHERE ca.IsFlagged = true AND ca.CallAttachmentType = 2 AND c.DepartmentId = %DID%
					ORDER BY ca.FlaggedOn DESC";
			SelectFlaggedCallFilesByDepartmentIdQuery = @"
					SELECT ca.*
					FROM %SCHEMA%.%CALLATTACHMENTSTABLE% ca
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON c.CallId = ca.CallId
					WHERE ca.IsFlagged = true AND ca.CallAttachmentType IN (1, 3, 4) AND c.DepartmentId = %DID%
					ORDER BY ca.FlaggedOn DESC";
			#endregion Calls

			#region Department Groups

			DepartmentGroupsTable = "DepartmentGroups";
			DepartmentGroupMembersTable = "DepartmentGroupMembers";
			//SelectGroupMembersByGroupIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentGroupId = %GROUPID%";

			SelectGroupMembersByGroupIdQuery = @"
					SELECT dgm.*
					FROM %SCHEMA%.%GROUPMEMBERSSTABLE% dgm
					INNER JOIN %SCHEMA%.%GROUPSTABLE% dg ON dg.DepartmentGroupId =  dgm.DepartmentGroupId
					INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSTABLE% dm ON dm.UserId = dgm.UserId AND dm.DepartmentId = dg.DepartmentId
					WHERE dgm.DepartmentGroupId = %GROUPID% AND dm.IsDisabled = false AND dm.IsDeleted = false";

			SelectGroupMembersByUserDidQuery = @"
					SELECT dgm.*, dg.*
					FROM %SCHEMA%.%GROUPMEMBERSSTABLE% dgm
					INNER JOIN %SCHEMA%.%GROUPSTABLE% dg ON dg.DepartmentGroupId =  dgm.DepartmentGroupId
					WHERE dgm.UserId = %USERID% AND dgm.DepartmentId = %DID%";
			SelectAllGroupsByDidQuery = @"
					SELECT dg.*, dgm.*
					FROM %SCHEMA%.%GROUPSTABLE% dg
					LEFT JOIN (SELECT dgm1.*
						FROM %SCHEMA%.%GROUPMEMBERSSTABLE% dgm1
						INNER JOIN %SCHEMA%.%DEPARTMENTMEMBERSSTABLE% dm ON dgm1.UserId = dm.UserId
						WHERE dm.IsDeleted = false AND dm.DepartmentId = %DID%) AS dgm ON dgm.DepartmentGroupId = dg.DepartmentGroupId
					WHERE dg.DepartmentId = %DID%";
			SelectAllGroupsByParentIdQuery = @"
					SELECT %SCHEMA%.%GROUPSTABLE%.*, %SCHEMA%.%GROUPMEMBERSSTABLE%.*
					FROM %SCHEMA%.%GROUPSTABLE%
					LEFT JOIN %SCHEMA%.%GROUPMEMBERSSTABLE% ON %SCHEMA%.%GROUPMEMBERSSTABLE%.DepartmentGroupId =  %SCHEMA%.%GROUPSTABLE%.DepartmentGroupId
					WHERE ParentDepartmentGroupId = %GROUPID%";
			SelectGroupByDispatchCodeQuery = @"
					SELECT %SCHEMA%.%GROUPSTABLE%.*, %SCHEMA%.%GROUPMEMBERSSTABLE%.*
					FROM %SCHEMA%.%GROUPSTABLE%
					LEFT JOIN %SCHEMA%.%GROUPMEMBERSSTABLE% ON %SCHEMA%.%GROUPMEMBERSSTABLE%.DepartmentGroupId =  %SCHEMA%.%GROUPSTABLE%.DepartmentGroupId
					WHERE DispatchEmail = %CODE%::citext";
			SelectGroupByMessageCodeQuery = @"
					SELECT %SCHEMA%.%GROUPSTABLE%.*, %SCHEMA%.%GROUPMEMBERSSTABLE%.*
					FROM %SCHEMA%.%GROUPSTABLE%
					LEFT JOIN %SCHEMA%.%GROUPMEMBERSSTABLE% ON %SCHEMA%.%GROUPMEMBERSSTABLE%.DepartmentGroupId =  %SCHEMA%.%GROUPSTABLE%.DepartmentGroupId
					WHERE MessageEmail = %CODE%::citext";
			SelectGroupByGroupIdQuery = @"
					SELECT dg.*, dgm.*
					FROM %SCHEMA%.%GROUPSTABLE% dg
					LEFT JOIN %SCHEMA%.%GROUPMEMBERSSTABLE% dgm ON dgm.DepartmentGroupId = dg.DepartmentGroupId
					WHERE dg.DepartmentGroupId = %GROUPID%";
			DeleteGroupMembersByGroupIdDidQuery = @"
					DELETE FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND DepartmentGroupId = %ID%";
			SelectGroupAdminsByDidQuery = @"
					SELECT dgm.*, dg.*
					FROM %SCHEMA%.%GROUPMEMBERSSTABLE% dgm
					INNER JOIN %SCHEMA%.%GROUPSTABLE% dg ON dg.DepartmentGroupId =  dgm.DepartmentGroupId
					WHERE dgm.IsAdmin = true AND dgm.DepartmentId = %DID%";
			#endregion Department Groups

			#region Payments

			PaymentsTable = "Payments";
			SelectGetDepartmentPlanCountsQuery = @"
					SELECT
					(SELECT COUNT(*) FROM DepartmentMembers dm WHERE dm.DepartmentId = %DID% AND IsDisabled = false AND IsDeleted = false) AS UsersCount,
					(SELECT COUNT(*) FROM DepartmentGroups dg WHERE dg.DepartmentId = %DID%) AS GroupsCount,
					(SELECT COUNT(*) FROM Units u WHERE u.DepartmentId = %DID% AND u.IsDeleted = false) AS UnitsCount";
			SelectPaymentByTransactionIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE TransactionId = %TRANSACTIONID%";
			SelectPaymentsByDIdQuery = @"
					SELECT pa.*, pl.*
					FROM %SCHEMA%.%PAYMENTSTSTABLE% pa
					LEFT JOIN %SCHEMA%.%PLANSTABLE% pl ON pl.PlanId = pa.PlanId
					WHERE pa.DepartmentId = %DID%";
			SelectPaymentByIdQuery = @"
					SELECT pa.*, pl.*
					FROM %SCHEMA%.%PAYMENTSTSTABLE% pa
					LEFT JOIN %SCHEMA%.%PLANSTABLE% pl ON pl.PlanId = pa.PlanId
					WHERE pa.PaymentId = %PAYMENTID%";

			#endregion Payments

			#region User States

			UserStatesTable = "UserStates";
			SelectLatestUserStatesByDidQuery =
				@"SELECT us.* FROM %SCHEMA%.%TABLENAME% us
				INNER JOIN (
					SELECT MAX(UserStateId) AS LatestId FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND Timestamp >= %TIMESTAMP%
					GROUP BY UserId
				) latest ON latest.LatestId = us.UserStateId";
			SelectUserStatesByUserIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID%";
			SelectLastUserStatesByUserIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID% ORDER BY UserStateId DESC limit 1";
			SelectPreviousUserStatesByUserIdQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE UserId = %USERID% AND UserStateId < %USERSTATEID% ORDER BY UserStateId DESC limit 1";
			SelectUserStatesByDIdDateRangeQuery =
				"SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DID% AND Timestamp >= %STARTDATE% AND Timestamp <= %ENDDATE%";

			#endregion User States

			#region Plans

			PlansTable = "Plans";
			PlanLimitsTable = "PlanLimits";
			SelectPlanByPlanIdQuery = @"
					SELECT p.*, pl.*
					FROM %SCHEMA%.%PLANSTABLE% p
					INNER JOIN %SCHEMA%.%PLANLIMITS% pl ON pl.PlanId = p.PlanId
					WHERE p.PlanId = %PLANID%";

			#endregion Plans

			#region Mapping

			PoisTableName = "Pois";
			POITypesTableName = "POITypes";
			SelectPoiTypesByDIdQuery = @"
					SELECT pt.*, p.*
					FROM %SCHEMA%.%POITYPESTABLE% pt
					LEFT JOIN %SCHEMA%.%POISTABLE% p ON pt.PoiTypeId = p.PoiTypeId
					WHERE pt.DepartmentId = %DID%";
			SelectPoiTypeByIdQuery = @"
					SELECT pt.*, p.*
					FROM %SCHEMA%.%POITYPESTABLE% pt
					LEFT JOIN %SCHEMA%.%POISTABLE% p ON pt.PoiTypeId = p.PoiTypeId
					WHERE pt.PoiTypeId = %POITYPEID%";

			#endregion Mapping

			#region Notes

			NotesTableName = "Notes";
			SelectNotesByDIdQuery = @"
					SELECT n.*, d.*
					FROM %SCHEMA%.%NOTESTABLE% n
					INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON d.DepartmentId = n.DepartmentId
					WHERE n.DepartmentId = %DID%";

			#endregion Notes

			#region Forms

			FormsTable = "Forms";
			FormAutomationsTable = "FormAutomations";
			SelectFormByIdQuery = @"
					SELECT f.*, fa.*
					FROM %SCHEMA%.%FORMSTABLE% f
					LEFT OUTER JOIN %SCHEMA%.%FORMAUTOMATIONSTABLE% fa ON fa.FormId = f.FormId
					WHERE f.FormId = %FORMID%";
			SelectFormsByDIdQuery = @"
					SELECT f.*, fa.*
					FROM %SCHEMA%.%FORMSTABLE% f
					LEFT OUTER JOIN %SCHEMA%.%FORMAUTOMATIONSTABLE% fa ON fa.FormId = f.FormId
					WHERE f.DepartmentId = %DID% AND IsDeleted = false";
			SelectFormAutomationsByFormIdQuery = @"
					SELECT fa.*
					FROM %SCHEMA%.%FORMAUTOMATIONSTABLE% fa
					WHERE fa.FormId = %FORMID%";
			SelectNonDeletedFormsByDIdQuery = @"
					SELECT f.*, fa.*
					FROM %SCHEMA%.%FORMSTABLE% f
					LEFT OUTER JOIN %SCHEMA%.%FORMAUTOMATIONSTABLE% fa ON fa.FormId = f.FormId
					WHERE f.IsDeleted = false AND f.DepartmentId = %DID%";
			UpdateFormsToEnableQuery = @"
					UPDATE Forms
					SET IsActive = true
					WHERE FormId = %FORMID%";
			UpdateFormsToDisableQuery = @"
					UPDATE Forms
					SET IsActive = false
					WHERE FormId = %FORMID%";

			#endregion Forms

			#region Voice

			DepartmentVoiceTableName = "DepartmentVoices";
			DepartmentVoiceChannelsTableName = "DepartmentVoiceChannels";
			DepartmentVoiceUsersTableName = "DepartmentVoiceUsers";
			SelectVoiceByDIdQuery = @"
					SELECT dv.*, dvc.*
					FROM %SCHEMA%.%DEPARTMENTVOICETABLE% dv
					LEFT OUTER JOIN %SCHEMA%.%DEPARTMENTVOICECHANNELSTABLE% dvc ON dv.DepartmentVoiceId = dvc.DepartmentVoiceId
					WHERE dv.DepartmentId = %DID%";
			SelectVoiceChannelsByVoiceIdQuery = @"
					SELECT dvc.*
					FROM %SCHEMA%.%DEPARTMENTVOICECHANNELSTABLE% dvc
					WHERE dvc.DepartmentVoiceId = %VOICEID%";
			SelectVoiceUserByUserIdQuery = @"
					SELECT dvu.*
					FROM %SCHEMA%.%DEPARTMENTVOICEUSERSSTABLE% dvu
					WHERE dvu.UserId = %USERID%";
			SelectVoiceChannelsByDIdQuery = @"
					SELECT dvc.*
					FROM %SCHEMA%.%DEPARTMENTVOICECHANNELSTABLE% dvc
					WHERE dvc.DepartmentId = %DID%";

			#endregion Voice

			#region Unit States
			SelectUnitStatesByUnitInDateRangeQuery = @"
					SELECT us.*, u.*
					FROM %SCHEMA%.%UNITSTATESTABLE% us
					INNER JOIN %SCHEMA%.%UNITSTABLE% u ON u.UnitId = us.UnitId
					WHERE us.UnitId = %UNITID% AND us.Timestamp >= %STARTDATE% AND us.Timestamp <= %ENDDATE%";
			#endregion Unit States

			#region Workshifts
			WorkshiftsTable = "Workshifts";
			WorkshiftDaysTable = "WorkshiftDays";
			WorkshiftEntitiesTable = "WorkshiftEntities";
			WorkshiftFillsTable = "WorkshiftFills";
			SelectAllWorkshiftsAndDaysByDidQuery = @"
					SELECT ws.*, wsd.*
					FROM %SCHEMA%.%WORKSHIFTSTABLE% ws
					LEFT OUTER JOIN %SCHEMA%.%WORKSHIFTDAYSTABLE% wsd ON ws.WorkshiftId = wsd.WorkshiftId
					WHERE ws.DepartmentId = %DID%";
			SelectWorkshiftByIdQuery = @"
					SELECT ws.*, wsd.*
					FROM %SCHEMA%.%WORKSHIFTSTABLE% ws
					LEFT OUTER JOIN %SCHEMA%.%WORKSHIFTDAYSTABLE% wsd ON ws.WorkshiftId = wsd.WorkshiftId
					WHERE ws.WorkshiftId = %ID%";
			SelectWorkshiftEntitiesByWorkshiftIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%WORKSHIFTENTITIESTABLE%
					WHERE WorkshiftId = %ID%";
			SelectWorkshiftFillsByWorkshiftIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%WORKSHIFTFILLSTABLE%
					WHERE WorkshiftId = %ID%";
			#endregion Workshifts

			#region CallReferences
			CallReferencesTable = "CallReferences";
			SelectAllCallReferencesBySourceCallIdQuery = @"
					SELECT cr.*, c.*
					FROM %SCHEMA%.%CALLREFERENCESTABLE% cr
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON cr.TargetCallId = c.CallId
					WHERE cr.SourceCallId = %CALLID%";
			SelectAllCallReferencesByTargetCallIdQuery = @"
					SELECT cr.*, c.*
					FROM %SCHEMA%.%CALLREFERENCESTABLE% cr
					INNER JOIN %SCHEMA%.%CALLSTABLE% c ON cr.SourceCallId = c.CallId
					WHERE cr.TargetCallId = %CALLID%";
			#endregion CallReferences

			#region Scheduled Tasks

			ScheduledTasksTable = "ScheduledTasks";
			SelectAllUpcomingOrRecurringReportTasksQuery = @"
					SELECT st.*, d.TimeZone as DepartmentTimeZone, u.Email as UserEmailAddress
					FROM %SCHEMA%.%SCHEDULEDTASKSTABLE% st
					INNER JOIN %SCHEMA%.%DEPARTMENTSTABLE% d ON st.DepartmentId = d.DepartmentId
					INNER JOIN %SCHEMA%.%ASPNETUSERSTABLE% u ON st.UserId = u.Id
					WHERE st.Active = true AND st.TaskType = 3 AND (st.ScheduleType <> 1 OR st.SpecifcDate > %DATETIME%) AND st.DepartmentId != 0
			";

			#endregion Scheduled Tasks

			#region Contacts
			ContactsTableName = "Contacts";
			ContactAssociationsTableName = "ContactAssociations";
			ContactCategoriesTableName = "ContactCategories";
			ContactNotesTableName = "ContactNotes";
			ContactNoteTypesTableName = "ContactNoteTypes";
			CallContactTableName = "CallContacts";
			SelectContactsByCategoryIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE ContactCategoryId = %CATEGORYID% AND DepartmentId = %DID%";
			SelectContactNotesByContactIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE ContactId = %CONTACTID%";
			SelectAllCallContactsByCallIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE CallId = %CALLID%";
			#endregion Contacts

			#region IndoorMaps
			IndoorMapsTableName = "IndoorMaps";
			IndoorMapFloorsTableName = "IndoorMapFloors";
			IndoorMapZonesTableName = "IndoorMapZones";
			SelectIndoorMapsByDepartmentIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND IsDeleted = false";
			SelectIndoorMapFloorsByMapIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE IndoorMapId = %MAPID% AND IsDeleted = false
					ORDER BY FloorOrder";
			SelectIndoorMapZonesByFloorIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE IndoorMapFloorId = %FLOORID% AND IsDeleted = false";
			SearchIndoorMapZonesQuery = @"
					SELECT z.*
					FROM %SCHEMA%.indoormapzones z
					INNER JOIN %SCHEMA%.indoormapfloors f ON z.IndoorMapFloorId = f.IndoorMapFloorId
					INNER JOIN %SCHEMA%.indoormaps m ON f.IndoorMapId = m.IndoorMapId
					WHERE m.DepartmentId = %DID%
					AND z.IsSearchable = true
					AND z.IsDeleted = false
					AND f.IsDeleted = false
					AND m.IsDeleted = false
					AND z.Name ILIKE '%' || %TERM% || '%'";
			#endregion IndoorMaps

			#region CustomMaps
			CustomMapTilesTableName = "CustomMapTiles";
			CustomMapImportsTableName = "CustomMapImports";
			SelectCustomMapTileQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE CustomMapLayerId = %LAYERID% AND ZoomLevel = %ZOOM% AND TileX = %TX% AND TileY = %TY%";
			SelectCustomMapTilesForLayerQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE CustomMapLayerId = %LAYERID%";
			DeleteCustomMapTilesForLayerQuery = @"
					DELETE FROM %SCHEMA%.%TABLENAME%
					WHERE CustomMapLayerId = %LAYERID%";
			SelectCustomMapImportsForMapQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE CustomMapId = %MAPID%
					ORDER BY ImportedOn DESC";
			SelectPendingCustomMapImportsQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE Status = 0
					ORDER BY ImportedOn";
			#endregion CustomMaps

			#region Routes
			RoutePlansTableName = "RoutePlans";
			RouteStopsTableName = "RouteStops";
			RouteSchedulesTableName = "RouteSchedules";
			RouteInstancesTableName = "RouteInstances";
			RouteInstanceStopsTableName = "RouteInstanceStops";
			RouteDeviationsTableName = "RouteDeviations";

			SelectRoutePlansByDepartmentIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND IsDeleted = false";
			SelectRoutePlansByUnitIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE UnitId = %UNITID% AND IsDeleted = false";
			SelectActiveRoutePlansByDepartmentIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND RouteStatus = 1 AND IsDeleted = false";
			SelectRouteStopsByRoutePlanIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE RoutePlanId = %RPID% AND IsDeleted = false
					ORDER BY StopOrder";
			SelectRouteStopsByCallIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE CallId = %CALLID% AND IsDeleted = false";
			SelectRouteStopsByContactIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE ContactId = %CONTACTID% AND IsDeleted = false";
			SelectRouteSchedulesByRoutePlanIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE RoutePlanId = %RPID%";
			SelectActiveSchedulesDueQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE IsActive = true AND EffectiveFrom <= %ASOF%
					AND (EffectiveTo IS NULL OR EffectiveTo >= %ASOF%)";
			SelectRouteInstancesByDepartmentIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID%
					ORDER BY AddedOn DESC";
			SelectActiveRouteInstancesByUnitIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE UnitId = %UNITID% AND Status = 1";
			SelectRouteInstancesByRoutePlanIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE RoutePlanId = %RPID%
					ORDER BY AddedOn DESC";
			SelectRouteInstancesByDateRangeQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID%
					AND AddedOn >= %STARTDATE% AND AddedOn <= %ENDDATE%
					ORDER BY AddedOn DESC";
			SelectRouteInstanceStopsByRouteInstanceIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE RouteInstanceId = %RIID%
					ORDER BY StopOrder";
			SelectRouteDeviationsByRouteInstanceIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE RouteInstanceId = %RIID%
					ORDER BY DetectedOn DESC";
			SelectUnacknowledgedRouteDeviationsByDepartmentQuery = @"
					SELECT d.*
					FROM %SCHEMA%.RouteDeviations d
					INNER JOIN %SCHEMA%.RouteInstances i ON d.RouteInstanceId = i.RouteInstanceId
					WHERE i.DepartmentId = %DID% AND d.IsAcknowledged = false
					ORDER BY d.DetectedOn DESC";
			#endregion Routes

			#region CheckIns
			CheckInTimerConfigsTableName = "CheckInTimerConfigs";
			CheckInTimerOverridesTableName = "CheckInTimerOverrides";
			CheckInRecordsTableName = "CheckInRecords";

			SelectCheckInTimerConfigsByDepartmentIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID%";
			SelectCheckInTimerConfigByDepartmentAndTargetQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID% AND TimerTargetType = %TTT%
				AND (UnitTypeId = %UTID% OR (%UTID% IS NULL AND UnitTypeId IS NULL))";
			SelectCheckInTimerOverridesByDepartmentIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID%";
			SelectMatchingCheckInTimerOverridesQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID% AND IsEnabled = true
				AND (CallTypeId = %CTID% OR CallTypeId IS NULL)
				AND (CallPriority = %CPRI% OR CallPriority IS NULL)";
			SelectCheckInRecordsByCallIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CallId = %CALLID%
				ORDER BY Timestamp DESC";
			SelectLastCheckInForUserOnCallQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CallId = %CALLID% AND UserId = %UID%
				ORDER BY Timestamp DESC
				LIMIT 1";
			SelectLastCheckInForUnitOnCallQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CallId = %CALLID% AND UnitId = %UNITID%
				ORDER BY Timestamp DESC
				LIMIT 1";
			SelectCheckInRecordsByDepartmentIdAndDateRangeQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID%
				AND Timestamp >= %STARTDATE% AND Timestamp <= %ENDDATE%
				ORDER BY Timestamp DESC";
			#endregion CheckIns

			#region RunCards
			RunCardsTableName = "RunCards";
			RunCardTriggersTableName = "RunCardTriggers";
			RunCardAlarmLevelsTableName = "RunCardAlarmLevels";
			RunCardUnitRequirementsTableName = "RunCardUnitRequirements";
			RunCardRoleRequirementsTableName = "RunCardRoleRequirements";
			RunCardAvailabilitySelectionsTableName = "RunCardAvailabilitySelections";
			StationCoverageRequirementsTableName = "StationCoverageRequirements";

			SelectRunCardTriggersByRunCardIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE RunCardId = %RCID%";
			SelectRunCardTriggersByDepartmentIdQuery = @"
				SELECT t.*
				FROM %SCHEMA%.RunCardTriggers t
				INNER JOIN %SCHEMA%.RunCards rc ON t.RunCardId = rc.RunCardId
				WHERE rc.DepartmentId = %DID%";
			SelectRunCardAlarmLevelsByRunCardIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE RunCardId = %RCID%
				ORDER BY AlarmLevel ASC";
			SelectRunCardUnitRequirementsByRunCardIdQuery = @"
				SELECT r.*
				FROM %SCHEMA%.RunCardUnitRequirements r
				INNER JOIN %SCHEMA%.RunCardAlarmLevels l ON r.RunCardAlarmLevelId = l.RunCardAlarmLevelId
				WHERE l.RunCardId = %RCID%
				ORDER BY r.SortOrder ASC";
			SelectRunCardRoleRequirementsByRunCardIdQuery = @"
				SELECT r.*
				FROM %SCHEMA%.RunCardRoleRequirements r
				INNER JOIN %SCHEMA%.RunCardAlarmLevels l ON r.RunCardAlarmLevelId = l.RunCardAlarmLevelId
				WHERE l.RunCardId = %RCID%
				ORDER BY r.SortOrder ASC";
			SelectRunCardAvailabilitySelectionsByRunCardIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE RunCardId = %RCID%";
			SelectLastUnitDispatchTimesByDepartmentQuery = @"
				SELECT du.UnitId, MAX(du.DispatchedOn) AS LastDispatchedOn
				FROM %SCHEMA%.CallDispatchUnits du
				INNER JOIN %SCHEMA%.Calls c ON du.CallId = c.CallId
				WHERE c.DepartmentId = %DID% AND du.DispatchedOn IS NOT NULL
				GROUP BY du.UnitId";
			SelectLastUserDispatchTimesByDepartmentQuery = @"
				SELECT d.UserId, MAX(d.DispatchedOn) AS LastDispatchedOn
				FROM %SCHEMA%.CallDispatches d
				INNER JOIN %SCHEMA%.Calls c ON d.CallId = c.CallId
				WHERE c.DepartmentId = %DID% AND d.DispatchedOn IS NOT NULL
				GROUP BY d.UserId";
			RunCardActivationsTableName = "RunCardActivations";
			SelectRunCardActivationsByCallIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CallId = %CALLID%
				ORDER BY CreatedOn DESC";
			#endregion RunCards

			#region CalendarItemCheckIns
			CalendarItemCheckInsTableName = "CalendarItemCheckIns";
			SelectCalendarItemCheckInByItemAndUserQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CalendarItemId = %CALITEMID% AND UserId = %USERID%
				LIMIT 1";
			SelectCalendarItemCheckInsByItemIdQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE CalendarItemId = %CALITEMID%
				ORDER BY CheckInTime DESC";
			SelectCalendarItemCheckInsByDeptDateRangeQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE DepartmentId = %DID%
				AND CheckInTime >= %STARTDATE% AND CheckInTime <= %ENDDATE%
				ORDER BY CheckInTime DESC";
			SelectCalendarItemCheckInsByUserDateRangeQuery = @"
				SELECT *
				FROM %SCHEMA%.%TABLENAME%
				WHERE UserId = %USERID% AND DepartmentId = %DID%
				AND CheckInTime >= %STARTDATE% AND CheckInTime <= %ENDDATE%
				ORDER BY CheckInTime DESC";
			#endregion CalendarItemCheckIns

			#region CommunicationTests
			CommunicationTestsTable = "CommunicationTests";
			CommunicationTestRunsTable = "CommunicationTestRuns";
			CommunicationTestResultsTable = "CommunicationTestResults";
			CommunicationTestTargetsTable = "CommunicationTestTargets";
			SelectActiveCommTestsByScheduleTypeQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Active = true AND ScheduleType = %SCHEDULETYPE%";
			SelectCommTestTargetsByTestIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommunicationTestId = %COMMTESTID%";
			SelectCommTestRunsByTestIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommunicationTestId = %COMMTESTID% ORDER BY StartedOn DESC";
			SelectCommTestRunByRunCodeQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE RunCode = %RUNCODE%::citext LIMIT 1";
			SelectOpenCommTestRunsQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Status IN (0, 1, 2)";
			SelectCommTestResultsByRunIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommunicationTestRunId = %RUNID%";
			SelectCommTestResultByResponseTokenQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ResponseToken = %TOKEN%::citext LIMIT 1";
			#endregion CommunicationTests

			#region Commands
			CommandDefinitionRolesTable = "CommandDefinitionRoles";
			CommandDefinitionRoleUnitTypesTable = "CommandDefinitionRoleUnitTypes";
			CommandDefinitionRolePersonnelRolesTable = "CommandDefinitionRolePersonnelRoles";
			SelectCommandDefinitionRolesByCommandIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommandDefinitionId = %COMMANDDEFINITIONID% ORDER BY SortOrder";
			SelectCmdRoleUnitTypesByCommandIdQuery = "SELECT rut.* FROM %SCHEMA%.%TABLENAME% rut INNER JOIN %SCHEMA%.%ROLESTABLE% r ON r.CommandDefinitionRoleId = rut.CommandDefinitionRoleId WHERE r.CommandDefinitionId = %COMMANDDEFINITIONID%";
			SelectCmdRoleUnitTypesByRoleIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommandDefinitionRoleId = %COMMANDDEFINITIONROLEID%";
			SelectCmdRolePersonnelRolesByCommandIdQuery = "SELECT rpr.* FROM %SCHEMA%.%TABLENAME% rpr INNER JOIN %SCHEMA%.%ROLESTABLE% r ON r.CommandDefinitionRoleId = rpr.CommandDefinitionRoleId WHERE r.CommandDefinitionId = %COMMANDDEFINITIONID%";
			SelectCmdRolePersonnelRolesByRoleIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE CommandDefinitionRoleId = %COMMANDDEFINITIONROLEID%";
			#endregion Commands

			#region WeatherAlerts
			WeatherAlertSourcesTable = "WeatherAlertSources";
			WeatherAlertsTable = "WeatherAlerts";
			WeatherAlertZonesTable = "WeatherAlertZones";
			SelectActiveWeatherAlertSourcesForPollingQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Active = true";
			SelectWeatherAlertSourcesByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID%";
			SelectActiveWeatherAlertsByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND Status = 0";
			SelectWeatherAlertByExternalIdAndSourceIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE ExternalId = %EXTERNALID% AND WeatherAlertSourceId = %SOURCEID% LIMIT 1";
			SelectWeatherAlertsByDepartmentAndSeverityQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND Severity <= %MAXSEVERITY% AND Status = 0";
			SelectActiveWeatherAlertSeverityCountsByDepartmentIdQuery = "SELECT Severity, COUNT(*) AS AlertCount FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND Status = 0 AND Severity <= %MAXSEVERITY% AND (ExpiresUtc IS NULL OR ExpiresUtc > %NOW%) GROUP BY Severity";
			SelectWeatherAlertsByDepartmentAndCategoryQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND AlertCategory = %CATEGORY% AND Status = 0";
			SelectExpiredUnprocessedWeatherAlertsQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE Status = 0 AND ExpiresUtc IS NOT NULL AND ExpiresUtc < NOW() AT TIME ZONE 'UTC'";
			SelectUnnotifiedWeatherAlertsQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE NotificationSent = false AND Status = 0";
			SelectWeatherAlertHistoryByDepartmentQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND FirstSeenUtc >= %STARTDATE% AND FirstSeenUtc <= %ENDDATE% ORDER BY FirstSeenUtc DESC";
			SelectWeatherAlertZonesByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID%";
			SelectActiveWeatherAlertZonesByDepartmentIdQuery = "SELECT * FROM %SCHEMA%.%TABLENAME% WHERE DepartmentId = %DEPARTMENTID% AND IsActive = true";
			DeleteWeatherAlertsBySourceIdQuery = "DELETE FROM %SCHEMA%.%TABLENAME% WHERE WeatherAlertSourceId = %SOURCEID%::citext";
			#endregion WeatherAlerts

			#region User Defined Fields
			UdfDefinitionsTableName = "UdfDefinitions";
			UdfFieldsTableName = "UdfFields";
			UdfFieldValuesTableName = "UdfFieldValues";
			SelectActiveUdfDefinitionByDeptAndTypeQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND EntityType = %ENTITYTYPE% AND IsActive = true";
			SelectUdfDefinitionsByDeptAndTypeQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE DepartmentId = %DID% AND EntityType = %ENTITYTYPE%
					ORDER BY Version DESC";
			SelectUdfFieldsByDefinitionIdQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE UdfDefinitionId = %DEFINITIONID%
					ORDER BY SortOrder ASC";
			SelectUdfFieldValuesByEntityQuery = @"
					SELECT *
					FROM %SCHEMA%.%TABLENAME%
					WHERE EntityType = %ENTITYTYPE% AND EntityId = %ENTITYID% AND UdfDefinitionId = %DEFINITIONID%";
			UpdateUdfDefinitionsToInactiveQuery = @"
					UPDATE %SCHEMA%.%TABLENAME%
					SET IsActive = false
					WHERE DepartmentId = %DID% AND EntityType = %ENTITYTYPE% AND IsActive = true";
			DeleteUdfFieldValuesByEntityAndDefinitionQuery = @"
					DELETE FROM %SCHEMA%.%TABLENAME%
					WHERE EntityType = %ENTITYTYPE% AND EntityId = %ENTITYID% AND UdfDefinitionId = %DEFINITIONID%";
			#endregion User Defined Fields
		}
	}
}
