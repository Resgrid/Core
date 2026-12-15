using System;
using System.Globalization;

namespace Resgrid.Model.ReleaseNotes;

public readonly record struct ReleaseVersion : IComparable<ReleaseVersion>
{
	public ReleaseVersion(int year, int month, int sequence)
	{
		if (year is < 2000 or > 2099 || month is < 1 or > 12 || sequence is < 1 or > 99)
			throw new ArgumentOutOfRangeException(nameof(sequence), "Invalid release version components.");
		Key = year * 10000 + month * 100 + sequence;
	}

	public int Key { get; }
	public int CompareTo(ReleaseVersion other) => Key.CompareTo(other.Key);
	public override string ToString() => FormattableString.Invariant($"{Key / 10000}.{Key / 100 % 100}.{Key % 100}");

	public static bool TryParse(string text, out ReleaseVersion version)
	{
		version = default;
		if (text is null || text.Length is < 8 or > 10)
			return false;

		var parts = text.Split('.');
		if (parts.Length != 3 || parts[0].Length != 4 || parts[1].Length is < 1 or > 2 || parts[2].Length is < 1 or > 2 ||
			!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year is < 2000 or > 2099 ||
			!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var month) || month is < 1 or > 12 ||
			!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence is < 1 or > 99)
			return false;

		version = new ReleaseVersion(year, month, sequence);
		return true;
	}

	public static ReleaseVersion? Next(int year, int month, int highestSequence) =>
		highestSequence >= 99 ? null : new ReleaseVersion(year, month, highestSequence + 1);
}
