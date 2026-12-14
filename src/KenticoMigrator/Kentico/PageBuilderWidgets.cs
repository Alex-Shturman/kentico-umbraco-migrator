using System.Text.Json;
using System.Text.RegularExpressions;

namespace KenticoMigrator.Kentico;

/// <summary>
/// Reads editable text from the Page Builder JSON of Kentico Xperience 13 (<c>CMS_Document.DocumentPageBuilderWidgets</c>):
/// <c>editableAreas[] → sections[] → zones[] → widgets[] → variants[]</c>.
/// </summary>
public static partial class PageBuilderWidgets
{
    /// <summary>
    /// Returns one region per text widget, in page order (areas, sections, zones, widgets). Only the first variant of a
    /// widget is read: it is the one shown without personalisation. The region id is <c>area/widget-identifier</c>.
    /// </summary>
    /// <param name="textWidgets">
    /// Widget type → name of the property that holds its HTML (both case-insensitive). When empty, every string property of the first variant
    /// that contains an HTML tag is taken.
    /// </param>
    /// <param name="context">Names the page (for example its alias path) in the error message when the JSON is invalid.</param>
    /// <exception cref="InvalidDataException">The JSON is malformed or does not have the Page Builder shape.</exception>
    public static IReadOnlyList<EditableRegion> Parse(
        string? pageBuilderJson,
        IReadOnlyDictionary<string, string> textWidgets,
        string? context = null)
    {
        if (string.IsNullOrWhiteSpace(pageBuilderJson))
        {
            return [];
        }

        textWidgets = new Dictionary<string, string>(textWidgets, StringComparer.OrdinalIgnoreCase);
        var what = $"Page Builder widgets of {context ?? "(unnamed)"}";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(pageBuilderJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid JSON in the {what}: {ex.Message}", ex);
        }

        using (document)
        {
            var regions = new List<EditableRegion>();
            foreach (var area in Items(document.RootElement, "editableAreas", what))
            {
                var areaId = Text(area, "identifier") ?? string.Empty;
                foreach (var section in Items(area, "sections", what))
                {
                    foreach (var zone in Items(section, "zones", what))
                    {
                        foreach (var widget in Items(zone, "widgets", what))
                        {
                            AddWidget(regions, areaId, widget, textWidgets, what);
                        }
                    }
                }
            }

            return regions;
        }
    }

    private static void AddWidget(
        List<EditableRegion> regions, string areaId, JsonElement widget, IReadOnlyDictionary<string, string> textWidgets, string what)
    {
        var type = Text(widget, "type") ?? string.Empty;
        var variant = Items(widget, "variants", what).FirstOrDefault();
        if (variant.ValueKind != JsonValueKind.Object
            || !variant.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var id = $"{areaId}/{Text(widget, "identifier") ?? type}";
        if (textWidgets.Count > 0)
        {
            if (textWidgets.TryGetValue(type, out var property)
                && TryGetPropertyIgnoreCase(properties, property, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } html)
            {
                regions.Add(new EditableRegion(id, html));
            }

            return;
        }

        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text && HtmlTag().IsMatch(text))
            {
                regions.Add(new EditableRegion(id, text));
            }
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name, string what)
    {
        if (parent.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(parent, name, out var items)
            || items.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"The {what}: '{name}' must be an array.");
        }

        return items.EnumerateArray();
    }

    private static string? Text(JsonElement element, string name) =>
        TryGetPropertyIgnoreCase(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    [GeneratedRegex(@"<[a-zA-Z][^>]*>")]
    private static partial Regex HtmlTag();
}
