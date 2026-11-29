using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Industrial ERT G5 M3 / readiness RDY2 (core): ReadinessLabels, the scan labels behind /r/{code} (QR now, NFC on demand: R-D14).
	/// A random code unique across departments (UX_ReadinessLabels_Code), its target (inventory asset or location, unit, fire-watch
	/// checkpoint, checklist, station) and caption; retired labels stay so an old scan can say so. No foreign keys; UnlinkedDepartmentCleanup
	/// removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(426)]
	public class M0426_AddReadinessLabels : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("ReadinessLabels").Exists())
			{
				Create.Table("ReadinessLabels")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Code").AsString(16).NotNullable()
					.WithColumn("TargetType").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("TargetId").AsString(64).Nullable()
					.WithColumn("Caption").AsString(200).Nullable()
					.WithColumn("RetiredOn").AsDateTime2().Nullable()
					.WithColumn("RetiredBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ReadinessLabels_Code' AND object_id = OBJECT_ID('dbo.ReadinessLabels')) CREATE UNIQUE INDEX [UX_ReadinessLabels_Code] ON [dbo].[ReadinessLabels] ([Code]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReadinessLabels_DepartmentId_TargetType_TargetId' AND object_id = OBJECT_ID('dbo.ReadinessLabels')) CREATE INDEX [IX_ReadinessLabels_DepartmentId_TargetType_TargetId] ON [dbo].[ReadinessLabels] ([DepartmentId], [TargetType], [TargetId]);");
		}

		public override void Down()
		{
			if (Schema.Table("ReadinessLabels").Exists())
				Delete.Table("ReadinessLabels");
		}
	}
}
