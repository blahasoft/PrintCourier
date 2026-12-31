using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintCourier;

// The protocol is described in docs/protocol.md. The agent is always the side that prints:
//   - it connects out to a server (ServerClient), or
//   - a web page on the same computer connects to it (LocalInterface).

/// <summary>ZPL goes to the printer unchanged; PDF is rendered by the printer driver.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrintFormat>))]
public enum PrintFormat
{
    [JsonStringEnumMemberName("pdf")]
    Pdf,

    [JsonStringEnumMemberName("zpl")]
    Zpl,
}

/// <param name="Name">Name of the printer in the system; jobs are addressed by it.</param>
/// <param name="Driver">Driver or model, e.g. "ZDesigner GK420d".</param>
/// <param name="Port">Port or device address, only to tell similar printers apart.</param>
public sealed record PrinterInfo(string Name, string? Driver = null, string? Port = null, bool Default = false,
    PrinterStatus? Status = null)
{
    /// <summary>A guess whether the printer understands ZPL (Zebra drivers and generic ZPL drivers).</summary>
    [JsonIgnore]
    public bool LooksLikeZpl => new[] { Driver, Name }.Any(t => t is not null
        && (t.Contains("ZDesigner", StringComparison.OrdinalIgnoreCase) || t.Contains("Zebra", StringComparison.OrdinalIgnoreCase)
            || t.Contains("ZPL", StringComparison.OrdinalIgnoreCase)));
}

/// <param name="Code">One of <see cref="StatusCodes"/>; treat an unknown code as a warning.</param>
/// <param name="Text">Description for people; null when the printer is ready.</param>
public sealed record PrinterStatus(string Code, string? Text = null)
{
    public static readonly PrinterStatus Ok = new(StatusCodes.Ready);

    /// <summary>Nothing would come out of the printer now, so the agent refuses to print.</summary>
    [JsonIgnore]
    public bool Blocks => StatusCodes.Blocking.Contains(Code);

    [JsonIgnore]
    public bool IsReady => Code == StatusCodes.Ready;
}

/// <summary>
/// Only states that reliably mean "nothing will print" block a job: what a Zebra says about itself (~HS) and a queue that is
/// offline or paused. Other reports of the system are often wrong for label and network printers, so they are warnings.
/// </summary>
public static class StatusCodes
{
    public const string Ready = "ready";
    public const string Offline = "offline";
    public const string Paused = "paused";
    public const string Paper = "paper";
    public const string Head = "head";
    public const string Ribbon = "ribbon";
    public const string Warning = "warning";

    public static readonly IReadOnlySet<string> Blocking = new HashSet<string>(StringComparer.Ordinal) { Offline, Paused, Paper, Head, Ribbon };
}

/// <summary>A message of the protocol; the field "type" says which one.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Print), "print")]
[JsonDerivedType(typeof(Printed), "printed")]
[JsonDerivedType(typeof(PrintersChanged), "printers")]
[JsonDerivedType(typeof(Ping), "ping")]
[JsonDerivedType(typeof(Goodbye), "goodbye")]
public abstract record AgentMessage
{
    /// <summary>Version of the protocol, also the WebSocket subprotocol "printcourier.v1".</summary>
    public const int ProtocolVersion = 1;

    public const string Subprotocol = "printcourier.v1";

    /// <summary>The longest message the agent accepts (labels in base64).</summary>
    public const int MaxLength = 24 * 1024 * 1024;

    /// <summary>The agent reports at most this many printers.</summary>
    public const int MaxPrinters = 50;

    /// <summary>First message of the agent after connecting.</summary>
    /// <param name="Protocol">Highest protocol version the agent speaks.</param>
    /// <param name="Os">windows, linux or macos.</param>
    public sealed record Hello(int Protocol, string Version, string Os, string Computer, IReadOnlyList<PrinterInfo> Printers) : AgentMessage;

    /// <summary>The server accepted the agent.</summary>
    public sealed record Welcome : AgentMessage;

    /// <summary>Print a file.</summary>
    /// <param name="Id">Chosen by the sender (string or number); the agent returns it in Printed as a string.</param>
    /// <param name="Title">Name of the job in the print queue.</param>
    /// <param name="Data">Content of the file in base64.</param>
    public sealed record Print([property: JsonConverter(typeof(IdConverter))] string Id, string Printer, PrintFormat Format, string Data,
        string? Title = null) : AgentMessage;

    /// <summary>Result of a job. Ok means the printer took the job over, not just that it is in the queue.</summary>
    /// <param name="NotReady">The printer was not ready and nothing was printed; it is safe to print again later.</param>
    public sealed record Printed(string Id, bool Ok, string? Error = null, bool NotReady = false) : AgentMessage;

    /// <summary>The list of printers or their status changed.</summary>
    public sealed record PrintersChanged(IReadOnlyList<PrinterInfo> Printers) : AgentMessage;

    /// <summary>The server sends it at least every 60 s so that the agent knows the connection is alive.</summary>
    public sealed record Ping : AgentMessage;

    /// <summary>The server removed the agent; the agent deletes its key and waits for a new pairing.</summary>
    public sealed record Goodbye(string? Reason = null) : AgentMessage;

    private sealed class IdConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()!,
                JsonTokenType.Number => reader.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new JsonException("id must be a string or a number"),
            };

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }
}

/// <summary>Reads and writes messages: protocol v1, or the older Czech dialect of the Expedice server.</summary>
public abstract class MessageCodec
{
    public static readonly MessageCodec V1 = new V1Codec();

    public static readonly MessageCodec Expedice = new ExpediceCodec();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowOutOfOrderMetadataProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public abstract byte[] Write(AgentMessage message);

    /// <summary>An unknown or invalid message is null and is ignored.</summary>
    public abstract AgentMessage? Read(ReadOnlySpan<byte> json);

    private sealed class V1Codec : MessageCodec
    {
        public override byte[] Write(AgentMessage message) => JsonSerializer.SerializeToUtf8Bytes(message, Json);

        public override AgentMessage? Read(ReadOnlySpan<byte> json)
        {
            try
            {
                return JsonSerializer.Deserialize<AgentMessage>(json, Json);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or FormatException)
            {
                return null;
            }
        }
    }
}
