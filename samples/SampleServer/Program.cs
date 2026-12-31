// Sample server for PrintCourier: pairing, list of printers and printing from a web page. See docs/protocol.md.
// It is a starting point, not a finished product: anybody who can open its page can print, so add a login before you put it
// on the internet, and serve it over https (the agent refuses http, except on the same computer). Then set AllowedHosts to the
// name of your server.
//
//   dotnet run --project samples/SampleServer        then open http://localhost:5080

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
// A site on the internet can point its own name at this computer (DNS rebinding); it must not get an answer.
builder.Configuration["AllowedHosts"] ??= "localhost;127.0.0.1";
// Nobody may try one pairing code after another.
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddFixedWindowLimiter("pairing", window => (window.PermitLimit, window.Window) = (10, TimeSpan.FromMinutes(1)));
});
var app = builder.Build();
var codes = new ConcurrentDictionary<string, DateTime>(); // pairing code -> valid until
var agents = new ConcurrentDictionary<string, Agent>(); // connected agents by the hash of their key
var keys = KeyFile.Load(); // hash of a key -> name of the computer
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
// Another web site must not be able to use the page's API through the browser of somebody who can reach this server.
app.Use(async (context, next) =>
{
    var origin = context.Request.Headers.Origin.ToString();
    if (origin.Length > 0 && origin != $"{context.Request.Scheme}://{context.Request.Host}")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next();
});

app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();

// ---- For the agent ----

app.MapPost("/api/printcourier/v1/pair", (PairRequest request) =>
{
    if (!codes.TryRemove((request.Code ?? "").Trim().ToUpperInvariant(), out var validUntil) || validUntil < DateTime.UtcNow)
    {
        return Results.Problem("The code is not valid. Create a new one.", statusCode: 400);
    }

    var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    keys[KeyFile.Hash(key)] = request.Computer;
    KeyFile.Save(keys);
    return Results.Ok(new { key, name = "Sample server" });
}).RequireRateLimiting("pairing");

app.Map("/api/printcourier/v1/socket", async (HttpContext context) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    var hash = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? KeyFile.Hash(authorization["Bearer ".Length..]) : "";
    if (!context.WebSockets.IsWebSocketRequest || !keys.ContainsKey(hash))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync("printcourier.v1");
    var agent = new Agent(socket, hash);
    agents[hash] = agent;
    try
    {
        await agent.RunAsync(app.Lifetime.ApplicationStopping);
    }
    finally
    {
        agents.TryRemove(new(hash, agent));
        agent.Disconnected();
    }
});

// ---- For the page in wwwroot ----

app.MapPost("/api/code", () =>
{
    const string letters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // without letters that look alike
    var code = RandomNumberGenerator.GetString(letters, 8);
    foreach (var old in codes.Where(c => c.Value < DateTime.UtcNow))
    {
        codes.TryRemove(old);
    }

    codes[code] = DateTime.UtcNow.AddMinutes(10);
    return new { code };
});

app.MapGet("/api/agents", () => agents.Values.Select(a => new { id = a.Id, computer = a.Computer, printers = a.Printers }));

app.MapPost("/api/print", async (PrintRequest request) =>
{
    if (!agents.TryGetValue(request.Agent, out var agent))
    {
        return Results.Problem("The computer is not connected.", statusCode: 409);
    }

    var result = await agent.PrintAsync(request.Printer, request.Format, request.Data, request.Title);
    return result.Ok ? Results.Ok() : Results.Problem(result.Error, statusCode: 409, extensions: new Dictionary<string, object?> { ["notReady"] = result.NotReady });
});

app.Run(app.Configuration["urls"] is null ? "http://localhost:5080" : null);

/// <summary>A connected computer.</summary>
internal sealed class Agent(WebSocket socket, string id)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PrintResult>> jobs = new();
    private readonly SemaphoreSlim sending = new(1, 1);

    public string Id => id;

    public string Computer { get; private set; } = "";

    public JsonNode? Printers { get; private set; }

    public async Task RunAsync(CancellationToken cancel)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var pinging = PingAsync(connection.Token);
        try
        {
            while (await ReceiveAsync(connection.Token) is { } message)
            {
                switch ((string?)message["type"])
                {
                    case "hello":
                        Computer = (string?)message["computer"] ?? "";
                        Printers = message["printers"]?.DeepClone();
                        await SendAsync(new { type = "welcome" }, connection.Token);
                        break;
                    case "printers":
                        Printers = message["printers"]?.DeepClone();
                        break;
                    case "printed" when jobs.TryRemove((string)message["id"]!, out var job):
                        job.TrySetResult(new PrintResult((bool)message["ok"]!, (string?)message["error"], (bool?)message["notReady"] ?? false));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException)
        {
            // the agent disconnected; it will come back
        }
        finally
        {
            await connection.CancelAsync();
            await pinging.ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    public async Task<PrintResult> PrintAsync(string printer, string format, string data, string? title)
    {
        var jobId = Guid.NewGuid().ToString("N");
        var job = jobs[jobId] = new TaskCompletionSource<PrintResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await SendAsync(new { type = "print", id = jobId, printer, format, data, title }, CancellationToken.None);
            return await job.Task.WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch (Exception ex) when (ex is WebSocketException or TimeoutException or ObjectDisposedException)
        {
            return Unknown;
        }
        finally
        {
            jobs.TryRemove(jobId, out _);
        }
    }

    public void Disconnected()
    {
        foreach (var job in jobs.Values)
        {
            job.TrySetResult(Unknown);
        }
    }

    private static PrintResult Unknown => new(false, "The computer did not confirm the job. Check whether it was printed before you print it again.", false);

    private async Task PingAsync(CancellationToken cancel)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(45), cancel); // the agent drops a connection that is silent for 100 s
            await SendAsync(new { type = "ping" }, cancel);
        }
    }

    private async Task SendAsync(object message, CancellationToken cancel)
    {
        await sending.WaitAsync(cancel);
        try
        {
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, cancel);
        }
        finally
        {
            sending.Release();
        }
    }

    private async Task<JsonNode?> ReceiveAsync(CancellationToken cancel)
    {
        var message = new MemoryStream();
        var chunk = new byte[16 * 1024];
        WebSocketReceiveResult received;
        do
        {
            received = await socket.ReceiveAsync(chunk, cancel);
            message.Write(chunk, 0, received.Count);
            if (received.MessageType == WebSocketMessageType.Close || message.Length > 1024 * 1024)
            {
                return null;
            }
        }
        while (!received.EndOfMessage);
        return JsonNode.Parse(message.ToArray());
    }
}

internal sealed record PairRequest(string? Code, string Computer, string? Os, int Protocol);

internal sealed record PrintRequest(string Agent, string Printer, string Format, string Data, string? Title);

internal sealed record PrintResult(bool Ok, string? Error, bool NotReady);

/// <summary>Paired computers. Only hashes are stored: the file is of no use to anybody who gets it.</summary>
internal static class KeyFile
{
    private const string Name = "agents.json";

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static ConcurrentDictionary<string, string> Load() =>
        File.Exists(Name) ? JsonSerializer.Deserialize<ConcurrentDictionary<string, string>>(File.ReadAllText(Name))! : new();

    public static void Save(ConcurrentDictionary<string, string> keys)
    {
        lock (Name)
        {
            File.WriteAllText(Name, JsonSerializer.Serialize(keys));
        }
    }
}
