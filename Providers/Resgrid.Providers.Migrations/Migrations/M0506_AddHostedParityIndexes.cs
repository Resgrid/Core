using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// The secondary indexes the hosted database carries from the Entity Framework era that no migration creates.
	/// <para>
	/// M0001 creates no secondary index in either dialect. The hosted database kept the indexes Entity Framework built
	/// before the move to migrations (IX_DepartmentId, IX_UserId, ... on the foreign-key columns, and a few named ones such
	/// as IX_Calls_DepartmentIdStateIsDeleted), so every database built from the migrations (self-hosted SQL Server, every
	/// PostgreSQL install) lacked them: UserStates by UserId, ActionLogs by UserId, Calls by (DepartmentId, State,
	/// IsDeleted) for the active calls list, the per-department lookups the generic SelectByDepartmentIdQuery runs, and
	/// the by-user deletes in DeleteRepository all scan their tables there.
	/// </para>
	/// <para>
	/// The list was taken on 2026-12-19 from the hosted schema (the nightly ResgridQA restore at M0503): every index on a
	/// column the model maps that no migration (M0504 included) builds with the same leading key columns. Left out: the
	/// Azure automatic-tuning nci_wi_ indexes, EF shadow foreign keys the model does not map (Message_MessageId,
	/// IdentityUser_Id, ...), tables with no entity (Incidents, IncidentLogs) and Jobs(JobType), which JobsService reads
	/// whole. HostedParityIndexTests holds the list against the model.
	/// </para>
	/// <para>
	/// Each index is created only when no index on the table already leads with the same key columns, whatever its name,
	/// so the hosted database (which has all of them under their EF names) builds nothing. IX_Invites_Code is the one name
	/// the hosted database already uses for the very same index, so Down leaves it in place rather than drop an index this
	/// migration may not have built.
	/// </para>
	/// Built ONLINE where the edition supports it (SqlServerOnlineIndex), so writers are not blocked while one builds.
	/// </summary>
	[Migration(506, TransactionBehavior.None)]
	public class M0506_AddHostedParityIndexes : Migration
	{
		/// <summary>Table and key columns, in key order.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("ActionLogs", new[] { "UserId" }),
			("Automations", new[] { "DepartmentId" }),
			("CalendarItemAttendees", new[] { "UserId" }),
			("CalendarItems", new[] { "DepartmentId" }),
			("CalendarItemTypes", new[] { "DepartmentId" }),
			("CallDispatches", new[] { "ActionLogId" }),
			("CallDispatches", new[] { "UserId" }),
			("CallDispatchGroups", new[] { "DepartmentGroupId" }),
			("CallDispatchRoles", new[] { "RoleId" }),
			("CallDispatchUnits", new[] { "UnitId" }),
			("CallLogs", new[] { "CallId" }),
			("CallLogs", new[] { "DepartmentId" }),
			("CallLogs", new[] { "LoggedByUserId" }),
			("CallNotes", new[] { "UserId" }),
			("CallQuickTemplates", new[] { "CreatedByUserId" }),
			("CallQuickTemplates", new[] { "DepartmentId" }),
			("Calls", new[] { "ClosedByUserId" }),
			("Calls", new[] { "DepartmentId", "State", "IsDeleted" }),
			("Calls", new[] { "ReportingUserId" }),
			("CallTypes", new[] { "DepartmentId" }),
			("CallUnits", new[] { "CallId" }),
			("CallUnits", new[] { "UnitId" }),
			("CallUnits", new[] { "UnitStateId" }),
			("CommandDefinitionRolePersonnelRoles", new[] { "PersonnelRoleId" }),
			("CommandDefinitionRoleUnitTypes", new[] { "UnitTypeId" }),
			("CommandDefinitions", new[] { "CallTypeId" }),
			("CommandDefinitions", new[] { "DepartmentId" }),
			("CustomStates", new[] { "DepartmentId" }),
			("DepartmentCallEmails", new[] { "DepartmentId" }),
			("DepartmentCallPriorities", new[] { "DepartmentId" }),
			("DepartmentCallPruning", new[] { "DepartmentId" }),
			("DepartmentFiles", new[] { "DepartmentId" }),
			("DepartmentGroupMembers", new[] { "UserId" }),
			("DepartmentGroups", new[] { "AddressId" }),
			("DepartmentGroups", new[] { "ParentDepartmentGroupId" }),
			("DepartmentLinks", new[] { "DepartmentId" }),
			("DepartmentLinks", new[] { "LinkedDepartmentId" }),
			("DepartmentMembers", new[] { "UserId" }),
			("DepartmentNotifications", new[] { "DepartmentId" }),
			("DepartmentProfileArticles", new[] { "CreatedByUserId" }),
			("DepartmentProfileArticles", new[] { "DepartmentProfileId" }),
			("DepartmentProfileInvites", new[] { "DepartmentProfileId" }),
			("DepartmentProfileMessages", new[] { "CallId" }),
			("DepartmentProfileMessages", new[] { "DepartmentProfileId" }),
			("DepartmentProfileMessages", new[] { "ReplyToMessageId" }),
			("DepartmentProfiles", new[] { "AddressId" }),
			("DepartmentProfiles", new[] { "DepartmentId" }),
			("DepartmentProfileUserFollows", new[] { "DepartmentProfileId" }),
			("DepartmentProfileUserFollows", new[] { "DepartmentProfileUserId" }),
			("Departments", new[] { "AddressId" }),
			("Departments", new[] { "ManagingUserId" }),
			("DepartmentSettings", new[] { "DepartmentId" }),
			("DispatchProtocols", new[] { "DepartmentId" }),
			("DistributionListMembers", new[] { "UserId" }),
			("DistributionLists", new[] { "DepartmentId" }),
			("Documents", new[] { "DepartmentId" }),
			("Documents", new[] { "UserId" }),
			("Files", new[] { "DepartmentId" }),
			("Files", new[] { "MessageId" }),
			("Inventories", new[] { "AddedByUserId" }),
			("Inventories", new[] { "DepartmentId" }),
			("Inventories", new[] { "GroupId" }),
			("Inventories", new[] { "TypeId" }),
			("Inventories", new[] { "UnitId" }),
			("InventoryTypes", new[] { "DepartmentId" }),
			("Invites", new[] { "Code" }),
			("Invites", new[] { "SendingUserId" }),
			("LogAttachments", new[] { "LogId" }),
			("Logs", new[] { "CallId" }),
			("Logs", new[] { "DepartmentId" }),
			("Logs", new[] { "InvestigatedByUserId" }),
			("Logs", new[] { "LoggedByUserId" }),
			("Logs", new[] { "OfficerUserId" }),
			("Logs", new[] { "StationGroupId" }),
			("LogUnits", new[] { "UnitId" }),
			("LogUsers", new[] { "UnitId" }),
			("LogUsers", new[] { "UserId" }),
			("Messages", new[] { "ReceivingUserId" }),
			("Messages", new[] { "SendingUserId" }),
			("Notes", new[] { "DepartmentId" }),
			("NotificationAlerts", new[] { "DepartmentGroupId" }),
			("NotificationAlerts", new[] { "DepartmentId" }),
			("Payments", new[] { "DepartmentId" }),
			("Payments", new[] { "PlanId" }),
			("Payments", new[] { "PurchasingUserId" }),
			("Permissions", new[] { "DepartmentId" }),
			("PersonnelCertifications", new[] { "UserId" }),
			("PersonnelRoles", new[] { "DepartmentId" }),
			("PersonnelRoleUsers", new[] { "UserId" }),
			("POITypes", new[] { "DepartmentId" }),
			("PushUris", new[] { "UserId" }),
			("Ranks", new[] { "DepartmentId" }),
			("ResourceOrderFills", new[] { "AcceptedUserId" }),
			("ResourceOrderFills", new[] { "DepartmentId" }),
			("ResourceOrderFills", new[] { "FillingUserId" }),
			("ResourceOrderFills", new[] { "LeadUserId" }),
			("ResourceOrderFillUnits", new[] { "UnitId" }),
			("ResourceOrderSettings", new[] { "DepartmentId" }),
			("ResourceOrderSettings", new[] { "RoleAllowedToFulfilOrdersRoleId" }),
			("ScheduledTaskLogs", new[] { "ScheduledTaskId" }),
			("ScheduledTasks", new[] { "UserId" }),
			("ShiftAdmins", new[] { "UserId" }),
			("ShiftGroupAssignments", new[] { "UserId" }),
			("ShiftGroupRoles", new[] { "PersonnelRoleId" }),
			("ShiftGroups", new[] { "DepartmentGroupId" }),
			("ShiftPersons", new[] { "GroupId" }),
			("ShiftPersons", new[] { "UserId" }),
			("Shifts", new[] { "DepartmentId" }),
			("ShiftSignups", new[] { "DepartmentGroupId" }),
			("ShiftSignups", new[] { "UserId" }),
			("ShiftSignupTrades", new[] { "SourceShiftSignupId" }),
			("ShiftSignupTrades", new[] { "UserId" }),
			("ShiftSignupTradeUserShifts", new[] { "ShiftSignupId" }),
			("ShiftStaffingPersons", new[] { "GroupId" }),
			("ShiftStaffingPersons", new[] { "UserId" }),
			("ShiftStaffings", new[] { "AddedByUserId" }),
			("ShiftStaffings", new[] { "ShiftId" }),
			("Trainings", new[] { "DepartmentId" }),
			("TrainingUsers", new[] { "UserId" }),
			("UnitLocations", new[] { "UnitId" }),
			("UnitLogs", new[] { "UnitId" }),
			("UnitRoles", new[] { "UnitId" }),
			("Units", new[] { "StationGroupId" }),
			("UnitStateRoles", new[] { "UserId" }),
			("UnitTypes", new[] { "DepartmentId" }),
			("UserProfiles", new[] { "UserId" }),
			("UserStates", new[] { "UserId" })
		};

		/// <summary>Names the hosted database already gives the same index (same table, same keys); Down never drops these.</summary>
		public static readonly IReadOnlySet<string> SharedWithHosted = new HashSet<string> { "IX_Invites_Code" };

		public static string IndexName((string Table, string[] Columns) index) =>
			$"IX_{index.Table}_{string.Join("_", index.Columns)}";

		public override void Up()
		{
			foreach (var index in Indexes)
				Execute.Sql(CreateUnlessKeyPrefixIndexed(index));
		}

		public override void Down()
		{
			foreach (var index in Indexes.Reverse())
			{
				var name = IndexName(index);
				if (!SharedWithHosted.Contains(name) && Schema.Table(index.Table).Index(name).Exists())
					Delete.Index(name).OnTable(index.Table);
			}
		}

		/// <summary>
		/// True when no enabled, unfiltered rowstore index on the table has these columns as its leading keys, in this
		/// order. A column that does not exist makes COLUMNPROPERTY NULL, so the guard passes and the CREATE fails loudly
		/// rather than being skipped.
		/// </summary>
		public static string KeyPrefixNotIndexed((string Table, string[] Columns) index)
		{
			var table = $"OBJECT_ID(N'[dbo].[{index.Table}]')";
			var keys = string.Join(@"
			OR ", index.Columns.Select((column, i) =>
				$"(ic.key_ordinal = {i + 1} AND ic.column_id = COLUMNPROPERTY({table}, N'{column}', 'ColumnId'))"));

			return $@"NOT EXISTS (SELECT 1 FROM sys.indexes i
	WHERE i.[object_id] = {table} AND i.[type] IN (1, 2)
	AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
	AND (SELECT COUNT(*) FROM sys.index_columns ic
		WHERE ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
		AND ({keys})) = {index.Columns.Length})";
		}

		/// <summary>SqlServerOnlineIndex's statement, run only when <see cref="KeyPrefixNotIndexed"/> holds.</summary>
		public static string CreateUnlessKeyPrefixIndexed((string Table, string[] Columns) index)
		{
			// SqlServerOnlineIndex.Create validates the table and column identifiers before they reach the guard.
			var create = SqlServerOnlineIndex.Create(IndexName(index), index.Table, index.Columns.Select(c => $"[{c}] ASC"));

			return $@"IF {KeyPrefixNotIndexed(index)}
BEGIN
{create}
END";
		}
	}
}
