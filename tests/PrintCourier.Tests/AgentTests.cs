using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PrintCourier.Tests;

public sealed class AgentTests
{
    [Fact]
    public async Task Pairs_remembers_the_server_and_forgets_it_when_removed()
    {
        var folder = Net.TempFolder();
        var remove = new TaskCompletionSource();
        var (app, address) = await Net.StartAsync(a =>
        {
            a.MapPost("/api/printcourier/v1/pair", () => new { key = "top-secret", name = "Shop" });
            a.Map("/api/printcourier/v1/socket", async (HttpContext http) =>
            {
                using var socket = await http.WebSockets.AcceptWebSocketAsync(AgentMessage.Subprotocol);
                var peer = new Peer(socket);
                await peer.ReceiveAsync();
                await peer.SendAsync("""{"type":"welcome"}""");
                await remove.Task;
                await peer.SendAsync("""{"type":"goodbye","reason":"Removed."}""");
                await peer.ReceiveAsync();
            });
        });
        await using var _ = app;
        var notices = new List<string>();

        AgentApp NewAgent()
        {
            var agent = new AgentApp(folder, new FilePermissions(), new FakePrinters(), "2.0.0", new DailyLog(Path.Combine(folder, "log")),
                (_, _) => Task.FromResult<bool?>(true), [0]);
            agent.Notice += (title, text, _) => notices.Add($"{title}: {text}");
            return agent;
        }

        using (var first = NewAgent())
        {
            Assert.False(first.Start());
            await first.PairAsync(address.ToString(), "CODE", default);
            await Net.UntilAsync(() => first.State == ServerState.Connected, "connected");
            Assert.Equal("Shop", first.Pairing!.Name);
        }

        using var second = NewAgent();
        Assert.True(second.Start());
        await Net.UntilAsync(() => second.State == ServerState.Connected, "connected again");
        await Net.UntilAsync(() => second.DemoAddress is not null, "local interface");
        remove.SetResult();
        await Net.UntilAsync(() => notices.Count == 1, "notice");
        Assert.Equal("Not paired with the server: Removed.", notices[0]);
        Assert.Null(second.Pairing);
        Assert.False(File.Exists(AgentApp.SettingsFile(folder)));
        var log = string.Concat(Directory.GetFiles(Path.Combine(folder, "log")).Select(File.ReadAllText));
        Assert.DoesNotContain("top-secret", log);
    }

    [Fact]
    public void Settings_that_belong_to_somebody_else_are_ignored()
    {
        var file = AgentApp.SettingsFile(Net.TempFolder());
        new PairingStore(file, new FilePermissions()).Save(new Pairing(new Uri("https://a.example/"), ServerKind.Expedice, "k", "N"));
        Assert.Equal(new Pairing(new Uri("https://a.example/"), ServerKind.Expedice, "k", "N"), new PairingStore(file, new FilePermissions()).Load());
        Assert.Null(new PairingStore(file, new BrokenProtector()).Load());
        File.WriteAllText(file, "{");
        Assert.Null(new PairingStore(file, new FilePermissions()).Load());
    }

    [Fact]
    public void Pairing_of_Expedice_Tisk_is_converted()
    {
        var file = Path.Combine(Net.TempFolder(), "nastaveni.json");
        Assert.Null(PairingStore.FromExpediceTisk(file, new FilePermissions()));

        File.WriteAllText(file, $$"""
            {"server":"https://expedice.example/","agent":"0c5b7f0e-8a53-4d3e-9f0d-0a4b7f3f2b11","firma":"Příkladná s.r.o.",
             "klicChraneny":"{{Convert.ToBase64String("tajny-klic"u8)}}"}
            """);
        Assert.Equal(new Pairing(new Uri("https://expedice.example/"), ServerKind.Expedice, "tajny-klic", "Příkladná s.r.o."),
            PairingStore.FromExpediceTisk(file, new FilePermissions()));
        Assert.Null(PairingStore.FromExpediceTisk(file, new BrokenProtector()));
    }

    private sealed class BrokenProtector : IKeyProtector
    {
        public byte[] Protect(byte[] data) => throw new CryptographicException();

        public byte[] Unprotect(byte[] data) => throw new CryptographicException();
    }

    [Fact]
    public async Task Finds_and_checks_a_new_version()
    {
        var content = "new version"u8.ToArray();
        var (tag, page) = ("v2.1.0", "https://github.com/blahasoft/PrintCourier/releases/tag/v2.1.0");
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        var (app, address) = await Net.StartAsync(a =>
        {
            a.MapGet("/latest", (HttpContext http) => http.Request.Headers.UserAgent != "PrintCourier"
                ? Results.StatusCode(403)
                : Results.Text(JsonSerializer.Serialize(new
                {
                    tag_name = tag,
                    html_url = page,
                    assets = new[] { new { name = "PrintCourier.exe", browser_download_url = $"{http.Request.Scheme}://{http.Request.Host}/file", digest = $"sha256:{hash}" } },
                }), "application/json"));
            a.MapGet("/file", () => Results.Bytes(content));
        });
        await using var _ = app;
        using var client = new HttpClient();
        var updates = new Updates(client, new Uri(address, "latest"));
        var file = Path.Combine(Net.TempFolder(), "new.exe");

        var update = await updates.FindAsync("2.0.0", "PrintCourier.exe", default);
        Assert.Equal(new Version(2, 1, 0), update!.Version);
        await updates.DownloadAsync(update, file, default);
        Assert.Equal(content, File.ReadAllBytes(file));

        await Assert.ThrowsAsync<InvalidDataException>(() => updates.DownloadAsync(update with { Sha256 = new string('0', 64) }, file, default));
        Assert.False(File.Exists(file));
        Assert.Null((await updates.FindAsync("2.0.0", "other", default))!.File);
        Assert.Null(await updates.FindAsync("2.1.0", "PrintCourier.exe", default));
        Assert.Null(await new Updates(client, new Uri(address, "missing")).FindAsync("2.0.0", "PrintCourier.exe", default));
        page = @"file:///\\evil.example\share\x.exe";
        await Assert.ThrowsAsync<JsonException>(() => updates.FindAsync("2.0.0", "PrintCourier.exe", default));
    }
}
