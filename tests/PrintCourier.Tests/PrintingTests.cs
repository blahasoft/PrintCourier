using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PrintCourier.Tests;

public sealed class PrintingTests
{
    /// <summary>A pretend Zebra: answers ~HS and keeps what it got.</summary>
    internal sealed class FakeZebra : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);

        public FakeZebra()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public string? Status { get; set; } = "\u0002030,0,0,0,000,0,0,0,000,0,0,0\u0003\r\n\u0002000,0,0,0,0,2,4,0,00000000,1,000\u0003\r\n\u00021234,0\u0003\r\n";

        public List<string> Labels { get; } = [];

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    var data = new StringBuilder();
                    var chunk = new byte[1024];
                    int read;
                    while ((read = await stream.ReadAsync(chunk)) > 0)
                    {
                        data.Append(Encoding.UTF8.GetString(chunk, 0, read));
                        if (data.ToString() == "~HS" && Status is not null)
                        {
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(Status));
                        }
                    }

                    if (data.Length > 0 && data.ToString() != "~HS")
                    {
                        lock (Labels)
                        {
                            Labels.Add(data.ToString());
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // the test ended
            }
        }

        public void Dispose() => listener.Dispose();
    }

    [Theory]
    [InlineData("0,0", "0,0", StatusCodes.Ready)]
    [InlineData("1,0", "0,0", StatusCodes.Paper)]
    [InlineData("0,1", "0,0", StatusCodes.Paused)]
    [InlineData("1,1", "1,0", StatusCodes.Head)]
    [InlineData("0,0", "0,1", StatusCodes.Ribbon)]
    public void Understands_what_a_zebra_says(string paperPause, string headRibbon, string code) =>
        Assert.Equal(code, Zebra.Parse($"\u0002030,{paperPause},0,000\u0003\r\n\u0002000,0,{headRibbon},0\u0003\r\n\u00021234,0\u0003\r\n")!.Code);

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 400 Bad Request")]
    [InlineData("\u0002030,0,0\u0003\r\n")]
    public void An_incomplete_answer_is_unknown(string answer) => Assert.Null(Zebra.Parse(answer));

    [Fact]
    public void A_blocking_report_wins_and_a_ready_zebra_corrects_the_system()
    {
        var warning = new PrinterStatus(StatusCodes.Warning, "offline?");
        var paused = new PrinterStatus(StatusCodes.Paused);
        var paper = new PrinterStatus(StatusCodes.Paper);
        Assert.Equal(paper, Zebra.Combine(paused, paper));
        Assert.Equal(paused, Zebra.Combine(paused, PrinterStatus.Ok));
        Assert.Equal(PrinterStatus.Ok, Zebra.Combine(warning, PrinterStatus.Ok));
        Assert.Equal(warning, Zebra.Combine(warning, null));
    }

    [Fact]
    public async Task Talks_to_a_network_zebra()
    {
        using var zebra = new FakeZebra();
        Assert.Equal(PrinterStatus.Ok, await Zebra.StatusAsync("127.0.0.1", zebra.Port, default));
        await Zebra.SendAsync("Z", "127.0.0.1", zebra.Port, "^XA^XZ"u8.ToArray(), default);
        await Net.UntilAsync(() => zebra.Labels.Count == 1, "label");
        Assert.Equal("^XA^XZ", zebra.Labels[0]);

        var off = Net.FreePort();
        Assert.False(await Zebra.AnswersAsync("127.0.0.1", off, default));
        Assert.Equal(StatusCodes.Warning, (await Zebra.StatusAsync("127.0.0.1", off, default))!.Code);
        await Assert.ThrowsAsync<PrinterNotReadyException>(() => Zebra.SendAsync("Z", "127.0.0.1", off, [1], default));
    }

    [Fact]
    public async Task Does_not_wait_before_printing_for_a_printer_that_never_answers()
    {
        using var emulator = new FakeZebra { Status = null };
        var cache = new ZebraStatusCache();
        var printer = new PrinterInfo("Label printer");
        (string, int)? address = ("127.0.0.1", emulator.Port);
        Assert.Null(await cache.AskAsync(printer, address, 0, false, default)); // not known as a label printer, not asked
        cache.GotZpl(printer.Name);
        Assert.Null(await cache.AskAsync(printer, address, 0, false, default));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await cache.AskAsync(printer, address, 0, true, default));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void A_job_that_leaves_the_queue_is_printed()
    {
        var watcher = new JobWatcher();
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Waiting), S(0)));
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Printing), S(1)));
        Assert.Equal(JobStep.Done, watcher.Step(new(JobPhase.Done), S(2)));
        Assert.Equal(JobStep.Canceled, watcher.Step(new(JobPhase.Canceled), S(2)));
    }

    [Fact]
    public void A_lasting_problem_means_not_ready_but_a_short_one_does_not()
    {
        var watcher = new JobWatcher();
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Waiting, "offline"), S(0)));
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Waiting), S(3)));
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Waiting, "offline"), S(4)));
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Waiting, "offline"), S(7.9)));
        Assert.Equal(JobStep.NotReady, watcher.Step(new(JobPhase.Waiting, "offline"), S(8)));
    }

    [Fact]
    public void After_the_limit_only_a_job_that_prints_counts_as_done()
    {
        Assert.Equal(JobStep.Done, new JobWatcher().Step(new(JobPhase.Printing), S(20)));
        Assert.Equal(JobStep.NotReady, new JobWatcher().Step(new(JobPhase.Waiting), S(20)));
        var watcher = new JobWatcher();
        Assert.False(watcher.WantsProbe(S(2)));
        Assert.True(watcher.WantsProbe(S(3)));
        watcher.Probed(false, S(3));
        Assert.False(watcher.WantsProbe(S(4)));
        Assert.Equal(JobStep.Wait, watcher.Step(new(JobPhase.Printing), S(3)));
        Assert.Equal(JobStep.NotReady, watcher.Step(new(JobPhase.Printing), S(7)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_that_cannot_be_removed_is_an_ordinary_error(bool removed)
    {
        var canceled = false;
        var watch = JobWatcher.WatchAsync("Z", PrinterStatus.Ok, null,
            _ => Task.FromResult(new JobSnapshot(canceled ? JobPhase.Canceled : JobPhase.Waiting, "offline")),
            _ => Task.FromResult(canceled = removed), default);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => watch);
        Assert.Equal(removed, error is PrinterNotReadyException);
        Assert.Contains("offline", error.Message);
    }

    [Fact]
    public async Task Jobs_go_to_the_printers_one_at_a_time()
    {
        var printers = new FakePrinters { Duration = TimeSpan.FromMilliseconds(50) };
        var sequential = new SequentialPrinters(printers);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => sequential.PrintAsync("Z", PrintFormat.Zpl, [], $"{i}", default)));
        Assert.Equal((5, 1), (printers.Jobs.Count, printers.MostAtOnce));
    }

    [Fact]
    public async Task Printing_goes_on_when_a_new_version_does_not_take_over()
    {
        var printers = new FakePrinters();
        var sequential = new SequentialPrinters(printers);
        Task? waiting = null;
        await Assert.ThrowsAsync<InvalidDataException>(() => sequential.HandOverAsync(() =>
        {
            waiting = sequential.PrintAsync("Z", PrintFormat.Zpl, [], "during", default);
            Assert.Empty(printers.Jobs);
            throw new InvalidDataException("did not start");
        }));
        await waiting!.WaitAsync(TimeSpan.FromSeconds(5));
        await sequential.PrintAsync("Z", PrintFormat.Zpl, [], "after", default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["during", "after"], printers.Jobs.Select(j => j.Title));
    }

    [Fact]
    public async Task No_job_starts_when_the_new_version_takes_over()
    {
        var printers = new FakePrinters();
        var sequential = new SequentialPrinters(printers);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sequential.HandOverAsync(() => Task.FromCanceled(new(canceled: true))));
        using var soon = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sequential.PrintAsync("Z", PrintFormat.Zpl, [], "late", soon.Token));
        Assert.Empty(printers.Jobs);
    }
}
