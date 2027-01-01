namespace PrintCourier;

public enum NoticeKind
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// The agent without its windows: keeps the connection to the server and the local interface running and tells the user
/// interface (tray icon, or the console of a service) what is going on. Events come from background threads.
/// </summary>
public sealed class AgentApp : IDisposable
{
    public const string Name = "PrintCourier";

    private readonly PairingStore store;
    private readonly SequentialPrinters printers;
    private readonly string version;
    private readonly DailyLog log;
    private readonly CancellationTokenSource stopping = new();
    private readonly LocalInterface local;
    private CancellationTokenSource? serverRun;

    /// <param name="folder">Folder for settings.json, sites.json and the log.</param>
    /// <param name="askSite">Asks the user whether a site may print: true, false, or null = no answer.</param>
    public AgentApp(string folder, IKeyProtector protector, IComputerPrinters printers, string version, DailyLog log,
        Func<string, CancellationToken, Task<bool?>> askSite, IReadOnlyList<int>? ports = null)
    {
        store = new PairingStore(SettingsFile(folder), protector);
        this.printers = new SequentialPrinters(printers);
        (this.version, this.log) = (version, log);
        Sites = new ApprovedSites(SitesFile(folder), async (site, cancel) =>
        {
            log.Write(Lang.T($"Site {site} wants to print - waiting for the user.", $"Web {site} chce tisknout – čeká na odpověď uživatele."));
            var answer = await askSite(site, cancel);
            log.Write($"{site}: " + answer switch
            {
                true => Lang.T("printing allowed.", "tisk povolen."),
                false => Lang.T("printing denied.", "tisk zakázán."),
                null => Lang.T("no answer.", "bez odpovědi."),
            });
            return answer;
        });
        local = new LocalInterface(NewSession(), Sites, log.Write, ports);
        local.Started += () => Changed?.Invoke();
    }

    public static string SettingsFile(string folder) => Path.Combine(folder, "settings.json");

    public static string SitesFile(string folder) => Path.Combine(folder, "sites.json");

    /// <summary>Something shown in the menu changed.</summary>
    public event Action? Changed;

    /// <summary>Title, text and kind of a message for the user.</summary>
    public event Action<string, string, NoticeKind>? Notice;

    public Pairing? Pairing { get; private set; }

    public ServerState State { get; private set; } = ServerState.NotPaired;

    public string? StateReason { get; private set; }

    public ApprovedSites Sites { get; }

    /// <summary>Address of the demo page; null = the local interface is not running.</summary>
    public string? DemoAddress => local.Port == 0 ? null : $"http://127.0.0.1:{local.Port}/";

    /// <summary>State for the menu and the tooltip of the icon.</summary>
    public string StateText
    {
        get
        {
            var text = State switch
            {
                ServerState.Connected => Lang.T("Connected to the server", "Připojeno k serveru"),
                ServerState.Connecting => Lang.T("Connecting to the server…", "Připojuji k serveru…"),
                ServerState.Disconnected => Lang.T("Not connected, trying again", "Nepřipojeno, zkouším znovu"),
                _ when DemoAddress is not null => Lang.T("Printing from web pages on this computer", "Tisk z webových stránek na tomto počítači"),
                _ => Lang.T("Not paired with a server", "Nespárováno se serverem"),
            };
            return State is ServerState.Disconnected && StateReason is not null ? $"{text}: {StateReason}" : text;
        }
    }

    /// <summary>Starts everything; returns false when the computer is not paired with a server yet.</summary>
    public bool Start()
    {
        log.Write($"{Name} {version}");
        _ = Task.Run(RunLocalAsync);
        Pairing = store.Load();
        if (Pairing is null)
        {
            return false;
        }

        Connect(Pairing);
        return true;
    }

    /// <summary>Pairs the computer and connects. Errors are exceptions with a text for the user.</summary>
    public async Task PairAsync(string address, string code, CancellationToken cancel)
    {
        var pairing = await PairAndSaveAsync(store, address, code, log.Write, cancel);
        Pairing = pairing;
        Connect(pairing);
    }

    /// <summary>Pairing from the command line, without a running agent.</summary>
    public static async Task<Pairing> PairAndSaveAsync(PairingStore store, string address, string code, LogWriter log, CancellationToken cancel)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var server))
        {
            throw new InvalidOperationException(Lang.T("The server address is not valid.", "Adresa serveru není platná."));
        }

        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 1024 * 1024,
            };
            var pairing = await ServerClient.PairAsync(http, server, code, cancel);
            store.Save(pairing);
            log(Lang.T($"Paired with {pairing.Server.Authority} ({pairing.Name}).", $"Spárováno s {pairing.Server.Authority} ({pairing.Name})."));
            return pairing;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException or TaskCanceledException)
        {
            log(Lang.T($"Pairing with {server.Authority} failed: {ex.Message}", $"Spárování s {server.Authority} se nepodařilo: {ex.Message}"));
            throw ex is HttpRequestException or TaskCanceledException
                ? new InvalidOperationException(Lang.T($"The server does not answer ({ex.Message}).", $"Server neodpovídá ({ex.Message})."), ex)
                : ex is ArgumentException ? new InvalidOperationException(ex.Message, ex) : ex;
        }
    }

    /// <summary>Forgets the server; web pages can print on.</summary>
    public void Unpair()
    {
        serverRun?.Cancel();
        store.Delete();
        Pairing = null;
        SetState(ServerState.NotPaired, null);
        log.Write(Lang.T("Pairing removed.", "Spárování zrušeno."));
    }

    /// <summary>Lets the current job finish before another version takes over; the others wait for it.</summary>
    public Task HandOverAsync(Func<Task> takeOver) => printers.HandOverAsync(takeOver);

    private void Connect(Pairing pairing)
    {
        serverRun?.Cancel();
        var run = serverRun = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        var client = new ServerClient(pairing, NewSession(), log.Write);
        client.StateChanged += (state, reason) =>
        {
            if (!run.IsCancellationRequested)
            {
                SetState(state, reason);
            }
        };
        _ = Task.Run(async () =>
        {
            await client.RunAsync(run.Token);
            if (client.State == ServerState.NotPaired && !run.IsCancellationRequested)
            {
                store.Delete();
                Pairing = null;
                Changed?.Invoke();
                Notice?.Invoke(Lang.T("Not paired with the server", "Nespárováno se serverem"), StateReason ?? "", NoticeKind.Warning);
            }
        });
    }

    private PrintSession NewSession()
    {
        var session = new PrintSession(printers, version, log.Write);
        session.JobFinished += (_, error) =>
        {
            if (error is not null)
            {
                Notice?.Invoke(Lang.T("Not printed", "Nevytisklo se"), error, NoticeKind.Error);
            }
        };
        return session;
    }

    private async Task RunLocalAsync()
    {
        try
        {
            await local.RunAsync(stopping.Token);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            log.Write(ex.Message);
        }
    }

    private void SetState(ServerState state, string? reason)
    {
        (State, StateReason) = (state, reason);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (!stopping.IsCancellationRequested)
        {
            stopping.Cancel();
            log.Write(Lang.T("Stopped.", "Konec."));
        }
    }
}
