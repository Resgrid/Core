using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0431_AddDepartmentTaskRecurrencesAndFiles: departmenttaskrecurrences and departmenttaskfiles (member ids and the
	/// audience id as citext, as M0428), their indexes, and the department / recurrence / state index on departmenttasks.
	/// </summary>
	[Migration(431)]
	public class M0431_AddDepartmentTaskRecurrencesAndFilesPg : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("departmenttaskrecurrences").Exists())
			{
				Create.Table("departmenttaskrecurrences")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("title").AsString(200).NotNullable()
					.WithColumn("categoryid").AsString(36).Nullable()
					.WithColumn("priority").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("audiencekind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("audienceid").AsCustom("citext").Nullable()
					.WithColumn("frequency").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("timezoneid").AsString(100).Nullable()
					.WithColumn("startdate").AsDateTime2().NotNullable()
					.WithColumn("enddate").AsDateTime2().Nullable()
					.WithColumn("clockminutes").AsString(100).Nullable()
					.WithColumn("weekdays").AsInt32().NotNullable().WithDefaultValue(127)
					.WithColumn("dayofmonth").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("monthofyear").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("dueafterminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("workshiftid").AsString(64).Nullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("isactive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("activefromutc").AsDateTime2().NotNullable()
					.WithColumn("generatedthroughutc").AsDateTime2().NotNullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttaskrecurrences_departmentid_isactive ON departmenttaskrecurrences (departmentid, isactive);");

			if (!Schema.Table("departmenttaskfiles").Exists())
			{
				Create.Table("departmenttaskfiles")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("taskid").AsString(36).NotNullable()
					.WithColumn("eventid").AsString(36).Nullable()
					.WithColumn("purpose").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("contenttype").AsString(100).NotNullable()
					.WithColumn("size").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("sha256").AsString(64).NotNullable()
					.WithColumn("data").AsCustom("bytea").Nullable()
					.WithColumn("scanstate").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttaskfiles_departmentid_taskid ON departmenttaskfiles (departmentid, taskid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_departmenttasks_departmentid_recurrenceid_state ON departmenttasks (departmentid, recurrenceid, state) WHERE recurrenceid IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("DROP INDEX IF EXISTS ix_departmenttasks_departmentid_recurrenceid_state;");
			Execute.Sql("DROP TABLE IF EXISTS departmenttaskfiles;");
			Execute.Sql("DROP TABLE IF EXISTS departmenttaskrecurrences;");
		}
	}
}
