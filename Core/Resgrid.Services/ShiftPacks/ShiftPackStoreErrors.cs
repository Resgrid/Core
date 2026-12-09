using System;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Resgrid.Services
{
	/// <summary>Store errors the SM9 pack services tell apart from other failures.</summary>
	public static class ShiftPackStoreErrors
	{
		/// <summary>
		/// A unique index refused the write (SQL Server 2601/2627, PostgreSQL 23505). A wrapped error without the provider's exception type is
		/// recognised by the message both engines emit. Anything else (a dropped connection, a timeout) is not.
		/// </summary>
		public static bool IsUniqueViolation(Exception exception)
		{
			for (var ex = exception; ex != null; ex = ex.InnerException)
			{
				if (ex is PostgresException postgres)
					return postgres.SqlState == PostgresErrorCodes.UniqueViolation;
				if (ex is SqlException sql)
					return sql.Number == 2601 || sql.Number == 2627;
				var message = ex.Message ?? string.Empty;
				if (message.Contains("Cannot insert duplicate key", StringComparison.OrdinalIgnoreCase) ||
				    message.Contains("duplicate key value violates unique constraint", StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}
	}
}
