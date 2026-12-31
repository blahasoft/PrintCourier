using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace PrintCourier.Cups;

/// <summary>Request of the Internet Printing Protocol (RFC 8010) - just what is needed to talk to CUPS.</summary>
internal sealed class IppRequest
{
    private const byte OperationGroup = 0x01, JobGroup = 0x02, End = 0x03;

    private readonly MemoryStream buffer = new();
    private static int lastId;

    public IppRequest(IppOperation operation)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(head, 0x0200);
        BinaryPrimitives.WriteUInt16BigEndian(head[2..], (ushort)operation);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], Interlocked.Increment(ref lastId) & int.MaxValue);
        buffer.Write(head);
        buffer.WriteByte(OperationGroup);
        Add(IppTag.Charset, "attributes-charset", "utf-8");
        Add(IppTag.Language, "attributes-natural-language", "en");
    }

    public IppRequest Add(IppTag tag, string name, params string[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            // The first value has the name, the others have an empty one.
            Write(tag, i == 0 ? name : "", Encoding.UTF8.GetBytes(values[i]));
        }

        return this;
    }

    public IppRequest Add(string name, int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        Write(IppTag.Integer, name, bytes);
        return this;
    }

    public IppRequest Add(string name, bool value)
    {
        Write(IppTag.Boolean, name, [value ? (byte)1 : (byte)0]);
        return this;
    }

    /// <summary>The following attributes describe the job.</summary>
    public IppRequest Job()
    {
        buffer.WriteByte(JobGroup);
        return this;
    }

    public byte[] Finish(byte[]? document = null)
    {
        buffer.WriteByte(End);
        buffer.Write(document ?? []);
        return buffer.ToArray();
    }

    private void Write(IppTag tag, string name, byte[] value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Span<byte> length = stackalloc byte[2];
        buffer.WriteByte((byte)tag);
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)nameBytes.Length));
        buffer.Write(length);
        buffer.Write(nameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)value.Length));
        buffer.Write(length);
        buffer.Write(value);
    }
}

internal enum IppOperation : ushort
{
    PrintJob = 0x0002,
    CancelJob = 0x0008,
    GetJobAttributes = 0x0009,
    GetPrinterAttributes = 0x000B,
    CupsGetDefault = 0x4001,
    CupsGetPrinters = 0x4002,
}

internal enum IppTag : byte
{
    Integer = 0x21,
    Boolean = 0x22,
    Enum = 0x23,
    Text = 0x41,
    Name = 0x42,
    Keyword = 0x44,
    Uri = 0x45,
    Charset = 0x47,
    Language = 0x48,
    MimeType = 0x49,
}

/// <summary>Attributes of one printer or job; numbers are int, the rest is string or bool.</summary>
internal sealed class IppGroup(byte tag)
{
    public const byte Job = 0x02, Printer = 0x04;

    private readonly Dictionary<string, List<object>> attributes = new(StringComparer.Ordinal);

    public byte Tag { get; } = tag;

    public void Add(string name, object value)
    {
        if (!attributes.TryGetValue(name, out var values))
        {
            attributes[name] = values = [];
        }

        values.Add(value);
    }

    public string? Text(string name) => attributes.GetValueOrDefault(name)?.OfType<string>().FirstOrDefault();

    public int? Number(string name) => attributes.GetValueOrDefault(name)?.OfType<int>().Cast<int?>().FirstOrDefault();

    public bool? Flag(string name) => attributes.GetValueOrDefault(name)?.OfType<bool>().Cast<bool?>().FirstOrDefault();

    public IReadOnlyList<string> Texts(string name) => [.. attributes.GetValueOrDefault(name)?.OfType<string>() ?? []];
}

internal sealed class IppResponse
{
    public const int NotFound = 0x0406;

    public int Status { get; private init; }

    public bool Ok => Status < 0x0100;

    /// <summary>Explanation of an error from CUPS.</summary>
    public string? Message { get; private set; }

