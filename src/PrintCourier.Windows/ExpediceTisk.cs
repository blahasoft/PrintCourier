using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace PrintCourier.WindowsApp;

/// <summary>
/// "Expedice Tisk" is what the agent was called up to version 1. PrintCourier takes its pairing over and removes it, so a
/// computer does not have to be paired again.
/// </summary>
internal static class ExpediceTisk
{
    private const string Name = "Expedice Tisk";

    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string Settings => Path.Combine(LocalData, Name, "nastaveni.json");

    private static string Folder => Path.Combine(LocalData, "Programs", Name);

    /// <summary>Stops the old agent and converts its pairing, unless this one is already paired.</summary>
    public static void TakeOver()
    {
        if (!Directory.Exists(Folder) && !File.Exists(Settings))
        {
            return;
        }

        Installation.StopRunning(@"Local\ExpediceTisk.Konec", @"Local\ExpediceTisk");
        var store = new PairingStore(AgentApp.SettingsFile(Installation.Data), new DpapiProtector());
        if (store.Load() is null && PairingStore.FromExpediceTisk(Settings, new DpapiProtector("Expedice Tisk – klíč agenta")) is { } pairing)
        {
            store.Save(pairing);
            File.Delete(Settings); // one key must not be used by two agents
        }
    }

    /// <summary>Removes the old program. Its log stays in %LOCALAPPDATA%\Expedice Tisk\log.</summary>
    public static void Remove()
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            run.DeleteValue(Name, throwOnMissingValue: false);
        }

        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ExpediceTisk", throwOnMissingSubKey: false);
        File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"));
        Directory.Delete(Folder, recursive: true);
    }
}

/// <summary>The key is encrypted for the current Windows user: another user or computer cannot read it.</summary>
internal sealed class DpapiProtector(string purpose = "PrintCourier agent key") : IKeyProtector
{
    private readonly byte[] entropy = Encoding.UTF8.GetBytes(purpose);

    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, entropy, DataProtectionScope.CurrentUser);
}
