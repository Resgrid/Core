using System;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// A filter value for <see cref="IWorkforceRowRepository"/> reads: the column is in [<see cref="From"/>, <see cref="Until"/>) (either bound
	/// may be left open). Applied in the database before the page, so a dated read pages through only the rows inside its window.
	/// </summary>
	public sealed class WorkforceRowRange
	{
		public WorkforceRowRange(DateTime? from, DateTime? until)
		{
			From = from;
			Until = until;
		}

		/// <summary>Inclusive lower bound (null: open).</summary>
		public DateTime? From { get; }

		/// <summary>Exclusive upper bound (null: open).</summary>
		public DateTime? Until { get; }
	}
}
