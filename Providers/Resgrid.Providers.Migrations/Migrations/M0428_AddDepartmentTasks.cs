using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM10a Tasks (shifts-scheduling-modernization-plan.md §11.4, §12.5):
	/// <list type="bullet">
	/// <item>DepartmentTaskCategories: a department's categories with their completion policy and escalation ladder (configuration,
	/// never protected);</item>
	/// <item>DepartmentTasks: one task (number, title, category, priority, state, audience, source and dates are operational columns;
	/// Content is the wholly private JSON, ADP catalog 40 departmenttasks.content, sealed for protected departments with the
	/// IsProtected marker);</item>
	/// <item>DepartmentTaskEvents: the append-only timeline (Content holds the private note, ADP catalog 40 departmenttaskevents.content);
	/// ReminderSent and Escalated rows with their Step let the sweep send each reminder and rung once;</item>
	/// <item>WorkforceProAddonStates.LastNotifiedState: the add-on state last announced (WorkforceProStateChanged), set by
	/// compare-and-set so each transition is raised once;</item>
	/// <item>the Workforce.Tasks flag (child of Workforce.Pro), seeded off.</item>
	/// </list>
	/// GUID text ids like the readiness registers. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for
	/// safe retry.
	/// </summary>
	[Migration(428)]
	public class M0428_AddDepartmentTasks : Migration
	{
		public const string FlagKey = "Workforce.Tasks";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Workforce Pro tasks', 'Workforce Pro tasks (SM10) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the Tasks module, its dashboard widgets, v4 routes and the reminder and escalation sweep are hidden or skipped; the data is kept. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("DepartmentTaskCategories").Exists())
			{
				Create.Table("DepartmentTaskCategories")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Color").AsString(20).Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("DefaultPriority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("RequiresVerification").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("VerifierMustDiffer").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("CompletionNoteRequired").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("CompletionPhotoRequired").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("CompletionSignatureLevel").AsInt32().Nullable()
					.WithColumn("EscalationJson").AsString(int.MaxValue).Nullable()
					.WithColumn("DueSoonMinutes").AsInt32().NotNullable().WithDefaultValue(60)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTaskCategories_DepartmentId_SortOrder' AND object_id = OBJECT_ID('dbo.DepartmentTaskCategories')) CREATE INDEX [IX_DepartmentTaskCategories_DepartmentId_SortOrder] ON [dbo].[DepartmentTaskCategories] ([DepartmentId], [SortOrder]);");

			if (!Schema.Table("DepartmentTasks").Exists())
			{
				Create.Table("DepartmentTasks")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("DisplayNumber").AsString(50).Nullable()
					.WithColumn("NumberYear").AsInt32().NotNullable()
					.WithColumn("NumberSequence").AsInt32().NotNullable()
					.WithColumn("Title").AsString(200).NotNullable()
					.WithColumn("CategoryId").AsString(36).Nullable()
					.WithColumn("Priority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("DueOn").AsDateTime2().Nullable()
					.WithColumn("AudienceKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AudienceId").AsString(128).Nullable()
					.WithColumn("ClaimedByUserId").AsString(128).Nullable()
					.WithColumn("StartedOn").AsDateTime2().Nullable()
					.WithColumn("CompletedByUserId").AsString(128).Nullable()
					.WithColumn("CompletedOn").AsDateTime2().Nullable()
					.WithColumn("VerifiedByUserId").AsString(128).Nullable()
					.WithColumn("VerifiedOn").AsDateTime2().Nullable()
					.WithColumn("CancelledOn").AsDateTime2().Nullable()
					.WithColumn("CancelledByUserId").AsString(128).Nullable()
					.WithColumn("CancelKind").AsInt32().Nullable()
					.WithColumn("SourceKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SourceRef").AsString(200).Nullable()
					.WithColumn("SourceLabel").AsString(500).Nullable()
					.WithColumn("CallId").AsInt32().Nullable()
					.WithColumn("RecurrenceId").AsString(36).Nullable()
					.WithColumn("OccurrenceKey").AsString(64).Nullable()
					.WithColumn("PromotedWorkOrderId").AsString(36).Nullable()
					.WithColumn("CompletionSignatureId").AsString(64).Nullable()
					.WithColumn("OverdueRaisedOn").AsDateTime2().Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_State_DueOn' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_State_DueOn] ON [dbo].[DepartmentTasks] ([DepartmentId], [State], [DueOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_AudienceKind_AudienceId_State' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_AudienceKind_AudienceId_State] ON [dbo].[DepartmentTasks] ([DepartmentId], [AudienceKind], [AudienceId], [State]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_SourceKind_SourceRef' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_SourceKind_SourceRef] ON [dbo].[DepartmentTasks] ([DepartmentId], [SourceKind], [SourceRef]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_ClaimedByUserId_State' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_ClaimedByUserId_State] ON [dbo].[DepartmentTasks] ([DepartmentId], [ClaimedByUserId], [State]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTasks_DepartmentId_CreatedBy' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE INDEX [IX_DepartmentTasks_DepartmentId_CreatedBy] ON [dbo].[DepartmentTasks] ([DepartmentId], [CreatedBy]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_DepartmentTasks_DepartmentId_NumberYear_NumberSequence' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE UNIQUE INDEX [UX_DepartmentTasks_DepartmentId_NumberYear_NumberSequence] ON [dbo].[DepartmentTasks] ([DepartmentId], [NumberYear], [NumberSequence]);");
			// One task per recurrence occurrence (SM10b generation is idempotent); manual and sourced tasks have no recurrence.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_DepartmentTasks_RecurrenceId_OccurrenceKey' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) CREATE UNIQUE INDEX [UX_DepartmentTasks_RecurrenceId_OccurrenceKey] ON [dbo].[DepartmentTasks] ([RecurrenceId], [OccurrenceKey]) WHERE [RecurrenceId] IS NOT NULL;");

			if (!Schema.Table("DepartmentTaskEvents").Exists())
			{
				Create.Table("DepartmentTaskEvents")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("TaskId").AsString(36).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("FromState").AsInt32().Nullable()
					.WithColumn("ToState").AsInt32().Nullable()
					.WithColumn("SubjectUserId").AsString(128).Nullable()
					.WithColumn("Recipients").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentTaskEvents_DepartmentId_TaskId_CreatedOn' AND object_id = OBJECT_ID('dbo.DepartmentTaskEvents')) CREATE INDEX [IX_DepartmentTaskEvents_DepartmentId_TaskId_CreatedOn] ON [dbo].[DepartmentTaskEvents] ([DepartmentId], [TaskId], [CreatedOn]);");

			if (Schema.Table("WorkforceProAddonStates").Exists() && !Schema.Table("WorkforceProAddonStates").Column("LastNotifiedState").Exists())
				Alter.Table("WorkforceProAddonStates").AddColumn("LastNotifiedState").AsInt32().Nullable();
		}

		public override void Down()
		{
			if (Schema.Table("WorkforceProAddonStates").Exists() && Schema.Table("WorkforceProAddonStates").Column("LastNotifiedState").Exists())
				Delete.Column("LastNotifiedState").FromTable("WorkforceProAddonStates");
			if (Schema.Table("DepartmentTaskEvents").Exists())
				Delete.Table("DepartmentTaskEvents");
			if (Schema.Table("DepartmentTasks").Exists())
				Delete.Table("DepartmentTasks");
			if (Schema.Table("DepartmentTaskCategories").Exists())
				Delete.Table("DepartmentTaskCategories");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "';");
		}
	}
}
