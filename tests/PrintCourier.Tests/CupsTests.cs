using System.Buffers.Binary;
using System.Text;
using PrintCourier.Cups;

namespace PrintCourier.Tests;

/// <summary>Reading of IPP answers and what they mean. Printing itself is tested against a real CUPS, see tests/cups.</summary>
public class CupsTests
{
    [Fact]
    public void Answer_with_several_printers_and_values_is_read()
    {
        var data = new Message(0x0000)
            .Group(0x01).Text(0x47, "attributes-charset", "utf-8").Text(0x41, "status-message", "successful-ok")
            .Group(0x04).Text(0x42, "printer-name", "Zebra").Text(0x44, "printer-state-reasons", "media-empty-error").Text(0x44, "", "door-open-warning")
            .Number(0x23, "printer-state", 5).Flag("printer-is-accepting-jobs", false)
            .Group(0x04).Text(0x42, "printer-name", "Tiskárna")
            .End();

        var answer = IppResponse.Parse(data);

        Assert.True(answer.Ok);
        Assert.Equal("successful-ok", answer.Message);
        var printers = answer.Groups.Where(g => g.Tag == IppGroup.Printer).ToList();
        Assert.Equal(["Zebra", "Tiskárna"], printers.Select(p => p.Text("printer-name")));
        Assert.Equal(["media-empty-error", "door-open-warning"], printers[0].Texts("printer-state-reasons"));
        Assert.Equal(5, printers[0].Number("printer-state"));
        Assert.False(printers[0].Flag("printer-is-accepting-jobs"));
        Assert.Null(printers[1].Number("printer-state"));
    }

    [Fact]
    public void Truncated_answer_is_an_error()
    {
        var data = new Message(0).Group(0x04).Text(0x42, "printer-name", "Zebra").End();

        for (var length = 0; length < data.Length - 1; length++)
        {
            Assert.Throws<IOException>(() => IppResponse.Parse(data.AsSpan(0, length)));
        }
    }

    [Fact]
    public void Request_carries_the_attributes_and_the_document()
    {
        var request = new IppRequest(IppOperation.PrintJob).Add(IppTag.Uri, "printer-uri", "ipp://localhost/printers/Zebra").Finish("^XA^XZ"u8.ToArray());

        Assert.Equal((byte)IppOperation.PrintJob, request[3]);
        var text = Encoding.UTF8.GetString(request);
        Assert.Contains("printer-uri\0\u001eipp://localhost/printers/Zebra", text);
        Assert.EndsWith("\u0003^XA^XZ", text);
    }

    [Theory]
    [InlineData(3, null, StatusCodes.Ready)]
    [InlineData(3, "none", StatusCodes.Ready)]
    [InlineData(3, "marker-supply-low-warning", StatusCodes.Ready)]
    [InlineData(3, "media-empty-error", StatusCodes.Warning)]
    [InlineData(3, "offline-report", StatusCodes.Warning)]
    [InlineData(5, "paused", StatusCodes.Paused)]
    public void Status_of_the_queue(int state, string? reason, string expected) => Assert.Equal(expected, CupsPrinters.StatusOf(Printer(state, reason)).Code);

    [Fact]
    public void Queue_that_rejects_jobs_is_stopped()
    {
        var printer = Printer(3, "none");
        printer.Add("printer-is-accepting-jobs", false);

        Assert.True(CupsPrinters.StatusOf(printer).Blocks);
    }

    [Theory]
    [InlineData(5, null, "none", JobPhase.Printing, false)]
    [InlineData(5, "Sending data to printer.", "none", JobPhase.Printing, false)]
    [InlineData(5, "The printer may not exist or is unavailable at this time.", "none", JobPhase.Waiting, true)]
    [InlineData(5, "Waiting for printer to become available.", "none", JobPhase.Waiting, true)]
    [InlineData(5, "Connecting to printer.", "connecting-to-device", JobPhase.Waiting, false)]
    [InlineData(5, null, "media-empty-error", JobPhase.Printing, true)]
    [InlineData(3, null, "none", JobPhase.Waiting, false)]
    [InlineData(4, null, "none", JobPhase.Waiting, true)]
    public void State_of_a_job(int state, string? message, string reason, JobPhase phase, bool problem)
    {
        var job = CupsPrinters.Snapshot(state, message, Printer(4, reason));

        Assert.Equal((phase, problem), (job.Phase, job.Problem is not null));
    }

    [Theory]
    [InlineData("socket://10.0.0.5", "10.0.0.5", 9100)]
    [InlineData("socket://zebra.local:6101/?waiteof=false", "zebra.local", 6101)]
    [InlineData("usb://Zebra/ZD421?serial=1", null, 0)]
    [InlineData("ipp://10.0.0.5/ipp/print", null, 0)]
    [InlineData(null, null, 0)]
    public void Address_of_the_raw_port(string? device, string? host, int port) =>
        Assert.Equal(host is null ? null : (host, port), CupsPrinters.NetworkAddress(device));

    [Theory]
    [InlineData("smb://jan:secret@server/printer", "smb://server/printer")]
    [InlineData("usb://Zebra%20Technologies/ZD421?serial=123", "usb://zebra%20technologies/ZD421")]
    [InlineData("socket://10.0.0.5:9100/?waiteof=false", "socket://10.0.0.5:9100")]
    [InlineData("file:///dev/null", "file:///dev/null")]
    public void Password_from_the_address_is_not_shown(string device, string shown) => Assert.Equal(shown, CupsPrinters.Shown(device), ignoreCase: true);

    private static IppGroup Printer(int state, string? reason)
    {
        var printer = new IppGroup(IppGroup.Printer);
        printer.Add("printer-state", state);
        if (reason is not null)
        {
            printer.Add("printer-state-reasons", reason);
        }

        return printer;
    }

    /// <summary>Writes an IPP answer the way a server does.</summary>
    private sealed class Message
    {
        private readonly MemoryStream data = new();

        public Message(ushort status) => data.Write([2, 0, (byte)(status >> 8), (byte)status, 0, 0, 0, 1]);

        public Message Group(byte tag)
        {
            data.WriteByte(tag);
            return this;
        }

        public Message Text(byte tag, string name, string value) => Value(tag, name, Encoding.UTF8.GetBytes(value));

        public Message Number(byte tag, string name, int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return Value(tag, name, bytes);
        }

        public Message Flag(string name, bool value) => Value(0x22, name, [value ? (byte)1 : (byte)0]);

        public byte[] End()
        {
            data.WriteByte(0x03);
            return data.ToArray();
        }

        private Message Value(byte tag, string name, byte[] value)
        {
            data.WriteByte(tag);
            foreach (var part in new[] { Encoding.UTF8.GetBytes(name), value })
            {
                data.Write([(byte)(part.Length >> 8), (byte)part.Length]);
                data.Write(part);
            }

            return this;
        }
    }
}
