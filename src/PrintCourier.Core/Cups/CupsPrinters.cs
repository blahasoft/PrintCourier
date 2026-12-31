namespace PrintCourier.Cups;

/// <summary>
/// Printers on Linux (and later macOS) through CUPS. PDF goes to the queue and its driver renders it. ZPL for a printer on the
/// network (queue with a socket:// address) goes straight to the printer: CUPS is dropping queues for raw data, and the printer
/// can tell its status. ZPL for other printers (USB) goes to the queue as raw data.
/// </summary>
public sealed class CupsPrinters : IComputerPrinters
{
    private static readonly string[] Attributes =
    [
        "printer-name", "printer-make-and-model", "device-uri", "printer-state", "printer-state-reasons", "printer-is-accepting-jobs",
        "queued-job-count",
    ];

    private readonly CupsConnection cups;
    private readonly ZebraStatusCache zebras = new();

    /// <param name="server">Socket or host:port of CUPS; null = as the system has it.</param>
    public CupsPrinters(string? server = null) => cups = new CupsConnection(server);

    private sealed record Queue(PrinterInfo Printer, int Jobs, (string Host, int Port)? Address);

    public async Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel)
    {
        var queues = await LoadAsync(cancel);
        var answers = await Task.WhenAll(queues.Select(q => zebras.AskAsync(q.Printer, q.Address, q.Jobs, false, cancel)));
        return [.. queues.Zip(answers, (q, zebra) => q.Printer with { Status = Zebra.Combine(q.Printer.Status!, zebra) })];
    }

    public async Task PrintAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel)
    {
        var queue = (await LoadAsync(cancel)).FirstOrDefault(q => q.Printer.Name == printer) ?? throw PrintTexts.Missing(printer);
        if (format == PrintFormat.Zpl)
        {
            zebras.GotZpl(printer);
        }

        var status = Zebra.Combine(queue.Printer.Status!, await zebras.AskAsync(queue.Printer, queue.Address, queue.Jobs, true, cancel));
        if (status.Blocks)
        {
            throw PrintTexts.NotReady(printer, status.Text);
        }

        if (format == PrintFormat.Zpl && queue.Address is { } address)
        {
            await Zebra.SendAsync(printer, address.Host, address.Port, data, cancel);
            return;
        }

        var job = await SubmitAsync(printer, format, data, title, cancel);
        await JobWatcher.WatchAsync(printer, status, zebras.IsLabelPrinter(queue.Printer) ? queue.Address : null,
            c => JobAsync(printer, job, c), c => CancelAsync(printer, job, c), cancel);
    }

    private async Task<List<Queue>> LoadAsync(CancellationToken cancel)
    {
        var list = await cups.SendAsync("/", new IppRequest(IppOperation.CupsGetPrinters)
            .Add(IppTag.Name, "requesting-user-name", Environment.UserName)
            .Add(IppTag.Keyword, "requested-attributes", Attributes).Finish(), cancel);
        if (list.Status == IppResponse.NotFound)
        {
            return []; // no printer is installed
        }

        Check(list);
        var chosen = UserDefault() ?? (await cups.SendAsync("/", new IppRequest(IppOperation.CupsGetDefault)
            .Add(IppTag.Keyword, "requested-attributes", "printer-name").Finish(), cancel)).Groups.FirstOrDefault(g => g.Tag == IppGroup.Printer)?.Text("printer-name");
        return [.. list.Groups.Where(g => g.Tag == IppGroup.Printer && g.Text("printer-name") is not null)
            .Select(g =>
            {
                var name = g.Text("printer-name")!;
                var device = g.Text("device-uri");
                return new Queue(new PrinterInfo(name, g.Text("printer-make-and-model"), Shown(device), name == chosen, StatusOf(g)),
                    g.Number("queued-job-count") ?? 0, NetworkAddress(device));
            })
            .OrderBy(q => q.Printer.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Default printer the user chose for themselves (lpoptions -d), which has priority over the one of the system.</summary>
    private static string? UserDefault()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cups", "lpoptions");
            return File.Exists(file)
                ? File.ReadLines(file).FirstOrDefault(l => l.StartsWith("Default ", StringComparison.Ordinal))?.Split(' ')[1].Split('/')[0]
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Address of a printer with a raw network port: socket://host[:port][/?options].</summary>
    internal static (string Host, int Port)? NetworkAddress(string? device) =>
        Uri.TryCreate(device, UriKind.Absolute, out var uri) && uri.Scheme == "socket" && uri.Host.Length > 0
            ? (uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 9100)
            : null;

    /// <summary>Device address without a user name, password and options.</summary>
    internal static string? Shown(string? device) => Uri.TryCreate(device, UriKind.Absolute, out var uri) && uri.Host.Length > 0
        ? $"{uri.Scheme}://{uri.Host}{(uri.Port > 0 ? $":{uri.Port}" : "")}{Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/')}"
        : device?.Split('?')[0].Split('@')[^1];

    /// <summary>A stopped or closed queue blocks; problems the printer reports are warnings, the job will show whether they matter.</summary>
    internal static PrinterStatus StatusOf(IppGroup printer)
    {
        const int stopped = 5;
        if (printer.Number("printer-state") == stopped || printer.Flag("printer-is-accepting-jobs") == false)
        {
            return new PrinterStatus(StatusCodes.Paused, Lang.T("The print queue is stopped in the system.", "Tisková fronta je v systému zastavená."));
        }

        var problems = Problems(printer);
        return problems is null ? PrinterStatus.Ok
            : new PrinterStatus(StatusCodes.Warning, Lang.T($"The printer reports: {problems}.", $"Tiskárna hlásí: {problems}."));
    }

    /// <summary>Problems from printer-state-reasons (RFC 8011) that stop printing, as a text; null = none.</summary>
    internal static string? Problems(IppGroup printer)
    {
        var texts = printer.Texts("printer-state-reasons").Select(r => r.Split('-') switch
        {
            [.. var words, "error" or "warning" or "report"] when r != "offline-report" => string.Join('-', words),
            _ => r,
        }).Select(r => r switch
        {
            "offline" or "offline-report" or "shutdown" => Lang.T("offline", "offline"),
            "media-empty" or "media-needed" => Lang.T("out of paper", "došel papír"),
            "media-jam" => Lang.T("paper jam", "uvízlý papír"),
            "door-open" or "cover-open" or "interlock-open" => Lang.T("open cover", "otevřený kryt"),
            "marker-supply-empty" or "toner-empty" => Lang.T("out of toner or ribbon", "došel toner nebo páska"),
            "output-area-full" => Lang.T("full output tray", "plná výstupní přihrádka"),
            "paused" or "stopped" => Lang.T("paused", "pozastavená"),
            "timed-out" => Lang.T("not responding", "neodpovídá"),
            _ => null,
        }).OfType<string>().Distinct().ToList();
        return texts.Count == 0 ? null : string.Join(", ", texts);
    }

    private async Task<int> SubmitAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel)
    {
        var request = Request(IppOperation.PrintJob, printer)
            .Add(IppTag.Name, "job-name", Untrusted.Line(title, 80))
            .Add(IppTag.MimeType, "document-format", format == PrintFormat.Zpl ? "application/vnd.cups-raw" : "application/pdf");
        if (format == PrintFormat.Pdf)
        {
            // The label fills the paper set for the printer, whatever size the PDF has.
            request.Job().Add(IppTag.Keyword, "print-scaling", "fit").Add("fit-to-page", true);
        }

        var answer = await cups.SendAsync(QueuePath(printer), request.Finish(data), cancel);
        Check(answer);
        return answer.Groups.FirstOrDefault(g => g.Tag == IppGroup.Job)?.Number("job-id") ?? throw new IOException("CUPS did not return the job number.");
    }

    private async Task<JobSnapshot> JobAsync(string printer, int job, CancellationToken cancel)
    {
        var answer = await cups.SendAsync(QueuePath(printer), Request(IppOperation.GetJobAttributes, printer).Add("job-id", job)
            .Add(IppTag.Keyword, "requested-attributes", "job-state", "job-printer-state-message").Finish(), cancel);
        if (answer.Status == IppResponse.NotFound)
        {
            return new JobSnapshot(JobPhase.Done); // CUPS does not have to keep finished jobs
        }

        Check(answer);
        var attributes = answer.Groups.First(g => g.Tag == IppGroup.Job);
        switch (attributes.Number("job-state"))
        {
            case 7:
                return new JobSnapshot(JobPhase.Canceled);
            case 8:
                var why = attributes.Text("job-printer-state-message") is { Length: > 0 } message ? $": {message}" : ".";
                throw new IOException(Lang.T($"Printer \"{printer}\" could not print the file{why}", $"Tiskárna „{printer}“ soubor nevytiskla{why}"));
            case 9:
                return new JobSnapshot(JobPhase.Done);
        }

        var state = await cups.SendAsync(QueuePath(printer), Request(IppOperation.GetPrinterAttributes, printer)
            .Add(IppTag.Keyword, "requested-attributes", "printer-state", "printer-state-reasons", "printer-is-accepting-jobs").Finish(), cancel);
        Check(state);
        var queue = state.Groups.First(g => g.Tag == IppGroup.Printer);
        return Snapshot(attributes.Number("job-state") ?? 0, attributes.Text("job-printer-state-message"), queue);
    }

    /// <summary>
    /// What the CUPS backends say (in the language of the request, English) while they keep trying to reach a printer. CUPS shows
    /// such a job as "processing" and the printer without any problem.
    /// </summary>
    private static readonly string[] Unreachable =
    [
        "The printer may not exist or is unavailable at this time.", "The printer is unreachable at this time.", "The printer is not responding.",
        "The printer did not respond.", "The printer is in use.", "Waiting for printer to become available.", "Unable to locate printer",
    ];

    internal static JobSnapshot Snapshot(int jobState, string? message, IppGroup printer)
    {
        var status = StatusOf(printer);
        var unreachable = message is not null && Unreachable.Any(u => message.StartsWith(u, StringComparison.Ordinal));
        var problem = jobState is 4 or 6 ? Lang.T("the job is held", "úloha je pozastavená")
            : unreachable ? Lang.T("the printer is not responding", "tiskárna neodpovídá")
            : status.IsReady ? null
            : Problems(printer) ?? Lang.T("the queue is stopped", "fronta je zastavená");
        var connecting = unreachable || printer.Texts("printer-state-reasons").Any(r => r.StartsWith("connecting-to-device", StringComparison.Ordinal));
        return new JobSnapshot(jobState == 5 && !connecting ? JobPhase.Printing : JobPhase.Waiting, problem);
    }

    private async Task<bool> CancelAsync(string printer, int job, CancellationToken cancel) =>
        (await cups.SendAsync(QueuePath(printer), Request(IppOperation.CancelJob, printer).Add("job-id", job).Finish(), cancel)).Ok;

    private static string QueuePath(string printer) => $"/printers/{Uri.EscapeDataString(printer)}";

    private static IppRequest Request(IppOperation operation, string printer) => new IppRequest(operation)
        .Add(IppTag.Uri, "printer-uri", $"ipp://localhost{QueuePath(printer)}")
        .Add(IppTag.Name, "requesting-user-name", Environment.UserName);

    private static void Check(IppResponse answer)
    {
        if (!answer.Ok)
        {
            throw new IOException($"CUPS: {answer.Message ?? $"error 0x{answer.Status:x4}"}");
        }
    }
}
