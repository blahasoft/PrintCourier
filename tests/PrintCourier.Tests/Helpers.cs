using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace PrintCourier.Tests;

internal static class Setup
{
    /// <summary>Texts are checked in English whatever the computer speaks.</summary>
    [ModuleInitializer]
    public static void English() => Lang.Czech = false;
}

internal sealed class FakePrinters : IComputerPrinters
{
    private int running;

    public List<PrinterInfo> List { get; set; } = [new("Zebra", "ZDesigner GK420d", "USB001", true, PrinterStatus.Ok)];

    public ConcurrentQueue<(string Printer, PrintFormat Format, string Data, string Title)> Jobs { get; } = new();

    public Func<string, Exception?> Fails { get; set; } = _ => null;

    public TimeSpan Duration { get; set; }

    public int MostAtOnce { get; private set; }

    public Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel) => Task.FromResult<IReadOnlyList<PrinterInfo>>([.. List]);

    public async Task PrintAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel)
    {
        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref running));
        await Task.Delay(Duration, cancel);
        Interlocked.Decrement(ref running);
        if (Fails(printer) is { } error)
        {
            throw error;
        }

        Jobs.Enqueue((printer, format, Encoding.UTF8.GetString(data), title));
    }
}

internal sealed class TestLog
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public void Write(string text) => Lines.Enqueue(text);
}

/// <summary>The other side of a connection: sends and receives JSON.</summary>
internal sealed class Peer(WebSocket socket)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public async Task SendAsync(string json) =>
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, new CancellationTokenSource(Limit).Token);

    public async Task<JsonNode?> ReceiveAsync()
    {
        var chunk = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(chunk, new CancellationTokenSource(Limit).Token);
        return received.MessageType == WebSocketMessageType.Close ? null : JsonNode.Parse(Encoding.UTF8.GetString(chunk, 0, received.Count));
    }
}

internal static class Net
{
    /// <summary>A web server on a free port of this computer.</summary>
    public static async Task<(WebApplication App, Uri Address)> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();
        map(app);
        await app.StartAsync();
        return (app, new Uri(app.Urls.First()));
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Not in 10 s: {what}");
    }

    public static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string TempFolder() => Directory.CreateTempSubdirectory("printcourier-").FullName;
}
