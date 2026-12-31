using System.Net.Sockets;
using System.Text;

namespace PrintCourier;

/// <summary>
/// Zebra printer on the network (raw port, usually 9100): asks for its status with ~HS and sends ZPL directly. An emulator or
/// another printer may not answer ~HS at all; then the status is unknown (null) and nothing is blocked.
/// </summary>
public static class Zebra
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    /// <summary>Does the printer accept a connection? Nothing is sent.</summary>
    public static async Task<bool> AnswersAsync(string host, int port, CancellationToken cancel)
    {
        using var connection = await ConnectAsync(host, port, cancel);
        return connection is not null;
    }

    /// <summary>Status of the printer, a warning when nothing answers at the address, null when it does not understand ~HS.</summary>
    public static async Task<PrinterStatus?> StatusAsync(string host, int port, CancellationToken cancel)
    {
        using var connection = await ConnectAsync(host, port, cancel);
        if (connection is null)
        {
            return new PrinterStatus(StatusCodes.Warning, PrintTexts.NotAnswering(host, port));
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Limit);
        try
        {
            var stream = connection.GetStream();
            await stream.WriteAsync("~HS"u8.ToArray(), limit.Token);
            var answer = new StringBuilder();
            var chunk = new byte[256];
            // Three strings, each ends with ETX; the printer does not close the connection itself.
            while (answer.Length <= 4096 && answer.ToString().Count(c => c == '\x03') < 3)
            {
                var read = await stream.ReadAsync(chunk, limit.Token);
                if (read == 0)
                {
                    break;
                }

                answer.Append(Encoding.ASCII.GetString(chunk, 0, read));
            }

            return Parse(answer.ToString());
        }
        catch (Exception ex) when (ex is IOException or SocketException || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>
    /// Sends data straight to the printer, without the print queue. Returns once the printer has accepted all of it; a printer
    /// that does not accept the connection is not ready and nothing was printed.
    /// </summary>
    public static async Task SendAsync(string printer, string host, int port, byte[] data, CancellationToken cancel)
    {
        using var connection = await ConnectAsync(host, port, cancel) ?? throw PrintTexts.NotReady(printer, PrintTexts.NotAnswering(host, port));
        // A printer that is out of labels stops reading once its buffer is full, so the write needs a limit.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(JobWatcher.TakeoverLimit);
        try
        {
            var stream = connection.GetStream();
            await stream.WriteAsync(data, limit.Token);
            connection.Client.Shutdown(SocketShutdown.Send);
            await DrainAsync(stream, cancel);
        }
        catch (Exception ex) when (ex is IOException or SocketException || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new IOException(Lang.T(
                $"The connection to printer \"{printer}\" ({host}:{port}) broke while printing - check whether the label came out before printing again.",
                $"Spojení s tiskárnou „{printer}“ ({host}:{port}) se při tisku přerušilo – než budete tisknout znovu, zkontrolujte, jestli štítek vyjel."), ex);
        }
    }

    /// <summary>Waits for the printer to close its side, so that the end of the data is not lost; some printers never do.</summary>
    private static async Task DrainAsync(NetworkStream stream, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Limit);
        var chunk = new byte[256];
        try
        {
            while (await stream.ReadAsync(chunk, limit.Token) > 0)
            {
                // the printer may report something back; it is not needed
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // it keeps the connection open, the data is delivered
        }
    }

    private static async Task<TcpClient?> ConnectAsync(string host, int port, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Limit);
        var connection = new TcpClient();
        try
        {
            await connection.ConnectAsync(host, port, limit.Token);
            return connection;
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            connection.Dispose();
            return null;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Answer to ~HS: strings &lt;STX&gt;…&lt;ETX&gt;. String 1 is aaa,b,c,… (b = out of labels, c = paused), string 2 is
    /// mmm,n,o,p,… (o = head open, p = out of ribbon). An incomplete answer is null.
    /// </summary>
    internal static PrinterStatus? Parse(string answer)
    {
        var strings = answer.Split('\x02', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split('\x03')[0].Trim())
            .Where(s => s.Length > 0)
            .Select(s => s.Split(','))
            .ToList();
        if (strings.Count < 2 || strings[0].Length < 3 || strings[1].Length < 4)
        {
            return null;
        }

        static bool Flag(string value) => value.Trim() == "1";
        if (Flag(strings[1][2]))
        {
            return new PrinterStatus(StatusCodes.Head, Lang.T("The print head is open.", "Zebra hlásí otevřenou hlavu tiskárny."));
        }

        if (Flag(strings[0][1]))
        {
            return new PrinterStatus(StatusCodes.Paper, Lang.T("The printer is out of labels.", "Zebra hlásí, že došly štítky."));
        }

        if (Flag(strings[1][3]))
        {
            return new PrinterStatus(StatusCodes.Ribbon, Lang.T("The printer is out of ribbon.", "Zebra hlásí, že došla barvicí páska."));
        }

        return Flag(strings[0][2])
            ? new PrinterStatus(StatusCodes.Paused, Lang.T("The printer is paused (Pause button).", "Zebra je pozastavená (tlačítko Pause)."))
            : PrinterStatus.Ok;
    }

    /// <summary>A blocking report wins, then what the Zebra says (it knows best), then the system.</summary>
    public static PrinterStatus Combine(PrinterStatus system, PrinterStatus? zebra) => zebra switch
    {
        { Blocks: true } => zebra,
        _ when system.Blocks => system,
        { Code: StatusCodes.Warning } => zebra,
        { IsReady: true } => zebra, // the system often reports a network printer as offline by mistake
        _ => system,
    };
}

/// <summary>Remembers which printers got ZPL and which do not answer ~HS, and asks the network ones for their status.</summary>
public sealed class ZebraStatusCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> gotZpl = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> silent = new(StringComparer.OrdinalIgnoreCase);

    public void GotZpl(string printer) => gotZpl[printer] = true;

    public bool IsLabelPrinter(PrinterInfo printer) => printer.LooksLikeZpl || gotZpl.ContainsKey(printer.Name);

    /// <param name="address">Raw network port of the printer; null = USB and others, which cannot be asked.</param>
    /// <param name="queued">Jobs in the queue: a question would get in their way.</param>
    /// <param name="beforePrint">Do not wait for a printer that is known not to answer.</param>
    public async Task<PrinterStatus?> AskAsync(PrinterInfo printer, (string Host, int Port)? address, int queued, bool beforePrint,
        CancellationToken cancel)
    {
        if (address is not { } a || queued > 0 || !IsLabelPrinter(printer) || (beforePrint && silent.ContainsKey(printer.Name)))
        {
            return null;
        }

        var status = await Zebra.StatusAsync(a.Host, a.Port, cancel);
        if (status is null)
        {
            silent[printer.Name] = true;
        }
        else
        {
            silent.TryRemove(printer.Name, out _);
        }

        return status;
    }
}
