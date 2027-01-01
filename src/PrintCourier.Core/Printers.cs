namespace PrintCourier;

/// <summary>Printers of the computer; every operating system has its own implementation.</summary>
public interface IComputerPrinters
{
    /// <summary>Printers with their status, including questions that take a while (network Zebra).</summary>
    Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel);

    /// <summary>
    /// Prints a file and waits until the printer takes it over. An error is an exception with a text for the user;
    /// <see cref="PrinterNotReadyException"/> means that nothing was printed for sure.
    /// </summary>
    Task PrintAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel);
}

/// <summary>
/// The printer is not ready (offline, out of labels, did not take the job) and nothing was printed: the job was either never
/// sent or was removed from the queue. It is safe to print it again.
/// </summary>
public sealed class PrinterNotReadyException(string message) : IOException(message);

/// <summary>A line for the log. Never the content of labels or the key.</summary>
public delegate void LogWriter(string text);

/// <summary>Jobs from the server and from web pages go to the printers one at a time.</summary>
public sealed class SequentialPrinters(IComputerPrinters printers) : IComputerPrinters
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel) => printers.ListAsync(cancel);

    public async Task PrintAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try
        {
            await printers.PrintAsync(printer, format, data, title, cancel);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Waits for the job that is being printed and holds the others back while another version takes over from this one.
    /// When that fails, printing goes on.
    /// </summary>
    /// <param name="takeOver">Ends with an exception: cancellation = this agent is quitting, anything else = it goes on.</param>
    public async Task HandOverAsync(Func<Task> takeOver)
    {
        var held = await gate.WaitAsync(TimeSpan.FromMinutes(1));
        try
        {
            await takeOver();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (held)
            {
                gate.Release();
            }

            throw;
        }
    }
}

/// <summary>Texts of printing errors shared by all systems.</summary>
public static class PrintTexts
{
    public static IOException Missing(string printer) => new(Lang.T(
        $"There is no printer \"{printer}\" on computer {Environment.MachineName} (disconnected or uninstalled).",
        $"Tiskárna „{printer}“ na počítači {Environment.MachineName} není (odpojená nebo odinstalovaná)."));

    public static PrinterNotReadyException NotReady(string printer, string? reason) => new(Lang.T(
        $"Printer \"{printer}\" is not ready: {reason} Nothing was printed.",
        $"Tiskárna „{printer}“ není připravená: {reason} Nic se nevytisklo."));

    public static PrinterNotReadyException Removed(string printer, string reason) => new(Lang.T(
        $"Printer \"{printer}\" did not take the job ({reason}). The job was removed from the queue, nothing was printed.",
        $"Tiskárna „{printer}“ úlohu nepřevzala ({reason}). Úloha je z fronty odebraná, nic se nevytisklo."));

    public static IOException Stuck(string printer, string reason) => new(Lang.T(
        $"Printer \"{printer}\" did not take the job ({reason}). The job stays in the queue and may print later - do not print it again.",
        $"Tiskárna „{printer}“ úlohu nepřevzala ({reason}). Úloha zůstala ve frontě a může se vytisknout později – netiskněte ji znovu."));

    public static IOException Canceled(string printer) => new(Lang.T(
        $"Somebody canceled the job in the queue of printer \"{printer}\" - it was not printed.",
        $"Úlohu ve frontě tiskárny „{printer}“ někdo zrušil – nevytiskla se."));

    public static string NotAnswering(string address, int port) => Lang.T(
        $"The printer at {address}:{port} does not answer (turned off or not on the network).",
        $"Tiskárna na adrese {address}:{port} neodpovídá (vypnutá nebo mimo síť).");
}
