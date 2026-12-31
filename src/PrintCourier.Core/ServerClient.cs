using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace PrintCourier;

public enum ServerKind
{
    /// <summary>Any server that speaks the protocol in docs/protocol.md.</summary>
    V1,

    /// <summary>Expedice, the server this agent was first written for: other addresses and Czech names of fields.</summary>
    Expedice,
}

/// <summary>Result of pairing. The key goes only to the server it came from.</summary>
/// <param name="Name">Who the computer prints for (shown to the user).</param>
public sealed record Pairing(Uri Server, ServerKind Kind, string Key, string? Name);

public enum ServerState
{
    NotPaired,
    Connecting,
    Connected,

    /// <summary>The connection is lost or cannot be made; the agent keeps trying.</summary>
    Disconnected,
}

/// <summary>
/// Connection to the server. The agent connects out over a WebSocket, so nothing has to be opened in the firewall. A silent
/// connection is dropped, a lost one is renewed after 2, 4, 8… at most 60 s. It ends for good when the server refuses the key
/// (401) or says goodbye.
/// </summary>
public sealed class ServerClient
{
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(100);

    private readonly Pairing pairing;
    private readonly PrintSession session;
    private readonly LogWriter log;
    private readonly TimeSpan firstDelay;

    /// <param name="firstDelay">Wait after the first failure (tests use a shorter one).</param>
    public ServerClient(Pairing pairing, PrintSession session, LogWriter log, TimeSpan? firstDelay = null)
    {
        CheckAddress(pairing.Server);
        (this.pairing, this.session, this.log) = (pairing, session, log);
        this.firstDelay = firstDelay ?? TimeSpan.FromSeconds(2);
    }

    public ServerState State { get; private set; } = ServerState.Connecting;

    /// <summary>State and the reason as a text for the user.</summary>
    public event Action<ServerState, string?>? StateChanged;

