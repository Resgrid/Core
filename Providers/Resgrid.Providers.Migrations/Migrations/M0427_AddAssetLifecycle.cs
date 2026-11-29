using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Industrial ERT G6 RDY4-WE (Readiness Pro, R-D8): the workplace-equipment slice of asset lifecycle. AssetClasses (inventory items grouped
	/// as a class: extinguishers, hose cabinets, fire doors, emergency lighting, eyewash, AEDs, spill kits, gas detectors), AssetServiceRequirements
	/// (interval, basis, performer, lead days), AssetRequirementStates (one asset under one requirement: confirmed, anchor, last service, next due;
	/// unique per department, asset and requirement), AssetServiceEvents (append-only service history from a manual entry, a route or the contractor
	/// CSV import) and AssetRouteRuns (one requirement over a class at a location). Operational data only. No foreign keys; UnlinkedDepartmentCleanup
	/// removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(427)]
	public class M0427_AddAssetLifecycle : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("AssetClasses").Exists())
			{
				Create.Table("AssetClasses")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(200).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ItemIdsJson").AsString(int.MaxValue).Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetClasses_DepartmentId' AND object_id = OBJECT_ID('dbo.AssetClasses')) CREATE INDEX [IX_AssetClasses_DepartmentId] ON [dbo].[AssetClasses] ([DepartmentId]);");
			if (!Schema.Table("AssetServiceRequirements").Exists())
			{
				Create.Table("AssetServiceRequirements")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("AssetClassId").AsString(36).NotNullable()
					.WithColumn("Name").AsString(200).NotNullable()
					.WithColumn("Code").AsString(32).Nullable()
					.WithColumn("IntervalUnit").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Interval").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Basis").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Performer").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("LeadDays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetServiceRequirements_DepartmentId_AssetClassId' AND object_id = OBJECT_ID('dbo.AssetServiceRequirements')) CREATE INDEX [IX_AssetServiceRequirements_DepartmentId_AssetClassId] ON [dbo].[AssetServiceRequirements] ([DepartmentId], [AssetClassId]);");
			if (!Schema.Table("AssetRequirementStates").Exists())
			{
				Create.Table("AssetRequirementStates")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("AssetId").AsString(36).NotNullable()
					.WithColumn("ItemId").AsString(36).Nullable()
					.WithColumn("AssetClassId").AsString(36).NotNullable()
					.WithColumn("RequirementId").AsString(36).NotNullable()
					.WithColumn("Applies").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ConfirmedBy").AsString(128).Nullable()
					.WithColumn("ConfirmedOn").AsDateTime2().Nullable()
					.WithColumn("AnchorOn").AsDateTime2().Nullable()
					.WithColumn("LastServiceOn").AsDateTime2().Nullable()
					.WithColumn("LastResult").AsInt32().Nullable()
					.WithColumn("NextDueOn").AsDateTime2().Nullable()
					.WithColumn("DueEmittedFor").AsDateTime2().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AssetRequirementStates_DepartmentId_AssetId_RequirementId' AND object_id = OBJECT_ID('dbo.AssetRequirementStates')) CREATE UNIQUE INDEX [UX_AssetRequirementStates_DepartmentId_AssetId_RequirementId] ON [dbo].[AssetRequirementStates] ([DepartmentId], [AssetId], [RequirementId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetRequirementStates_DepartmentId_AssetId' AND object_id = OBJECT_ID('dbo.AssetRequirementStates')) CREATE INDEX [IX_AssetRequirementStates_DepartmentId_AssetId] ON [dbo].[AssetRequirementStates] ([DepartmentId], [AssetId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetRequirementStates_DepartmentId_RequirementId' AND object_id = OBJECT_ID('dbo.AssetRequirementStates')) CREATE INDEX [IX_AssetRequirementStates_DepartmentId_RequirementId] ON [dbo].[AssetRequirementStates] ([DepartmentId], [RequirementId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetRequirementStates_Applies_NextDueOn' AND object_id = OBJECT_ID('dbo.AssetRequirementStates')) CREATE INDEX [IX_AssetRequirementStates_Applies_NextDueOn] ON [dbo].[AssetRequirementStates] ([Applies], [NextDueOn]);");
			if (!Schema.Table("AssetServiceEvents").Exists())
			{
				Create.Table("AssetServiceEvents")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("AssetId").AsString(36).NotNullable()
					.WithColumn("ItemId").AsString(36).Nullable()
					.WithColumn("AssetClassId").AsString(36).Nullable()
					.WithColumn("RequirementId").AsString(36).Nullable()
					.WithColumn("PerformedOn").AsDateTime2().NotNullable()
					.WithColumn("Result").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PerformedByUserId").AsString(128).Nullable()
					.WithColumn("Vendor").AsString(200).Nullable()
					.WithColumn("Technician").AsString(200).Nullable()
					.WithColumn("TagNumber").AsString(64).Nullable()
					.WithColumn("Source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RouteRunId").AsString(36).Nullable()
					.WithColumn("ImportBatchId").AsString(36).Nullable()
					.WithColumn("WorkOrderId").AsString(36).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetServiceEvents_DepartmentId_AssetId' AND object_id = OBJECT_ID('dbo.AssetServiceEvents')) CREATE INDEX [IX_AssetServiceEvents_DepartmentId_AssetId] ON [dbo].[AssetServiceEvents] ([DepartmentId], [AssetId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetServiceEvents_DepartmentId_RouteRunId' AND object_id = OBJECT_ID('dbo.AssetServiceEvents')) CREATE INDEX [IX_AssetServiceEvents_DepartmentId_RouteRunId] ON [dbo].[AssetServiceEvents] ([DepartmentId], [RouteRunId]);");
			if (!Schema.Table("AssetRouteRuns").Exists())
			{
				Create.Table("AssetRouteRuns")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("AssetClassId").AsString(36).NotNullable()
					.WithColumn("RequirementId").AsString(36).NotNullable()
					.WithColumn("LocationId").AsString(36).Nullable()
					.WithColumn("CompletedOn").AsDateTime2().Nullable()
					.WithColumn("Assets").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Recorded").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Failed").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Missing").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AssetRouteRuns_DepartmentId' AND object_id = OBJECT_ID('dbo.AssetRouteRuns')) CREATE INDEX [IX_AssetRouteRuns_DepartmentId] ON [dbo].[AssetRouteRuns] ([DepartmentId]);");
		}

		public override void Down()
		{
			if (Schema.Table("AssetRouteRuns").Exists())
				Delete.Table("AssetRouteRuns");
			if (Schema.Table("AssetServiceEvents").Exists())
				Delete.Table("AssetServiceEvents");
			if (Schema.Table("AssetRequirementStates").Exists())
				Delete.Table("AssetRequirementStates");
			if (Schema.Table("AssetServiceRequirements").Exists())
				Delete.Table("AssetServiceRequirements");
			if (Schema.Table("AssetClasses").Exists())
				Delete.Table("AssetClasses");
		}
	}
}
