using System.Diagnostics;
using Microsoft.Win32;

namespace PrintCourier.WindowsApp;

/// <summary>
/// Installation for the current user, without administrator rights: the program goes to %LOCALAPPDATA%\Programs\PrintCourier,
/// with a shortcut in the Start menu, start after login (HKCU Run) and an entry in Settings > Apps. Pairing, allowed sites and
/// the log are in %LOCALAPPDATA%\PrintCourier.
/// </summary>
internal static class Installation
{
    /// <summary>Event that asks the running agent to quit.</summary>
    public const string QuitEvent = @"Local\PrintCourier.Quit";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PrintCourier";

    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Folder => Path.Combine(LocalData, "Programs", AgentApp.Name);

    public static string Exe => Path.Combine(Folder, "PrintCourier.exe");

    public static string NewExe => Path.Combine(Folder, "PrintCourier.new.exe");

    private static string OldExe => Path.Combine(Folder, "PrintCourier.old.exe");

    public static string Data => Path.Combine(LocalData, AgentApp.Name);

    public static string Log => Path.Combine(Data, "log");

    private static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AgentApp.Name + ".lnk");

    public static bool IsInstalled => string.Equals(Path.GetFullPath(Environment.ProcessPath!), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase);

    public static bool StartsAfterLogin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(AgentApp.Name) is not null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
            {
                key.SetValue(AgentApp.Name, $"\"{Exe}\"");
            }
            else
            {
                key.DeleteValue(AgentApp.Name, throwOnMissingValue: false);
            }
        }
    }

    /// <summary>Installs the running file over a possible older version and starts it; false = it failed and the user knows.</summary>
    public static bool Install()
    {
        try
        {
            var update = File.Exists(Exe);
            StopRunning(QuitEvent, Program.InstanceLock);
            ExpediceTisk.TakeOver();
            Directory.CreateDirectory(Folder);
            Retry(() => File.Copy(Environment.ProcessPath!, Exe, overwrite: true));
            WriteUninstall();
            CreateShortcut();
            if (!update)
            {
                StartsAfterLogin = true;
            }

            Start("--installed");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(Lang.T($"The installation failed: {ex.Message}", $"Instalace se nepovedla: {ex.Message}"),
                AgentApp.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    public static void Uninstall()
    {
        if (MessageBox.Show(Lang.T(
                "Uninstall PrintCourier? Web pages and the server will not be able to print on this computer any more.",
                "Odinstalovat PrintCourier? Webové stránky ani server pak na tomto počítači nevytisknou."),
                AgentApp.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        StopRunning(QuitEvent, Program.InstanceLock);
        StartsAfterLogin = false;
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        File.Delete(Shortcut);
        try
        {
            Directory.Delete(Data, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no data, or another program holds the log
        }

        // A running program cannot delete itself: the command line does it a moment later.
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c timeout /t 3 /nobreak > nul & rmdir /s /q \"{Folder}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
        });
    }

    /// <summary>Puts the downloaded version in place of the running one (Windows lets a running file be renamed).</summary>
    public static void ReplaceWithNew()
    {
        File.Delete(OldExe);
        File.Move(Exe, OldExe);
        try
        {
            File.Move(NewExe, Exe);
        }
        catch
        {
            File.Move(OldExe, Exe);
            throw;
        }
    }

    public static void Start(string argument) =>
        Process.Start(new ProcessStartInfo(Exe, argument) { UseShellExecute = false, WorkingDirectory = Folder })?.Dispose();

    /// <summary>After an update or installation: removes what the previous version left, in the background.</summary>
    public static void CleanUp()
    {
        if (File.Exists(OldExe))
        {
            WriteUninstall();
            _ = Task.Run(() => TryRetry(() => File.Delete(OldExe)));
        }

        _ = Task.Run(() => TryRetry(ExpediceTisk.Remove));
    }

    /// <summary>Asks a running agent to quit and waits until it does.</summary>
    public static void StopRunning(string quitEvent, string instanceLock)
    {
        if (!EventWaitHandle.TryOpenExisting(quitEvent, out var quit))
        {
            return;
        }

        using (quit)
        {
            quit.Set();
        }

        using var single = new Mutex(false, instanceLock);
        try
        {
            if (single.WaitOne(TimeSpan.FromSeconds(15)))
            {
                single.ReleaseMutex();
            }
        }
        catch (AbandonedMutexException)
        {
            // it finished without releasing the lock
        }
    }

    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void TryRetry(Action action)
    {
        try
        {
            Retry(action);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // next start tries again
        }
    }

    private static void WriteUninstall()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", AgentApp.Name);
        key.SetValue("DisplayVersion", Program.Version);
        key.SetValue("Publisher", "BlahaSoft");
        key.SetValue("URLInfoAbout", $"https://github.com/{Updates.Repository}");
        key.SetValue("DisplayIcon", Exe);
        key.SetValue("InstallLocation", Folder);
        key.SetValue("UninstallString", $"\"{Exe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
    }

    private static void CreateShortcut()
    {
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type)
        {
            return;
        }

        dynamic shell = Activator.CreateInstance(type)!;
        var shortcut = shell.CreateShortcut(Shortcut);
        shortcut.TargetPath = Exe;
        shortcut.WorkingDirectory = Folder;
        shortcut.Description = Lang.T("Prints from web pages and servers without a dialog", "Tisk z webových stránek a serverů bez dialogu");
        shortcut.Save();
    }
}
