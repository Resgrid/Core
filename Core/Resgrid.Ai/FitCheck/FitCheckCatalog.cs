using System.Text.Json;
using System.Text.RegularExpressions;

namespace Resgrid.Ai.FitCheck;

/// <summary>One capability the public fit check may cite, as published by resgrid.com at /fit-check/catalog.json.</summary>
public sealed record FitCheckCapability(string Id, string Name, string Category, string Availability, string Summary, string? Note,
    IReadOnlyList<string>? Requires = null);

/// <summary>A need Resgrid is known not to cover.</summary>
public sealed record FitCheckKnownGap(string Id, string Name, string Note);

/// <summary>
/// The capability catalog that grounds the public fit check. The marketing site owns it (src/lib/fit-check/catalog.ts in the
/// Public repo) so the AI can only name capabilities the site can price and link to. Parsing is defensive: the file comes
/// from an operator-configured URL, but every value still ends up inside a prompt.
/// </summary>
public sealed class FitCheckCatalog
{
    public const int MaxCapabilities = 120;
    public const int MaxGaps = 20;
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex AddonPattern = new("^[a-zA-Z][a-zA-Z0-9]{0,39}$", RegexOptions.CultureInvariant);

    public FitCheckCatalog(IReadOnlyList<FitCheckCapability> capabilities, IReadOnlyList<FitCheckKnownGap> gaps)
    {
        Capabilities = capabilities;
        Gaps = gaps;
        _byId = capabilities.ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    private readonly Dictionary<string, FitCheckCapability> _byId;

    public IReadOnlyList<FitCheckCapability> Capabilities { get; }
    public IReadOnlyList<FitCheckKnownGap> Gaps { get; }

    public bool Contains(string id) => _byId.ContainsKey(id);

    public FitCheckCapability? Find(string id) => _byId.TryGetValue(id, out var capability) ? capability : null;

    /// <summary>Parses the published catalog. Throws <see cref="FormatException"/> when it is unusable.</summary>
    public static FitCheckCatalog Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 512 * 1024)
            throw new FormatException("The fit check catalog is empty or too large.");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException ex)
        {
            throw new FormatException("The fit check catalog is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("capabilities", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new FormatException("The fit check catalog has no capabilities.");

            var capabilities = new List<FitCheckCapability>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (capabilities.Count >= MaxCapabilities) break;
                var id = Str(item, "id", 64);
                var name = Str(item, "name", 120);
                var summary = Str(item, "summary", 600);
                if (id == null || name == null || summary == null || !IdPattern.IsMatch(id) || !seen.Add(id))
                    continue;
                capabilities.Add(new FitCheckCapability(id, name, Str(item, "category", 80) ?? "", Str(item, "availability", 40) ?? "core",
                    summary, Str(item, "note", 300), Requires(item)));
            }

            if (capabilities.Count == 0)
                throw new FormatException("The fit check catalog has no usable capabilities.");

            var gaps = new List<FitCheckKnownGap>();
            if (root.TryGetProperty("gaps", out var gapList) && gapList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in gapList.EnumerateArray())
                {
                    if (gaps.Count >= MaxGaps) break;
                    var id = Str(item, "id", 64);
                    var name = Str(item, "name", 120);
                    var note = Str(item, "note", 600);
                    if (id != null && name != null && note != null)
                        gaps.Add(new FitCheckKnownGap(id, name, note));
                }
            }

            return new FitCheckCatalog(capabilities, gaps);
        }
    }

    private static IReadOnlyList<string> Requires(JsonElement capability)
    {
        if (!capability.TryGetProperty("requires", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        return list.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!)
            .Where(id => AddonPattern.IsMatch(id))
            .Distinct(StringComparer.Ordinal)
            .Take(4)
            .ToArray();
    }

    private static string? Str(JsonElement element, string name, int max)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = FitCheckText.Clean(value.GetString(), max);
        return string.IsNullOrEmpty(text) ? null : text;
    }
}

/// <summary>Whitespace and length normalization for every string that enters or leaves the fit check prompt.</summary>
public static class FitCheckText
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);

    public static string Clean(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var chars = value.Where(c => !char.IsControl(c) || c == '\n' || c == '\t').ToArray();
        var text = Whitespace.Replace(new string(chars), " ").Trim();
        return text.Length <= max ? text : text[..Math.Max(0, max - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// <see cref="Clean"/>, but a value over <paramref name="max"/> is cut at the last word boundary (when one falls in the
    /// second half) and loses trailing punctuation before the ellipsis, so a clipped summary still reads as words.
    /// </summary>
    public static string Shorten(string? value, int max)
    {
        var text = Clean(value, int.MaxValue);
        if (text.Length <= max) return text;

        var cut = text[..Math.Max(0, max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > max / 2) cut = cut[..space];
        return cut.TrimEnd(' ', ',', ';', ':', '.', '-', '(', '–', '—') + "…";
    }
}
