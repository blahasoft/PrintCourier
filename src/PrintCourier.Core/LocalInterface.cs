using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace PrintCourier;

/// <summary>
/// Local interface for web pages open on this computer: a WebSocket at ws://127.0.0.1:{port}/. The page (library
/// printcourier.js) gets "hello" with the printers and sends "print".
/// <list type="bullet">
/// <item>It listens on 127.0.0.1 only and accepts only the Host 127.0.0.1 or localhost (against DNS rebinding).</item>
/// <item>The user has to approve a site (Origin) once, a denied one gets 403. Taking the approval back ends its connections. Origin "null" (a file, a sandbox) is refused. A
/// connection without Origin is a program on this computer - browsers always send it - and is allowed.</item>
/// <item>GET / is a demo page and GET /printcourier.js the library; there is nothing else.</item>
/// </list>
/// </summary>
public sealed class LocalInterface(PrintSession session, ISiteApproval approval, LogWriter log, IReadOnlyList<int>? ports = null)
{
    /// <summary>Ports the agent tries to listen on and the library tries to connect to, in this order.</summary>
    public static readonly IReadOnlyList<int> Ports = [8743, 8744, 8745];

    /// <summary>Connections at the same time; more of them are closed, so that nobody uses up everything the system allows.</summary>
    public const int MaxConnections = 200;

    private readonly IReadOnlyList<int> ports = ports ?? Ports;

    /// <summary>The port it listens on; 0 = not running.</summary>
    public int Port { get; private set; }

    public event Action? Started;

    /// <summary>Listens until canceled. Throws IOException when none of the ports is free.</summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        var listener = Listen();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        log(Lang.T($"Local interface for web pages: ws://127.0.0.1:{Port}/", $"Místní rozhraní pro webové stránky: ws://127.0.0.1:{Port}/"));
        Started?.Invoke();
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancel);
                }
                catch (SocketException ex)
                {
                    // e.g. too many open files: it passes, the agent has to survive it
                    log(Lang.T($"Local interface: {ex.Message}", $"Místní rozhraní: {ex.Message}"));
                    await Task.Delay(1000, cancel);
                    continue;
                }

                connections.RemoveAll(t => t.IsCompleted);
                if (connections.Count >= MaxConnections)
                {
                    client.Dispose();
                    continue;
                }

                connections.Add(ServeAsync(client, cancel));
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // stopped on request
        }
        finally
        {
            listener.Stop();
            Port = 0;
            await Task.WhenAll(connections);
        }
    }

    private TcpListener Listen()
    {
        foreach (var port in ports)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            if (OperatingSystem.IsWindows())
            {
                listener.Server.ExclusiveAddressUse = true; // nobody else can share the port and pretend to be the agent
            }

            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException ex)
            {
                listener.Dispose();
                log(Lang.T($"Port {port} is taken: {ex.Message}", $"Port {port} je obsazený: {ex.Message}"));
            }
        }

        throw new IOException(Lang.T($"None of the ports {string.Join(", ", ports)} is free - web pages on this computer cannot print.",
            $"Žádný z portů {string.Join(", ", ports)} není volný – webové stránky na tomto počítači tisknout nemůžou."));
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancel)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                if (await HttpHead.ReadAsync(stream, cancel) is not { } request)
                {
                    return;
                }

                if (!IsLocalHost(request["Host"]))
                {
                    await AnswerAsync(stream, "421 Misdirected Request", "Use the address 127.0.0.1 or localhost.", cancel);
                }
                else if (!request.IsWebSocket)
                {
                    await SendFileAsync(stream, request, cancel);
                }
                else if (!await IsAllowedAsync(request["Origin"], cancel))
                {
                    log(Lang.T($"Site {request["Origin"]} may not print (denied, not answered, or too many questions).",
                        $"Web {request["Origin"]} nesmí tisknout (zakázaný, bez odpovědi uživatele, nebo je dotazů moc)."));
                    await AnswerAsync(stream, "403 Forbidden", "This site is not allowed to print in PrintCourier.", cancel);
                }
                else
                {
                    await RunSocketAsync(stream, request, cancel);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           || (ex is OperationCanceledException && cancel.IsCancellationRequested))
            {
                // the connection broke or the agent is stopping
            }
            catch (Exception ex)
            {
                // an error of one connection must not bring down the agent
                log(Lang.T($"Local interface: {ex.Message}", $"Místní rozhraní: {ex.Message}"));
            }
        }
    }

    private async Task RunSocketAsync(NetworkStream stream, HttpHead request, CancellationToken cancel)
    {
        var protocol = (request["Sec-WebSocket-Protocol"] ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(AgentMessage.Subprotocol)
            ? $"Sec-WebSocket-Protocol: {AgentMessage.Subprotocol}\r\n"
            : "";
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"{protocol}Sec-WebSocket-Accept: {AcceptKey(request["Sec-WebSocket-Key"]!)}\r\n\r\n"), cancel);
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30),
        });
        var origin = request["Origin"];
        await session.RunAsync(socket, MessageCodec.V1, origin is null
            ? Lang.T("from a program on this computer", "program na tomto počítači")
            : Lang.T($"from site {origin}", $"web {origin}"), null, null, cancel,
            origin is null || IsOwn(origin) ? null : () => approval.IsAllowedNow(ApprovedSites.Normalize(origin)!));
    }

    /// <summary>The demo page of the agent itself. Not "localhost": that can lead to another program, on the IPv6 address.</summary>
    private bool IsOwn(string origin) => origin == $"http://127.0.0.1:{Port}";

    private async Task<bool> IsAllowedAsync(string? origin, CancellationToken cancel)
    {
        if (origin is null)
        {
            return true;
        }

        return IsOwn(origin) || (ApprovedSites.Normalize(origin) is { } site && await approval.IsAllowedAsync(site, cancel));
    }

    internal static bool IsLocalHost(string? host) => host?.Split(':')[0] is { } name
        && (name == "127.0.0.1" || name.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>Sec-WebSocket-Accept according to RFC 6455.</summary>
    internal static string AcceptKey(string key) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

    private static async Task SendFileAsync(NetworkStream stream, HttpHead request, CancellationToken cancel)
    {
        var (file, type) = request.Path switch
        {
            "/" => ("demo.html", "text/html"),
            "/demo.js" => ("demo.js", "text/javascript"),
            "/printcourier.js" => ("printcourier.js", "text/javascript"),
            _ => (null, null),
        };
        if (request.Method != "GET" || file is null)
        {
            await AnswerAsync(stream, "404 Not Found", "PrintCourier: demo at /, library at /printcourier.js, WebSocket at /.", cancel);
            return;
        }

        await using var resource = typeof(LocalInterface).Assembly.GetManifestResourceStream($"Web.{file}")!;
        var content = new byte[resource.Length];
        await resource.ReadExactlyAsync(content, cancel);
        // Only for the demo page. Other sites must have their own copy of the library: code taken from a local port could come from
        // any program that got the port first.
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {content.Length}\r\n"
            + "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nCross-Origin-Resource-Policy: same-origin\r\n"
            + "Content-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; connect-src ws://127.0.0.1:* ws://localhost:*; frame-ancestors 'none'\r\n"
            + "Connection: close\r\n\r\n"), cancel);
        await stream.WriteAsync(content, cancel);
    }

    private static async Task AnswerAsync(NetworkStream stream, string status, string text, CancellationToken cancel) =>
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(text)}\r\nConnection: close\r\n\r\n{text}"), cancel);
}

