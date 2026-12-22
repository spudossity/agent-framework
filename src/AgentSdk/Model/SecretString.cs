using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Model;

[JsonConverter(typeof(SecretStringConverter))]
public sealed class SecretString
{
    private readonly string _value;

    public SecretString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
    }

    public string Reveal() => _value;

    public override string ToString() => "[REDACTED]";
}

public sealed class SecretStringConverter : JsonConverter<SecretString>
{
    public override SecretString Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetString() ?? throw new JsonException("secret must be a string"));

    public override void Write(Utf8JsonWriter writer, SecretString value, JsonSerializerOptions options) =>
        throw new JsonException("secrets cannot be serialized");
}
