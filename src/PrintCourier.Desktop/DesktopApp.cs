using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using PrintCourier.Cups;

namespace PrintCourier.Desktop;

/// <summary>Tray icon with a menu and a small window with the same functions, for desktops that do not show tray icons.</summary>
internal sealed class DesktopApp : Application
{
    private readonly NativeMenuItem stateItem = new() { IsEnabled = false };
    private readonly NativeMenuItem serverItem = new() { IsEnabled = false, IsVisible = false };
    private readonly NativeMenuItem updateItem = new() { IsVisible = false };
    private readonly CancellationTokenSource stopping = new();
    private AgentApp agent = null!;
    private DailyLog log = null!;
    private TrayIcon? tray;
    private MainWindow? window;
    private Update? update;

    public static SingleInstance Instance { get; set; } = null!;

    public static bool ShowAtStart { get; set; }

    public static WindowIcon Icon => field ??= new(AssetLoader.Open(new Uri("avares://printcourier/Assets/icon.png")));

    public override void Initialize()
    {
        Name = AgentApp.Name;
        RequestedThemeVariant = ThemeVariant.Default;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var firstStart = !Directory.Exists(Folders.Log);
        log = new DailyLog(Folders.Log);
        agent = new AgentApp(Folders.Data, new FilePermissions(), new CupsPrinters(), Program.Version, log, AskSiteAsync);
        agent.Changed += () => Dispatcher.UIThread.Post(Refresh);
        agent.Notice += (title, text, kind) =>
        {
            SystemActions.Notify(title, text, kind);
            Dispatcher.UIThread.Post(() => window?.ShowMessage($"{title}: {text}", kind));
        };
        tray = CreateTray();
        Instance.ShowRequested += () => Dispatcher.UIThread.Post(ShowWindow);
        agent.Start();
        if (firstStart)
        {
            SystemActions.StartsAfterLogin = true;
        }

        Refresh();
        if (ShowAtStart)
        {
            ShowWindow();
        }

        _ = Updates.WatchAsync(Program.Version, "", log.Write, async (_, found, _) => await Dispatcher.UIThread.InvokeAsync(() =>
        {
            update = found;
            updateItem.Header = Lang.T($"New version {found.Version}…", $"Nová verze {found.Version}…");
            updateItem.IsVisible = true;
            window?.ShowUpdate(found);
            return true;
        }), stopping.Token);
        base.OnFrameworkInitializationCompleted();
    }

    private TrayIcon CreateTray()
    {
        var menu = new NativeMenu();
        void Add(NativeMenuItem item, Action action)
        {
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        menu.Items.Add(stateItem);
        menu.Items.Add(serverItem);
        Add(updateItem, () => SystemActions.Open(update!.Page.ToString()));
        menu.Items.Add(new NativeMenuItemSeparator());
        Add(new NativeMenuItem(Lang.T("Open PrintCourier", "Otevřít PrintCourier")), ShowWindow);
        Add(new NativeMenuItem(Lang.T("Print a test page from the browser", "Zkušební tisk z prohlížeče")), OpenDemo);
        menu.Items.Add(new NativeMenuItemSeparator());
        Add(new NativeMenuItem(Lang.T("Quit", "Ukončit")), Quit);
        var icon = new TrayIcon
        {
            Icon = new WindowIcon(new Bitmap(AssetLoader.Open(new Uri("avares://printcourier/Assets/tray.png")))),
            ToolTipText = AgentApp.Name,
            Menu = menu,
        };
        icon.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, [icon]);
        return icon;
    }

    private void Refresh()
    {
        stateItem.Header = agent.StateText;
        serverItem.Header = agent.Pairing is { } p ? $"{p.Name} – {p.Server.Host}" : "";
        serverItem.IsVisible = agent.Pairing is not null;
        tray!.ToolTipText = $"{AgentApp.Name}: {agent.StateText}";
        window?.Refresh();
    }

    private void ShowWindow()
    {
        if (window is null)
        {
            window = new MainWindow(agent, log.Folder, OpenDemo, Quit);
            window.Closed += (_, _) => window = null;
            if (update is not null)
            {
                window.ShowUpdate(update);
            }
        }

        window.Show();
        window.Activate();
    }

    private void OpenDemo()
    {
        if (agent.DemoAddress is { } address)
        {
            SystemActions.Open(address);
        }
    }

    private Task<bool?> AskSiteAsync(string site, CancellationToken cancel) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        var question = new SiteWindow(site);
        var answer = new TaskCompletionSource<bool?>();
        question.Closed += (_, _) => answer.TrySetResult(question.Answer);
        await using var canceled = cancel.Register(() => Dispatcher.UIThread.Post(question.Close));
        question.Show();
        return await answer.Task;
    });

    private void Quit()
    {
        stopping.Cancel();
        agent.Dispose();
        tray?.Dispose();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
