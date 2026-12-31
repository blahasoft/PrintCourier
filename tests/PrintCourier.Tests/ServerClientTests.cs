using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PrintCourier.Tests;

public sealed class ServerClientTests
{
    private readonly FakePrinters printers = new();
    private readonly TestLog log = new();

    private ServerClient Client(Pairing pairing) =>
        new(pairing, new PrintSession(printers, "2.0.0", log.Write, TimeSpan.FromMilliseconds(100)), log.Write, TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task Prints_jobs_in_order_and_reports_results_and_changes_of_printers()
    {
        var done = new TaskCompletionSource();
        string? authorization = null, protocol = null;
        var (app, address) = await Net.StartAsync(a => a.Map("/print/api/printcourier/v1/socket", async (HttpContext http) =>
        {
            authorization = http.Request.Headers.Authorization;
            using var socket = await http.WebSockets.AcceptWebSocketAsync(AgentMessage.Subprotocol);
            protocol = socket.SubProtocol;
            var peer = new Peer(socket);
            try
            {
                var hello = await peer.ReceiveAsync();
                Assert.Equal("hello", (string?)hello!["type"]);
                Assert.Equal("Zebra", (string?)hello["printers"]![0]!["name"]);
                await peer.SendAsync("""{"type":"welcome","anything":1}""");
                await peer.SendAsync($$"""{"type":"print","id":"a","printer":"Zebra","format":"zpl","title":"First","data":"{{Net.Base64("^XA^XZ")}}"}""");
                await peer.SendAsync("""{"type":"future"}""");
                await peer.SendAsync($$"""{"type":"print","id":"b","printer":"Off","format":"pdf","data":"{{Net.Base64("%PDF-1.7")}}"}""");
                await peer.SendAsync("""{"type":"print","id":"c","printer":"Zebra","format":"zpl","data":"***"}""");
                Assert.Equal("""{"type":"printed","id":"a","ok":true,"notReady":false}""", (await peer.ReceiveAsync())!.ToJsonString());
                Assert.Equal("""{"type":"printed","id":"b","ok":false,"error":"Turned off.","notReady":true}""", (await peer.ReceiveAsync())!.ToJsonString());
                var damaged = await peer.ReceiveAsync();
                Assert.Equal(("c", false, false), ((string?)damaged!["id"], (bool)damaged["ok"]!, (bool)damaged["notReady"]!));
                printers.List = [new("New")];
                Assert.Equal("""{"type":"printers","printers":[{"name":"New","default":false}]}""", (await peer.ReceiveAsync())!.ToJsonString());
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        }));
        await using var _ = app;
        printers.Fails = p => p == "Off" ? new PrinterNotReadyException("Turned off.") : null;
        using var stop = new CancellationTokenSource();
        var client = Client(new Pairing(new Uri(address, "print/"), ServerKind.V1, "secret", null));
        var running = client.RunAsync(stop.Token);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await stop.CancelAsync();
        await running;
        Assert.Equal(("Bearer secret", AgentMessage.Subprotocol), (authorization, protocol));
        Assert.Equal(("Zebra", PrintFormat.Zpl, "^XA^XZ", "First"), Assert.Single(printers.Jobs));
        Assert.DoesNotContain(log.Lines, l => l.Contains("secret") || l.Contains("^XA"));
    }

    [Fact]
    public async Task Reconnects_after_a_failure_and_ends_with_goodbye()
    {
        var attempts = 0;
        var (app, address) = await Net.StartAsync(a => a.Map("/api/v1/tisk/agent/spojeni", async (HttpContext http) =>
        {
            Assert.Equal("Agent id.key", http.Request.Headers.Authorization);
            if (++attempts == 1)
            {
                http.Response.StatusCode = 503;
                return;
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var peer = new Peer(socket);
            Assert.Equal("ahoj", (string?)(await peer.ReceiveAsync())!["typ"]);
            if (attempts == 2)
            {
                socket.Abort();
                return;
            }

            await peer.SendAsync("""{"typ":"vitej"}""");
            await peer.SendAsync("""{"typ":"konec","duvod":"Removed on the web."}""");
            await peer.ReceiveAsync();
        }));
        await using var _ = app;
        var states = new List<(ServerState, string?)>();
        var client = Client(new Pairing(address, ServerKind.Expedice, "id.key", "Firm"));
        client.StateChanged += (s, r) => states.Add((s, r));
        await client.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(3, attempts);
        Assert.Contains(states, s => s.Item1 == ServerState.Disconnected);
        Assert.Contains((ServerState.Connected, null), states);
        Assert.Equal((ServerState.NotPaired, "Removed on the web."), states[^1]);
    }

    [Fact]
    public async Task Stops_when_the_server_refuses_the_key()
    {
        var (app, address) = await Net.StartAsync(a => a.Map("/api/printcourier/v1/socket", () => Results.Unauthorized()));
        await using var _ = app;
        var client = Client(new Pairing(address, ServerKind.V1, "old", null));
        await client.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ServerState.NotPaired, client.State);
    }

    [Fact]
    public async Task Pairs_with_a_v1_server()
    {
        var (app, address) = await Net.StartAsync(a => a.MapPost("/shop/api/printcourier/v1/pair", (System.Text.Json.JsonElement body) =>
            body.GetProperty("code").GetString() == "ABCD"
                ? Results.Json(new { key = "k1", name = "Shop", more = 1 })
                : Results.Problem("The code is not valid.", statusCode: 400)));
        await using var _ = app;
        using var http = new HttpClient();
        var server = new Uri(address, "shop");
        Assert.Equal(new Pairing(new Uri(address, "shop/"), ServerKind.V1, "k1", "Shop"), await ServerClient.PairAsync(http, server, " ABCD ", default));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ServerClient.PairAsync(http, server, "WRONG", default));
        Assert.Equal("The code is not valid.", error.Message);
    }

    [Fact]
    public async Task Pairs_with_expedice_when_v1_is_not_there()
    {
        var (app, address) = await Net.StartAsync(a => a.MapPost("/api/v1/tisk/agent/parovani", (System.Text.Json.JsonElement body) =>
            body.GetProperty("kod").GetString() == "K7QM-4XPA" && body.GetProperty("pocitac").GetString() is { Length: > 0 }
                ? Results.Json(new { agent = Guid.NewGuid(), klic = "id.key", firma = "Firm" })
                : Results.Problem("Neplatný kód.", statusCode: 400)));
        await using var _ = app;
        using var http = new HttpClient();
        Assert.Equal(new Pairing(address, ServerKind.Expedice, "id.key", "Firm"), await ServerClient.PairAsync(http, address, "K7QM-4XPA", default));
        Assert.Equal("Neplatný kód.", (await Assert.ThrowsAsync<InvalidOperationException>(() => ServerClient.PairAsync(http, address, "X", default))).Message);
    }

    [Fact]
    public async Task Pairing_explains_that_there_is_no_server()
    {
        var (app, address) = await Net.StartAsync(a => a.MapGet("/", () => "a web page"));
        await using var _ = app;
        using var http = new HttpClient();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ServerClient.PairAsync(http, address, "X", default));
        Assert.Contains("no PrintCourier server", error.Message);
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost:5000", true)]
    [InlineData("http://example.com", false)]
    [InlineData("ftp://example.com", false)]
    public void The_key_never_travels_unencrypted(string address, bool allowed)
    {
        var error = Record.Exception(() => ServerClient.CheckAddress(new Uri(address)));
        Assert.Equal(allowed, error is null);
    }
}
