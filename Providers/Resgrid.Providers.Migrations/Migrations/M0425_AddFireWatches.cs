using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Industrial ERT G3 FW2 (Readiness Pro): the fire-watch engine. FireWatchTypes (department presets: duration, monitoring, round interval,
	/// grace, ladder), FireWatches (from a permit, an impairment, a call or standalone; clock, escalation state, ladder copy), FireWatchWatchers
	/// (assignment, acknowledgement, handover), FireWatchCheckpoints (route order, label link), FireWatchRounds and FireWatchEvents (both
	/// append-only: the round log and the miss/escalation log). Adds the hot-work permit fields: RmsPermitTypes.FireWatchTypeId and
	/// RmsPermits.WorkArea, OperatorUserId, AuthorizedByUserId, WorkCompletedOn, FireWatchId (core Records Prevention data). Operational data
	/// only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(425)]
	public class M0425_AddFireWatches : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("RmsPermitTypes").Column("FireWatchTypeId").Exists())
				Alter.Table("RmsPermitTypes").AddColumn("FireWatchTypeId").AsString(36).Nullable();
			if (!Schema.Table("RmsPermits").Column("WorkArea").Exists())
				Alter.Table("RmsPermits").AddColumn("WorkArea").AsString(500).Nullable();
			if (!Schema.Table("RmsPermits").Column("OperatorUserId").Exists())
				Alter.Table("RmsPermits").AddColumn("OperatorUserId").AsString(128).Nullable();
			if (!Schema.Table("RmsPermits").Column("AuthorizedByUserId").Exists())
				Alter.Table("RmsPermits").AddColumn("AuthorizedByUserId").AsString(128).Nullable();
			if (!Schema.Table("RmsPermits").Column("WorkCompletedOn").Exists())
				Alter.Table("RmsPermits").AddColumn("WorkCompletedOn").AsDateTime2().Nullable();
			if (!Schema.Table("RmsPermits").Column("FireWatchId").Exists())
				Alter.Table("RmsPermits").AddColumn("FireWatchId").AsString(36).Nullable();

			if (!Schema.Table("FireWatchTypes").Exists())
			{
				Create.Table("FireWatchTypes")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(200).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MinimumMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MonitoringMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RoundIntervalMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("GraceMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StepMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SupervisorUserId").AsString(128).Nullable()
					.WithColumn("SupervisorRoleId").AsInt32().Nullable()
					.WithColumn("LeadUserId").AsString(128).Nullable()
					.WithColumn("LeadGroupId").AsInt32().Nullable()
					.WithColumn("PageGroupId").AsInt32().Nullable()
					.WithColumn("RequireScan").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchTypes_DepartmentId' AND object_id = OBJECT_ID('dbo.FireWatchTypes')) CREATE INDEX [IX_FireWatchTypes_DepartmentId] ON [dbo].[FireWatchTypes] ([DepartmentId]);");
			if (!Schema.Table("FireWatches").Exists())
			{
				Create.Table("FireWatches")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireWatchTypeId").AsString(36).Nullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RmsPermitId").AsString(36).Nullable()
					.WithColumn("FireImpairmentId").AsString(36).Nullable()
					.WithColumn("CallId").AsInt32().Nullable()
					.WithColumn("Title").AsString(200).NotNullable()
					.WithColumn("Area").AsString(500).Nullable()
					.WithColumn("RmsOccupancyId").AsString(36).Nullable()
					.WithColumn("PoiId").AsInt32().Nullable()
					.WithColumn("OperatorUserId").AsString(128).Nullable()
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StartedOn").AsDateTime2().NotNullable()
					.WithColumn("MinimumEndOn").AsDateTime2().Nullable()
					.WithColumn("MonitoringEndOn").AsDateTime2().Nullable()
					.WithColumn("RoundIntervalMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("GraceMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StepMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("NextRoundDueOn").AsDateTime2().Nullable()
					.WithColumn("MissedSince").AsDateTime2().Nullable()
					.WithColumn("EscalationStep").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("LastEscalatedOn").AsDateTime2().Nullable()
					.WithColumn("LastRoundOn").AsDateTime2().Nullable()
					.WithColumn("Rounds").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MissedRounds").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SupervisorUserId").AsString(128).Nullable()
					.WithColumn("SupervisorRoleId").AsInt32().Nullable()
					.WithColumn("LeadUserId").AsString(128).Nullable()
					.WithColumn("LeadGroupId").AsInt32().Nullable()
					.WithColumn("PageGroupId").AsInt32().Nullable()
					.WithColumn("RequireScan").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ClosedOn").AsDateTime2().Nullable()
					.WithColumn("ClosedBy").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(0);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatches_DepartmentId_State' AND object_id = OBJECT_ID('dbo.FireWatches')) CREATE INDEX [IX_FireWatches_DepartmentId_State] ON [dbo].[FireWatches] ([DepartmentId], [State]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatches_DepartmentId_RmsPermitId' AND object_id = OBJECT_ID('dbo.FireWatches')) CREATE INDEX [IX_FireWatches_DepartmentId_RmsPermitId] ON [dbo].[FireWatches] ([DepartmentId], [RmsPermitId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatches_DepartmentId_FireImpairmentId' AND object_id = OBJECT_ID('dbo.FireWatches')) CREATE INDEX [IX_FireWatches_DepartmentId_FireImpairmentId] ON [dbo].[FireWatches] ([DepartmentId], [FireImpairmentId]);");
			if (!Schema.Table("FireWatchWatchers").Exists())
			{
				Create.Table("FireWatchWatchers")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireWatchId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("HandoverFromUserId").AsString(128).Nullable()
					.WithColumn("AcceptedOn").AsDateTime2().Nullable()
					.WithColumn("EndedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchWatchers_DepartmentId_FireWatchId' AND object_id = OBJECT_ID('dbo.FireWatchWatchers')) CREATE INDEX [IX_FireWatchWatchers_DepartmentId_FireWatchId] ON [dbo].[FireWatchWatchers] ([DepartmentId], [FireWatchId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchWatchers_DepartmentId_UserId' AND object_id = OBJECT_ID('dbo.FireWatchWatchers')) CREATE INDEX [IX_FireWatchWatchers_DepartmentId_UserId] ON [dbo].[FireWatchWatchers] ([DepartmentId], [UserId]);");
			if (!Schema.Table("FireWatchCheckpoints").Exists())
			{
				Create.Table("FireWatchCheckpoints")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireWatchId").AsString(36).NotNullable()
					.WithColumn("Sequence").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Name").AsString(200).NotNullable()
					.WithColumn("LabelId").AsString(36).Nullable()
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchCheckpoints_DepartmentId_FireWatchId' AND object_id = OBJECT_ID('dbo.FireWatchCheckpoints')) CREATE INDEX [IX_FireWatchCheckpoints_DepartmentId_FireWatchId] ON [dbo].[FireWatchCheckpoints] ([DepartmentId], [FireWatchId]);");
			if (!Schema.Table("FireWatchRounds").Exists())
			{
				Create.Table("FireWatchRounds")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireWatchId").AsString(36).NotNullable()
					.WithColumn("Sequence").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("DueOn").AsDateTime2().Nullable()
					.WithColumn("PerformedOn").AsDateTime2().NotNullable()
					.WithColumn("DeviceRecordedOn").AsDateTime2().Nullable()
					.WithColumn("PerformedBy").AsString(128).Nullable()
					.WithColumn("Method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Observation").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("CheckpointIdsJson").AsString(int.MaxValue).Nullable()
					.WithColumn("CheckpointsScanned").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("CheckpointsTotal").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RecordedOffline").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Latitude").AsDecimal(10, 7).Nullable()
					.WithColumn("Longitude").AsDecimal(10, 7).Nullable()
					.WithColumn("Late").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("RequestId").AsString(64).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchRounds_DepartmentId_FireWatchId' AND object_id = OBJECT_ID('dbo.FireWatchRounds')) CREATE INDEX [IX_FireWatchRounds_DepartmentId_FireWatchId] ON [dbo].[FireWatchRounds] ([DepartmentId], [FireWatchId]);");
			if (!Schema.Table("FireWatchEvents").Exists())
			{
				Create.Table("FireWatchEvents")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireWatchId").AsString(36).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("DueOn").AsDateTime2().Nullable()
					.WithColumn("Recipients").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SubjectUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireWatchEvents_DepartmentId_FireWatchId' AND object_id = OBJECT_ID('dbo.FireWatchEvents')) CREATE INDEX [IX_FireWatchEvents_DepartmentId_FireWatchId] ON [dbo].[FireWatchEvents] ([DepartmentId], [FireWatchId]);");
		}

		public override void Down()
		{
			if (Schema.Table("RmsPermits").Column("FireWatchId").Exists())
				Delete.Column("FireWatchId").FromTable("RmsPermits");
			if (Schema.Table("RmsPermits").Column("WorkCompletedOn").Exists())
				Delete.Column("WorkCompletedOn").FromTable("RmsPermits");
			if (Schema.Table("RmsPermits").Column("AuthorizedByUserId").Exists())
				Delete.Column("AuthorizedByUserId").FromTable("RmsPermits");
			if (Schema.Table("RmsPermits").Column("OperatorUserId").Exists())
				Delete.Column("OperatorUserId").FromTable("RmsPermits");
			if (Schema.Table("RmsPermits").Column("WorkArea").Exists())
				Delete.Column("WorkArea").FromTable("RmsPermits");
			if (Schema.Table("RmsPermitTypes").Column("FireWatchTypeId").Exists())
				Delete.Column("FireWatchTypeId").FromTable("RmsPermitTypes");
			if (Schema.Table("FireWatchEvents").Exists())
				Delete.Table("FireWatchEvents");
			if (Schema.Table("FireWatchRounds").Exists())
				Delete.Table("FireWatchRounds");
			if (Schema.Table("FireWatchCheckpoints").Exists())
				Delete.Table("FireWatchCheckpoints");
			if (Schema.Table("FireWatchWatchers").Exists())
				Delete.Table("FireWatchWatchers");
			if (Schema.Table("FireWatches").Exists())
				Delete.Table("FireWatches");
			if (Schema.Table("FireWatchTypes").Exists())
				Delete.Table("FireWatchTypes");
		}
	}
}
