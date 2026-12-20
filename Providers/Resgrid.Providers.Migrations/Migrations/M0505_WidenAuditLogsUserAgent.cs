using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// AuditLogs.UserAgent was added by M0017 as AsString(), FluentMigrator's default nvarchar(255). Writers fill it with the
	/// User-Agent and Accept-Language request headers, and a long Accept-Language list took the value past 255: SQL Server
	/// then failed the whole insert with error 2628 ("String or binary data would be truncated in table 'AuditLogs', column
	/// 'UserAgent'") and the audit row was lost. Widened to nvarchar(1024), the width UserSessions.UserAgent has (M0121).
	/// AuditLog.ClipToColumnWidths still clips anything longer, since both headers are client-controlled.
	/// <para>
	/// The column is not indexed and the size grows within nvarchar(n), so on SQL Server this is a metadata-only change and does
	/// not rewrite the table. NULL is kept explicitly so ALTER COLUMN does not change the column's nullability.
	/// </para>
	/// </summary>
	[Migration(505)]
	public class M0505_WidenAuditLogsUserAgent : Migration
	{
		public override void Up()
		{
			Alter.Table("AuditLogs").AlterColumn("UserAgent").AsString(1024).Nullable();
		}

		public override void Down()
		{
			// Shrinking back to nvarchar(255) would fail on, or truncate, any longer user agent stored since; one-way.
		}
	}
}
