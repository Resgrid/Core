using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	internal static class DepartmentNumberAllocation
	{
		internal const int MaximumAttempts = 1024;

		internal static Task<int> TakeAsync(IDepartmentNumberClaimsRepository claims, int departmentId, string family,
			int candidate, Func<int, string> format, Func<int, Task<int>> takeAtLeast, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return claims == null ? Task.FromResult(candidate) : TakeAsync(candidate, format, takeAtLeast,
				number => claims.TryReserveAsync(departmentId, family, number, cancellationToken),
				() => claims.ReadOccupiedNumbersAsync(departmentId, family, cancellationToken), cancellationToken);
		}

		internal static async Task<int> TakeBuiltInAsync(IDocumentNumberingService numbering, int departmentId, string family, DateTime utcDate,
			Func<Task<int>> takeNext, Func<int, Task<int>> takeAtLeast, CancellationToken cancellationToken)
		{
			if (numbering == null)
				return await takeNext();

			var minimum = await numbering.GetBuiltInStartingSequenceAsync(departmentId, family, utcDate);
			var first = minimum > 1 ? await takeAtLeast(minimum) : await takeNext();
			return await TakeAsync(first, number => number.ToString(CultureInfo.InvariantCulture), takeAtLeast,
				number => numbering.TryReserveAsync(departmentId, family, number, cancellationToken),
				() => numbering.ReadOccupiedNumbersAsync(departmentId, family, cancellationToken), cancellationToken);
		}

		private static async Task<int> TakeAsync(int candidate, Func<int, string> format, Func<int, Task<int>> takeAtLeast,
			Func<string, Task<bool>> reserve, Func<Task<IReadOnlyList<string>>> readOccupied, CancellationToken cancellationToken)
		{
			HashSet<string> occupied = null;
			for (var attempt = 0; attempt < MaximumAttempts; attempt++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var number = format(candidate);
				if (await reserve(number))
					return candidate;

				// A single inventory skips existing ranges in memory. The reservation still checks the database
				// for writers that committed after the inventory was read.
				occupied ??= CanonicalSet(await readOccupied());
				occupied.Add(DepartmentNumberKey.Normalize(number));
				var next = FirstUnoccupied(checked(candidate + 1), format, occupied, cancellationToken);
				candidate = await takeAtLeast(next);
			}

			throw new InvalidOperationException("The numbering scope has too many concurrent conflicts. Review the department numbering settings.");
		}

		internal static HashSet<string> CanonicalSet(IReadOnlyList<string> numbers)
			=> (numbers ?? Array.Empty<string>()).Select(DepartmentNumberKey.Normalize).ToHashSet(StringComparer.Ordinal);

		internal static int FirstUnoccupied(int candidate, Func<int, string> format, HashSet<string> occupied, CancellationToken cancellationToken)
		{
			while (occupied.Contains(DepartmentNumberKey.Normalize(format(candidate))))
			{
				cancellationToken.ThrowIfCancellationRequested();
				candidate = checked(candidate + 1);
			}
			return candidate;
		}
	}
}
