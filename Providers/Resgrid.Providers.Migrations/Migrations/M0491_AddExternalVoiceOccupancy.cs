using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(491)]
public sealed class M0491_AddExternalVoiceOccupancy : Migration
{
	public override void Up()
	{
		Create.Table("ExternalVoiceLegs")
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("BindingId").AsString(32).NotNullable()
			.WithColumn("LegKey").AsString(64).NotNullable()
			.WithColumn("EventSequence").AsInt64().NotNullable()
			.WithColumn("OccurredOnUtc").AsDateTime2().NotNullable()
			.WithColumn("BusyUntilUtc").AsDateTime2().Nullable()
			.WithColumn("RetainUntilUtc").AsDateTime2().NotNullable();
		Create.PrimaryKey("PK_ExternalVoiceLegs").OnTable("ExternalVoiceLegs").Columns("DepartmentId", "BindingId", "LegKey");
		Create.Index("IX_ExternalVoiceLegs_Busy").OnTable("ExternalVoiceLegs")
			.OnColumn("DepartmentId").Ascending().OnColumn("BindingId").Ascending().OnColumn("BusyUntilUtc").Ascending();
		Create.Index("IX_ExternalVoiceLegs_Expiry").OnTable("ExternalVoiceLegs").OnColumn("RetainUntilUtc").Ascending();
	}

	public override void Down() => Delete.Table("ExternalVoiceLegs");
}
