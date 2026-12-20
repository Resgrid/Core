using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// The PostgreSQL twin of M0506_AddHostedParityIndexes: the secondary indexes the hosted SQL Server carries from the
	/// Entity Framework era (UserStates by UserId, Calls by DepartmentId/State/IsDeleted, the foreign-key and per-department
	/// lookups) that no migration creates. M0001 creates no secondary index, so every PostgreSQL install lacked all of them.
	///
	/// PostgreSQL index names are unique per schema, so each is named for its table (ix_table_columns). Every PostgreSQL
	/// database is built by these migrations, which never created any of these names, so IF NOT EXISTS on the name is the
	/// whole guard. TransactionBehavior.None because CREATE INDEX CONCURRENTLY cannot run inside a transaction; a
	/// concurrent build that failed part-way leaves an invalid index behind, which IF NOT EXISTS would then keep, so those
	/// are dropped first and a re-run builds them again.
	/// </summary>
	[Migration(506, TransactionBehavior.None)]
	public class M0506_AddHostedParityIndexesPg : Migration
	{
		/// <summary>Table and key columns, in key order.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("actionlogs", new[] { "userid" }),
			("automations", new[] { "departmentid" }),
			("calendaritemattendees", new[] { "userid" }),
			("calendaritems", new[] { "departmentid" }),
			("calendaritemtypes", new[] { "departmentid" }),
			("calldispatches", new[] { "actionlogid" }),
			("calldispatches", new[] { "userid" }),
			("calldispatchgroups", new[] { "departmentgroupid" }),
			("calldispatchroles", new[] { "roleid" }),
			("calldispatchunits", new[] { "unitid" }),
			("calllogs", new[] { "callid" }),
			("calllogs", new[] { "departmentid" }),
			("calllogs", new[] { "loggedbyuserid" }),
			("callnotes", new[] { "userid" }),
			("callquicktemplates", new[] { "createdbyuserid" }),
			("callquicktemplates", new[] { "departmentid" }),
			("calls", new[] { "closedbyuserid" }),
			("calls", new[] { "departmentid", "state", "isdeleted" }),
			("calls", new[] { "reportinguserid" }),
			("calltypes", new[] { "departmentid" }),
			("callunits", new[] { "callid" }),
			("callunits", new[] { "unitid" }),
			("callunits", new[] { "unitstateid" }),
			("commanddefinitionrolepersonnelroles", new[] { "personnelroleid" }),
			("commanddefinitionroleunittypes", new[] { "unittypeid" }),
			("commanddefinitions", new[] { "calltypeid" }),
			("commanddefinitions", new[] { "departmentid" }),
			("customstates", new[] { "departmentid" }),
			("departmentcallemails", new[] { "departmentid" }),
			("departmentcallpriorities", new[] { "departmentid" }),
			("departmentcallpruning", new[] { "departmentid" }),
			("departmentfiles", new[] { "departmentid" }),
			("departmentgroupmembers", new[] { "userid" }),
			("departmentgroups", new[] { "addressid" }),
			("departmentgroups", new[] { "parentdepartmentgroupid" }),
			("departmentlinks", new[] { "departmentid" }),
			("departmentlinks", new[] { "linkeddepartmentid" }),
			("departmentmembers", new[] { "userid" }),
			("departmentnotifications", new[] { "departmentid" }),
			("departmentprofilearticles", new[] { "createdbyuserid" }),
			("departmentprofilearticles", new[] { "departmentprofileid" }),
			("departmentprofileinvites", new[] { "departmentprofileid" }),
			("departmentprofilemessages", new[] { "callid" }),
			("departmentprofilemessages", new[] { "departmentprofileid" }),
			("departmentprofilemessages", new[] { "replytomessageid" }),
			("departmentprofiles", new[] { "addressid" }),
			("departmentprofiles", new[] { "departmentid" }),
			("departmentprofileuserfollows", new[] { "departmentprofileid" }),
			("departmentprofileuserfollows", new[] { "departmentprofileuserid" }),
			("departments", new[] { "addressid" }),
			("departments", new[] { "managinguserid" }),
			("departmentsettings", new[] { "departmentid" }),
			("dispatchprotocols", new[] { "departmentid" }),
			("distributionlistmembers", new[] { "userid" }),
			("distributionlists", new[] { "departmentid" }),
			("documents", new[] { "departmentid" }),
			("documents", new[] { "userid" }),
			("files", new[] { "departmentid" }),
			("files", new[] { "messageid" }),
			("inventories", new[] { "addedbyuserid" }),
			("inventories", new[] { "departmentid" }),
			("inventories", new[] { "groupid" }),
			("inventories", new[] { "typeid" }),
			("inventories", new[] { "unitid" }),
			("inventorytypes", new[] { "departmentid" }),
			("invites", new[] { "code" }),
			("invites", new[] { "sendinguserid" }),
			("logattachments", new[] { "logid" }),
			("logs", new[] { "callid" }),
			("logs", new[] { "departmentid" }),
			("logs", new[] { "investigatedbyuserid" }),
			("logs", new[] { "loggedbyuserid" }),
			("logs", new[] { "officeruserid" }),
			("logs", new[] { "stationgroupid" }),
			("logunits", new[] { "unitid" }),
			("logusers", new[] { "unitid" }),
			("logusers", new[] { "userid" }),
			("messages", new[] { "receivinguserid" }),
			("messages", new[] { "sendinguserid" }),
			("notes", new[] { "departmentid" }),
			("notificationalerts", new[] { "departmentgroupid" }),
			("notificationalerts", new[] { "departmentid" }),
			("payments", new[] { "departmentid" }),
			("payments", new[] { "planid" }),
			("payments", new[] { "purchasinguserid" }),
			("permissions", new[] { "departmentid" }),
			("personnelcertifications", new[] { "userid" }),
			("personnelroles", new[] { "departmentid" }),
			("personnelroleusers", new[] { "userid" }),
			("poitypes", new[] { "departmentid" }),
			("pushuris", new[] { "userid" }),
			("ranks", new[] { "departmentid" }),
			("resourceorderfills", new[] { "accepteduserid" }),
			("resourceorderfills", new[] { "departmentid" }),
			("resourceorderfills", new[] { "fillinguserid" }),
			("resourceorderfills", new[] { "leaduserid" }),
			("resourceorderfillunits", new[] { "unitid" }),
			("resourceordersettings", new[] { "departmentid" }),
			("resourceordersettings", new[] { "roleallowedtofulfilordersroleid" }),
			("scheduledtasklogs", new[] { "scheduledtaskid" }),
			("scheduledtasks", new[] { "userid" }),
			("shiftadmins", new[] { "userid" }),
			("shiftgroupassignments", new[] { "userid" }),
			("shiftgrouproles", new[] { "personnelroleid" }),
			("shiftgroups", new[] { "departmentgroupid" }),
			("shiftpersons", new[] { "groupid" }),
			("shiftpersons", new[] { "userid" }),
			("shifts", new[] { "departmentid" }),
			("shiftsignups", new[] { "departmentgroupid" }),
			("shiftsignups", new[] { "userid" }),
			("shiftsignuptrades", new[] { "sourceshiftsignupid" }),
			("shiftsignuptrades", new[] { "userid" }),
			("shiftsignuptradeusershifts", new[] { "shiftsignupid" }),
			("shiftstaffingpersons", new[] { "groupid" }),
			("shiftstaffingpersons", new[] { "userid" }),
			("shiftstaffings", new[] { "addedbyuserid" }),
			("shiftstaffings", new[] { "shiftid" }),
			("trainings", new[] { "departmentid" }),
			("trainingusers", new[] { "userid" }),
			("unitlocations", new[] { "unitid" }),
			("unitlogs", new[] { "unitid" }),
			("unitroles", new[] { "unitid" }),
			("units", new[] { "stationgroupid" }),
			("unitstateroles", new[] { "userid" }),
			("unittypes", new[] { "departmentid" }),
			("userprofiles", new[] { "userid" }),
			("userstates", new[] { "userid" })
		};

		/// <summary>At most 63 bytes, PostgreSQL's identifier limit (HostedParityIndexTests holds it).</summary>
		public static string IndexName((string Table, string[] Columns) index) =>
			$"ix_{index.Table}_{string.Join("_", index.Columns)}";

		public override void Up()
		{
			var names = string.Join(", ", Indexes.Select(index => $"'{IndexName(index)}'"));
			Execute.Sql($@"
				DO $$
				DECLARE invalid_index record;
				BEGIN
					FOR invalid_index IN
						SELECT n.nspname AS schema_name, c.relname AS index_name
						FROM pg_class c
						JOIN pg_index i ON i.indexrelid = c.oid
						JOIN pg_namespace n ON n.oid = c.relnamespace
						WHERE n.nspname = current_schema()
						AND c.relname IN ({names})
						AND NOT i.indisvalid
					LOOP
						EXECUTE format('DROP INDEX %I.%I', invalid_index.schema_name, invalid_index.index_name);
					END LOOP;
				END $$;");

			foreach (var index in Indexes)
				Execute.Sql($"CREATE INDEX CONCURRENTLY IF NOT EXISTS {IndexName(index)} ON {index.Table} ({string.Join(", ", index.Columns)});");
		}

		public override void Down()
		{
			foreach (var index in Indexes.Reverse())
				Execute.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {IndexName(index)};");
		}
	}
}
