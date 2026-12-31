using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Libraries of Windows only from System32: the program is first run from the folder with downloads, where anything can be.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace PrintCourier.WindowsApp;

/// <summary>
/// Authenticode signature of an update. The new version must have a valid and trusted signature with the same Subject (the
/// publisher verified by a certificate authority). The issuer is not compared: a renewed certificate often has another one.
/// </summary>
internal static class Signature
{
    public static bool IsSigned(string file) => Certificate(file) is not null;

    public static bool SamePublisher(string running, string update) => Certificate(running) is { } mine && Certificate(update) is { } theirs
        && string.Equals(mine.Subject, theirs.Subject, StringComparison.Ordinal) && IsValid(update);

    private static X509Certificate? Certificate(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057 // .NET has no other way to read the signature of a program
            return X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool IsValid(string file)
    {
        var info = new WinTrustFileInfo { StructSize = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = file };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(info, memory, false);
            var data = new WinTrustData
            {
                StructSize = (uint)Marshal.SizeOf<WinTrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN: a stolen certificate gets revoked
                ProvFlags = 0x80 | 0x2000, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT, WTD_DISABLE_MD2_MD4
                UnionChoice = 1, // WTD_CHOICE_FILE
                FileInfo = memory,
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(memory);
            Marshal.FreeHGlobal(memory);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint StructSize;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr File;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint StructSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
}
