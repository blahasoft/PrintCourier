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

    /// <summary>Jobs of one connection waiting for the printer, and their size in base64; more of them are refused.</summary>
    public const int MaxWaiting = 1000, MaxWaitingSize = 4 * AgentMessage.MaxLength;

    private const int MaxTitle = 80, MaxPrinterName = 300;

    private readonly TimeSpan interval = printerInterval ?? PrinterInterval;

    /// <summary>Result of a job: the job and the error, or null.</summary>
    public event Action<AgentMessage.Print, string?>? JobFinished;

    /// <param name="peer">For the log, e.g. "to server example.com" or "from https://shop.example".</param>
    /// <param name="silenceLimit">How long the other side may stay silent before the connection is dropped; null = no limit.</param>
    /// <param name="onWelcome">Only for a server. Null = a web page, whose welcome and goodbye are ignored.</param>
    /// <param name="mayPrint">Checked before every job and with the printers; false ends the connection. Null = always.</param>
    /// <returns>The reason when the server removed the agent, otherwise null.</returns>
    public async Task<string?> RunAsync(WebSocket socket, MessageCodec codec, string peer, TimeSpan? silenceLimit, Action? onWelcome,
        CancellationToken cancel, Func<bool>? mayPrint = null)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var sender = new Sender(socket, codec);
        var queue = Channel.CreateUnbounded<AgentMessage.Print>(new UnboundedChannelOptions { SingleReader = true });
        var waiting = new Waiting();
        using var checkNow = new SemaphoreSlim(0);
        var known = await ListAsync(connection.Token);
        await sender.SendAsync(new AgentMessage.Hello(AgentMessage.ProtocolVersion, version, SystemName, Environment.MachineName, known), connection.Token);
        log(Lang.T($"Connected {peer}, printers: {known.Count}.", $"Připojeno: {peer}, tiskáren {known.Count}."));

        async Task<bool> EndedAsync()
        {
            if (mayPrint?.Invoke() != false)
            {
                return false;
            }

            log(Lang.T($"Connection {peer} ends, it may not print any more.", $"Spojení ({peer}) končí, tisknout už nesmí."));
            await connection.CancelAsync();
            return true;
        }

        var printing = PrintQueueAsync(sender, queue.Reader, waiting, checkNow, EndedAsync, connection.Token);
        var watching = WatchPrintersAsync(sender, known, checkNow, EndedAsync, connection.Token);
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
                        goodbye = bye.Reason is { } why ? Untrusted.Line(why, 300) : Lang.T("The server removed this computer.", "Server tento počítač odpojil.");
                        break;
                    case AgentMessage.Print job when waiting.TryAdd(job):
                        await queue.Writer.WriteAsync(job, connection.Token);
                        break;
                    case AgentMessage.Print job:
                        await sender.SendAsync(new AgentMessage.Printed(job.Id, false, Lang.T("Too many jobs are waiting. Nothing was printed.",
                            "Na tisk čeká příliš mnoho úloh. Nic se nevytisklo."), true), reading.Token);
                        break;
                    default:
                        break; // ping and unknown messages only prolong the silence limit
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidDataException or IOException)
        {
            if (!connection.IsCancellationRequested)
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

    private async Task PrintQueueAsync(Sender sender, ChannelReader<AgentMessage.Print> queue, Waiting waiting, SemaphoreSlim checkNow,
        Func<Task<bool>> endedAsync, CancellationToken cancel)
    {
        await foreach (var job in queue.ReadAllAsync(cancel))
        {
            if (await endedAsync())
            {
                return;
            }

            var (error, notReady) = await PrintAsync(job, cancel);
            waiting.Remove(job);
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
            if (job.Printer.Length > MaxPrinterName)
            {
                throw PrintTexts.Missing(Untrusted.Line(job.Printer, MaxTitle));
            }

            var title = Untrusted.Line(job.Title ?? "", MaxTitle).Trim();
            await printers.PrintAsync(job.Printer, job.Format, Untrusted.File(job.Format, job.Data), title.Length > 0 ? title : AgentApp.Name, cancel);
            return (null, false);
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

    private async Task WatchPrintersAsync(Sender sender, IReadOnlyList<PrinterInfo> known, SemaphoreSlim checkNow, Func<Task<bool>> endedAsync,
        CancellationToken cancel)
    {
        while (true)
        {
            await checkNow.WaitAsync(interval, cancel);
            if (await endedAsync())
            {
                return;
            }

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

    private sealed class Waiting
    {
        private int count;
        private long size;

        public bool TryAdd(AgentMessage.Print job)
        {
            lock (this)
            {
                if (count >= MaxWaiting || (count > 0 && size + job.Data.Length > MaxWaitingSize))
                {
                    return false;
                }

                (count, size) = (count + 1, size + job.Data.Length);
                return true;
            }
        }

        public void Remove(AgentMessage.Print job)
        {
            lock (this)
            {
                (count, size) = (count - 1, size - job.Data.Length);
            }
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
