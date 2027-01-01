using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// Writes a long string (a save body in base64) in pieces, the same bytes as the default. In one piece the writer rents
/// a scratch buffer of six characters for each one, 144 MB for a 12 MB save, and the shared array pool keeps such a
/// buffer for every thread that ever wrote one (SE-3423).
/// </summary>
internal sealed class LongTextConverter : JsonConverter<string>
{
    private const int Piece = 8 * 1024;

    public override string? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        // The Gateway's answers redact strings through their options; a converter on the property would skip that.
        ReadOnlySpan<char> rest =
            options == DirectGateway.RedactingJson ? SecretRedactor.Redact(value) : value;
        for (; rest.Length > Piece; rest = rest[Piece..])
            writer.WriteStringValueSegment(rest[..Piece], isFinalSegment: false);
        writer.WriteStringValueSegment(rest, isFinalSegment: true);
    }
}
