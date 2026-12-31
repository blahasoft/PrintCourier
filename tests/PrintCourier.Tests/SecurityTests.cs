using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PrintCourier.Tests;

/// <summary>What a hostile page, server or file must not be able to do.</summary>
public sealed class SecurityTests
{
    private static readonly string Job = Print(Net.Base64("^XA^XZ"));

    private static string Print(string data, string id = "1", string printer = "Zebra", string format = "zpl") =>
        $$"""{"type":"print","id":"{{id}}","printer":"{{printer}}","format":"{{format}}","data":"{{data}}"}""";

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(true)] // the page sends a job
    [InlineData(false)] // the page only listens
    public async Task Taking_the_permission_back_ends_the_connection(bool sendsJob)
    {
        var printers = new FakePrinters();
        var log = new TestLog();
        var sites = new ApprovedSites(Path.Combine(Net.TempFolder(), "sites.json"), (_, _) => Task.FromResult<bool?>(true));
        var local = new LocalInterface(new PrintSession(printers, "2.0.0", log.Write, sendsJob ? null : TimeSpan.FromMilliseconds(200)), sites, log.Write, [0]);
        using var stop = new CancellationTokenSource();
        var running = local.RunAsync(stop.Token);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "https://shop.example");
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{local.Port}/"), default);
        var page = new Peer(socket);
        await page.ReceiveAsync();
        await page.SendAsync(Job);
        Assert.True((bool)(await page.ReceiveAsync())!["ok"]!);

        sites.Forget();
        if (sendsJob)
        {
            await page.SendAsync(Job);
        }

        try
        {
            Assert.Null(await page.ReceiveAsync());
        }
        catch (WebSocketException)
        {
            // cut off
        }

        Assert.Single(printers.Jobs);
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task Sites_cannot_flood_the_user_with_questions()
    {
        var clock = new Clock();
        var asked = new List<string>();
        TaskCompletionSource<bool?> answer = new();
        var sites = new ApprovedSites(Path.Combine(Net.TempFolder(), "sites.json"), (site, _) =>
        {
            asked.Add(site);
            return answer.Task;
        }, clock);

        async Task<bool> AskAsync(string site, bool? reply)
        {
            answer = new();
            var allowed = sites.IsAllowedAsync(site, default);
            answer.SetResult(reply);
            return await allowed;
        }

        // one window at a time
        var first = sites.IsAllowedAsync("https://a.example", default);
        Assert.False(await sites.IsAllowedAsync("https://b.example", default));
        answer.SetResult(null);
        Assert.False(await first);
        Assert.Equal(["https://a.example"], asked);

        // closed without an answer: not again at once
        Assert.False(await AskAsync("https://a.example", true));
        Assert.Single(asked);
        clock.Now += ApprovedSites.Pause;
        Assert.True(await AskAsync("https://a.example", true));
        Assert.Equal(2, asked.Count);

        // any number of made-up names: only a few questions, and allowed sites are not affected
        for (var i = 0; i < 20; i++)
        {
            Assert.False(await AskAsync($"https://x{i}.evil.example", i % 2 == 0 ? false : null));
        }

        Assert.Equal(1 + ApprovedSites.MaxRefused, asked.Count);
        Assert.True(await sites.IsAllowedAsync("https://a.example", default));
        clock.Now += ApprovedSites.Period;
        Assert.True(await AskAsync("https://new.example", true));
    }

    [Fact]
    public async Task Too_many_connections_do_not_stop_the_interface()
    {
        var log = new TestLog();
        var local = new LocalInterface(new PrintSession(new FakePrinters(), "2.0.0", log.Write), null!, log.Write, [0]);
        using var stop = new CancellationTokenSource();
        var running = local.RunAsync(stop.Token);
        var open = new List<TcpClient>();
        for (var i = 0; i < LocalInterface.MaxConnections + 20; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, local.Port);
            open.Add(client);
        }

        // the last one is closed at once, the first one still waits for a request
        Assert.Equal(0, await ReadAsync(open[^1]));
        await open[0].GetStream().WriteAsync("GET /x HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray());
        Assert.NotEqual(0, await ReadAsync(open[0]));
        open.ForEach(c => c.Dispose());
        using var http = new HttpClient();
        await Net.UntilAsync(() => Answers(http, local.Port), "answers again");
        await stop.CancelAsync();
        await running;

        static async Task<int> ReadAsync(TcpClient client)
        {
            try
            {
                return await client.GetStream().ReadAsync(new byte[10], new CancellationTokenSource(5000).Token);
            }
            catch (IOException)
            {
                return 0;
            }
        }

        static bool Answers(HttpClient http, int port)
        {
            try
            {
                return http.Send(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/")).IsSuccessStatusCode;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }
    }

    [Theory]
    [InlineData("^XA^FDa^FS^XZ", PrintFormat.Zpl, true)]
    [InlineData("\u0010CT~~CD,~CC^~CT~\r\n^XA^XZ", PrintFormat.Zpl, true)] // ZebraDesigner starts like this
    [InlineData("^XA^XZ\e%-12345X@PJL DEFAULT PASSWORD=1", PrintFormat.Zpl, false)]
    [InlineData("\r\n@PJL FSUPLOAD NAME=\"0:/x\"", PrintFormat.Zpl, false)]
    [InlineData("%!PS\nshowpage", PrintFormat.Zpl, false)]
    [InlineData("%PDF-1.7\n…", PrintFormat.Pdf, true)]
    [InlineData("\e%-12345X@PJL DEFAULT PASSWORD=1\n%PDF-1.7", PrintFormat.Pdf, false)]
    [InlineData("^XA^XZ", PrintFormat.Pdf, false)]
    public void Commands_for_other_printers_are_refused(string content, PrintFormat format, bool passes)
    {
        if (passes)
        {
            Assert.Equal(Encoding.UTF8.GetBytes(content), Untrusted.File(format, Net.Base64(content)));
        }
        else
        {
            Assert.Throws<IOException>(() => Untrusted.File(format, Net.Base64(content)));
        }
    }

    [Fact]
    public async Task Waiting_jobs_have_a_limit()
    {
        var printers = new FakePrinters { Duration = TimeSpan.FromSeconds(30) };
        var done = new TaskCompletionSource<string[]>();
        var (app, address) = await Net.StartAsync(a => a.Map("/api/printcourier/v1/socket", async (HttpContext http) =>
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync(AgentMessage.Subprotocol);
            var peer = new Peer(socket);
            await peer.ReceiveAsync();
            for (var i = 0; i <= PrintSession.MaxWaiting; i++)
            {
                await peer.SendAsync(Print("XlhB", i.ToString()));
            }

            var refused = await peer.ReceiveAsync();
            done.SetResult([(string)refused!["id"]!, refused["ok"]!.ToString(), refused["notReady"]!.ToString()]);
        }));
        await using var _ = app;
        using var stop = new CancellationTokenSource();
        var log = new TestLog();
        var client = new ServerClient(new Pairing(address, ServerKind.V1, "k", null), new PrintSession(printers, "2.0.0", log.Write), log.Write);
        var running = client.RunAsync(stop.Token);
        Assert.Equal([$"{PrintSession.MaxWaiting}", "false", "true"], await done.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public void Log_has_limits_and_no_control_characters()
    {
        var folder = Path.Combine(Net.TempFolder(), "log");
        var log = new DailyLog(folder);
        log.Write("red \e[31m\r\nnext line \u202Eturned " + new string('x', 5000));
        var file = Assert.Single(Directory.GetFiles(folder));
        var line = Assert.Single(File.ReadAllLines(file));
        Assert.Contains("red  [31m  next line turned x", line);
        Assert.InRange(line.Length, DailyLog.MaxLine, DailyLog.MaxLine + 10);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }

        File.WriteAllBytes(file, new byte[DailyLog.MaxDay - 100]);
        for (var i = 0; i < 10; i++)
        {
            log.Write(new string('y', 90));
        }

        Assert.InRange(new FileInfo(file).Length, DailyLog.MaxDay, DailyLog.MaxDay + 10);
        Assert.Contains("nothing more is logged today", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("abc", 3, "abc")]
    [InlineData("abcd", 3, "ab…")]
    [InlineData("a😀b", 3, "a…")]
    [InlineData("a\u200Bb\tc", 9, "ab c")]
    public void Texts_are_cut_and_cleaned(string text, int max, string expected) => Assert.Equal(expected, Untrusted.Line(text, max));

    [Theory]
    [InlineData("http://shop.example", true)]
    [InlineData("https://shop.example", false)]
    [InlineData("http://localhost:3000", false)]
    public void Warns_about_unencrypted_sites(string site, bool warns) => Assert.Equal(warns, ApprovedSites.Warning(site) is not null);

    [Fact]
    public async Task Pairing_does_not_follow_the_server_elsewhere()
    {
        var (app, address) = await Net.StartAsync(a =>
        {
            a.MapPost("/api/printcourier/v1/pair", () => Results.Redirect("/other", preserveMethod: true));
            a.MapPost("/other", () => new { key = "stolen", name = "Other" });
        });
        await using var _ = app;
        var file = Path.Combine(Net.TempFolder(), "settings.json");
        var store = new PairingStore(file, new FilePermissions());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AgentApp.PairAndSaveAsync(store, address.ToString(), "CODE", _ => { }, default));
        Assert.Contains("at another address: /other", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentApp.PairAndSaveAsync(store, "https://shop.example@evil.example/", "CODE", _ => { }, default));
        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("PrintCourier", "2.1.0", true)]
    [InlineData("PrintCourier", "2.0.0", false)] // an older signed version under a new number
    [InlineData("Another program", "2.1.0", false)] // signed by the same publisher
    [InlineData(null, null, false)]
    public void An_update_must_be_what_the_release_says(string? product, string? version, bool ok) =>
        Assert.Equal(ok, Updates.IsOffered(product, version, new Update(new Version(2, 1, 0), new Uri("https://github.com/"), null, null)));

    /// <summary>Random and damaged input must end with an answer the callers expect, never with another exception.</summary>
    [Fact]
    public void Parsers_survive_damaged_input()
    {
        var random = new Random(1);
        byte[][] samples =
        [
            Encoding.UTF8.GetBytes(Job), """{"typ":"tisk","id":5,"tiskarna":"Zebra","format":"zpl","data":"AA=="}"""u8.ToArray(),
            "GET / HTTP/1.1\r\nHost: 127.0.0.1:8743\r\nOrigin: https://a.example\r\n\r\n"u8.ToArray(),
            "\x02030,0,0,1245,000,0,0,0,000,0,0,0\x03\r\n\x02000,0,0,0,0,2,4,0,00000000,1,000\x03\r\n\x021234,0\x03"u8.ToArray(),
            [2, 0, 0, 0, 0, 0, 0, 1, 1, 0x47, 0, 18, .. "attributes-charset"u8, 0, 5, .. "utf-8"u8, 4, 0x42, 0, 12, .. "printer-name"u8, 0, 1, 65, 3],
        ];
        for (var i = 0; i < 50_000; i++)
        {
            var data = (byte[])samples[i % samples.Length].Clone();
            for (var changes = random.Next(4); changes >= 0; changes--)
            {
                data[random.Next(data.Length)] = (byte)random.Next(256);
            }

            data = data[..random.Next(data.Length + 1)];
            var text = Encoding.Latin1.GetString(data);
            MessageCodec.V1.Read(data);
            MessageCodec.Expedice.Read(data);
            _ = HttpHead.Parse(text)?.IsWebSocket;
            Zebra.Parse(text);
            ApprovedSites.Normalize(text);
            Untrusted.Line(text, 20);
            try
            {
                Cups.IppResponse.Parse(data);
            }
            catch (IOException)
            {
                // cut off
            }
        }
    }
}
