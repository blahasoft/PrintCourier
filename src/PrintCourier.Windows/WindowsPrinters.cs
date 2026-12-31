using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using PrintCourier.Windows;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace PrintCourier.WindowsApp;

/// <summary>
/// Printers of Windows. ZPL goes to the queue as raw data; pages of a PDF are drawn by Windows and printed through the driver
/// on the paper set in the preferences of the printer. The job is then watched until the printer takes it over.
/// </summary>
internal sealed class WindowsPrinters : IComputerPrinters
{
    /// <summary>Resolution for PDF pages; label printers have 203 or 300 dpi.</summary>
    private const int Dpi = 300;

    /// <summary>The longest side of a page in dots (A4 at 300 dpi has 3508).</summary>
    private const int MaxSide = 4000;

    /// <summary>Pages are drawn into memory before printing starts.</summary>
    private const int MaxPages = 1000;

    private readonly ZebraStatusCache zebras = new();

    private sealed record Queue(PrinterInfo Printer, int Jobs, (string Host, int Port)? Address);

    public async Task<IReadOnlyList<PrinterInfo>> ListAsync(CancellationToken cancel)
    {
        var queues = Load();
        var answers = await Task.WhenAll(queues.Select(q => zebras.AskAsync(q.Printer, q.Address, q.Jobs, false, cancel)));
        return [.. queues.Zip(answers, (q, zebra) => q.Printer with { Status = Zebra.Combine(q.Printer.Status!, zebra) })];
    }

    public async Task PrintAsync(string printer, PrintFormat format, byte[] data, string title, CancellationToken cancel)
    {
        var queue = Load().FirstOrDefault(q => q.Printer.Name.Equals(printer, StringComparison.OrdinalIgnoreCase)) ?? throw PrintTexts.Missing(printer);
        printer = queue.Printer.Name;
        if (format == PrintFormat.Zpl)
        {
            zebras.GotZpl(printer);
        }

        var zebra = await zebras.AskAsync(queue.Printer, queue.Address, queue.Jobs, true, cancel);
        var status = Zebra.Combine(queue.Printer.Status!, zebra);
        if (status.Blocks)
        {
            throw PrintTexts.NotReady(printer, status.Text);
        }

        // A network label printer that refuses connections: Windows would show the job as printing for more than a minute, and
        // the label would come out by itself after the printer is turned on. Office printers are not probed, some accept only
        // one connection at a time.
        var probe = zebras.IsLabelPrinter(queue.Printer) ? queue.Address : null;
        if (probe is { } a && zebra?.IsReady != true && !await Zebra.AnswersAsync(a.Host, a.Port, cancel))
        {
            throw PrintTexts.NotReady(printer, PrintTexts.NotAnswering(a.Host, a.Port));
        }

        foreach (var job in format == PrintFormat.Zpl
            ? [await Task.Run(() => PrintQueue.SendRaw(printer, data, title), cancel)]
            : await PrintPdfAsync(printer, data, title, cancel))
        {
            var canceling = false;
            await JobWatcher.WatchAsync(printer, status, probe, _ => Task.FromResult(Spooler.Job(PrintQueue.JobStatus(printer, job), canceling)), _ =>
            {
                canceling = true;
                return Task.FromResult(PrintQueue.Cancel(printer, job));
            }, cancel);
        }
    }

    private static List<Queue> Load()
    {
        var chosen = PrintQueue.DefaultPrinter();
        return [.. PrintQueue.Printers().Where(p => p.Name.Length > 0)
            .Select(p => new Queue(new PrinterInfo(p.Name, p.Driver, p.Port, p.Name.Equals(chosen, StringComparison.OrdinalIgnoreCase),
                Spooler.Status(p.Status, p.Attributes)), p.Jobs, PrintQueue.NetworkAddress(p.Port)))
            .OrderBy(q => q.Printer.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static async Task<List<uint>> PrintPdfAsync(string printer, byte[] data, string title, CancellationToken cancel)
    {
        var pages = new List<Image>();
        try
        {
            await DrawPagesAsync(data, pages, cancel);
            return await Task.Run(() => PrintPages(printer, pages, title), cancel);
        }
        finally
        {
            pages.ForEach(p => p.Dispose());
        }
    }

    private static async Task DrawPagesAsync(byte[] data, List<Image> pages, CancellationToken cancel)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(data.AsBuffer());
        stream.Seek(0);
        PdfDocument document;
        try
        {
            document = await PdfDocument.LoadFromStreamAsync(stream);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            throw new IOException(Lang.T("The PDF file cannot be opened (it is damaged).", "Soubor PDF nejde otevřít (je poškozený)."), ex);
        }

        if (document.PageCount > MaxPages)
        {
            throw new IOException(Lang.T($"The PDF file has too many pages ({document.PageCount}, at most {MaxPages}).",
                $"Soubor PDF má příliš mnoho stránek ({document.PageCount}, nejvýš {MaxPages})."));
        }

        for (uint i = 0; i < document.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            using var page = document.GetPage(i);
            var scale = Math.Min(Dpi / 96.0, MaxSide / Math.Max(page.Size.Width, page.Size.Height));
            using var picture = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(picture, new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Round(page.Size.Width * scale),
                DestinationHeight = (uint)Math.Round(page.Size.Height * scale),
                BackgroundColor = global::Windows.UI.Color.FromArgb(255, 255, 255, 255),
            });
            var copy = new MemoryStream(); // the image needs it for its whole life
            await picture.AsStreamForRead().CopyToAsync(copy, cancel);
            pages.Add(Image.FromStream(copy));
        }

        if (pages.Count == 0)
        {
            throw new IOException(Lang.T("The PDF file has no pages.", "Soubor PDF nemá žádnou stránku."));
        }
    }

    /// <summary>Every page fills the printable area, keeps its proportions and is turned when that fits the paper better.</summary>
    private static List<uint> PrintPages(string printer, List<Image> pages, string title)
    {
        using var document = new PrintDocument { DocumentName = title, PrintController = new StandardPrintController() };
        document.PrinterSettings.PrinterName = printer;
        document.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
        var index = 0;
        document.PrintPage += (_, e) =>
        {
            var page = pages[index];
            var graphics = e.Graphics!;
            var (width, height) = (graphics.VisibleClipBounds.Width, graphics.VisibleClipBounds.Height);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (page.Width > page.Height != width > height)
            {
                graphics.TranslateTransform(width, 0);
                graphics.RotateTransform(90);
                (width, height) = (height, width);
            }

            var scale = Math.Min(width / page.Width, height / page.Height);
            graphics.DrawImage(page, 0, 0, page.Width * scale, page.Height * scale);
            e.HasMorePages = ++index < pages.Count;
        };

        // PrintDocument does not tell the number of its job: it is the new one with our title.
        var before = PrintQueue.Jobs(printer).Select(j => j.Id).ToHashSet();
        try
        {
            document.Print();
        }
        catch (Exception ex) when (ex is InvalidPrinterException or Win32Exception)
        {
            throw new IOException(Lang.T($"Printing on \"{printer}\" failed: {ex.Message}", $"Tisk na „{printer}“ selhal: {ex.Message}"), ex);
        }

        return [.. PrintQueue.Jobs(printer).Where(j => !before.Contains(j.Id) && j.Document == title).Select(j => j.Id)];
    }
}
