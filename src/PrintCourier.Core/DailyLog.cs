namespace PrintCourier;

/// <summary>Log files agent-YYYYMMDD.log, kept for 14 days. Only the course of events, never labels or keys.</summary>
public sealed class DailyLog
{
    private readonly Lock gate = new();
    private readonly bool console;

    /// <param name="console">Write to the console as well (service without a window).</param>
    public DailyLog(string folder, bool console = false)
    {
        (Folder, this.console) = (folder, console);
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var old in Directory.GetFiles(folder, "agent-*.log").Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)))
            {
                File.Delete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // next time
        }
    }

    public string Folder { get; }

    public void Write(string text)
    {
        // Names of printers and sites come from outside: one event stays on one line.
        var line = $"{DateTime.Now:HH:mm:ss} {text.ReplaceLineEndings(" ")}";
        lock (gate)
        {
            if (console)
            {
                Console.WriteLine(line);
            }

            try
            {
                File.AppendAllText(Path.Combine(Folder, $"agent-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the log must not stop printing
            }
        }
    }
}