/// <summary>First line and headers of an HTTP request - the local interface needs nothing more.</summary>
internal sealed class HttpHead
{
    private const int MaxLength = 16 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);

    public required string Method { get; init; }

    public required string Path { get; init; }

    public string? this[string header] => headers.GetValueOrDefault(header);

    public bool IsWebSocket => Method == "GET"
        && string.Equals(this["Upgrade"], "websocket", StringComparison.OrdinalIgnoreCase)
        && (this["Connection"] ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("upgrade", StringComparer.OrdinalIgnoreCase)
        && this["Sec-WebSocket-Version"] == "13"
        && !string.IsNullOrWhiteSpace(this["Sec-WebSocket-Key"]);

    /// <summary>Reads up to the empty line; a head that is too long, too slow or makes no sense is null.</summary>
    public static async Task<HttpHead?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Limit);
        var data = new List<byte>();
        var one = new byte[1];
        try
        {
            // Byte by byte: WebSocket frames follow right after the head and must not be read here.
            while (data.Count < MaxLength && await stream.ReadAsync(one, limit.Token) > 0)
            {
                data.Add(one[0]);
                if (data.Count >= 4 && data[^4] == '\r' && data[^3] == '\n' && data[^2] == '\r' && data[^1] == '\n')
                {
                    return Parse(Encoding.Latin1.GetString([.. data]));
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // the client did not send anything
        }

        return null;
    }

    internal static HttpHead? Parse(string text)
    {
        var lines = text.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            return null;
        }

        var head = new HttpHead { Method = first[0], Path = first[1].Split('?')[0] };
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return null;
            }

            head.headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        return head;
    }
}
