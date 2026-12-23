using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Indexes for reads that run constantly and had none to use.
	/// <para>
	/// ActionLogs (DepartmentId, Timestamp) and UserStates (DepartmentId, Timestamp): the latest status and staffing of a
	/// department's members, polled by every board. UnitStates (UnitId, UnitStateId): the latest state of a unit. ActionLogs
	/// and UnitStates by DestinationId: the responses of a call, on each View Call. UnitActiveRoles: the crew of a department
	/// or a unit, on each unit list. CallReferences: a call's linked calls. Calls (State, CheckInTimersEnabled, IsDeleted):
	/// the open calls with check-in timers of every department, read each minute by the PAR worker. ProcessLogs: whether a
	/// shift day was already handled.
	/// </para>
	/// CallProtocols by CallId is not here: its unique index (M0337) already leads with CallId.
	/// <para>
	/// The hosted database can hold automatic-tuning indexes no migration knows, so each index is created only when none on
	/// the table already leads with the same key columns (M0506's guard), ONLINE where the edition supports it.
	/// </para>
	/// </summary>
	[Migration(508, TransactionBehavior.None)]
	public class M0508_AddFrequentReadIndexes : Migration
	{
		/// <summary>Table and key columns, in key order.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("ActionLogs", new[] { "DepartmentId", "Timestamp" }),
			("ActionLogs", new[] { "DestinationId", "DepartmentId" }),
			("CallReferences", new[] { "SourceCallId" }),
			("CallReferences", new[] { "TargetCallId" }),
			("Calls", new[] { "State", "CheckInTimersEnabled", "IsDeleted" }),
			("ProcessLogs", new[] { "Type", "SourceId" }),
			("UnitActiveRoles", new[] { "DepartmentId" }),
			("UnitActiveRoles", new[] { "UnitId" }),
			("UnitStates", new[] { "DestinationId" }),
			("UnitStates", new[] { "UnitId", "UnitStateId" }),
			("UserStates", new[] { "DepartmentId", "Timestamp" })
		};

		public override void Up()
		{
			foreach (var index in Indexes)
				Execute.Sql(M0506_AddHostedParityIndexes.CreateUnlessKeyPrefixIndexed(index));
		}

		public override void Down()
		{
			foreach (var index in Indexes.Reverse())
			{
				var name = M0506_AddHostedParityIndexes.IndexName(index);
				if (Schema.Table(index.Table).Index(name).Exists())
					Delete.Index(name).OnTable(index.Table);
			}
		}
	}
}
