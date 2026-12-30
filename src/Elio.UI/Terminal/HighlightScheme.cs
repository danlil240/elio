using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI.Terminal;

/// <summary>A missing list uses the rules from Settings. An empty list matches nothing.</summary>
internal sealed record HighlightScheme(string FileName, string Name, IReadOnlyList<(Regex Pattern, uint Color, int Ansi)>? Rules)
{
    // Changing the theme only changes the colors. The file and the compiled patterns stay the same.
    public IReadOnlyList<(Regex Pattern, uint Color)>? Resolve(TerminalTheme theme)
    {
        // Some themes use one of their ANSI colors as the background.
        uint Ink(int index) => theme.Ansi[index] == theme.Background ? theme.Foreground : theme.Ansi[index];
        return Rules?.Select(r => (r.Pattern, r.Ansi < 0 ? r.Color : Ink(r.Ansi))).ToArray();
    }
}

internal static class HighlightSchemes
{
    internal const int MaxBytes = 32 * 1024;
    private const int MostRules = 128;
    private const int LongestPattern = 512;
    // Allow for the first match on a cold start, with the same per-line limit as terminal search.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    internal static string Folder => Path.Combine(ElioPaths.DataDirectory, "highlight-schemes");

    internal static bool FileProblem(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException;

    private static bool IsName(string name) =>
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name))
        && !name.Contains(':') && LocalNames.Safe(name) == name;

    internal static void CheckName(string fileName)
    {
        if (!IsName(fileName)) throw new InvalidDataException(L.T("Choose a JSON file in the highlight schemes folder."));
    }

    internal static string[] Files(string folder) => !Directory.Exists(folder) ? [] :
        new DirectoryInfo(folder).EnumerateFiles()
            .Where(f => IsName(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal).Take(500).ToArray();

    internal static HighlightScheme Read(string folder, string fileName, bool nameOnly = false)
    {
        // A saved choice can outlive the file that was in the folder when it was picked.
        CheckName(fileName);
        string path = Path.Combine(folder, fileName);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(L.T("Choose a highlight scheme file instead of a link."));

        using var stream = File.OpenRead(path);
        byte[] data = new byte[Math.Min(stream.Length, MaxBytes) + 1];
        int count = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        return Parse(fileName, data.AsMemory(0, count), nameOnly);
    }

    internal static HighlightScheme Parse(string fileName, ReadOnlyMemory<byte> data, bool nameOnly = false)
    {
        CheckName(fileName);
        if (data.Length > MaxBytes) throw new InvalidDataException(L.T("A highlight scheme can be at most {0} KB.", MaxBytes / 1024));
        if (data.Span.StartsWith(Encoding.UTF8.Preamble)) data = data[Encoding.UTF8.Preamble.Length..];
        try
        {
            using JsonDocument document = JsonDocument.Parse(data, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
            });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() == 0) throw new JsonException();

            var colors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name is "name" or "rules") continue;
                if (string.IsNullOrWhiteSpace(property.Name) || property.Name.StartsWith('#')
                    || property.Value.ValueKind != JsonValueKind.String || !TryColor(property.Value.GetString()!, out _))
                    throw new InvalidDataException(L.T("Use #RRGGBB for scheme color {0}.", property.Name));
                colors.Add(property.Name, property.Value.GetString()!);
            }

            string name = Path.GetFileNameWithoutExtension(fileName);
            if (root.TryGetProperty("name", out JsonElement title))
            {
                name = title.ValueKind == JsonValueKind.String ? title.GetString()!.Trim() : string.Empty;
                if (name.Length == 0 || name.Any(char.IsControl))
                    throw new InvalidDataException(L.T("Give the highlight scheme a name on one line."));
            }

            if (nameOnly || !root.TryGetProperty("rules", out JsonElement rules)) return new(fileName, name, null);
            if (rules.ValueKind != JsonValueKind.Array || rules.GetArrayLength() > MostRules)
                throw new InvalidDataException(L.T("Use a rules array with at most {0} entries.", MostRules));

            // Check the whole file before replacing the rules in use.
            var compiled = new List<(Regex, uint, int)>(rules.GetArrayLength());
            foreach (JsonElement rule in rules.EnumerateArray()) compiled.Add(Rule(rule, compiled.Count + 1, colors));
            return new(fileName, name, compiled);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(L.T("Use a JSON object with an optional name and a list of rules."), ex);
        }
    }

    private static (Regex, uint, int) Rule(JsonElement rule, int number, Dictionary<string, string> colors)
    {
        InvalidDataException BadRule() => new(L.T("Rule {0} needs either keyword or regex, a color and optionally a boolean caseSensitive.", number));
        if (rule.ValueKind != JsonValueKind.Object || rule.EnumerateObject().Any(p => p.Name is not ("keyword" or "regex" or "color" or "caseSensitive")))
            throw BadRule();

        bool literal = rule.TryGetProperty("keyword", out JsonElement keyword);
        if (literal == rule.TryGetProperty("regex", out JsonElement regex)) throw BadRule();
        JsonElement pattern = literal ? keyword : regex;
        if (pattern.ValueKind != JsonValueKind.String || !rule.TryGetProperty("color", out JsonElement color) || color.ValueKind != JsonValueKind.String)
            throw BadRule();
        if (rule.TryGetProperty("caseSensitive", out JsonElement sensitive) && sensitive.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw BadRule();

        string text = pattern.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > LongestPattern)
            throw new InvalidDataException(L.T("Rule {0} needs a pattern of 1 to {1} characters.", number, LongestPattern));
        string value = colors.GetValueOrDefault(color.GetString()!, color.GetString()!);
        int ansi = TerminalThemeFile.AnsiIndex(value);
        if (!TryColor(value, out uint rgb) && ansi < 0)
            throw new InvalidDataException(L.T("Use a theme color name or #RRGGBB for rule {0}.", number));

        var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        if (sensitive.ValueKind != JsonValueKind.True) options |= RegexOptions.IgnoreCase;
        try
        {
            return (new Regex(literal ? Regex.Escape(text) : text, options, MatchTimeout), rgb, ansi);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException(L.T("Rule {0} has an invalid or unsupported pattern. {1}", number, ex.Message), ex);
        }
    }

    private static bool TryColor(string value, out uint rgb)
    {
        rgb = 0;
        return value is { Length: 7 } && value[0] == '#'
            && uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }
}
