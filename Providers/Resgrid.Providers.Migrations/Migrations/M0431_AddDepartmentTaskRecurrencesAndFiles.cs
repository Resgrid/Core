using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM10b Tasks (shifts-scheduling-modernization-plan.md §11.4, §12.5):
	/// <list type="bullet">
	/// <item>DepartmentTaskRecurrences: recurring task templates (title, category, priority, audience and the schedule are operational
	/// columns; Content is the wholly private description, ADP catalog 40 departmenttaskrecurrences.content, with the IsProtected marker).
	/// Each occurrence is a DepartmentTasks row keyed by the existing unique (RecurrenceId, OccurrenceKey) index of M0428;</item>
	/// <item>DepartmentTaskFiles: files on a task (the completion photo and timeline attachments), wholly private like work-order files: Data
	/// (ADP catalog 40 departmenttaskfiles.data, binary) and Content (the file name, departmenttaskfiles.content); type, size, hash and scan
	/// state are operational.</item>
	/// </list>
	/// GUID text ids like M0428. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(431)]
	public class M0431_AddDepartmentTaskRecurrencesAndFiles : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("DepartmentTaskRecurrences").Exists())
			{
				Create.Table("DepartmentTaskRecurrences")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Title").AsString(200).NotNullable()
					.WithColumn("CategoryId").AsString(36).Nullable()
					.WithColumn("Priority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("AudienceKind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("AudienceId").AsString(128).Nullable()
					.WithColumn("Frequency").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("TimeZoneId").AsString(100).Nullable()
					.WithColumn("StartDate").AsDateTime2().NotNullable()
					.WithColumn("EndDate").AsDateTime2().Nullable()
					.WithColumn("ClockMinutes").AsString(100).Nullable()
					.WithColumn("Weekdays").AsInt32().NotNullable().WithDefaultValue(127)
					.WithColumn("DayOfMonth").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("MonthOfYear").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("DueAfterMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("WorkshiftId").AsString(64).Nullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("ActiveFromUtc").AsDateTime2().NotNullable()
					.WithColumn("GeneratedThroughUtc").AsDateTime2().NotNullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTaskRecurrences_DepartmentId_IsActive' AND object_id = OBJECT_ID('dbo.DepartmentTaskRecurrences')) CREATE INDEX [IX_DepartmentTaskRecurrences_DepartmentId_IsActive] ON [dbo].[DepartmentTaskRecurrences] ([DepartmentId], [IsActive]);");

			if (!Schema.Table("DepartmentTaskFiles").Exists())
			{
				Create.Table("DepartmentTaskFiles")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("TaskId").AsString(36).NotNullable()
					.WithColumn("EventId").AsString(36).Nullable()
					.WithColumn("Purpose").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("ContentType").AsString(100).NotNullable()
					.WithColumn("Size").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Sha256").AsString(64).NotNullable()
					.WithColumn("Data").AsBinary(int.MaxValue).Nullable()
					.WithColumn("ScanState").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTaskFiles_DepartmentId_TaskId' AND object_id = OBJECT_ID('dbo.DepartmentTaskFiles')) CREATE INDEX [IX_DepartmentTaskFiles_DepartmentId_TaskId] ON [dbo].[DepartmentTaskFiles] ([DepartmentId], [TaskId]);");
			// A task's occurrence lookups (the recurrence's upcoming occurrences, reconciling an edit) read by RecurrenceId within the department.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_RecurrenceId_State' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_RecurrenceId_State] ON [dbo].[DepartmentTasks] ([DepartmentId], [RecurrenceId], [State]) WHERE [RecurrenceId] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_RecurrenceId_State' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) DROP INDEX [IX_DepartmentTasks_DepartmentId_RecurrenceId_State] ON [dbo].[DepartmentTasks];");
			if (Schema.Table("DepartmentTaskFiles").Exists())
				Delete.Table("DepartmentTaskFiles");
			if (Schema.Table("DepartmentTaskRecurrences").Exists())
				Delete.Table("DepartmentTaskRecurrences");
		}
	}
}
