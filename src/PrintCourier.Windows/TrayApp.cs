using System.ComponentModel;
using System.Diagnostics;

namespace PrintCourier.WindowsApp;

/// <summary>Icon next to the clock with a menu. Errors are shown as notifications.</summary>
internal sealed class TrayApp : ApplicationContext
{
    public static readonly Icon Icon = LoadIcon();

    private readonly SynchronizationContext ui;
    private readonly DailyLog log = new(Installation.Log);
    private readonly AgentApp agent;
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem stateItem = new() { Enabled = false };
    private readonly ToolStripMenuItem serverItem = new() { Enabled = false };
    private readonly ToolStripMenuItem updateItem = new() { Visible = false };
    private readonly ToolStripMenuItem openItem = new();
    private readonly ToolStripMenuItem unpairItem = new();
    private readonly ToolStripMenuItem demoItem = new();
    private readonly ToolStripMenuItem startItem = new() { CheckOnClick = true };
    private readonly EventWaitHandle quitEvent = new(false, EventResetMode.AutoReset, Installation.QuitEvent);
    private readonly RegisteredWaitHandle quitWait;
    private readonly CancellationTokenSource stopping = new();

    public TrayApp(bool welcome)
    {
        // Always a new context of WinForms: the menu items above install a plain SynchronizationContext, whose Post runs on a
        // pool thread without a message loop, where windows freeze.
        ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);

        agent = new AgentApp(Installation.Data, new DpapiProtector(), new WindowsPrinters(), Program.Version, log, AskSiteAsync);
        agent.Changed += () => ui.Post(_ => Refresh(), null);
        agent.Notice += (title, text, kind) => ui.Post(_ => Notify(title, text, kind), null);
        icon = new NotifyIcon { Icon = Icon, ContextMenuStrip = CreateMenu(), Visible = true, Text = AgentApp.Name };
        icon.DoubleClick += (_, _) =>
        {
            if (agent.Pairing is null)
            {
                Pair();
            }
            else
            {
                OpenServer();
            }
        };
        quitWait = ThreadPool.RegisterWaitForSingleObject(quitEvent, (_, _) => ui.Post(_ => Quit(), null), null, Timeout.Infinite, executeOnlyOnce: true);

        var paired = agent.Start();
        Refresh();
        if (welcome)
        {
            Notify(Lang.T("PrintCourier is running", "PrintCourier běží"), paired
                ? Lang.T("Its icon is here, next to the clock.", "Ikona je tady vedle hodin.")
                : Lang.T("Right-click this icon to pair the computer with a server or to try printing from a web page.",
                    "Klikněte na tuto ikonu pravým tlačítkem: spárujete počítač se serverem, nebo vyzkoušíte tisk z webové stránky."), NoticeKind.Info);
        }

