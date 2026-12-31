using System.Net.WebSockets;
using System.Threading.Channels;

namespace PrintCourier;

/// <summary>
/// One connection that brings jobs, either to a server (<see cref="ServerClient"/>) or from a web page
/// (<see cref="LocalInterface"/>). The agent says hello with its printers, prints jobs one by one in the order they came and
/// returns the results; meanwhile it keeps receiving and reports changes of printers.
/// </summary>
public sealed class PrintSession(IComputerPrinters printers, string version, LogWriter log, TimeSpan? printerInterval = null)
{
    /// <summary>How often the agent checks the printers (and right after every job).</summary>
    public static readonly TimeSpan PrinterInterval = TimeSpan.FromSeconds(30);

    private readonly TimeSpan interval = printerInterval ?? PrinterInterval;

    /// <summary>Result of a job: the job and the error, or null.</summary>
    public event Action<AgentMessage.Print, string?>? JobFinished;

    /// <param name="peer">For the log, e.g. "to server example.com" or "from https://shop.example".</param>
    /// <param name="silenceLimit">How long the other side may stay silent before the connection is dropped; null = no limit.</param>
    /// <param name="onWelcome">Only for a server. Null = a web page, whose welcome and goodbye are ignored.</param>
    /// <returns>The reason when the server removed the agent, otherwise null.</returns>
    public async Task<string?> RunAsync(WebSocket socket, MessageCodec codec, string peer, TimeSpan? silenceLimit, Action? onWelcome,
        CancellationToken cancel)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var sender = new Sender(socket, codec);
        var queue = Channel.CreateUnbounded<AgentMessage.Print>(new UnboundedChannelOptions { SingleReader = true });
        using var checkNow = new SemaphoreSlim(0);
        var known = await ListAsync(connection.Token);
        await sender.SendAsync(new AgentMessage.Hello(AgentMessage.ProtocolVersion, version, SystemName, Environment.MachineName, known), connection.Token);
        log(Lang.T($"Connected {peer}, printers: {known.Count}.", $"Připojeno: {peer}, tiskáren {known.Count}."));

        var printing = PrintQueueAsync(sender, queue.Reader, checkNow, connection.Token);
        var watching = WatchPrintersAsync(sender, known, checkNow, connection.Token);
        string? goodbye = null;
        try
        {
            using var silence = new CancellationTokenSource();
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(connection.Token, silence.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open && goodbye is null)
            {
                if (silenceLimit is { } limit)
                {
                    silence.CancelAfter(limit);
                }

                buffer.SetLength(0);
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(chunk.AsMemory(), reading.Token);
                    buffer.Write(chunk, 0, received.Count);
                    if (buffer.Length > AgentMessage.MaxLength)
                    {
                        throw new InvalidDataException(Lang.T("The message is too long.", "Zpráva je příliš dlouhá."));
                    }
                }
                while (!received.EndOfMessage);

                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                switch (codec.Read(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)))
                {
                    case AgentMessage.Welcome when onWelcome is not null:
                        onWelcome();
                        break;
                    case AgentMessage.Goodbye bye when onWelcome is not null:
                        goodbye = bye.Reason ?? Lang.T("The server removed this computer.", "Server tento počítač odpojil.");
                        break;
                    case AgentMessage.Print job:
                        await queue.Writer.WriteAsync(job, connection.Token);
                        break;
                    default:
                        break; // ping and unknown messages only prolong the silence limit
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidDataException or IOException)
        {
            if (!cancel.IsCancellationRequested)
            {
                log(Lang.T($"Connection {peer} broke: {ex.Message}", $"Spojení ({peer}) se přerušilo: {ex.Message}"));
            }
        }
        finally
        {
            queue.Writer.TryComplete();
            await connection.CancelAsync();
            await Task.WhenAll(QuietlyAsync(printing), QuietlyAsync(watching));
            await CloseAsync(socket);
        }

        return goodbye;
    }

    internal static string SystemName => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    private async Task PrintQueueAsync(Sender sender, ChannelReader<AgentMessage.Print> queue, SemaphoreSlim checkNow, CancellationToken cancel)
    {
        await foreach (var job in queue.ReadAllAsync(cancel))
        {
            var (error, notReady) = await PrintAsync(job, cancel);
            var format = job.Format.ToString().ToUpperInvariant();
            log(error is null
                ? Lang.T($"Job {job.Id}: {format} on \"{job.Printer}\" printed.", $"Úloha {job.Id}: {format} na „{job.Printer}“ vytištěna.")
                : Lang.T($"Job {job.Id}: {format} on \"{job.Printer}\" not printed: {error}", $"Úloha {job.Id}: {format} na „{job.Printer}“ se nevytiskla: {error}"));
            JobFinished?.Invoke(job, error);
            await sender.SendAsync(new AgentMessage.Printed(job.Id, error is null, error, notReady), cancel);
            if (checkNow.CurrentCount == 0)
            {
                checkNow.Release();
            }
        }
    }

    private async Task<(string? Error, bool NotReady)> PrintAsync(AgentMessage.Print job, CancellationToken cancel)
    {
        try
        {
            var title = string.IsNullOrWhiteSpace(job.Title) ? "PrintCourier" : job.Title;
            await printers.PrintAsync(job.Printer, job.Format, Convert.FromBase64String(job.Data), title, cancel);
            return (null, false);
        }
        catch (FormatException)
        {
            return (Lang.T("The file to print is damaged (invalid base64).", "Soubor k tisku je poškozený (neplatný base64)."), false);
        }
        catch (PrinterNotReadyException ex)
        {
            return (ex.Message, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            return (ex.Message, false);
        }
    }

    private async Task WatchPrintersAsync(Sender sender, IReadOnlyList<PrinterInfo> known, SemaphoreSlim checkNow, CancellationToken cancel)
    {
        while (true)
        {
            await checkNow.WaitAsync(interval, cancel);
            var current = await ListAsync(cancel);
            if (current.SequenceEqual(known))
            {
                continue;
            }

            var changes = string.Join("; ", current.Except(known).Select(p => $"\"{p.Name}\" {p.Status?.Text ?? p.Status?.Code}".TrimEnd()));
            known = current;
            log(Lang.T($"Printers changed, now {current.Count}: {changes}", $"Změna tiskáren, teď {current.Count}: {changes}"));
            await sender.SendAsync(new AgentMessage.PrintersChanged(current), cancel);
        }
    }

    private async Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel)
    {
        try
        {
            return [.. (await printers.ListAsync(cancel)).Take(AgentMessage.MaxPrinters)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            log(Lang.T($"The list of printers cannot be read: {ex.Message}", $"Seznam tiskáren nejde načíst: {ex.Message}"));
            return [];
        }
    }

    private static async Task CloseAsync(WebSocket socket)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // the other side has already closed it
        }
    }

    private static async Task QuietlyAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
            // the connection ended
        }
    }

    /// <summary>A WebSocket sends one message at a time.</summary>
    private sealed class Sender(WebSocket socket, MessageCodec codec)
    {
        private readonly SemaphoreSlim gate = new(1, 1);

        public async Task SendAsync(AgentMessage message, CancellationToken cancel)
        {
            await gate.WaitAsync(cancel);
            try
            {
                await socket.SendAsync(codec.Write(message), WebSocketMessageType.Text, true, cancel);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
