using System.Reflection;

namespace PrintCourier.WindowsApp;

/// <summary>
/// A downloaded file installs itself and starts the installed copy, which runs once for a user as an icon next to the clock.
/// Arguments: --uninstall (from Settings > Apps), --installed (first start of the installed copy), --update (a downloaded update
/// takes over from the running version), --updated (start after an update), --portable (run without installation, for
/// development), --pair SERVER CODE (pairs the computer first, for mass deployment; exit code 2 = it failed, the reason is in
/// the log).
/// </summary>
internal static class Program
{
    public const string InstanceLock = @"Local\PrintCourier";

    public static readonly string Version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Contains("--uninstall"))
        {
            Installation.Uninstall();
            return 0;
        }

        var pair = Array.IndexOf(args, "--pair");
        if (pair >= 0 && !Pair(args.ElementAtOrDefault(pair + 1), args.ElementAtOrDefault(pair + 2)))
        {
            return 2;
        }

        if (!Installation.IsInstalled && !args.Contains("--portable"))
        {
            return (args.Contains(Installation.UpdateArgument) ? Installation.Update() : Installation.Install()) ? 0 : 1;
        }

        using var single = new Mutex(false, InstanceLock);
        bool first;
        try
        {
            // The previous version needs a moment to finish after an update.
            first = single.WaitOne(args.Contains("--updated") || args.Contains("--installed") ? TimeSpan.FromSeconds(30) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            first = true;
        }

        if (!first)
        {
            MessageBox.Show(Lang.T("PrintCourier is already running - its icon is next to the clock (it may be hidden under the arrow).",
                "PrintCourier už běží – ikona je vedle hodin (případně ve skrytých ikonách pod šipkou)."),
                AgentApp.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        try
        {
            if (Installation.IsInstalled)
            {
                Installation.CleanUp();
            }

            using var app = new TrayApp(welcome: args.Contains("--installed"));
            Application.Run(app);
            return 0;
        }
        finally
        {
            single.ReleaseMutex();
        }
    }

    private static bool Pair(string? server, string? code)
    {
        try
        {
            var store = new PairingStore(AgentApp.SettingsFile(Installation.Data), new DpapiProtector());
            var log = new DailyLog(Installation.Log);
            AgentApp.PairAndSaveAsync(store, server ?? "", code ?? "", log.Write, CancellationToken.None).GetAwaiter().GetResult();
            Installation.StopRunning(Installation.QuitEvent, InstanceLock); // a running agent has the old pairing
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // already in the log
        }
    }
}
