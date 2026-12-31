namespace PrintCourier.Windows;

/// <summary>Meaning of the numbers from the Windows spooler (winspool.h), without calling Windows, so it is tested anywhere.</summary>
internal static class Spooler
{
    private const uint WorkOffline = 0x400; // PRINTER_ATTRIBUTE_WORK_OFFLINE
    private const uint PrinterPaused = 0x1; // PRINTER_STATUS_PAUSED

    // JOB_STATUS_*
    private const uint Paused = 0x1, Error = 0x2, Deleting = 0x4, Printing = 0x10, Offline = 0x20, PaperOut = 0x40,
        Printed = 0x80, Deleted = 0x100, Blocked = 0x200, UserIntervention = 0x400, Complete = 0x1000;

    /// <summary>
    /// An offline or paused queue blocks. Other reports are only warnings: network and label printers often report offline
    /// (SNMP) or paper wrongly, and the job shows whether it matters.
    /// </summary>
    public static PrinterStatus Status(uint status, uint attributes)
    {
        if ((attributes & WorkOffline) != 0)
        {
            return new PrinterStatus(StatusCodes.Offline, Lang.T(
                "Windows has the printer offline (turned off, disconnected, or \"Use Printer Offline\" is on).",
                "Windows má tiskárnu offline (vypnutá nebo odpojená, případně zapnuté „Používat tiskárnu offline“)."));
        }

        if ((status & PrinterPaused) != 0)
        {
            return new PrinterStatus(StatusCodes.Paused, Lang.T("Printing is paused in Windows (queue of the printer).",
                "Tisk je ve Windows pozastavený (fronta tiskárny)."));
        }

        var reports = Texts(status,
            (0x2, Lang.T("printer error", "chyba tiskárny")),
            (0x8, Lang.T("paper jam", "uvízlý papír")),
            (0x10, Lang.T("out of paper", "došel papír")),
            (0x40, Lang.T("paper problem", "problém s papírem")),
            (0x80, "offline"),
            (0x800, Lang.T("full output tray", "plná výstupní přihrádka")),
            (0x1000, Lang.T("not available", "nedostupná")),
            (0x40000, Lang.T("out of toner", "došel toner")),
            (0x100000, Lang.T("needs attention", "čeká na obsluhu")),
            (0x200000, Lang.T("out of memory", "málo paměti")),
            (0x400000, Lang.T("open cover", "otevřený kryt")));
        return reports is null ? PrinterStatus.Ok : new PrinterStatus(StatusCodes.Warning, Lang.T($"Windows reports: {reports}.", $"Windows hlásí: {reports}."));
    }

    /// <param name="status">JOB_INFO_1.Status; null = the job is not in the queue any more.</param>
    /// <param name="canceling">
    /// The agent itself is canceling the job: "deleting" then still means that the job is there. The port may keep trying to
    /// send it for a few seconds and the label could still come out.
    /// </param>
    public static JobSnapshot Job(uint? status, bool canceling = false)
    {
        if (status is not { } s || (s & (Printed | Complete)) != 0)
        {
            return new JobSnapshot(JobPhase.Done);
        }

        if ((s & Deleted) != 0 || ((s & Deleting) != 0 && !canceling))
        {
            return new JobSnapshot(JobPhase.Canceled);
        }

        var problem = Texts(s,
            (Offline, Lang.T("the printer is offline", "tiskárna je offline")),
            (PaperOut, Lang.T("out of paper", "došel papír")),
            (UserIntervention, Lang.T("the printer needs attention", "tiskárna čeká na obsluhu")),
            (Paused, Lang.T("the job is paused", "úloha je pozastavená")),
            (Blocked, Lang.T("the queue is blocked", "fronta je zablokovaná")));
        problem ??= (s & Error) != 0 ? Lang.T("printing error", "chyba tisku") : null;
        return new JobSnapshot((s & Printing) != 0 ? JobPhase.Printing : JobPhase.Waiting, problem);
    }

    private static string? Texts(uint value, params (uint Flag, string Text)[] flags)
    {
        var texts = flags.Where(f => (value & f.Flag) != 0).Select(f => f.Text).ToList();
        return texts.Count == 0 ? null : string.Join(", ", texts);
    }
}
