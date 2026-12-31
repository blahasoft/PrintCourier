using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PrintCourier.Desktop;

/// <summary>State of the agent, pairing with a server and the settings from the menu.</summary>
internal sealed class MainWindow : Window
{
    private readonly AgentApp agent;
    private readonly TextBlock state = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock serverText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBox server = new() { PlaceholderText = "https://" };
    private readonly TextBox code = new();
    private readonly Button pair = new() { Content = Lang.T("Pair", "Spárovat"), IsDefault = true };
    private readonly Button demo = new() { Content = Lang.T("Test print from the browser", "Zkušební tisk z prohlížeče") };
    private readonly Button updateButton = new() { IsVisible = false };
    private readonly StackPanel pairing = new() { Spacing = 6 };
    private readonly StackPanel paired = new() { Spacing = 8 };

    public MainWindow(AgentApp agent, string logFolder, Action openDemo, Action quit)
    {
        this.agent = agent;
        Title = AgentApp.Name;
        Icon = DesktopApp.Icon;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var unpair = new Button { Content = Lang.T("Forget the server", "Zapomenout server") };
        unpair.Click += (_, _) => agent.Unpair();
        paired.Children.Add(serverText);
        paired.Children.Add(unpair);

        pairing.Children.Add(new TextBlock { Text = Lang.T("Server address", "Adresa serveru") });
        pairing.Children.Add(server);
        pairing.Children.Add(new TextBlock { Text = Lang.T("Pairing code from the server", "Párovací kód ze serveru") });
        pairing.Children.Add(code);
        pairing.Children.Add(pair);
        pair.Click += async (_, _) => await PairAsync();

        demo.Click += (_, _) => openDemo();
        var forget = new Button { Content = Lang.T("Forget allowed web sites", "Zapomenout povolené weby") };
        forget.Click += (_, _) =>
        {
            var count = agent.Sites.Forget();
            ShowMessage(Lang.T($"Forgotten sites: {count}. The agent will ask again.", $"Zapomenuté weby: {count}. Agent se zeptá znovu."), NoticeKind.Info);
        };
        var log = new Button { Content = Lang.T("Open the log", "Otevřít log") };
        log.Click += (_, _) => SystemActions.Open(logFolder);
        var exit = new Button { Content = Lang.T("Quit", "Ukončit") };
        exit.Click += (_, _) => quit();
        var autostart = new CheckBox { Content = Lang.T("Start after login", "Spouštět po přihlášení"), IsChecked = SystemActions.StartsAfterLogin };
        autostart.IsCheckedChanged += (_, _) => SystemActions.StartsAfterLogin = autostart.IsChecked == true;

        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 14,
            Children =
            {
                state,
                message,
                updateButton,
                paired,
                pairing,
                new Separator(),
                new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { demo, forget, log, exit } },
                autostart,
                new TextBlock { Text = $"{AgentApp.Name} {Program.Version}", Opacity = 0.6, FontSize = 12 },
            },
        };
        Refresh();
    }

    public void Refresh()
    {
        state.Text = agent.StateText;
        serverText.Text = agent.Pairing is { } p ? Lang.T($"This computer prints for {p.Name ?? p.Server.Host} ({p.Server.Host}).",
            $"Tento počítač tiskne pro {p.Name ?? p.Server.Host} ({p.Server.Host}).") : "";
        paired.IsVisible = agent.Pairing is not null;
        pairing.IsVisible = agent.Pairing is null;
        demo.IsEnabled = agent.DemoAddress is not null;
    }

    public void ShowMessage(string text, NoticeKind kind)
    {
        message.Text = text;
        message.Foreground = kind == NoticeKind.Error ? Brushes.IndianRed : null;
        message.IsVisible = true;
    }

    public void ShowUpdate(Update update)
    {
        updateButton.Content = Lang.T($"Download version {update.Version}", $"Stáhnout verzi {update.Version}");
        updateButton.IsVisible = true;
        updateButton.Click += (_, _) => SystemActions.Open(update.Page.ToString());
    }

    private async Task PairAsync()
    {
        pair.IsEnabled = false;
        message.IsVisible = false;
        try
        {
            await agent.PairAsync(server.Text ?? "", code.Text ?? "", CancellationToken.None);
            code.Text = "";
        }
        catch (InvalidOperationException ex)
        {
            ShowMessage(ex.Message, NoticeKind.Error);
        }
        finally
        {
            pair.IsEnabled = true;
            Refresh();
        }
    }
}

/// <summary>
/// Asks whether a web site may print. Only the mouse can answer, and only after a moment: the window appears over the others
/// while somebody may be typing or scanning barcodes, and neither may confirm it by accident. A closed window is no answer.
/// </summary>
internal sealed class SiteWindow : Window
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(1.5);

    private readonly Button allow = Choice(Lang.T("Allow", "Povolit"));
    private readonly Button deny = Choice(Lang.T("Deny", "Zakázat"));

    public SiteWindow(string site)
    {
        Title = Lang.T($"{AgentApp.Name} – printing from the web", $"{AgentApp.Name} – tisk z webu");
        Icon = DesktopApp.Icon;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        allow.Click += (_, _) => Finish(true);
        deny.Click += (_, _) => Finish(false);
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 10,
            Children =
            {
                new TextBlock { Text = site, FontSize = 16, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = Lang.T("This web site wants to print on the printers of this computer without a print dialog. Allow it only if you know the site.",
                        "Tento web chce tisknout na tiskárnách tohoto počítače bez dialogu tisku. Povolte to jen webu, který znáte."),
                },
                new TextBlock { Text = ApprovedSites.Warning(site), IsVisible = ApprovedSites.Warning(site) is not null, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0), Children = { allow, deny } },
            },
        };
        AddHandler(KeyDownEvent, (_, e) => e.Handled = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Opened += (_, _) => DispatcherTimer.RunOnce(() => allow.IsEnabled = deny.IsEnabled = true, Delay);
    }

    /// <summary>true = allow, false = deny, null = closed without an answer.</summary>
    public bool? Answer { get; private set; }

    private static Button Choice(string text) => new() { Content = text, IsEnabled = false, Focusable = false, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };

    private void Finish(bool answer)
    {
        Answer = answer;
        Close();
    }
}
