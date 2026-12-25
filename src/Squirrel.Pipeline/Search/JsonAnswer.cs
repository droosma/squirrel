using System.Text.Json;

namespace Squirrel.Pipeline;

internal static class JsonAnswer
{
    /// <summary>The objects of the array <paramref name="name"/>. Throws when the answer is not JSON or has no such array.</summary>
    public static IReadOnlyList<JsonElement> Objects(byte[] answer, string name)
    {
        using var json = JsonDocument.Parse(answer);
        return [.. json.RootElement.GetProperty(name).EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone())];
    }

    public static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