    /// <summary>Runs until canceled, or until the server removes the agent (then <see cref="State"/> is NotPaired).</summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        var delay = firstDelay;
        while (!cancel.IsCancellationRequested)
        {
            SetState(ServerState.Connecting, null);
            string reason;
            try
            {
                using var socket = await ConnectAsync(cancel);
                var connected = false;
                var goodbye = await session.RunAsync(socket, Codec, Lang.T($"to server {pairing.Server.Authority}", $"server {pairing.Server.Authority}"),
                    SilenceLimit, () =>
                    {
                        connected = true;
                        SetState(ServerState.Connected, null);
                    }, cancel);
                if (goodbye is not null)
                {
                    log(Lang.T($"The server removed the agent: {goodbye}", $"Server agenta odpojil natrvalo: {goodbye}"));
                    SetState(ServerState.NotPaired, goodbye);
                    return;
                }

                delay = connected ? firstDelay : delay;
                reason = Lang.T("The connection was lost, reconnecting.", "Spojení se serverem se přerušilo, připojuji znovu.");
            }
            catch (WebSocketException ex) when (ex.Data["Unauthorized"] is true)
            {
                log(Lang.T("The server refused the key (401).", "Server klíč agenta odmítl (401)."));
                SetState(ServerState.NotPaired, Lang.T("The server does not know this computer. Pair it again with a new code.",
                    "Server tento počítač nezná. Spárujte ho znovu novým kódem."));
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                reason = Lang.T($"The server is not available: {ex.Message}", $"Server je nedostupný: {ex.Message}");
                log(reason);
            }

            if (cancel.IsCancellationRequested)
            {
                return;
            }

            SetState(ServerState.Disconnected, reason);
            await Task.Delay(delay, cancel).ContinueWith(_ => { }, CancellationToken.None);
            delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
        }
    }

    private MessageCodec Codec => pairing.Kind == ServerKind.Expedice ? MessageCodec.Expedice : MessageCodec.V1;

    private async Task<WebSocket> ConnectAsync(CancellationToken cancel)
    {
        var socket = new ClientWebSocket();
        var http = Address(pairing.Server, pairing.Kind, "socket");
        try
        {
            socket.Options.SetRequestHeader("Authorization", $"{(pairing.Kind == ServerKind.Expedice ? "Agent" : "Bearer")} {pairing.Key}");
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            socket.Options.CollectHttpResponseDetails = true;
            if (pairing.Kind == ServerKind.V1)
            {
                socket.Options.AddSubProtocol(AgentMessage.Subprotocol);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            await socket.ConnectAsync(new UriBuilder(http) { Scheme = http.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri, limit.Token);
            return socket;
        }
        catch (Exception ex)
        {
            if (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
            {
                ex.Data["Unauthorized"] = true;
            }

            socket.Dispose();
            throw;
        }
    }

    private void SetState(ServerState state, string? reason)
    {
        State = state;
        StateChanged?.Invoke(state, reason);
    }

    /// <summary>HTTPS only, except for this computer (development): the key must not travel unencrypted.</summary>
    public static void CheckAddress(Uri server)
    {
        if (!server.IsAbsoluteUri || (server.Scheme != Uri.UriSchemeHttps && !(server.Scheme == Uri.UriSchemeHttp && server.IsLoopback)))
        {
            throw new ArgumentException(Lang.T("The server address must start with https://.", "Adresa serveru musí začínat https://."));
        }

        if (server.UserInfo.Length > 0)
        {
            // https://shop.example@evil.example leads to evil.example
            throw new ArgumentException(Lang.T("The server address must not have a name before @.", "V adrese serveru nesmí být jméno před zavináčem."));
        }
    }

    /// <summary>
    /// Exchanges a one-time code from the server for a key of this computer. First tries protocol v1, then Expedice. An error of
    /// the server (invalid code) is an InvalidOperationException with a text for the user.
    /// </summary>
    public static async Task<Pairing> PairAsync(HttpClient http, Uri server, string code, CancellationToken cancel)
    {
        CheckAddress(server);
        var root = new Uri(server.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
        using var answer = await http.PostAsJsonAsync(Address(root, ServerKind.V1, "pair"),
            new PairRequest(code.Trim(), Environment.MachineName, PrintSession.SystemName, AgentMessage.ProtocolVersion), MessageCodec.Json, cancel);
        if (answer.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
        {
            var paired = await ReadAsync<PairAnswer>(answer, cancel);
            return new Pairing(root, ServerKind.V1, paired.Key, Name(paired.Name));
        }

        using var older = await http.PostAsJsonAsync(Address(root, ServerKind.Expedice, "pair"),
            new Dictionary<string, string> { ["kod"] = code.Trim(), ["pocitac"] = Environment.MachineName }, MessageCodec.Json, cancel);
        if (older.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed && older.Content.Headers.ContentType?.MediaType?.Contains("json") != true)
        {
            throw new InvalidOperationException(Lang.T("There is no PrintCourier server at this address.", "Na této adrese není server pro PrintCourier."));
        }

        var expedice = await ReadAsync<ExpedicePairAnswer>(older, cancel);
        return new Pairing(root, ServerKind.Expedice, expedice.Klic, Name(expedice.Firma));
    }

    private static string? Name(string? name) => name is null ? null : Untrusted.Line(name, 100);

    private static Uri Address(Uri root, ServerKind kind, string what) => new(root, (kind, what) switch
    {
        (ServerKind.Expedice, "pair") => "api/v1/tisk/agent/parovani",
        (ServerKind.Expedice, _) => "api/v1/tisk/agent/spojeni",
        _ => $"api/printcourier/v1/{what}",
    });

    private static async Task<T> ReadAsync<T>(HttpResponseMessage answer, CancellationToken cancel)
    {
        try
        {
            if (answer.IsSuccessStatusCode)
            {
                return await answer.Content.ReadFromJsonAsync<T>(MessageCodec.Json, cancel) ?? throw new JsonException();
            }

            if (answer.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new InvalidOperationException(Lang.T("Too many attempts. Try again in a minute.", "Příliš mnoho pokusů. Zkuste to znovu za minutu."));
            }

            if ((int)answer.StatusCode is >= 300 and < 400)
            {
                // The code and the key are for the server the user typed, not for the one it points to.
                throw new InvalidOperationException(Lang.T($"The server is at another address: {Untrusted.Line(answer.Headers.Location?.ToString() ?? "?", 200)}",
                    $"Server je na jiné adrese: {Untrusted.Line(answer.Headers.Location?.ToString() ?? "?", 200)}"));
            }

            var problem = await answer.Content.ReadFromJsonAsync<Problem>(MessageCodec.Json, cancel);
            if ((problem?.Detail ?? problem?.Title) is { Length: > 0 } text)
            {
                throw new InvalidOperationException(Untrusted.Line(text, 300));
            }
        }
        catch (JsonException)
        {
            // not a PrintCourier answer
        }

        throw new InvalidOperationException(Lang.T($"The server gave an unexpected answer ({(int)answer.StatusCode}).",
            $"Server odpověděl nečekaně ({(int)answer.StatusCode})."));
    }

    private sealed record PairRequest(string Code, string Computer, string Os, int Protocol);

    private sealed record PairAnswer(string Key, string? Name = null);

    private sealed record ExpedicePairAnswer(string Klic, string? Firma = null);

    private sealed record Problem(string? Title = null, string? Detail = null);
}
