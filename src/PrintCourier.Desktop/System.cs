using System.Diagnostics;
using System.Net.Sockets;

namespace PrintCourier.Desktop;

/// <summary>Folders according to the XDG specification.</summary>
internal static class Folders
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>settings.json and sites.json</summary>
    public static string Data => Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "printcourier");

    public static string Log => Path.Combine(Xdg("XDG_STATE_HOME", ".local/state"), "printcourier", "log");

    public static string Autostart => Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "autostart", "printcourier.desktop");

    /// <summary>Socket of the running agent.</summary>
    public static string Socket => Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
        ? Path.Combine(runtime, "printcourier.sock")
        : Path.Combine(Data, "agent.sock");

    private static string Xdg(string variable, string otherwise) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } folder ? folder : Path.Combine(Home, otherwise);
}

/// <summary>Only one agent runs for a user. Another start asks it to show its window - the only way to it on desktops without tray icons.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Socket listener;
    private readonly string path;

    private SingleInstance(Socket listener, string path)
    {
        (this.listener, this.path) = (listener, path);
        _ = Task.Run(ListenAsync);
    }

    public event Action? ShowRequested;

    /// <summary>Null = the agent is already running.</summary>
    public static SingleInstance? TryStart(bool show)
    {
        var path = Folders.Socket;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            try
            {
                client.Connect(new UnixDomainSocketEndPoint(path));
                client.Send([show ? (byte)1 : (byte)0]);
                return null;
            }
            catch (SocketException)
            {
                File.Delete(path); // nobody listens: left after a crash, or not there
            }
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        return new SingleInstance(listener, path);
    }

    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptAsync();
                var message = new byte[1];
                if (await client.ReceiveAsync(message) == 1 && message[0] == 1)
                {
                    ShowRequested?.Invoke();
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // the agent is stopping
        }
    }

    public void Dispose()
    {
        listener.Dispose();
        File.Delete(path);
    }
}

/// <summary>What the agent needs from the desktop.</summary>
internal static class SystemActions
{
    public static bool StartsAfterLogin
    {
        get => File.Exists(Folders.Autostart);
        set
        {
            if (!value)
            {
                File.Delete(Folders.Autostart);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Folders.Autostart)!);
            File.WriteAllText(Folders.Autostart, $"""
                [Desktop Entry]
                Type=Application
                Name={AgentApp.Name}
                Exec="{Environment.ProcessPath}" --background
                Icon=printcourier
                X-GNOME-Autostart-enabled=true

                """);
        }
    }

    public static void Open(string target) => Run("xdg-open", target);

    /// <summary>A notification of the desktop; without notify-send the text stays in the window and in the log.</summary>
    public static void Notify(string title, string text, NoticeKind kind) => Run("notify-send", "--app-name", AgentApp.Name,
        "--icon", "printcourier", "--urgency", kind == NoticeKind.Error ? "critical" : "normal", "--", title,
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")); // the text can have markup, also links and pictures

    private static void Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // the program is not installed
        }
    }
}
