using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace PrintCourier.Tests;

public sealed class LocalInterfaceTests : IAsyncDisposable
{
    private readonly FakePrinters printers = new();
    private readonly TestLog log = new();
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> asked = [];
    private readonly string folder = Net.TempFolder();
    private Task running = Task.CompletedTask;

    private async Task<LocalInterface> StartAsync(Func<string, bool?> answer, IReadOnlyList<int>? ports = null)
    {
        var sites = new ApprovedSites(AgentApp.SitesFile(folder), (site, _) =>
        {
            asked.Add(site);
            return Task.FromResult(answer(site));
        });
        var local = new LocalInterface(new PrintSession(printers, "2.0.0", log.Write), sites, log.Write, ports ?? [0]);
        running = local.RunAsync(stop.Token);
        await Net.UntilAsync(() => local.Port != 0, "listening");
        return local;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await running;
        Directory.Delete(folder, true);
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalInterface local, string? origin, string host = "127.0.0.1")
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.AddSubProtocol(AgentMessage.Subprotocol);
        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        if (host != "127.0.0.1")
        {
            socket.Options.SetRequestHeader("Host", host);
        }

        try
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{local.Port}/"), new CancellationTokenSource(5000).Token);
        }
        catch (WebSocketException)
        {
            // the caller looks at HttpStatusCode
        }

        return socket;
    }

    [Fact]
    public async Task An_approved_site_prints_and_cannot_remove_the_agent()
    {
        var local = await StartAsync(_ => true);
        using var socket = await ConnectAsync(local, "https://shop.example");
        Assert.Equal(AgentMessage.Subprotocol, socket.SubProtocol);
        var page = new Peer(socket);
        Assert.Equal("hello", (string?)(await page.ReceiveAsync())!["type"]);
        await page.SendAsync("""{"type":"goodbye","reason":"x"}""");
        await page.SendAsync($$"""{"type":"print","id":"1","printer":"Zebra","format":"zpl","data":"{{Net.Base64("^XA^XZ")}}"}""");
        Assert.True((bool)(await page.ReceiveAsync())!["ok"]!);
        Assert.Equal("PrintCourier", Assert.Single(printers.Jobs).Title);

        using var again = await ConnectAsync(local, "https://shop.example");
        Assert.Equal(WebSocketState.Open, again.State);
        Assert.Equal(["https://shop.example"], asked);
    }

    [Theory]
    [InlineData("https://denied.example")]
    [InlineData("null")]
    [InlineData("chrome-extension://abcdef")]
    [InlineData("file://")]
    public async Task Other_origins_get_403(string origin)
    {
        var local = await StartAsync(_ => false);
        using var socket = await ConnectAsync(local, origin);
        Assert.Equal(HttpStatusCode.Forbidden, socket.HttpStatusCode);
        Assert.Equal(origin.StartsWith("https", StringComparison.Ordinal) ? [origin] : [], asked);
    }

    [Fact]
    public async Task Programs_and_the_own_demo_page_are_allowed_without_asking()
    {
        var local = await StartAsync(_ => false);
        using var program = await ConnectAsync(local, null);
        using var demo = await ConnectAsync(local, $"http://127.0.0.1:{local.Port}");
        using var otherPort = await ConnectAsync(local, $"http://localhost:{local.Port}");
        Assert.Equal((WebSocketState.Open, WebSocketState.Open), (program.State, demo.State));
        Assert.Equal(HttpStatusCode.Forbidden, otherPort.HttpStatusCode);
        Assert.Equal([$"http://localhost:{local.Port}"], asked);
    }

    [Fact]
    public async Task A_foreign_host_is_refused()
    {
        var local = await StartAsync(_ => true);
        using var socket = await ConnectAsync(local, "https://evil.example", "evil.example");
        Assert.Equal((HttpStatusCode)421, socket.HttpStatusCode);
        Assert.Empty(asked);
    }

    [Fact]
    public async Task Serves_only_the_demo_and_the_library()
    {
        var local = await StartAsync(_ => false);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{local.Port}/") };
        using var demo = await http.GetAsync("");
        Assert.Contains("default-src 'self'", demo.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(demo.Headers.Contains("Access-Control-Allow-Origin"));
        using var library = await http.GetAsync("printcourier.js?v=1");
        Assert.False(library.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal("same-origin", library.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.Contains("export async function connect", await library.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("demo.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("settings.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("", null)).StatusCode);
    }

    [Fact]
    public async Task Takes_the_next_port_when_one_is_busy()
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var busy = ((IPEndPoint)other.LocalEndpoint).Port;
        var local = await StartAsync(_ => true, [busy, 0]);
        Assert.NotEqual(busy, local.Port);
        var session = new PrintSession(printers, "2.0.0", log.Write);
        await Assert.ThrowsAsync<IOException>(() => new LocalInterface(session, null!, log.Write, [busy]).RunAsync(default));
    }
}

public sealed class ApprovedSitesTests
{
    [Fact]
    public async Task Asks_once_and_remembers_only_real_answers()
    {
        var file = Path.Combine(Net.TempFolder(), "sites.json");
        var answers = new Queue<bool?>([null, true]);
        var asked = 0;
        var gate = new TaskCompletionSource();
        var clock = new SecurityTests.Clock();
        var sites = new ApprovedSites(file, async (_, _) =>
        {
            asked++;
            await gate.Task;
            return answers.Dequeue();
        }, clock);
        var first = sites.IsAllowedAsync("https://a.example", default);
        var second = sites.IsAllowedAsync("https://a.example", default);
        gate.SetResult();
        Assert.False(await first);
        Assert.False(await second);
        Assert.Equal(1, asked);
        Assert.Empty(sites.Decisions);
        clock.Now += ApprovedSites.Pause;
        Assert.True(await sites.IsAllowedAsync("https://a.example", default));

        // another program (the command line) changes the same file
        new ApprovedSites(file, null!).Decide("https://b.example", false);
        Assert.False(await sites.IsAllowedAsync("https://b.example", default));
        Assert.Equal(2, asked);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        Assert.Equal(2, sites.Forget());
        Assert.Empty(sites.Decisions);
    }

    [Theory]
    [InlineData("https://shop.example/page?x=1", "https://shop.example")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]
    [InlineData("https://user:x@Shop.example:443", "https://shop.example")]
    [InlineData("https://příklad.example", "https://xn--pklad-zsa96e.example")]
    [InlineData("http://[::1]:80/", "http://[::1]")]
    [InlineData("shop.example", null)]
    [InlineData("null", null)]
    public void Normalizes_addresses(string address, string? site) => Assert.Equal(site, ApprovedSites.Normalize(address));
}
