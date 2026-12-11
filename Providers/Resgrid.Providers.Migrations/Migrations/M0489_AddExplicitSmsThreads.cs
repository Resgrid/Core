using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(489)]
public sealed class M0489_AddExplicitSmsThreads : Migration
{
	public override void Up()
	{
		Alter.Table("IntakeConversations").AddColumn("ExplicitSmsReply").AsBoolean().NotNullable().WithDefaultValue(false);
		Execute.Sql("""
			DROP INDEX [UX_IntakeConversations_Open] ON [IntakeConversations];
			CREATE UNIQUE INDEX [UX_IntakeConversations_Open] ON [IntakeConversations] ([DepartmentId], [ChannelType], [ParticipantAddress])
				WHERE [State] = 1 AND [ExplicitSmsReply] = 0;
			CREATE UNIQUE INDEX [UX_IntakeConversations_ExplicitSmsCall] ON [IntakeConversations] ([DepartmentId], [CallId])
				WHERE [ExplicitSmsReply] = 1;
			""");
	}

	public override void Down()
	{
		Execute.Sql("""
			IF EXISTS (SELECT 1 FROM [IntakeConversations] WHERE [ExplicitSmsReply] = 1)
				THROW 51000, 'Retain explicitly addressed SMS history.', 1;
			DROP INDEX [UX_IntakeConversations_ExplicitSmsCall] ON [IntakeConversations];
			DROP INDEX [UX_IntakeConversations_Open] ON [IntakeConversations];
			CREATE UNIQUE INDEX [UX_IntakeConversations_Open] ON [IntakeConversations] ([DepartmentId], [ChannelType], [ParticipantAddress]) WHERE [State] = 1;
			""");
		Delete.Column("ExplicitSmsReply").FromTable("IntakeConversations");
	}
}
