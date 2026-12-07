using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Workforce Pro SM7 time and pay (shifts-scheduling-modernization-plan.md §4.7-§4.17, §14): pay codes, pay calendars, rule sets (FLSA 7(k),
	/// 40-hour and contract presets; RulesJson), member pay setup, timecards with their entries and append-only events, web time clock punches,
	/// leave / comp-time banks with their rules and append-only ledger, payroll export profiles and immutable export batches. Content columns are
	/// wholly private JSON (ADP catalog 42, sealed for protected departments with the IsProtected marker). EmployeeCompensationProfiles gains
	/// UserId for the member scope (CompensationScopes.Member): Workforce Pro writes member pay rates there and Business Ops reads them, so a
	/// department with both add-ons enters a rate once. Flags Workforce.Timecards, .TimeClock, .Accruals and .PayrollExport (children of
	/// Workforce.Pro) seeded off. GUID text ids; no foreign keys (UnlinkedDepartmentCleanup removes the rows). Existence-guarded for safe retry.
	/// </summary>
	[Migration(443)]
	public class M0443_AddWorkforcePayPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.Timecards', 'Workforce Pro timecards and pay', 'Workforce Pro time and pay (SM7) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: pay setup, timecards, the labor cost report, their v4 routes and the pay sweep are hidden or skipped; the data is kept. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.Timecards');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.TimeClock', 'Workforce Pro time clock', 'Workforce Pro web time clock (SM7), a child of Workforce.Timecards. Off: punches are hidden and refused; timecards build from the roster only. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.TimeClock');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.Accruals', 'Workforce Pro leave banks', 'Workforce Pro leave and comp-time banks (SM7), a child of Workforce.Timecards. Off: balances, grants and payouts are hidden or skipped; the ledger is kept. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.Accruals');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.PayrollExport', 'Workforce Pro payroll export', 'Workforce Pro payroll export batches (SM7), a child of Workforce.Timecards. Off: export profiles and batches are hidden and refused; past batches are kept. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.PayrollExport');");

			if (!Schema.Table("workforcepaycodes").Exists())
			{
				Create.Table("workforcepaycodes")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("code").AsString(20).NotNullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("category").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("basis").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("multiplier").AsDecimal(18, 4).NotNullable().WithDefaultValue(1m)
					.WithColumn("flatamount").AsDecimal(18, 4).Nullable()
					.WithColumn("externalcode").AsString(50).Nullable()
					.WithColumn("costingpaycode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("countsashoursworked").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("ispaid").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("accrualbankid").AsString(36).Nullable()
					.WithColumn("color").AsString(20).Nullable()
					.WithColumn("sortorder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("systemkey").AsString(50).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepaycodes_dept_sort ON workforcepaycodes (departmentid, sortorder);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepaycodes_dept_code ON workforcepaycodes (departmentid, code);");

			if (!Schema.Table("workforcepaycalendars").Exists())
			{
				Create.Table("workforcepaycalendars")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("frequency").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("anchordate").AsDateTime2().NotNullable()
					.WithColumn("secondperiodstartday").AsInt32().NotNullable().WithDefaultValue(16)
					.WithColumn("paydateoffsetdays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isdefault").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepaycalendars_dept ON workforcepaycalendars (departmentid);");

			if (!Schema.Table("workforcepayrulesets").Exists())
			{
				Create.Table("workforcepayrulesets")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("presetkey").AsString(50).Nullable()
					.WithColumn("version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("effectivefrom").AsDateTime2().NotNullable()
					.WithColumn("paycalendarid").AsString(36).Nullable()
					.WithColumn("workperioddays").AsInt32().NotNullable().WithDefaultValue(7)
					.WithColumn("workperiodanchor").AsDateTime2().NotNullable()
					.WithColumn("timeclockmode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("roleidscsv").AsString(1000).Nullable()
					.WithColumn("isdefault").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("priority").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("rulesjson").AsString(int.MaxValue).Nullable()
					.WithColumn("regularpaycodeid").AsString(36).Nullable()
					.WithColumn("overtimepaycodeid").AsString(36).Nullable()
					.WithColumn("doubletimepaycodeid").AsString(36).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepayrulesets_dept ON workforcepayrulesets (departmentid);");

			if (!Schema.Table("workforcepaymembers").Exists())
			{
				Create.Table("workforcepaymembers")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("rulesetid").AsString(36).Nullable()
					.WithColumn("costcenter").AsString(100).Nullable()
					.WithColumn("servicestartdate").AsDateTime2().Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcepaymembers_dept_userid ON workforcepaymembers (departmentid, userid);");

			if (!Schema.Table("workforcetimecards").Exists())
			{
				Create.Table("workforcetimecards")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("paycalendarid").AsString(36).NotNullable()
					.WithColumn("periodstart").AsDateTime2().NotNullable()
					.WithColumn("periodend").AsDateTime2().NotNullable()
					.WithColumn("rulesetid").AsString(36).Nullable()
					.WithColumn("rulesetversion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("totalhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("regularhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("overtimehours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("doubletimehours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("leavehours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("otherhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("compearnedhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("findingcount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("blockingcount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("paylinesjson").AsString(int.MaxValue).Nullable()
					.WithColumn("findingsjson").AsString(int.MaxValue).Nullable()
					.WithColumn("compelectionhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("calculatedon").AsDateTime2().Nullable()
					.WithColumn("submittedon").AsDateTime2().Nullable()
					.WithColumn("submittedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("approvedon").AsDateTime2().Nullable()
					.WithColumn("approvedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("lockedon").AsDateTime2().Nullable()
					.WithColumn("lockedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("exportbatchid").AsString(36).Nullable()
					.WithColumn("exportedon").AsDateTime2().Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcetimecards_dept_userid_cal_start ON workforcetimecards (departmentid, userid, paycalendarid, periodstart);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimecards_dept_cal_start_state ON workforcetimecards (departmentid, paycalendarid, periodstart, state);");

			if (!Schema.Table("workforcetimeentries").Exists())
			{
				Create.Table("workforcetimeentries")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("timecardid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("workdate").AsDateTime2().NotNullable()
					.WithColumn("startsonutc").AsDateTime2().Nullable()
					.WithColumn("endsonutc").AsDateTime2().Nullable()
					.WithColumn("hours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("units").AsDecimal(18, 4).Nullable()
					.WithColumn("paycodeid").AsString(36).Nullable()
					.WithColumn("source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("sourceref").AsString(200).Nullable()
					.WithColumn("issystem").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isexcluded").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("sleepinterrupted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("adjuststimecardid").AsString(36).Nullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("callid").AsInt32().Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimeentries_dept_timecardid ON workforcetimeentries (departmentid, timecardid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimeentries_dept_userid_workdate ON workforcetimeentries (departmentid, userid, workdate);");

			if (!Schema.Table("workforcetimecardevents").Exists())
			{
				Create.Table("workforcetimecardevents")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("timecardid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").Nullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("fromstate").AsInt32().Nullable()
					.WithColumn("tostate").AsInt32().Nullable()
					.WithColumn("entryid").AsString(36).Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimecardevents_dept_timecardid_created ON workforcetimecardevents (departmentid, timecardid, createdon);");

			if (!Schema.Table("workforcetimepunches").Exists())
			{
				Create.Table("workforcetimepunches")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("punchedon").AsDateTime2().NotNullable()
					.WithColumn("source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("latitude").AsDecimal(12, 7).Nullable()
					.WithColumn("longitude").AsDecimal(12, 7).Nullable()
					.WithColumn("accuracymeters").AsDecimal(10, 2).Nullable()
					.WithColumn("replacespunchid").AsString(36).Nullable()
					.WithColumn("isvoid").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimepunches_dept_userid_punchedon ON workforcetimepunches (departmentid, userid, punchedon);");

			if (!Schema.Table("workforceaccrualbanks").Exists())
			{
				Create.Table("workforceaccrualbanks")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("code").AsString(20).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("allownegative").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("maxbalancehours").AsDecimal(18, 4).Nullable()
					.WithColumn("carryovermaxhours").AsDecimal(18, 4).Nullable()
					.WithColumn("fiscalyearstartmonth").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("payoutpaycodeid").AsString(36).Nullable()
					.WithColumn("sortorder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforceaccrualbanks_dept_sort ON workforceaccrualbanks (departmentid, sortorder);");

			if (!Schema.Table("workforceaccrualrules").Exists())
			{
				Create.Table("workforceaccrualrules")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("bankid").AsString(36).NotNullable()
					.WithColumn("name").AsString(100).Nullable()
					.WithColumn("roleidscsv").AsString(1000).Nullable()
					.WithColumn("minservicemonths").AsInt32().Nullable()
					.WithColumn("maxservicemonths").AsInt32().Nullable()
					.WithColumn("method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ratehours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("waitingdays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforceaccrualrules_dept_bankid ON workforceaccrualrules (departmentid, bankid);");

			if (!Schema.Table("workforceaccrualentries").Exists())
			{
				Create.Table("workforceaccrualentries")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("bankid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("hours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("effectiveon").AsDateTime2().NotNullable()
					.WithColumn("sourcekind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("sourceref").AsString(200).Nullable()
					.WithColumn("reversesentryid").AsString(36).Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforceaccrualentries_dept_userid_bankid_eff ON workforceaccrualentries (departmentid, userid, bankid, effectiveon);");
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforceaccrualentries_dept_userid_bankid_sourceref ON workforceaccrualentries (departmentid, userid, bankid, sourceref) WHERE sourceref is not null;");

			if (!Schema.Table("workforcepayrollexportprofiles").Exists())
			{
				Create.Table("workforcepayrollexportprofiles")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("format").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("grouping").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("includeheader").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("dateformat").AsString(30).Nullable()
					.WithColumn("decimalplaces").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("columnsjson").AsString(int.MaxValue).Nullable()
					.WithColumn("paycodemapjson").AsString(int.MaxValue).Nullable()
					.WithColumn("presetkey").AsString(50).Nullable()
					.WithColumn("includeamounts").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepayrollexportprofiles_dept ON workforcepayrollexportprofiles (departmentid);");

			if (!Schema.Table("workforcepayrollexportbatches").Exists())
			{
				Create.Table("workforcepayrollexportbatches")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("profileid").AsString(36).NotNullable()
					.WithColumn("profileversion").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("profilename").AsString(100).Nullable()
					.WithColumn("paycalendarid").AsString(36).NotNullable()
					.WithColumn("periodstart").AsDateTime2().NotNullable()
					.WithColumn("periodend").AsDateTime2().NotNullable()
					.WithColumn("timecardcount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("membercount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("linecount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("totalhours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("checksum").AsString(64).Nullable()
					.WithColumn("filename").AsString(255).Nullable()
					.WithColumn("contenttype").AsString(100).Nullable()
					.WithColumn("supersedesbatchid").AsString(36).Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcepayrollexportbatches_dept_cal_start_created ON workforcepayrollexportbatches (departmentid, paycalendarid, periodstart, createdon);");

			Execute.Sql("ALTER TABLE IF EXISTS employeecompensationprofiles ADD COLUMN IF NOT EXISTS userid citext NULL;");
			Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_name = 'employeecompensationprofiles') THEN CREATE INDEX IF NOT EXISTS ix_employeecompensationprofiles_departmentid_userid ON employeecompensationprofiles (departmentid, userid) WHERE userid IS NOT NULL; END IF; END $$;");
		}

		public override void Down()
		{
			Execute.Sql("DROP INDEX IF EXISTS ix_employeecompensationprofiles_departmentid_userid;");
			Execute.Sql("ALTER TABLE IF EXISTS employeecompensationprofiles DROP COLUMN IF EXISTS userid;");
			if (Schema.Table("workforcepayrollexportbatches").Exists())
				Delete.Table("workforcepayrollexportbatches");
			if (Schema.Table("workforcepayrollexportprofiles").Exists())
				Delete.Table("workforcepayrollexportprofiles");
			if (Schema.Table("workforceaccrualentries").Exists())
				Delete.Table("workforceaccrualentries");
			if (Schema.Table("workforceaccrualrules").Exists())
				Delete.Table("workforceaccrualrules");
			if (Schema.Table("workforceaccrualbanks").Exists())
				Delete.Table("workforceaccrualbanks");
			if (Schema.Table("workforcetimepunches").Exists())
				Delete.Table("workforcetimepunches");
			if (Schema.Table("workforcetimecardevents").Exists())
				Delete.Table("workforcetimecardevents");
			if (Schema.Table("workforcetimeentries").Exists())
				Delete.Table("workforcetimeentries");
			if (Schema.Table("workforcetimecards").Exists())
				Delete.Table("workforcetimecards");
			if (Schema.Table("workforcepaymembers").Exists())
				Delete.Table("workforcepaymembers");
			if (Schema.Table("workforcepayrulesets").Exists())
				Delete.Table("workforcepayrulesets");
			if (Schema.Table("workforcepaycalendars").Exists())
				Delete.Table("workforcepaycalendars");
			if (Schema.Table("workforcepaycodes").Exists())
				Delete.Table("workforcepaycodes");
			// The flags' overrides, usage, targeting rules and prerequisite edges (either side) reference them: they go first (as M0442/M0444).
			const string flags = "(SELECT featureflagid FROM featureflags WHERE flagkey IN ('Workforce.Timecards', 'Workforce.TimeClock', 'Workforce.Accruals', 'Workforce.PayrollExport'))";
			Execute.Sql("DELETE FROM featureflagoverrides WHERE featureflagid IN " + flags + ";");
			Execute.Sql("DELETE FROM featureflagusages WHERE featureflagid IN " + flags + ";");
			Execute.Sql("DELETE FROM featureflagtargetingrules WHERE featureflagid IN " + flags + ";");
			Execute.Sql("DELETE FROM featureflagprerequisites WHERE featureflagid IN " + flags + " OR requiredfeatureflagid IN " + flags + ";");
			Execute.Sql("DELETE FROM featureflags WHERE flagkey IN ('Workforce.Timecards', 'Workforce.TimeClock', 'Workforce.Accruals', 'Workforce.PayrollExport');");
		}
	}
}
