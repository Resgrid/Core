using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Resgrid.Services.ReleaseNotes;

/// <summary>
/// Reads and stores the SBOM documents producers attach to build receipts: CycloneDX 1.2 or later, or SPDX 2.2 or
/// later, as JSON. The document is kept byte for byte (gzip-compressed at rest) and addressed by its SHA-256.
/// </summary>
public static partial class ReleaseSbomFormat
{
	/// <summary>The largest SBOM accepted, before compression; the same limit as the Software Factory's uploads.</summary>
	public const int MaxBytes = 50 * 1024 * 1024;
	public const string CycloneDx = "cyclonedx";
	public const string Spdx = "spdx";

	public sealed record Reading(string Format, string SpecVersion, int Components);

	/// <summary>Identifies the document, or returns an error that names what is wrong with it.</summary>
	public static Reading Read(byte[] content, out string error)
	{
		error = null;
		if (content == null || content.Length == 0)
		{
			error = "The SBOM is empty.";
			return null;
		}
		if (content.Length > MaxBytes)
		{
			error = "The SBOM is larger than 50 MiB.";
			return null;
		}
		var json = content.AsMemory();
		if (json.Length >= 3 && json.Span[0] == 0xEF && json.Span[1] == 0xBB && json.Span[2] == 0xBF)
			json = json[3..];
		try
		{
			using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
			var root = doc.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				error = "The SBOM is not a JSON object.";
				return null;
			}
			if (root.TryGetProperty("bomFormat", out var bomFormat))
			{
				var spec = root.TryGetProperty("specVersion", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
				if (bomFormat.ValueKind != JsonValueKind.String || bomFormat.GetString() != "CycloneDX" || !Minor(CycloneDxVersion(), spec, 2))
				{
					error = "Only CycloneDX 1.2 or later is accepted.";
					return null;
				}
				return new(CycloneDx, spec, CountComponents(root));
			}
			if (root.TryGetProperty("spdxVersion", out var spdxVersion))
			{
				var spec = spdxVersion.ValueKind == JsonValueKind.String ? spdxVersion.GetString() : null;
				if (!Minor(SpdxVersion(), spec, 2))
				{
					error = "Only SPDX 2.2 or later is accepted.";
					return null;
				}
				var packages = root.TryGetProperty("packages", out var p) && p.ValueKind == JsonValueKind.Array ? p.GetArrayLength() : 0;
				return new(Spdx, spec["SPDX-".Length..], packages);
			}
			error = "The document is not a CycloneDX or SPDX JSON SBOM.";
			return null;
		}
		catch (JsonException)
		{
			error = "The SBOM is not valid JSON.";
			return null;
		}
	}

	public static string ContentType(string format) =>
		format == Spdx ? "application/spdx+json" : "application/vnd.cyclonedx+json";

	public static string Extension(string format) => format == Spdx ? ".spdx.json" : ".cdx.json";

	public static bool IsSha256(string value) => value is { Length: 64 } && Sha256Pattern().IsMatch(value);

	public static byte[] Compress(byte[] content)
	{
		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
			gzip.Write(content);
		return output.ToArray();
	}

	/// <summary>Expands gzip content, or returns null when it is malformed or expands past <paramref name="max"/> bytes.</summary>
	public static byte[] Decompress(Stream compressed, int max)
	{
		try
		{
			using var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
			return ReadBounded(gzip, max);
		}
		catch (InvalidDataException)
		{
			return null;
		}
	}

	public static byte[] Decompress(byte[] compressed, int max) => Decompress(new MemoryStream(compressed), max);

	/// <summary>Reads a stream to its end, or returns null when it holds more than <paramref name="max"/> bytes.</summary>
	public static byte[] ReadBounded(Stream source, int max)
	{
		using var buffer = new MemoryStream();
		var chunk = new byte[81920];
		int read;
		while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
		{
			if (buffer.Length + read > max)
				return null;
			buffer.Write(chunk, 0, read);
		}
		return buffer.ToArray();
	}

	private static bool Minor(Regex pattern, string version, int floor)
	{
		var match = version == null ? null : pattern.Match(version);
		return match is { Success: true } && int.TryParse(match.Groups[1].Value, out var minor) && minor >= floor;
	}

	/// <summary>Counts components, including those nested inside other components.</summary>
	private static int CountComponents(JsonElement node)
	{
		if (!node.TryGetProperty("components", out var list) || list.ValueKind != JsonValueKind.Array)
			return 0;
		var count = 0;
		foreach (var component in list.EnumerateArray())
		{
			count++;
			if (component.ValueKind == JsonValueKind.Object)
				count += CountComponents(component);
		}
		return count;
	}

	[GeneratedRegex(@"^1\.(\d{1,3})$", RegexOptions.CultureInvariant)]
	private static partial Regex CycloneDxVersion();

	[GeneratedRegex(@"^SPDX-2\.(\d{1,3})$", RegexOptions.CultureInvariant)]
	private static partial Regex SpdxVersion();

	[GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
	private static partial Regex Sha256Pattern();
}
