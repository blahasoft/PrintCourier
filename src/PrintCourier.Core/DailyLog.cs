namespace PrintCourier;

/// <summary>
/// Log files agent-YYYYMMDD.log, kept for 14 days. Only the course of events, never labels or keys. Web pages and servers can cause
/// events and their names are in them, so a line and a day have a limit and only the user can read the folder.
/// </summary>
public sealed class DailyLog
{
    public const int MaxLine = 1000;

    public const long MaxDay = 10 * 1024 * 1024;

    private readonly Lock gate = new();
    private readonly bool console;

    /// <param name="console">Write to the console as well (service without a window).</param>
    public DailyLog(string folder, bool console = false)
    {
        (Folder, this.console) = (folder, console);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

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
        var line = $"{DateTime.Now:HH:mm:ss} {Untrusted.Line(text, MaxLine)}";
        lock (gate)
        {
            try
            {
                var file = new FileInfo(Path.Combine(Folder, $"agent-{DateTime.Now:yyyyMMdd}.log"));
                var size = file.Exists ? file.Length : 0;
                if (size >= MaxDay)
                {
                    return;
                }

                if (size + System.Text.Encoding.UTF8.GetByteCount(line + Environment.NewLine) >= MaxDay)
                {
                    line = Lang.T("Too many events, nothing more is logged today.", "Příliš mnoho událostí, dnes se už nic nezapisuje.").PadRight((int)(MaxDay - size));
                }

                if (console)
                {
                    Console.WriteLine(line.TrimEnd());
                }

                File.AppendAllText(file.FullName, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the log must not stop printing
            }
        }
    }
}