    public List<IppGroup> Groups { get; } = [];

    public static IppResponse Parse(ReadOnlySpan<byte> data)
    {
        try
        {
            var response = new IppResponse { Status = BinaryPrimitives.ReadUInt16BigEndian(data[2..]) };
            var at = 8;
            IppGroup? group = null;
            var name = "";
            while (data[at] != 0x03)
            {
                var tag = data[at++];
                if (tag < 0x10)
                {
                    response.Groups.Add(group = new IppGroup(tag));
                    continue;
                }

                var nameBytes = Block(data, ref at);
                var value = Block(data, ref at);
                name = nameBytes.Length > 0 ? Encoding.UTF8.GetString(nameBytes) : name;
                object? parsed = tag switch
                {
                    (byte)IppTag.Integer or (byte)IppTag.Enum when value.Length == 4 => BinaryPrimitives.ReadInt32BigEndian(value),
                    (byte)IppTag.Boolean when value.Length == 1 => value[0] != 0,
                    >= (byte)IppTag.Text and <= (byte)IppTag.MimeType => Encoding.UTF8.GetString(value),
                    _ => null, // collections, dates, no-value… are not needed
                };
                if (parsed is not null)
                {
                    group?.Add(name, parsed);
                }
            }

            response.Message = response.Groups.FirstOrDefault(g => g.Tag == 0x01)?.Text("status-message");
            return response;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new IOException("CUPS sent an answer that is cut off.", ex);
        }
    }

    private static ReadOnlySpan<byte> Block(ReadOnlySpan<byte> data, ref int at)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
        var block = data.Slice(at + 2, length);
        at += 2 + length;
        return block;
    }
}

/// <summary>Sends requests to CUPS over its socket, or over the network when CUPS_SERVER says so.</summary>
internal sealed class CupsConnection
{
    private static readonly string[] Sockets = ["/run/cups/cups.sock", "/var/run/cups/cups.sock", "/private/var/run/cupsd"];

    private readonly HttpClient http;
    private readonly bool socket;

    /// <param name="server">Path of the socket or host:port; null = as the system has it.</param>
    public CupsConnection(string? server = null)
    {
        server ??= Environment.GetEnvironmentVariable("CUPS_SERVER") is { Length: > 0 } variable
            ? variable
            : Sockets.FirstOrDefault(File.Exists) ?? "localhost:631";
        socket = server.StartsWith('/');
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        if (socket)
        {
            handler.ConnectCallback = async (_, cancel) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await connection.ConnectAsync(new UnixDomainSocketEndPoint(server), cancel);
                    return new NetworkStream(connection, ownsSocket: true);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            };
        }

        var host = socket ? "localhost" : server.Split('/')[0];
        http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"http://{(host.Contains(':') || socket ? host : host + ":631")}/"),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public async Task<IppResponse> SendAsync(string path, byte[] request, CancellationToken cancel)
    {
        try
        {
            using var answer = await PostAsync(path, request, false, cancel);
            if (answer.StatusCode != HttpStatusCode.Unauthorized || !socket)
            {
                return await ReadAsync(answer, cancel);
            }

            // CUPS wants to know who asks; over the socket the kernel confirms the user.
            using var again = await PostAsync(path, request, true, cancel);
            return await ReadAsync(again, cancel);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException(Lang.T($"The printing system CUPS does not answer: {ex.Message}", $"Tiskový systém CUPS neodpovídá: {ex.Message}"), ex);
        }
    }

    private async Task<HttpResponseMessage> PostAsync(string path, byte[] body, bool identify, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        if (identify)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("PeerCred", Environment.UserName);
        }

        return await http.SendAsync(request, cancel);
    }

    private static async Task<IppResponse> ReadAsync(HttpResponseMessage answer, CancellationToken cancel)
    {
        answer.EnsureSuccessStatusCode();
        return IppResponse.Parse(await answer.Content.ReadAsByteArrayAsync(cancel));
    }
}
