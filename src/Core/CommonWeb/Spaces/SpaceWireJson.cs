using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CarpaNet.Json;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public static class SpaceWireJson
{
    public static JsonSerializerOptions Options { get; } = new(ATProtoJsonContext.DefaultOptions)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ATProtoJsonContext.Default, new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(ConfigureLexiconBytes),
        Converters = { new LexiconBytesConverter() }
    };

    private static void ConfigureLexiconBytes(JsonTypeInfo typeInfo)
    {
        foreach (var property in typeInfo.Properties)
        {
            if (property.PropertyType == typeof(byte[]))
                property.CustomConverter = new LexiconBytesConverter();
        }
    }

    // Open policies retain their discriminator and unknown fields until the authority applies policy validation.
    public sealed record CreateSpace(
        [property: JsonRequired] string SpaceType,
        string? Skey,
        [property: JsonRequired] JsonElement Policy);

    // Use for updateSpace input and getSpace output, which have the same wire fields.
    public sealed record SpacePolicy(
        [property: JsonRequired] string Space,
        [property: JsonRequired] JsonElement Policy);

    public static byte[] ReadBytes(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("$bytes", out var bytes) || bytes.ValueKind != JsonValueKind.String)
            throw new JsonException("Expected a Lexicon bytes object.");

        var encoded = bytes.GetString()!;
        try
        {
            return Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException ex)
        {
            throw new JsonException("Invalid base64 in Lexicon bytes object.", ex);
        }
    }

    public static string EncodeBytes(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');

    private sealed class LexiconBytesConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            ReadBytes(JsonElement.ParseValue(ref reader));

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("$bytes", EncodeBytes(value));
            writer.WriteEndObject();
        }
    }
}
