using System.Text.Json;
using System.Text.Json.Serialization;

namespace K4Duels;

// Read the original map -> { T, CT } records without losing partially configured maps.
internal sealed class ArenaListConverter : JsonConverter<Arena[]>
{
    public override Arena[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
            return [JsonSerializer.Deserialize<Arena>(ref reader, options) ?? throw new JsonException()];
        var list = JsonSerializer.Deserialize<List<Arena>>(ref reader, options) ?? throw new JsonException();
        if (list.Any(a => a == null || !Arena.ValidName(a.Name)) ||
            list.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Count)
            throw new JsonException("Invalid or duplicate arena name");
        return list.ToArray();
    }
    public override void Write(Utf8JsonWriter writer, Arena[] value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToList(), options);
}
