using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Repositories;

namespace Resgrid.Services
{
	internal static class DepartmentNumberAllocation
	{
		// A saturated or heavily overlapping scope must fail explicitly instead of spinning in a dispatch request.
		internal const int MaximumAttempts = 1024;

		internal static async Task<string> TakeAsync(IDepartmentNumberClaimsRepository claims, int departmentId, string family,
			Func<Task<string>> next, CancellationToken cancellationToken)
		{
			for (var attempt = 0; attempt < MaximumAttempts; attempt++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var number = await next();
				if (claims == null || await claims.TryReserveAsync(departmentId, family, number, cancellationToken))
					return number;
			}

			throw new InvalidOperationException("The numbering scope has too many occupied values. Review the department numbering settings.");
		}
	}
}
