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

    /// <summary>Older versions start the downloaded one with it: never rename it.</summary>
    public const string UpdateArgument = "--update";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PrintCourier";

    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Folder => Path.Combine(LocalData, "Programs", AgentApp.Name);

    public static string Exe => Path.Combine(Folder, "PrintCourier.exe");

    public static string NewExe => Path.Combine(Folder, "PrintCourier.new.exe");

    private static string CopyExe => Path.Combine(Folder, "PrintCourier.copy.exe");

    /// <summary>Version 2.0.0 renamed itself to this during an update.</summary>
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
            CopyOverInstalled();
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

    /// <summary>
    /// Starts the downloaded version, which then replaces this one. The running program must not rename or replace its own file:
    /// .NET keeps loading its parts from it.
    /// </summary>
    public static Process StartUpdate() => Start(NewExe, UpdateArgument);

    /// <summary>
    /// The downloaded version takes over: asks the running one to quit, puts itself in its place and starts. Nobody has to be at the
    /// computer, so an error goes to the log and the previous version is started again.
    /// </summary>
    public static bool Update()
    {
        StopRunning(QuitEvent, Program.InstanceLock);
        var updated = false;
        try
        {
            CopyOverInstalled();
            updated = true;
            WriteUninstall();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            new DailyLog(Log).Write(Lang.T($"The update failed: {ex.Message}", $"Aktualizace se nepovedla: {ex.Message}"));
        }

        Start("--updated");
        return updated;
    }

    public static void Start(string argument) => Start(Exe, argument).Dispose();

    private static Process Start(string file, string argument) =>
        Process.Start(new ProcessStartInfo(file, argument) { UseShellExecute = false, WorkingDirectory = Folder })!;

    /// <summary>The installed file is replaced at once, so a full disk or a lost computer cannot leave a half of it.</summary>
    private static void CopyOverInstalled()
    {
        File.Copy(Environment.ProcessPath!, CopyExe, overwrite: true);
        Retry(() => File.Move(CopyExe, Exe, overwrite: true)); // the previous version may still be quitting
    }

    /// <summary>After an update or installation: removes what the previous version left, in the background.</summary>
    public static void CleanUp()
    {
        if (File.Exists(OldExe))
        {
            WriteUninstall();
        }

        foreach (var file in new[] { OldExe, NewExe, CopyExe }.Where(File.Exists))
        {
            _ = Task.Run(() => TryRetry(() => File.Delete(file)));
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
