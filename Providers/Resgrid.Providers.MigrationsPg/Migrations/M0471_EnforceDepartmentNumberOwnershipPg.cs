using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(471)]
	public sealed class M0471_EnforceDepartmentNumberOwnershipPg : Migration
	{
		private const string Activations = "departmentnumberingactivations";
		private const string Owners = "departmentnumberowners";
		private const string Claims = "departmentnumberclaims";
		private static readonly (string Family, string Table, string Id, string Number, string? Fallback)[] Sources =
		{
			("call", "calls", "callid", "number", null),
			("rms-record", "rmsoperationalrecords", "rmsoperationalrecordid", "recordnumber", null),
			("rms-record", "rmsincidentreports", "rmsincidentreportid", "recordnumber", null),
			("work-order", "workorders", "id", "displaynumber", "numbersequence"),
			("invoice", "invoices", "invoiceid", "displaynumber", "invoicenumber"),
			("bid", "bids", "bidid", "displaynumber", "bidnumber"),
			("time-report", "deploymenttimereports", "deploymenttimereportid", "displaynumber", "reportnumber"),
			("records-request", "rmsdisclosurerequests", "rmsdisclosurerequestid", "requestnumber", null),
			("occupancy", "rmsoccupancies", "rmsoccupancyid", "occupancynumber", null),
			("inspection", "rmsinspections", "rmsinspectionid", "inspectionnumber", null),
			("permit", "rmspermits", "rmspermitid", "permitnumber", null),
			("investigation", "rmsinvestigationcases", "rmsinvestigationcaseid", "casenumber", null),
			("evidence", "rmsinvestigationevidence", "rmsinvestigationevidenceid", "evidencenumber", null),
			("alarm-request", "rmscrralarmrequests", "rmscrralarmrequestid", "requestnumber", null),
			("protocol", "dispatchprotocols", "dispatchprotocolid", "number", null)
		};

		public override void Up()
		{
			Create.Table(Activations)
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("family").AsAnsiString(32).NotNullable()
				.WithColumn("activatedon").AsDateTime2().NotNullable();
			Create.PrimaryKey("pk_departmentnumberingactivations").OnTable(Activations).Columns("departmentid", "family");

			Create.Table(Owners)
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("family").AsAnsiString(32).NotNullable()
				.WithColumn("numberkey").AsAnsiString(64).NotNullable()
				.WithColumn("sourcetable").AsAnsiString(48).NotNullable()
				.WithColumn("ownerid").AsString(128).NotNullable();
			Create.PrimaryKey("pk_departmentnumberowners").OnTable(Owners)
				.Columns("departmentid", "family", "numberkey", "sourcetable", "ownerid");
			Alter.Table(Claims).AddColumn("writertransaction").AsAnsiString(32).Nullable();
			Alter.Table(Claims).AddColumn("issuedtext").AsString(int.MaxValue).Nullable();
			Create.Index("ix_departmentnumberclaims_writer").OnTable(Claims)
				.OnColumn("departmentid").Ascending().OnColumn("family").Ascending().OnColumn("writertransaction").Ascending();

			foreach (var source in Sources)
				if (Schema.Table(source.Table).Column(source.Id).Exists())
					AddGuard(source.Family, source.Table, source.Id, source.Number, source.Fallback);
		}

		private void AddGuard(string family, string table, string id, string number, string? fallback)
		{
			Execute.Sql(GuardSql(family, table, id, number, fallback));

			Execute.Sql($"CREATE TRIGGER rg_number_guard AFTER INSERT OR UPDATE ON {table} FOR EACH ROW EXECUTE FUNCTION rg_number_guard_{table}();");
		}

		internal static string GuardSql(string family, string table, string id, string number, string? fallback, bool allowTransfer = false, bool requireReview = false)
		{
			string Value(string row)
			{
				if (fallback == null) return $"{row}.{number}::text";
				var digits = $"{row}.{fallback}::text";
				var builtIn = family == "work-order"
					? $"concat('WO-', {row}.numberyear, '-', CASE WHEN {row}.{fallback} < 1000000 THEN lpad({digits}, 6, '0') ELSE {digits} END)"
					: digits;
				return $"coalesce(nullif({row}.{number}::text, ''), {builtIn})";
			}

			var requireNumber = requireReview ? """
					IF NULLIF(btrim(proposed), '') IS NULL
						AND (TG_OP = 'INSERT' OR NULLIF(btrim(prior), '') IS NOT NULL) THEN
						RAISE EXCEPTION 'Activated calls require an issued number';
					END IF;
				""" : "";
			var approval = requireReview ? """
					AND j.approvedon IS NOT NULL AND EXISTS
								(SELECT 1 FROM callrenumberaudit a WHERE a.jobid = j.jobid AND a.departmentid = j.departmentid
									AND a.userid = j.userid AND a.action = 'Approved')
				""" : "";
			var approvedTransfer = allowTransfer ? $"""
						AND NOT EXISTS (
							SELECT 1 FROM callnumbertransfers t
							JOIN callrenumberjobs j ON j.jobid = t.operationid AND j.departmentid = t.departmentid AND j.isreassignment AND j.state = 0
							{approval}
							JOIN callnumbertransfers incoming ON incoming.operationid = t.operationid AND incoming.departmentid = t.departmentid
								AND incoming.writertransaction = t.writertransaction AND incoming.tocallid = t.fromcallid
							JOIN calls donor ON donor.departmentid = t.departmentid AND donor.callid = t.fromcallid
								AND NOT donor.isdeleted AND donor.number::text COLLATE "C" = incoming.number COLLATE "C"
								AND donor.loggedon = incoming.tologgedon
							WHERE t.departmentid = NEW.departmentid AND t.numberkey = claimkey AND t.tocallid = NEW.callid
								AND t.tologgedon = NEW.loggedon AND t.writertransaction = pg_current_xact_id()::text
								AND t.number COLLATE "C" = proposed COLLATE "C" AND NOT NEW.isdeleted
								AND o.sourcetable = 'calls' AND o.ownerid = t.fromcallid::varchar(128))
					""" : "";
			return $"""
				CREATE OR REPLACE FUNCTION rg_number_guard_{table}() RETURNS trigger LANGUAGE plpgsql AS $$
				DECLARE proposed text; prior text; claimkey varchar(64); ownerkey varchar(128);
				BEGIN
					IF TG_OP = 'UPDATE' THEN
						IF OLD.departmentid <> NEW.departmentid AND EXISTS
							(SELECT 1 FROM {Activations} WHERE departmentid IN (OLD.departmentid, NEW.departmentid) AND family = '{family}') THEN
							RAISE EXCEPTION 'Numbered rows cannot change department';
						END IF;
						prior := {Value("OLD")};
					END IF;
					IF NOT EXISTS (SELECT 1 FROM {Activations} WHERE departmentid = NEW.departmentid AND family = '{family}') THEN
						RETURN NEW;
					END IF;
					proposed := {Value("NEW")};
					{requireNumber}
					IF proposed COLLATE "C" IS NOT DISTINCT FROM prior COLLATE "C" OR NULLIF(btrim(proposed), '') IS NULL THEN
						RETURN NEW;
					END IF;
					ownerkey := NEW.{id}::varchar(128);
					SELECT numberkey INTO claimkey FROM {Claims}
						WHERE departmentid = NEW.departmentid AND family = '{family}'
							AND writertransaction = pg_current_xact_id()::text AND issuedtext COLLATE "C" = proposed COLLATE "C"
						FOR UPDATE;
					IF NOT FOUND OR EXISTS (SELECT 1 FROM {Owners} o WHERE departmentid = NEW.departmentid AND family = '{family}'
						AND numberkey = claimkey AND (sourcetable <> '{table}' OR ownerid <> ownerkey)
						{approvedTransfer}) THEN
						RAISE EXCEPTION 'Number changes require an unoccupied reservation in the current transaction';
					END IF;
					INSERT INTO {Owners} (departmentid, family, numberkey, sourcetable, ownerid) VALUES
						(NEW.departmentid, '{family}', claimkey, '{table}', ownerkey) ON CONFLICT DO NOTHING;
					RETURN NEW;
				END $$;
				""";
		}

		public override void Down()
		{
			Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM departmentnumberingactivations) OR EXISTS (SELECT 1 FROM departmentnumberowners) THEN RAISE EXCEPTION 'Numbering ownership must be preserved'; END IF; END $$;");
			foreach (var source in Sources)
			{
				if (Schema.Table(source.Table).Exists())
					Execute.Sql($"DROP TRIGGER IF EXISTS rg_number_guard ON {source.Table}");
				Execute.Sql($"DROP FUNCTION IF EXISTS rg_number_guard_{source.Table}()");
			}
			Delete.Index("ix_departmentnumberclaims_writer").OnTable(Claims);
			Delete.Column("writertransaction").FromTable(Claims);
			Delete.Column("issuedtext").FromTable(Claims);
			Delete.Table(Owners);
			Delete.Table(Activations);
		}
	}
}