        if (Installation.IsInstalled)
        {
            _ = Updates.WatchAsync(Program.Version, "PrintCourier.exe", log.Write, UpdateAsync, stopping.Token);
        }
    }

    private ContextMenuStrip CreateMenu()
    {
        var menu = new ContextMenuStrip();
        void Add(ToolStripMenuItem item, string text, Action action)
        {
            item.Text = text;
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        menu.Items.Add(stateItem);
        menu.Items.Add(serverItem);
        menu.Items.Add(updateItem);
        menu.Items.Add(new ToolStripSeparator());
        Add(openItem, Lang.T("Open the server", "Otevřít server"), OpenServer);
        Add(new ToolStripMenuItem(), Lang.T("Pair with a server…", "Spárovat se serverem…"), Pair);
        Add(unpairItem, Lang.T("Forget the server", "Zapomenout server"), Unpair);
        menu.Items.Add(new ToolStripSeparator());
        Add(demoItem, Lang.T("Test print from the browser", "Zkušební tisk z prohlížeče"), () => Open(agent.DemoAddress!));
        Add(new ToolStripMenuItem(), Lang.T("Forget allowed web sites", "Zapomenout povolené weby"), ForgetSites);
        menu.Items.Add(new ToolStripSeparator());
        Add(startItem, Lang.T("Start after login", "Spouštět po přihlášení"), () => Installation.StartsAfterLogin = startItem.Checked);
        startItem.Enabled = Installation.IsInstalled;
        menu.Opening += (_, _) => startItem.Checked = Installation.StartsAfterLogin;
        Add(new ToolStripMenuItem(), Lang.T("Open the log", "Otevřít log"), () => Open(log.Folder));
        menu.Items.Add(new ToolStripSeparator());
        Add(new ToolStripMenuItem(), $"{AgentApp.Name} {Program.Version}", () => Open($"https://github.com/{Updates.Repository}"));
        Add(new ToolStripMenuItem(), Lang.T("Quit", "Ukončit"), Quit);
        return menu;
    }

    private void Refresh()
    {
        stateItem.Text = Shorten(agent.StateText, 120);
        serverItem.Text = agent.Pairing is { } p ? Shorten($"{p.Name} – {p.Server.Host}", 120) : "";
        serverItem.Visible = openItem.Visible = unpairItem.Visible = agent.Pairing is not null;
        demoItem.Enabled = agent.DemoAddress is not null;
        icon.Text = Shorten($"{AgentApp.Name}: {agent.StateText}", 127); // limit of Windows
    }

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private void Notify(string title, string text, NoticeKind kind) => icon.ShowBalloonTip(10_000, title, text, kind switch
    {
        NoticeKind.Error => ToolTipIcon.Error,
        NoticeKind.Warning => ToolTipIcon.Warning,
        _ => ToolTipIcon.Info,
    });

    private void Pair()
    {
        using var form = new PairingForm(agent);
        if (form.ShowDialog() == DialogResult.OK)
        {
            Notify(Lang.T("Paired", "Spárováno"), Lang.T($"This computer prints for {agent.Pairing!.Name ?? agent.Pairing.Server.Host}.",
                $"Tento počítač tiskne pro {agent.Pairing!.Name ?? agent.Pairing.Server.Host}."), NoticeKind.Info);
        }
    }

    private void Unpair()
    {
        if (MessageBox.Show(Lang.T("Forget the server? It will not be able to print on this computer until you pair again.",
                "Zapomenout server? Dokud počítač znovu nespárujete, server na něm nevytiskne."),
                AgentApp.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            agent.Unpair();
        }
    }

    private void OpenServer()
    {
        if (agent.Pairing is { } p)
        {
            Open((p.Kind == ServerKind.Expedice ? new Uri(p.Server, "nastaveni/tisk") : p.Server).ToString());
        }
    }

    private void ForgetSites()
    {
        var count = agent.Sites.Forget();
        Notify(Lang.T("Web sites forgotten", "Weby zapomenuté"), count == 0
            ? Lang.T("No web site was allowed or denied yet.", "Žádný web zatím povolený ani zakázaný nebyl.")
            : Lang.T($"Sites: {count}. The agent will ask again when they want to print.", $"Počet webů: {count}. Až budou chtít tisknout, agent se zeptá znovu."),
            NoticeKind.Info);
    }

    private Task<bool?> AskSiteAsync(string site, CancellationToken cancel)
    {
        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            var form = new SiteForm(site);
            var canceled = cancel.Register(() => ui.Post(_ => form.Close(), null));
            form.FormClosed += (_, _) =>
            {
                canceled.Dispose();
                answer.TrySetResult(form.Answer);
            };
            form.Show();
        }, null);
        return answer.Task;
    }

    /// <summary>Installs the update and starts it, when it is signed by the same publisher; otherwise only offers its page.</summary>
    private async Task<bool> UpdateAsync(Updates updates, Update update, CancellationToken cancel)
    {
        ui.Post(_ =>
        {
            if (!updateItem.Visible)
            {
                updateItem.Click += (_, _) => Open(update.Page.ToString());
            }

            updateItem.Text = Lang.T($"New version {update.Version}…", $"Nová verze {update.Version}…");
            updateItem.Visible = true;
        }, null);
        if (!Signature.IsSigned(Environment.ProcessPath!))
        {
            return true; // somebody's own build: they decide
        }

        try
        {
            await updates.DownloadAsync(update, Installation.NewExe, cancel);
            if (!Signature.SamePublisher(Environment.ProcessPath!, Installation.NewExe))
            {
                File.Delete(Installation.NewExe);
                log.Write(Lang.T("The new version is not signed by the same publisher, it is not used.", "Nová verze nemá podpis stejného vydavatele, nepoužije se."));
                return true;
            }

            var program = FileVersionInfo.GetVersionInfo(Installation.NewExe);
            if (!Updates.IsOffered(program.ProductName, program.ProductVersion, update))
            {
                File.Delete(Installation.NewExe);
                log.Write(Lang.T($"The new version is {program.ProductName} {program.ProductVersion} in fact, it is not used.",
                    $"Nová verze je ve skutečnosti {program.ProductName} {program.ProductVersion}, nepoužije se."));
                return true;
            }

            await agent.HandOverAsync(async () =>
            {
                using var next = Installation.StartUpdate();
                await next.WaitForExitAsync(cancel); // it asks this agent to quit, which cancels the waiting
                throw new InvalidDataException(Lang.T($"the new version did not start (exit code {next.ExitCode}).",
                    $"nová verze se nespustila (kód {next.ExitCode})."));
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            log.Write(Lang.T($"The update failed: {ex.Message}", $"Aktualizace se nepovedla: {ex.Message}"));
            return false;
        }
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();

    private void Quit()
    {
        stopping.Cancel();
        agent.Dispose();
        icon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            quitWait.Unregister(null);
            quitEvent.Dispose();
            icon.Dispose();
            agent.Dispose();
        }

        base.Dispose(disposing);
    }

    private static Icon LoadIcon()
    {
        using var stream = typeof(TrayApp).Assembly.GetManifestResourceStream("icon.ico")!;
        return new Icon(stream, SystemInformation.SmallIconSize);
    }
}
