using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Industrial ERT G3 FW1 (Readiness Pro): the fire-protection impairment register. FireImpairments (planned or emergency, coordinator,
	/// authorization, red-tag number, threshold minutes, measure, precautions, links to a watch and a work order), FireImpairmentSystems (the
	/// systems out of service), FireImpairmentIntervals (out-of-service periods: the rolling 24-hour clock) and FireImpairmentNotifications
	/// (append-only: fire department, insurer, alarm company, internal, occupants). Operational data only, no ADP slot. Seeds the feature
	/// flag Readiness.FireWatch off. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(424)]
	public class M0424_AddFireImpairments : Migration
	{
		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Readiness.FireWatch') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('Readiness.FireWatch', 'Fire protection (Readiness Pro)', 'Fire protection (Readiness Pro) rollout and kill switch: the impairment register and the fire-watch engine (watch types, rounds, missed-round escalation, worker 101). Also needs a Readiness Pro entitlement and Maintenance.WorkOrders. Off: the screens and API return 404 and the sweep skips the department; the data is kept. Seeded off.', 'Readiness', 0);");

			if (!Schema.Table("FireImpairments").Exists())
			{
				Create.Table("FireImpairments")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Title").AsString(200).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Area").AsString(500).Nullable()
					.WithColumn("RmsOccupancyId").AsString(36).Nullable()
					.WithColumn("PoiId").AsInt32().Nullable()
					.WithColumn("CoordinatorUserId").AsString(128).Nullable()
					.WithColumn("AuthorizedBy").AsString(128).Nullable()
					.WithColumn("AuthorizedOn").AsDateTime2().Nullable()
					.WithColumn("TagNumber").AsString(64).Nullable()
					.WithColumn("PlannedStartOn").AsDateTime2().Nullable()
					.WithColumn("ExpectedRestoreOn").AsDateTime2().Nullable()
					.WithColumn("StartedOn").AsDateTime2().Nullable()
					.WithColumn("RestoredOn").AsDateTime2().Nullable()
					.WithColumn("RestoredBy").AsString(128).Nullable()
					.WithColumn("RestorationTested").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("CancelledOn").AsDateTime2().Nullable()
					.WithColumn("ThresholdMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ThresholdExceededOn").AsDateTime2().Nullable()
					.WithColumn("Measure").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Precautions").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("FireWatchId").AsString(36).Nullable()
					.WithColumn("WorkOrderId").AsString(36).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(0);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireImpairments_DepartmentId_State' AND object_id = OBJECT_ID('dbo.FireImpairments')) CREATE INDEX [IX_FireImpairments_DepartmentId_State] ON [dbo].[FireImpairments] ([DepartmentId], [State]);");
			if (!Schema.Table("FireImpairmentSystems").Exists())
			{
				Create.Table("FireImpairmentSystems")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireImpairmentId").AsString(36).NotNullable()
					.WithColumn("SystemType").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Label").AsString(200).Nullable()
					.WithColumn("InventoryAssetId").AsString(36).Nullable()
					.WithColumn("PoiId").AsInt32().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireImpairmentSystems_DepartmentId_FireImpairmentId' AND object_id = OBJECT_ID('dbo.FireImpairmentSystems')) CREATE INDEX [IX_FireImpairmentSystems_DepartmentId_FireImpairmentId] ON [dbo].[FireImpairmentSystems] ([DepartmentId], [FireImpairmentId]);");
			if (!Schema.Table("FireImpairmentIntervals").Exists())
			{
				Create.Table("FireImpairmentIntervals")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireImpairmentId").AsString(36).NotNullable()
					.WithColumn("StartedOn").AsDateTime2().NotNullable()
					.WithColumn("EndedOn").AsDateTime2().Nullable()
					.WithColumn("EndedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireImpairmentIntervals_DepartmentId_FireImpairmentId' AND object_id = OBJECT_ID('dbo.FireImpairmentIntervals')) CREATE INDEX [IX_FireImpairmentIntervals_DepartmentId_FireImpairmentId] ON [dbo].[FireImpairmentIntervals] ([DepartmentId], [FireImpairmentId]);");
			if (!Schema.Table("FireImpairmentNotifications").Exists())
			{
				Create.Table("FireImpairmentNotifications")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FireImpairmentId").AsString(36).NotNullable()
					.WithColumn("Party").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Phase").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("NotifiedOn").AsDateTime2().NotNullable()
					.WithColumn("ContactName").AsString(200).Nullable()
					.WithColumn("Reference").AsString(100).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FireImpairmentNotifications_DepartmentId_FireImpairmentId' AND object_id = OBJECT_ID('dbo.FireImpairmentNotifications')) CREATE INDEX [IX_FireImpairmentNotifications_DepartmentId_FireImpairmentId] ON [dbo].[FireImpairmentNotifications] ([DepartmentId], [FireImpairmentId]);");
		}

		public override void Down()
		{
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = 'Readiness.FireWatch';");
			if (Schema.Table("FireImpairmentNotifications").Exists())
				Delete.Table("FireImpairmentNotifications");
			if (Schema.Table("FireImpairmentIntervals").Exists())
				Delete.Table("FireImpairmentIntervals");
			if (Schema.Table("FireImpairmentSystems").Exists())
				Delete.Table("FireImpairmentSystems");
			if (Schema.Table("FireImpairments").Exists())
				Delete.Table("FireImpairments");
		}
	}
}
