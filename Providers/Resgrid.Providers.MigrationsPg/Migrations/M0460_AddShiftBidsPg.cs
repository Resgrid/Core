using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts-scheduling-modernization-plan.md §4.16, SM8, §12): the seniority list and policy (D11; rank
	/// order is the revived Ranks.SortWeight), bid rounds with their options and bidders, the append-only pick ledger (unique per round and
	/// sequence, and per round and client request id) and standing position (seat) holders. TimeOffRequests gains SourceKey ("bid:{pickId}",
	/// unique per department when set) so a vacation pick's time off is written once. Flag Workforce.Bids (a child of Workforce.Pro) seeded
	/// off. GUID text ids; every column operational (no ADP catalog); no foreign keys (UnlinkedDepartmentCleanup removes the rows).
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(460)]
	public class M0460_AddShiftBidsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.Bids', 'Workforce Pro bids and seniority', 'Workforce Pro bids and seniority (SM8) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the seniority list, bid rounds, their v4 routes and the round timers are hidden or skipped; the data is kept. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.Bids');");

			if (!Schema.Table("workforcememberseniorities").Exists())
			{
				Create.Table("workforcememberseniorities")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("senioritydate").AsDateTime2().Nullable()
					.WithColumn("listnumber").AsInt32().Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcememberseniorities_dept_userid ON workforcememberseniorities (departmentid, userid);");

			if (!Schema.Table("workforcesenioritypolicies").Exists())
			{
				Create.Table("workforcesenioritypolicies")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("defaultfromemployment").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("tiebreaks").AsString(200).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcesenioritypolicies_dept ON workforcesenioritypolicies (departmentid);");

			if (!Schema.Table("workforcebidrounds").Exists())
			{
				Create.Table("workforcebidrounds")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("status").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ordermode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("lanemode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("audiencekind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("audienceids").AsString(4000).Nullable()
					.WithColumn("openson").AsDateTime2().Nullable()
					.WithColumn("closeson").AsDateTime2().Nullable()
					.WithColumn("turnminutes").AsInt32().NotNullable().WithDefaultValue(1440)
					.WithColumn("timeoutbehavior").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("pickspermember").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("periodstart").AsDateTime2().Nullable()
					.WithColumn("periodend").AsDateTime2().Nullable()
					.WithColumn("applyfrom").AsDateTime2().Nullable()
					.WithColumn("timeofftypeid").AsInt32().Nullable()
					.WithColumn("mindaysperpick").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("maxdaysperpick").AsInt32().NotNullable().WithDefaultValue(14)
					.WithColumn("maxdayspermember").AsInt32().Nullable()
					.WithColumn("slotscope").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("slotlimitperday").AsInt32().Nullable()
					.WithColumn("countexistingtimeoff").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("reliefruleid").AsInt32().Nullable()
					.WithColumn("notify").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("openedon").AsDateTime2().Nullable()
					.WithColumn("openedby").AsCustom("citext").Nullable()
					.WithColumn("closedon").AsDateTime2().Nullable()
					.WithColumn("closedby").AsCustom("citext").Nullable()
					.WithColumn("closereason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("pausedon").AsDateTime2().Nullable()
					.WithColumn("reliefrefreshfrom").AsDateTime2().Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			// A relief round's pending relief-day rewrite (a pick's group change whose days are not rewritten yet; the bid sweep retries it).
			if (Schema.Table("workforcebidrounds").Exists() && !Schema.Table("workforcebidrounds").Column("reliefrefreshfrom").Exists())
				Alter.Table("workforcebidrounds").AddColumn("reliefrefreshfrom").AsDateTime2().Nullable();
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcebidrounds_dept_status ON workforcebidrounds (departmentid, status);");

			if (!Schema.Table("workforcebidoptions").Exists())
			{
				Create.Table("workforcebidoptions")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("roundid").AsString(36).NotNullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("groupid").AsInt32().Nullable()
					.WithColumn("shiftpositionid").AsInt32().Nullable()
					.WithColumn("reliefgroup").AsInt32().Nullable()
					.WithColumn("capacity").AsInt32().Nullable()
					.WithColumn("sortorder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcebidoptions_dept_roundid ON workforcebidoptions (departmentid, roundid);");

			if (!Schema.Table("workforcebidders").Exists())
			{
				Create.Table("workforcebidders")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("roundid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("lane").AsString(64).Nullable()
					.WithColumn("position").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("senioritydate").AsDateTime2().Nullable()
					.WithColumn("senioritydatesource").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("rankorder").AsInt32().Nullable()
					.WithColumn("listnumber").AsInt32().Nullable()
					.WithColumn("employmentstart").AsDateTime2().Nullable()
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("picksmade").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("turnstaken").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("turnstartedon").AsDateTime2().Nullable()
					.WithColumn("turndueon").AsDateTime2().Nullable()
					.WithColumn("finishedon").AsDateTime2().Nullable()
					.WithColumn("lastreason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("movedtoend").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcebidders_dept_roundid_userid ON workforcebidders (departmentid, roundid, userid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcebidders_dept_state_turndueon ON workforcebidders (departmentid, state, turndueon);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcebidders_dept_userid ON workforcebidders (departmentid, userid);");

			if (!Schema.Table("workforcebidpicks").Exists())
			{
				Create.Table("workforcebidpicks")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("roundid").AsString(36).NotNullable()
					.WithColumn("bidderid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("sequence").AsInt32().NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("reason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("optionid").AsString(36).Nullable()
					.WithColumn("startdate").AsDateTime2().Nullable()
					.WithColumn("enddate").AsDateTime2().Nullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("shiftpositionid").AsInt32().Nullable()
					.WithColumn("reliefruleid").AsInt32().Nullable()
					.WithColumn("reliefgroup").AsInt32().Nullable()
					.WithColumn("previousreliefgroup").AsInt32().Nullable()
					.WithColumn("previousshiftid").AsInt32().Nullable()
					.WithColumn("previousgroupid").AsInt32().Nullable()
					.WithColumn("voidspickid").AsString(36).Nullable()
					.WithColumn("onbehalf").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("actoruserid").AsCustom("citext").Nullable()
					.WithColumn("requestid").AsString(64).Nullable()
					.WithColumn("appliedkind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("appliedref").AsString(64).Nullable()
					.WithColumn("rosterundo").AsString(int.MaxValue).Nullable();
			}
			// A shift pick's undo data (the roster rows it changed, with their dates), so a void restores exactly what the pick replaced.
			if (Schema.Table("workforcebidpicks").Exists() && !Schema.Table("workforcebidpicks").Column("rosterundo").Exists())
				Alter.Table("workforcebidpicks").AddColumn("rosterundo").AsString(int.MaxValue).Nullable();
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcebidpicks_dept_roundid_sequence ON workforcebidpicks (departmentid, roundid, sequence);");
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcebidpicks_dept_roundid_requestid ON workforcebidpicks (departmentid, roundid, requestid) WHERE requestid IS NOT NULL;");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcebidpicks_dept_userid ON workforcebidpicks (departmentid, userid);");

			if (!Schema.Table("workforcepositionholders").Exists())
			{
				Create.Table("workforcepositionholders")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("shiftid").AsInt32().NotNullable()
					.WithColumn("shiftpositionid").AsInt32().NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("effectivefrom").AsDateTime2().NotNullable()
					.WithColumn("effectiveto").AsDateTime2().Nullable()
					.WithColumn("sourcepickid").AsString(36).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepositionholders_dept_shiftpositionid ON workforcepositionholders (departmentid, shiftpositionid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepositionholders_dept_userid ON workforcepositionholders (departmentid, userid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepositionholders_dept_shiftid ON workforcepositionholders (departmentid, shiftid);");

			// A vacation pick's time off carries its apply key, so the pick is applied once however often it is retried.
			if (Schema.Table("timeoffrequests").Exists())
			{
				Execute.Sql("ALTER TABLE timeoffrequests ADD COLUMN IF NOT EXISTS sourcekey varchar(64) NULL;");
				Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_timeoffrequests_dept_sourcekey ON timeoffrequests (departmentid, sourcekey) WHERE sourcekey IS NOT NULL;");
			}
		}

		public override void Down()
		{
			Execute.Sql("DROP INDEX IF EXISTS ux_timeoffrequests_dept_sourcekey;");
			Execute.Sql("ALTER TABLE IF EXISTS timeoffrequests DROP COLUMN IF EXISTS sourcekey;");
			if (Schema.Table("workforcepositionholders").Exists())
				Delete.Table("workforcepositionholders");
			if (Schema.Table("workforcebidpicks").Exists())
				Delete.Table("workforcebidpicks");
			if (Schema.Table("workforcebidders").Exists())
				Delete.Table("workforcebidders");
			if (Schema.Table("workforcebidoptions").Exists())
				Delete.Table("workforcebidoptions");
			if (Schema.Table("workforcebidrounds").Exists())
				Delete.Table("workforcebidrounds");
			if (Schema.Table("workforcesenioritypolicies").Exists())
				Delete.Table("workforcesenioritypolicies");
			if (Schema.Table("workforcememberseniorities").Exists())
				Delete.Table("workforcememberseniorities");
			// The flag's overrides, usage, targeting rules and prerequisite edges (either side) reference it: they go first (as M0443).
			const string flag = "(SELECT featureflagid FROM featureflags WHERE flagkey = 'Workforce.Bids')";
			Execute.Sql("DELETE FROM featureflagoverrides WHERE featureflagid IN " + flag + ";");
			Execute.Sql("DELETE FROM featureflagusages WHERE featureflagid IN " + flag + ";");
			Execute.Sql("DELETE FROM featureflagtargetingrules WHERE featureflagid IN " + flag + ";");
			Execute.Sql("DELETE FROM featureflagprerequisites WHERE featureflagid IN " + flag + " OR requiredfeatureflagid IN " + flag + ";");
			Execute.Sql("DELETE FROM featureflags WHERE flagkey = 'Workforce.Bids';");
		}
	}
}
