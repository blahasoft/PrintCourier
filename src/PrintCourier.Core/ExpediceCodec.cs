using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PrintCourier;

/// <summary>
/// The dialect of the Expedice server (shipping module for ABRA Flexi), which PrintCourier grew out of. The messages mean the
/// same as in protocol v1, only the names are Czech. New servers should use v1.
/// </summary>
internal sealed class ExpediceCodec : MessageCodec
{
    private static readonly Dictionary<string, string> Codes = new(StringComparer.Ordinal)
    {
        [StatusCodes.Ready] = "pripravena",
        [StatusCodes.Offline] = "offline",
        [StatusCodes.Paused] = "pozastavena",
        [StatusCodes.Paper] = "papir",
        [StatusCodes.Head] = "hlava",
        [StatusCodes.Ribbon] = "paska",
        [StatusCodes.Warning] = "upozorneni",
    };

    public override byte[] Write(AgentMessage message) => JsonSerializer.SerializeToUtf8Bytes(message switch
    {
        AgentMessage.Hello m => new JsonObject
        {
            ["typ"] = "ahoj", ["verze"] = m.Version, ["pocitac"] = m.Computer, ["tiskarny"] = Printers(m.Printers),
        },
        AgentMessage.Printed m => new JsonObject
        {
            ["typ"] = "vytisteno", ["id"] = long.Parse(m.Id, CultureInfo.InvariantCulture), ["ok"] = m.Ok, ["chyba"] = m.Error,
            ["nepripravena"] = m.NotReady,
        },
        AgentMessage.PrintersChanged m => new JsonObject { ["typ"] = "tiskarny", ["seznam"] = Printers(m.Printers) },
        _ => throw new NotSupportedException($"The agent does not send {message.GetType().Name}."),
    }, Json);

    public override AgentMessage? Read(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var m = document.RootElement;
            return m.GetProperty("typ").GetString() switch
            {
                "vitej" => new AgentMessage.Welcome(),
                "tisk" => new AgentMessage.Print(
                    m.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture),
                    m.GetProperty("tiskarna").GetString()!,
                    m.GetProperty("format").GetString() switch
                    {
                        "zpl" => PrintFormat.Zpl,
                        "pdf" => PrintFormat.Pdf,
                        var other => throw new FormatException(other),
                    },
                    m.GetProperty("data").GetString()!,
                    m.TryGetProperty("nazev", out var title) ? title.GetString() : null),
                "ping" => new AgentMessage.Ping(),
                "konec" => new AgentMessage.Goodbye(m.TryGetProperty("duvod", out var reason) ? reason.GetString() : null),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static JsonArray Printers(IReadOnlyList<PrinterInfo> printers) => new([.. printers.Select(p => (JsonNode)new JsonObject
    {
        ["nazev"] = p.Name,
        ["ovladac"] = p.Driver,
        ["port"] = p.Port,
        ["vychozi"] = p.Default,
        ["stav"] = p.Status is null ? null : new JsonObject
        {
            ["kod"] = Codes.GetValueOrDefault(p.Status.Code, p.Status.Code), ["text"] = p.Status.Text,
        },
    })]);
}
