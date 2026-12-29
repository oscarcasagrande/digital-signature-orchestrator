using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orchestrator.Application.Processes;

/// <summary>Parses request bodies so that anything the code or PostgreSQL cannot represent is a 400, never a 500.</summary>
public static class RequestJson
{
    /// <summary>Returns the parsed body, or null (with an error on "body") when it is invalid.</summary>
    public static JsonNode? Parse(string body, List<FieldError> errors)
    {
        try
        {
            var root = JsonNode.Parse(body);
            if (HasNul(root)) { errors.Add(new("body", "The NUL character is not allowed")); return null; }
            return root;
        }
        catch (JsonException) { errors.Add(new("body", "Invalid JSON")); }
        catch (ArgumentException) { errors.Add(new("body", "Duplicate property names are not allowed")); } // thrown when an object is first read
        return null;
    }

    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool HasNul(JsonNode? n) => n switch
    {
        JsonObject o => o.Any(kv => kv.Key.Contains('\0') || HasNul(kv.Value)),
        JsonArray a => a.Any(HasNul),
        _ => Str(n)?.Contains('\0') == true
    };
}

public static class Paging
{
    /// <summary>Clamps page and size; the page is also limited so that the row offset always fits an int.</summary>
    public static (int Page, int Size) Normalize(int page, int size)
    {
        size = Math.Clamp(size <= 0 ? 50 : size, 1, ProcessQueries.MaxPageSize);
        return (Math.Clamp(page, 1, int.MaxValue / size), size);
    }
}
