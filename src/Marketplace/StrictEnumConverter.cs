using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupportPilot.Marketplace;

/// <summary>
/// Reads an enum only from its exact member name. Numbers, other casing and comma-combined names
/// (which <see cref="JsonStringEnumConverter"/> accepts) are rejected.
/// </summary>
internal sealed class StrictEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString();
            foreach (var value in Enum.GetValues<TEnum>())
            {
                if (string.Equals(value.ToString(), text, StringComparison.Ordinal))
                {
                    return value;
                }
            }
        }

        throw new JsonException(
            $"The value is not a valid {typeof(TEnum).Name}; expected one of: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
