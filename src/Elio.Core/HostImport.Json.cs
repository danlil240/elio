using System.Text.Json;

namespace Elio.Core;

/// <content>Reading the JSON that other programs write, which is looked through value by value: nothing in it is trusted to be of the kind it should be.</content>
public static partial class HostImport
{
    private static readonly JsonDocumentOptions ImportedJsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <exception cref="ImportFormatException">The text is not JSON, or is nested deeper than any of these programs nests.</exception>
    private static JsonDocument LoadImportedJson(string json, string program)
    {
        try
        {
            return JsonDocument.Parse(WithoutEncodingMark(json), ImportedJsonOptions);
        }
        catch (JsonException error)
        {
            throw error.LineNumber is long line ? NotUnderstood((int)line + 1) : NotAListFrom(program);
        }
    }

    /// <summary>A value of an object, or a value of no kind when the object has none by that name or is no object.</summary>
    private static JsonElement JsonList(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) ? value : default;

    /// <summary>What a list of an object holds. Nothing when there is no list by that name.</summary>
    private static IEnumerable<JsonElement> JsonItems(JsonElement item, string name) =>
        JsonList(item, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];

    /// <summary>A value of an object as text,whether it is written as text or as a number. Empty when there is neither.</summary>
    private static string JsonText(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out JsonElement value)) return string.Empty;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }
}
