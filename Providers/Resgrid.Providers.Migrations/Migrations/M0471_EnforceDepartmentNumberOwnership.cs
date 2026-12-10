using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(471)]
	public sealed class M0471_EnforceDepartmentNumberOwnership : Migration
	{
		private const string Activations = "DepartmentNumberingActivations";
		private const string Owners = "DepartmentNumberOwners";
		private const string Claims = "DepartmentNumberClaims";
		private static readonly (string Family, string Table, string Id, string Number, string Fallback)[] Sources =
		{
			("call", "Calls", "CallId", "Number", null),
			("rms-record", "RmsOperationalRecords", "RmsOperationalRecordId", "RecordNumber", null),
			("rms-record", "RmsIncidentReports", "RmsIncidentReportId", "RecordNumber", null),
			("work-order", "WorkOrders", "Id", "DisplayNumber", "NumberSequence"),
			("invoice", "Invoices", "InvoiceId", "DisplayNumber", "InvoiceNumber"),
			("bid", "Bids", "BidId", "DisplayNumber", "BidNumber"),
			("time-report", "DeploymentTimeReports", "DeploymentTimeReportId", "DisplayNumber", "ReportNumber"),
			("records-request", "RmsDisclosureRequests", "RmsDisclosureRequestId", "RequestNumber", null),
			("occupancy", "RmsOccupancies", "RmsOccupancyId", "OccupancyNumber", null),
			("inspection", "RmsInspections", "RmsInspectionId", "InspectionNumber", null),
			("permit", "RmsPermits", "RmsPermitId", "PermitNumber", null),
			("investigation", "RmsInvestigationCases", "RmsInvestigationCaseId", "CaseNumber", null),
			("evidence", "RmsInvestigationEvidence", "RmsInvestigationEvidenceId", "EvidenceNumber", null),
			("alarm-request", "RmsCrrAlarmRequests", "RmsCrrAlarmRequestId", "RequestNumber", null),
			("protocol", "DispatchProtocols", "DispatchProtocolId", "Number", null)
		};

		public override void Up()
		{
			Create.Table(Activations)
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("Family").AsAnsiString(32).NotNullable()
				.WithColumn("ActivatedOn").AsDateTime2().NotNullable();
			Create.PrimaryKey("PK_DepartmentNumberingActivations").OnTable(Activations).Columns("DepartmentId", "Family");

			Create.Table(Owners)
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("Family").AsAnsiString(32).NotNullable()
				.WithColumn("NumberKey").AsAnsiString(64).NotNullable()
				.WithColumn("SourceTable").AsAnsiString(48).NotNullable()
				.WithColumn("OwnerId").AsString(128).NotNullable();
			Create.PrimaryKey("PK_DepartmentNumberOwners").OnTable(Owners)
				.Columns("DepartmentId", "Family", "NumberKey", "SourceTable", "OwnerId");
			Alter.Table(Claims).AddColumn("WriterTransaction").AsAnsiString(32).Nullable();
			Alter.Table(Claims).AddColumn("IssuedText").AsString(int.MaxValue).Nullable();
			Create.Index("IX_DepartmentNumberClaims_Writer").OnTable(Claims)
				.OnColumn("DepartmentId").Ascending().OnColumn("Family").Ascending().OnColumn("WriterTransaction").Ascending();

			foreach (var source in Sources)
				if (Schema.Table(source.Table).Column(source.Id).Exists())
					AddGuard(source.Family, source.Table, source.Id, source.Number, source.Fallback);
		}

		private void AddGuard(string family, string table, string id, string number, string fallback)
		{
			Execute.Sql(GuardSql(family, table, id, number, fallback));
		}

		internal static string GuardSql(string family, string table, string id, string number, string fallback, bool replace = false, bool allowTransfer = false, bool requireReview = false)
		{
			string Value(string row)
			{
				if (fallback == null) return $"{row}.[{number}]";
				var digits = $"CAST({row}.[{fallback}] AS varchar(32))";
				var builtIn = family == "work-order"
					? $"CONCAT('WO-', {row}.[NumberYear], '-', CASE WHEN {row}.[{fallback}] < 1000000 THEN RIGHT(CONCAT('000000', {digits}), 6) ELSE {digits} END)"
					: digits;
				return $"COALESCE(NULLIF({row}.[{number}], ''), {builtIn})";
			}

			var requireNumber = requireReview ? """
						IF EXISTS (SELECT 1 FROM inserted i JOIN [DepartmentNumberingActivations] a ON a.DepartmentId = i.DepartmentId AND a.Family = 'call'
							LEFT JOIN deleted d ON d.CallId = i.CallId WHERE NULLIF(LTRIM(RTRIM(i.Number)), '') IS NULL
								AND (d.CallId IS NULL OR NULLIF(LTRIM(RTRIM(d.Number)), '') IS NOT NULL))
							THROW 50005, 'Activated calls require an issued number', 1;
					""" : "";
			var approval = requireReview ? """
					AND j.ApprovedOn IS NOT NULL AND EXISTS
									(SELECT 1 FROM [CallRenumberAudit] a WHERE a.JobId = j.JobId AND a.DepartmentId = j.DepartmentId
										AND a.UserId = j.UserId AND a.Action = 'Approved')
				""" : "";
			var approvedTransfer = allowTransfer ? $"""
							AND NOT EXISTS (
								SELECT 1 FROM [CallNumberTransfers] t
								JOIN [CallRenumberJobs] j ON j.JobId = t.OperationId AND j.DepartmentId = t.DepartmentId AND j.IsReassignment = 1 AND j.State = 0
							{approval}
								JOIN inserted recipient ON recipient.DepartmentId = t.DepartmentId AND recipient.CallId = t.ToCallId
									AND recipient.IsDeleted = 0 AND recipient.LoggedOn = t.ToLoggedOn
								JOIN deleted prior ON prior.DepartmentId = t.DepartmentId AND prior.CallId = t.FromCallId
									AND DATALENGTH(CONVERT(nvarchar(max), prior.Number)) = DATALENGTH(t.Number)
									AND prior.Number COLLATE Latin1_General_100_BIN2 = t.Number COLLATE Latin1_General_100_BIN2
								JOIN [CallNumberTransfers] incoming ON incoming.OperationId = t.OperationId AND incoming.DepartmentId = t.DepartmentId
									AND incoming.WriterTransaction = t.WriterTransaction AND incoming.ToCallId = t.FromCallId
								JOIN inserted donor ON donor.DepartmentId = t.DepartmentId AND donor.CallId = t.FromCallId
									AND donor.IsDeleted = 0 AND donor.LoggedOn = incoming.ToLoggedOn
									AND DATALENGTH(CONVERT(nvarchar(max), donor.Number)) = DATALENGTH(incoming.Number)
									AND donor.Number COLLATE Latin1_General_100_BIN2 = incoming.Number COLLATE Latin1_General_100_BIN2
								WHERE t.DepartmentId = p.DepartmentId AND t.NumberKey = p.NumberKey
									AND CAST(t.ToCallId AS nvarchar(128)) = p.OwnerId
									AND t.WriterTransaction = CONVERT(varchar(32), CURRENT_TRANSACTION_ID())
									AND o.SourceTable = 'Calls' AND o.OwnerId = CAST(t.FromCallId AS nvarchar(128)))
					""" : "";
			return $"""
				CREATE {(replace ? "OR ALTER " : "")}TRIGGER [RG_NumberGuard_{table}] ON [{table}] AFTER INSERT, UPDATE AS
				BEGIN
					SET NOCOUNT ON;
					IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.[{id}] = d.[{id}]
						JOIN [{Activations}] a ON a.[DepartmentId] IN (i.[DepartmentId], d.[DepartmentId]) AND a.[Family] = '{family}'
						WHERE i.[DepartmentId] <> d.[DepartmentId])
						THROW 50003, 'Numbered rows cannot change department', 1;

					{requireNumber}

					DECLARE @pending TABLE (DepartmentId int NOT NULL, OwnerId nvarchar(128) NOT NULL, NumberKey varchar(64) NULL);
					INSERT INTO @pending
					SELECT i.[DepartmentId], CAST(i.[{id}] AS nvarchar(128)), c.[NumberKey]
					FROM inserted i
					JOIN [{Activations}] a ON a.[DepartmentId] = i.[DepartmentId] AND a.[Family] = '{family}'
					LEFT JOIN deleted d ON i.[{id}] = d.[{id}]
					CROSS APPLY (SELECT {Value("i")} AS Proposed, CASE WHEN d.[{id}] IS NOT NULL THEN {Value("d")} END AS Prior) v
					LEFT JOIN [{Claims}] c WITH (UPDLOCK, HOLDLOCK) ON c.[DepartmentId] = i.[DepartmentId] AND c.[Family] = '{family}'
						AND c.[WriterTransaction] = CONVERT(varchar(32), CURRENT_TRANSACTION_ID())
						AND DATALENGTH(c.[IssuedText]) = DATALENGTH(CONVERT(nvarchar(max), v.Proposed))
						AND c.[IssuedText] COLLATE Latin1_General_100_BIN2 = v.Proposed COLLATE Latin1_General_100_BIN2
					WHERE NULLIF(LTRIM(RTRIM(v.Proposed)), '') IS NOT NULL AND
						(v.Prior IS NULL OR DATALENGTH(v.Prior) <> DATALENGTH(v.Proposed)
							OR v.Prior COLLATE Latin1_General_100_BIN2 <> v.Proposed COLLATE Latin1_General_100_BIN2);

					IF EXISTS (SELECT 1 FROM @pending p WHERE p.NumberKey IS NULL OR EXISTS
						(SELECT 1 FROM [{Owners}] o WHERE o.[DepartmentId] = p.DepartmentId AND o.[Family] = '{family}'
							AND o.[NumberKey] = p.NumberKey AND (o.[SourceTable] <> '{table}' OR o.[OwnerId] <> p.OwnerId)
							{approvedTransfer}))
						OR EXISTS (SELECT 1 FROM @pending GROUP BY DepartmentId, NumberKey HAVING COUNT(*) > 1)
						THROW 50004, 'Number changes require an unoccupied reservation in the current transaction', 1;

					INSERT INTO [{Owners}] ([DepartmentId], [Family], [NumberKey], [SourceTable], [OwnerId])
						SELECT p.DepartmentId, '{family}', p.NumberKey, '{table}', p.OwnerId FROM @pending p
						WHERE NOT EXISTS (SELECT 1 FROM [{Owners}] o WHERE o.[DepartmentId] = p.DepartmentId AND o.[Family] = '{family}'
							AND o.[NumberKey] = p.NumberKey AND o.[SourceTable] = '{table}' AND o.[OwnerId] = p.OwnerId);
				END
				""";
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [DepartmentNumberingActivations]) OR EXISTS (SELECT 1 FROM [DepartmentNumberOwners]) THROW 50001, 'Numbering ownership must be preserved', 1;");
			foreach (var source in Sources)
				Execute.Sql($"DROP TRIGGER IF EXISTS [RG_NumberGuard_{source.Table}]");
			Delete.Index("IX_DepartmentNumberClaims_Writer").OnTable(Claims);
			Delete.Column("WriterTransaction").FromTable(Claims);
			Delete.Column("IssuedText").FromTable(Claims);
			Delete.Table(Owners);
			Delete.Table(Activations);
		}
	}
}
