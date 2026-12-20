using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// An index leading with the parent key on every child table the repository cascade writes.
	/// <para>
	/// Re-saving an entity whose collection holds int-keyed children (RepositoryBase.SyncChildArrayUpdates) runs
	/// <c>DELETE FROM [Child] WHERE [ParentKey] = @ParentId AND [ChildId] NOT IN (...)</c>. Without an index on the parent
	/// key that delete scans the whole child table, as a parallel plan taking update locks, and deadlocks with concurrent
	/// readers and writers of the same table: SQL error 1205 on "lock | communication buffer" resources from
	/// <c>DeleteMultipleAsync</c>, first seen on POST User/Messages/Compose (MessageRecipients, about 480,000 rows).
	/// </para>
	/// <para>
	/// The hosted database has most of these indexes already, as EF-era leftovers (IX_CallId, IX_ShiftId, ...) that no
	/// migration ever created: M0001 creates no secondary index at all. So the hosted database lacked only
	/// MessageRecipients(MessageId), while every database built from the migrations (self-hosted, every PostgreSQL install)
	/// lacked all of them. Each index here is therefore created only when no index on the table already leads with that
	/// column, whatever its name, so the hosted database builds the MessageRecipients one and nothing else.
	/// </para>
	/// <para>
	/// MessageRecipients takes (MessageId, UserId): one member's recipient row (marking a message read or deleted) is
	/// found by both. Tables whose parent-key index comes from another migration are not listed here
	/// (ShiftDays, ShiftSignups M0312; TrainingUsers M0338; CallProtocols M0337; the run card children M0115/M0287);
	/// CascadeParentKeyIndexTests holds the whole set against the model, so a new cascaded collection cannot ship without one.
	/// </para>
	/// Built ONLINE where the edition supports it (SqlServerOnlineIndex), so neither write path blocks while it builds.
	/// </summary>
	[Migration(504, TransactionBehavior.None)]
	public class M0504_AddCascadeParentKeyIndexes : Migration
	{
		/// <summary>Child table and its key columns; the first is the parent key the cascade deletes by.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("MessageRecipients", new[] { "MessageId", "UserId" }),
			("CalendarItemAttendees", new[] { "CalendarItemId" }),
			("CallAttachments", new[] { "CallId" }),
			("CallDispatchGroups", new[] { "CallId" }),
			("CallDispatchRoles", new[] { "CallId" }),
			("CallDispatches", new[] { "CallId" }),
			("CallDispatchUnits", new[] { "CallId" }),
			("CallNotes", new[] { "CallId" }),
			("CommandDefinitionRolePersonnelRoles", new[] { "CommandDefinitionRoleId" }),
			("CommandDefinitionRoles", new[] { "CommandDefinitionId" }),
			("CommandDefinitionRoleUnitTypes", new[] { "CommandDefinitionRoleId" }),
			("CustomStateDetails", new[] { "CustomStateId" }),
			("DepartmentGroupMembers", new[] { "DepartmentGroupId" }),
			("DepartmentMembers", new[] { "RankId" }),
			("DispatchProtocolAttachments", new[] { "DispatchProtocolId" }),
			("DispatchProtocolQuestionAnswers", new[] { "DispatchProtocolQuestionId" }),
			("DispatchProtocolQuestions", new[] { "DispatchProtocolId" }),
			("DispatchProtocolTriggers", new[] { "DispatchProtocolId" }),
			("DistributionListMembers", new[] { "DistributionListId" }),
			("LogUnits", new[] { "LogId" }),
			("LogUsers", new[] { "LogId" }),
			("PersonnelRoleUsers", new[] { "PersonnelRoleId" }),
			("PlanLimits", new[] { "PlanId" }),
			("Pois", new[] { "PoiTypeId" }),
			("ResourceOrderFills", new[] { "ResourceOrderItemId" }),
			("ResourceOrderFillUnits", new[] { "ResourceOrderFillId" }),
			("ResourceOrderItems", new[] { "ResourceOrderId" }),
			("ShiftAdmins", new[] { "ShiftId" }),
			("ShiftGroupAssignments", new[] { "ShiftGroupId" }),
			("ShiftGroupRoles", new[] { "ShiftGroupId" }),
			("ShiftGroups", new[] { "ShiftId" }),
			("ShiftPersons", new[] { "ShiftId" }),
			("ShiftSignupTradeUsers", new[] { "ShiftSignupTradeId" }),
			("ShiftSignupTradeUserShifts", new[] { "ShiftSignupTradeUserId" }),
			("ShiftStaffingPersons", new[] { "ShiftStaffingId" }),
			("TrainingAttachments", new[] { "TrainingId" }),
			("TrainingQuestionAnswers", new[] { "TrainingQuestionId" }),
			("TrainingQuestions", new[] { "TrainingId" }),
			("UnitStateRoles", new[] { "UnitStateId" })
		};

		public static string IndexName((string Table, string[] Columns) index) =>
			$"IX_{index.Table}_{string.Join("_", index.Columns)}";

		public override void Up()
		{
			foreach (var index in Indexes)
				Execute.Sql(CreateUnlessLeadingColumnIndexed(index));
		}

		public override void Down()
		{
			// Only the names this migration creates: the EF-era indexes it found in place are left alone.
			foreach (var index in Indexes.Reverse())
			{
				var name = IndexName(index);
				if (Schema.Table(index.Table).Index(name).Exists())
					Delete.Index(name).OnTable(index.Table);
			}
		}

		/// <summary>
		/// SqlServerOnlineIndex's statement, run only when no usable index on the table leads with the parent-key column: a
		/// rowstore index that is not disabled, hypothetical or filtered (as M0506's guard), since a filtered index cannot serve
		/// the cascade's unfiltered lookup. A column that does not exist makes COLUMNPROPERTY NULL, so the guard passes and the
		/// CREATE fails loudly rather than being skipped.
		/// </summary>
		public static string CreateUnlessLeadingColumnIndexed((string Table, string[] Columns) index)
		{
			// SqlServerOnlineIndex.Create validates the table and column identifiers before they reach the guard below.
			var create = SqlServerOnlineIndex.Create(IndexName(index), index.Table, index.Columns.Select(c => $"[{c}] ASC"));

			return $@"IF NOT EXISTS (SELECT 1 FROM sys.indexes i
	JOIN sys.index_columns ic ON ic.[object_id] = i.[object_id] AND ic.index_id = i.index_id
	WHERE i.[object_id] = OBJECT_ID(N'[dbo].[{index.Table}]') AND i.[type] IN (1, 2)
	AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
	AND ic.key_ordinal = 1
	AND ic.column_id = COLUMNPROPERTY(OBJECT_ID(N'[dbo].[{index.Table}]'), N'{index.Columns[0]}', 'ColumnId'))
BEGIN
{create}
END";
		}
	}
}
