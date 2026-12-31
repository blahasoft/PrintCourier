using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using PrintCourier.Cups;

namespace PrintCourier.Desktop;

/// <summary>Without a command the agent starts with its icon and windows; commands work in a terminal and over ssh.</summary>
internal static class Program
{
    public static readonly string Version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return args switch
            {
                [] or ["--background"] => RunWindows(args),
                ["service"] => ServiceAsync().GetAwaiter().GetResult(),
                ["pair", var server, var code] => PairAsync(server, code).GetAwaiter().GetResult(),
                ["unpair"] => Unpair(),
                ["printers"] => ListAsync().GetAwaiter().GetResult(),
                ["print", var printer, var file] => PrintAsync(printer, file).GetAwaiter().GetResult(),
                ["sites"] => ListSites(),
                ["allow", var site] => Decide(site, true),
                ["deny", var site] => Decide(site, false),
                ["forget"] => Forget(),
                ["--version"] => Say(Version),
                ["--help" or "-h" or "help"] => Say(Help),
                _ => Fail(Help),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Fail(ex.Message);
        }
    }

    private static string Help => Lang.T(
        """
        PrintCourier prints labels and PDF files from web pages and servers without a dialog.

          printcourier                     start the agent (icon and window); a running agent shows its window
          printcourier --background        start the agent without the window
          printcourier service             run without a screen (e.g. as a systemd service)
          printcourier pair SERVER CODE    pair this computer with a server
          printcourier unpair              forget the server
          printcourier printers            list printers and their status
          printcourier print PRINTER FILE  print a file (.pdf, everything else as ZPL)
          printcourier sites               list allowed and denied web sites
          printcourier allow SITE          let a web site print (https://shop.example)
          printcourier deny SITE           do not let a web site print
          printcourier forget              forget all web sites

        A running agent or service has to be restarted after pair and unpair.
        """,
        """
        PrintCourier tiskne štítky a soubory PDF z webových stránek a serverů bez dialogu.

          printcourier                      spustí agenta (ikona a okno); běžící agent ukáže své okno
          printcourier --background         spustí agenta bez okna
          printcourier service              běh bez obrazovky (např. jako služba systemd)
          printcourier pair SERVER KÓD      spáruje počítač se serverem
          printcourier unpair               zapomene server
          printcourier printers             vypíše tiskárny a jejich stav
          printcourier print TISKÁRNA SOUBOR  vytiskne soubor (.pdf, ostatní jako ZPL)
          printcourier sites                vypíše povolené a zakázané weby
          printcourier allow WEB            povolí webu tisk (https://shop.example)
          printcourier deny WEB             zakáže webu tisk
          printcourier forget               zapomene všechny weby

        Po pair a unpair je potřeba běžícího agenta nebo službu spustit znovu.
        """);

    private static int RunWindows(string[] args)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            && !OperatingSystem.IsMacOS())
        {
            return Fail(Lang.T("There is no screen. Use \"printcourier service\", see \"printcourier --help\".",
                "Není tu obrazovka. Použijte „printcourier service“, viz „printcourier --help“."));
        }

        using var instance = SingleInstance.TryStart(show: args.Length == 0);
        if (instance is null)
        {
            return 0; // the running agent shows its window
        }

        DesktopApp.Instance = instance;
        DesktopApp.ShowAtStart = args.Length == 0;
        return AppBuilder.Configure<DesktopApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    private static async Task<int> ServiceAsync()
    {
        using var instance = SingleInstance.TryStart(show: false);
        if (instance is null)
        {
            return Fail(Lang.T("The agent is already running.", "Agent už běží."));
        }

        var log = new DailyLog(Folders.Log, console: true);
        using var agent = new AgentApp(Folders.Data, new FilePermissions(), new CupsPrinters(), Version, log, (site, _) =>
        {
            log.Write(Lang.T($"To let the site print, run: printcourier allow {site}", $"Tisk webu povolíte příkazem: printcourier allow {site}"));
            return Task.FromResult<bool?>(null);
        });
        agent.Notice += (title, text, _) => log.Write($"{title}: {text}");
        var stop = new TaskCompletionSource();
        using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Stop);
        using var interrupt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, Stop);
        agent.Start();
        await stop.Task;
        return 0;

        void Stop(System.Runtime.InteropServices.PosixSignalContext signal)
        {
            signal.Cancel = true;
            stop.TrySetResult();
        }
    }

    private static async Task<int> PairAsync(string server, string code)
    {
        var pairing = await AgentApp.PairAndSaveAsync(Store, server, code, _ => { }, CancellationToken.None);
        return Say(Lang.T($"Paired with {pairing.Name ?? pairing.Server.Host}. Restart the agent if it is running.",
            $"Spárováno: {pairing.Name ?? pairing.Server.Host}. Pokud agent běží, spusťte ho znovu."));
    }

    private static int Unpair()
    {
        Store.Delete();
        return Say(Lang.T("The server is forgotten.", "Server je zapomenutý."));
    }

    private static async Task<int> ListAsync()
    {
        foreach (var printer in await new CupsPrinters().ListAsync(CancellationToken.None))
        {
            var status = printer.Status is { IsReady: false } s ? s.Text ?? s.Code : Lang.T("ready", "připravená");
            Console.WriteLine($"{(printer.Default ? "*" : " ")} {printer.Name}\t{printer.Driver}\t{printer.Port}\t{status}");
        }

        return 0;
    }

    private static async Task<int> PrintAsync(string printer, string file)
    {
        var format = Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? PrintFormat.Pdf : PrintFormat.Zpl;
        await new CupsPrinters().PrintAsync(printer, format, await File.ReadAllBytesAsync(file), Path.GetFileName(file), CancellationToken.None);
        return Say(Lang.T("Printed.", "Vytištěno."));
    }

    private static int ListSites()
    {
        foreach (var (site, allowed) in Sites.Decisions)
        {
            Console.WriteLine($"{(allowed ? Lang.T("allowed", "povolený") : Lang.T("denied", "zakázaný"))}\t{site}");
        }

        return 0;
    }

    private static int Decide(string site, bool allowed)
    {
        var origin = ApprovedSites.Normalize(site) ?? throw new InvalidOperationException(Lang.T("Write the address with https://", "Napište adresu i s https://"));
        Sites.Decide(origin, allowed);
        return Say($"{origin}: {(allowed ? Lang.T("allowed", "povolený") : Lang.T("denied", "zakázaný"))}");
    }

    private static int Forget()
    {
        Sites.Forget();
        return 0;
    }

    private static PairingStore Store => new(AgentApp.SettingsFile(Folders.Data), new FilePermissions());

    private static ApprovedSites Sites => new(AgentApp.SitesFile(Folders.Data), (_, _) => Task.FromResult<bool?>(null));

    private static int Say(string text)
    {
        Console.WriteLine(text);
        return 0;
    }

    private static int Fail(string text)
    {
        Console.Error.WriteLine(text);
        return 1;
    }
}
