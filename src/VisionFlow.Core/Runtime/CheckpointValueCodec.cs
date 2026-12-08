using System.Text.Json;

namespace VisionFlow.Core.Runtime;

/// <summary>检查点标量值编解码。</summary>
public static class CheckpointValueCodec
{
    public static bool IsJsonSerializable(object? value)
    {
        if (value is null) return true;
        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum) return true;

        return value is string or decimal or DateTime or DateTimeOffset or TimeSpan or Guid
            or System.Collections.IEnumerable;
    }

    public static Models.PersistedValue? Encode(object? value)
    {
        if (value is null) return new Models.PersistedValue { Kind = Models.PersistedValueKinds.Json, Json = "null" };
        if (!IsJsonSerializable(value)) return null;

        return new Models.PersistedValue
        {
            Kind = Models.PersistedValueKinds.Json,
            Json = JsonSerializer.Serialize(value, value.GetType())
        };
    }

    public static object? Decode(Models.PersistedValue persisted)
    {
        if (persisted.Kind == Models.PersistedValueKinds.Artifact || string.IsNullOrWhiteSpace(persisted.Json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(persisted.Json);
            return FromElement(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object? FromElement(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var integer) ? (object)integer : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.EnumerateArray().Select(FromElement).ToList(),
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => FromElement(p.Value)),
            _ => element.ToString()
        };
}
