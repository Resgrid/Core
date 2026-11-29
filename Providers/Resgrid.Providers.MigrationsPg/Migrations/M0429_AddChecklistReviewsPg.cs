using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0429_AddChecklistReviews: the Workforce Pro supervisor review tables (checklistreviewpolicies, checklistreviews,
	/// checklistreviewactions; member ids and the reviewer id as citext, as M0428 does) and the Workforce.Reviews flag (off).
	/// </summary>
	[Migration(429)]
	public class M0429_AddChecklistReviewsPg : Migration
	{
		public const string FlagKey = "Workforce.Reviews";

		public override void Up()
		{
			Execute.Sql(
				"INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) " +
				"SELECT '" + FlagKey + "', 'Workforce Pro supervisor review', " +
				"'Workforce Pro supervisor review (SM11) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: checklist review policies, review panels, the My reviews inbox, v4 routes and the review sweep are hidden or skipped, and no new review is opened; the data is kept. Seeded off.', " +
				"'Workforce', false " +
				"WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = '" + FlagKey + "');");

			if (!Schema.Table("checklistreviewpolicies").Exists())
			{
				Create.Table("checklistreviewpolicies")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("definitionid").AsString(36).NotNullable()
					.WithColumn("policy").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("reviewerkind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("reviewerid").AsCustom("citext").Nullable()
					.WithColumn("dueminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("allowsubmitterreview").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("approvalsignaturelevel").AsInt32().Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_checklistreviewpolicies_departmentid_definitionid ON checklistreviewpolicies (departmentid, definitionid);");

			if (!Schema.Table("checklistreviews").Exists())
			{
				Create.Table("checklistreviews")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("completionid").AsString(36).NotNullable()
					.WithColumn("definitionid").AsString(36).Nullable()
					.WithColumn("versionid").AsString(36).Nullable()
					.WithColumn("occurrenceid").AsString(36).Nullable()
					.WithColumn("submitteruserid").AsCustom("citext").Nullable()
					.WithColumn("submittedon").AsDateTime2().NotNullable()
					.WithColumn("faileditemcount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("policy").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("reviewerkind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("reviewerid").AsCustom("citext").Nullable()
					.WithColumn("allowsubmitterreview").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("approvalsignaturelevel").AsInt32().Nullable()
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("dueon").AsDateTime2().Nullable()
					.WithColumn("reviewedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("reviewedon").AsDateTime2().Nullable()
					.WithColumn("signatureid").AsString(64).Nullable()
					.WithColumn("correctscompletionid").AsString(36).Nullable()
					.WithColumn("correctedbycompletionid").AsString(36).Nullable()
					.WithColumn("overdueraisedon").AsDateTime2().Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_checklistreviews_departmentid_completionid ON checklistreviews (departmentid, completionid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_checklistreviews_departmentid_state_dueon ON checklistreviews (departmentid, state, dueon);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_checklistreviews_departmentid_reviewerkind_reviewerid_state ON checklistreviews (departmentid, reviewerkind, reviewerid, state);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_checklistreviews_departmentid_correctedbycompletionid ON checklistreviews (departmentid, correctedbycompletionid);");

			if (!Schema.Table("checklistreviewactions").Exists())
			{
				Create.Table("checklistreviewactions")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("reviewid").AsString(36).NotNullable()
					.WithColumn("completionid").AsString(36).Nullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("subjectuserid").AsCustom("citext").Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_checklistreviewactions_departmentid_reviewid_createdon ON checklistreviewactions (departmentid, reviewid, createdon);");
		}

		public override void Down()
		{
			Execute.Sql("DROP TABLE IF EXISTS checklistreviewactions;");
			Execute.Sql("DROP TABLE IF EXISTS checklistreviews;");
			Execute.Sql("DROP TABLE IF EXISTS checklistreviewpolicies;");
			Execute.Sql("DELETE FROM featureflags WHERE flagkey = '" + FlagKey + "';");
		}
	}
}
