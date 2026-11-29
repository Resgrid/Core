using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0428_AddDepartmentTasks: the Workforce Pro task tables (departmenttaskcategories, departmenttasks,
	/// departmenttaskevents; member ids and the audience id as citext), workforceproaddonstates.lastnotifiedstate and the Workforce.Tasks
	/// flag (off).
	/// </summary>
	[Migration(428)]
	public class M0428_AddDepartmentTasksPg : Migration
	{
		public const string FlagKey = "Workforce.Tasks";

		public override void Up()
		{
			Execute.Sql(
				"INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) " +
				"SELECT '" + FlagKey + "', 'Workforce Pro tasks', " +
				"'Workforce Pro tasks (SM10) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the Tasks module, its dashboard widgets, v4 routes and the reminder and escalation sweep are hidden or skipped; the data is kept. Seeded off.', " +
				"'Workforce', false " +
				"WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = '" + FlagKey + "');");

			if (!Schema.Table("departmenttaskcategories").Exists())
			{
				Create.Table("departmenttaskcategories")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("color").AsString(20).Nullable()
					.WithColumn("sortorder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("defaultpriority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("requiresverification").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("verifiermustdiffer").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("completionnoterequired").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("completionphotorequired").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("completionsignaturelevel").AsInt32().Nullable()
					.WithColumn("escalationjson").AsString(int.MaxValue).Nullable()
					.WithColumn("duesoonminutes").AsInt32().NotNullable().WithDefaultValue(60)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttaskcategories_departmentid_sortorder ON departmenttaskcategories (departmentid, sortorder);");

			if (!Schema.Table("departmenttasks").Exists())
			{
				Create.Table("departmenttasks")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("displaynumber").AsCustom("citext").Nullable()
					.WithColumn("numberyear").AsInt32().NotNullable()
					.WithColumn("numbersequence").AsInt32().NotNullable()
					.WithColumn("title").AsString(200).NotNullable()
					.WithColumn("categoryid").AsString(36).Nullable()
					.WithColumn("priority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("dueon").AsDateTime2().Nullable()
					.WithColumn("audiencekind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("audienceid").AsCustom("citext").Nullable()
					.WithColumn("claimedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("startedon").AsDateTime2().Nullable()
					.WithColumn("completedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("completedon").AsDateTime2().Nullable()
					.WithColumn("verifiedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("verifiedon").AsDateTime2().Nullable()
					.WithColumn("cancelledon").AsDateTime2().Nullable()
					.WithColumn("cancelledbyuserid").AsCustom("citext").Nullable()
					.WithColumn("cancelkind").AsInt32().Nullable()
					.WithColumn("sourcekind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("sourceref").AsString(200).Nullable()
					.WithColumn("sourcelabel").AsString(500).Nullable()
					.WithColumn("callid").AsInt32().Nullable()
					.WithColumn("recurrenceid").AsString(36).Nullable()
					.WithColumn("occurrencekey").AsString(64).Nullable()
					.WithColumn("promotedworkorderid").AsString(36).Nullable()
					.WithColumn("completionsignatureid").AsString(64).Nullable()
					.WithColumn("overdueraisedon").AsDateTime2().Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_state_dueon ON departmenttasks (departmentid, state, dueon);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_audiencekind_audienceid_state ON departmenttasks (departmentid, audiencekind, audienceid, state);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_sourcekind_sourceref ON departmenttasks (departmentid, sourcekind, sourceref);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_claimedbyuserid_state ON departmenttasks (departmentid, claimedbyuserid, state);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_createdby ON departmenttasks (departmentid, createdby);");
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_departmenttasks_departmentid_numberyear_numbersequence ON departmenttasks (departmentid, numberyear, numbersequence);");
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_departmenttasks_recurrenceid_occurrencekey ON departmenttasks (recurrenceid, occurrencekey) WHERE recurrenceid IS NOT NULL;");

			if (!Schema.Table("departmenttaskevents").Exists())
			{
				Create.Table("departmenttaskevents")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("taskid").AsString(36).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("fromstate").AsInt32().Nullable()
					.WithColumn("tostate").AsInt32().Nullable()
					.WithColumn("subjectuserid").AsCustom("citext").Nullable()
					.WithColumn("recipients").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttaskevents_departmentid_taskid_createdon ON departmenttaskevents (departmentid, taskid, createdon);");

			Execute.Sql("ALTER TABLE IF EXISTS workforceproaddonstates ADD COLUMN IF NOT EXISTS lastnotifiedstate integer NULL;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE IF EXISTS workforceproaddonstates DROP COLUMN IF EXISTS lastnotifiedstate;");
			Execute.Sql("DROP TABLE IF EXISTS departmenttaskevents;");
			Execute.Sql("DROP TABLE IF EXISTS departmenttasks;");
			Execute.Sql("DROP TABLE IF EXISTS departmenttaskcategories;");
			Execute.Sql("DELETE FROM featureflags WHERE flagkey = '" + FlagKey + "';");
		}
	}
}
