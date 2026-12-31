using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PrintCourier.WindowsApp;

/// <summary>Print queues of Windows (winspool): printers, jobs and raw data.</summary>
internal static class PrintQueue
{
    public sealed record Printer(string Name, string? Driver, string? Port, uint Status, uint Attributes, int Jobs);

    public sealed record Job(uint Id, string? Document);

    public static List<Printer> Printers()
    {
        const int all = 0x2 | 0x4; // PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS
        EnumPrinters(all, null, 2, IntPtr.Zero, 0, out var needed, out _);
        return Read(needed, (IntPtr memory, out int count) => EnumPrinters(all, null, 2, memory, needed, out _, out count) ? true : throw new Win32Exception(),
            (PrinterInfo2 p) => new Printer(p.PrinterName ?? "", p.DriverName, p.PortName, p.Status, p.Attributes, (int)p.Jobs));
    }

    public static string? DefaultPrinter()
    {
        var length = 0;
        GetDefaultPrinter(null, ref length);
        var text = new char[length];
        return length > 0 && GetDefaultPrinter(text, ref length) ? new string(text, 0, length - 1) : null;
    }

    /// <summary>JOB_INFO_1.Status; null = the job is not in the queue.</summary>
    public static uint? JobStatus(string printer, uint job) => With(printer, handle =>
    {
        GetJob(handle, job, 1, IntPtr.Zero, 0, out var needed);
        return Read(needed, (IntPtr memory, out int count) =>
        {
            count = 1;
            return GetJob(handle, job, 1, memory, needed, out _);
        }, (JobInfo1 j) => (uint?)j.Status).FirstOrDefault();
    });

    public static List<Job> Jobs(string printer) => With(printer, handle =>
    {
        EnumJobs(handle, 0, 500, 1, IntPtr.Zero, 0, out var needed, out _);
        return Read(needed, (IntPtr memory, out int count) => EnumJobs(handle, 0, 500, 1, memory, needed, out _, out count),
            (JobInfo1 j) => new Job(j.JobId, Marshal.PtrToStringUni(j.Document)));
    });

    /// <summary>Cancels a job; true = it is being removed or it is gone already.</summary>
    public static bool Cancel(string printer, uint job) =>
        With(printer, handle => SetJob(handle, job, 0, IntPtr.Zero, 5 /* JOB_CONTROL_DELETE */)) || JobStatus(printer, job) is null;

    /// <summary>Sends data to the printer as they are, the driver does not touch them. Returns the number of the job.</summary>
    public static uint SendRaw(string printer, byte[] data, string title) => With(printer, handle =>
    {
        var job = StartDocPrinter(handle, 1, new DocInfo1 { DocName = title, Datatype = "RAW" });
        if (job == 0)
        {
            throw Error(printer);
        }

        try
        {
            if (!StartPagePrinter(handle) || !WritePrinter(handle, data, data.Length, out var written) || written != data.Length)
            {
                throw Error(printer);
            }

            EndPagePrinter(handle);
        }
        finally
        {
            EndDocPrinter(handle);
        }

        return (uint)job;
    });

    /// <summary>Address of a printer on a Standard TCP/IP port in RAW mode (a Zebra on 9100); other ports (USB, WSD, LPR) = null.</summary>
    public static (string Host, int Port)? NetworkAddress(string? port)
    {
        if (string.IsNullOrWhiteSpace(port))
        {
            return null;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports\{port}");
            var host = new[] { key?.GetValue("HostName") as string, key?.GetValue("IPAddress") as string }.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h));
            return host is not null && key!.GetValue("Protocol") is 1
                ? (host.Trim(), key.GetValue("PortNumber") is int n and > 0 and < 65536 ? n : 9100)
                : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static IOException Error(string printer)
    {
        var reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
        return new IOException(Lang.T($"Printer \"{printer}\" does not accept the job: {reason}", $"Tiskárna „{printer}“ úlohu nepřijala: {reason}"));
    }

    private static T With<T>(string printer, Func<IntPtr, T> action)
    {
        if (!OpenPrinter(printer, out var handle, IntPtr.Zero))
        {
            throw Error(printer);
        }

        try
        {
            return action(handle);
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    private delegate bool Fill(IntPtr memory, out int count);

    private static List<TItem> Read<TStruct, TItem>(int size, Fill fill, Func<TStruct, TItem> convert)
        where TStruct : struct
    {
        if (size <= 0)
        {
            return [];
        }

        var memory = Marshal.AllocHGlobal(size);
        try
        {
            return fill(memory, out var count)
                ? [.. Enumerable.Range(0, count).Select(i => convert(Marshal.PtrToStructure<TStruct>(memory + (i * Marshal.SizeOf<TStruct>()))))]
                : [];
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PrinterInfo2
    {
        public string? ServerName;
        public string? PrinterName;
        public string? ShareName;
        public string? PortName;
        public string? DriverName;
        public string? Comment;
        public string? Location;
        public IntPtr DevMode;
        public string? SepFile;
        public string? PrintProcessor;
        public string? Datatype;
        public string? Parameters;
        public IntPtr SecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint Jobs;
        public uint AveragePpm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobInfo1
    {
        public uint JobId;
        public IntPtr PrinterName;
        public IntPtr MachineName;
        public IntPtr UserName;
        public IntPtr Document;
        public IntPtr Datatype;
        public IntPtr StatusText;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfo1
    {
        public string? DocName;
        public string? OutputFile;
        public string? Datatype;
    }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrinters(int flags, string? name, int level, IntPtr printers, int size, out int needed, out int returned);

    [DllImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDefaultPrinter(char[]? buffer, ref int size);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string name, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true)]
    private static extern bool GetJob(IntPtr printer, uint job, int level, IntPtr memory, int size, out int needed);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", SetLastError = true)]
    private static extern bool EnumJobs(IntPtr printer, uint first, uint count, int level, IntPtr jobs, int size, out int needed, out int returned);

    [DllImport("winspool.drv", EntryPoint = "SetJobW", SetLastError = true)]
    private static extern bool SetJob(IntPtr printer, uint job, int level, IntPtr memory, uint command);

    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDocPrinter(IntPtr printer, int level, [In] DocInfo1 info);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr printer, byte[] data, int count, out int written);
}
