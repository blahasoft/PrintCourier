using System.Text;

namespace PrintCourier.Tests;

public sealed class ProtocolTests
{
    private static string Write(MessageCodec codec, AgentMessage message) => Encoding.UTF8.GetString(codec.Write(message));

    private static AgentMessage? Read(MessageCodec codec, string json) => codec.Read(Encoding.UTF8.GetBytes(json));

    private static readonly PrinterInfo Printer = new("Zebra", "ZDesigner", null, true, new PrinterStatus(StatusCodes.Paper, "Out"));

    [Fact]
    public void V1_writes_the_documented_messages()
    {
        Assert.Equal("""{"type":"hello","protocol":1,"version":"2.0.0","os":"linux","computer":"PC","printers":[{"name":"Zebra","driver":"ZDesigner","default":true,"status":{"code":"paper","text":"Out"}}]}""",
            Write(MessageCodec.V1, new AgentMessage.Hello(1, "2.0.0", "linux", "PC", [Printer])));
        Assert.Equal("""{"type":"printed","id":"7","ok":false,"error":"Off","notReady":true}""",
            Write(MessageCodec.V1, new AgentMessage.Printed("7", false, "Off", true)));
    }

    [Theory]
    [InlineData("""{"type":"print","id":"a-1","printer":"Zebra","format":"zpl","data":"XlhB"}""", "a-1", null)]
    [InlineData("""{"id":42,"printer":"Zebra","format":"zpl","title":"T","data":"XlhB","later":true,"type":"print"}""", "42", "T")]
    public void V1_reads_print(string json, string id, string? title) =>
        Assert.Equal(new AgentMessage.Print(id, "Zebra", PrintFormat.Zpl, "XlhB", title), Read(MessageCodec.V1, json));

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"type":"future"}""")]
    [InlineData("""{"type":"print","id":"1"}""")]
    [InlineData("""{"type":"print","id":"1","printer":null,"format":"zpl","data":""}""")]
    [InlineData("""{"type":"print","id":1.5,"printer":"Z","format":"zpl","data":""}""")]
    [InlineData("""{"type":"print","id":"1","printer":"Z","format":"docx","data":""}""")]
    public void V1_ignores_what_it_does_not_understand(string json) => Assert.Null(Read(MessageCodec.V1, json));

    [Fact]
    public void Expedice_dialect_is_the_same_protocol_in_czech()
    {
        Assert.Equal("""{"typ":"ahoj","verze":"2.0.0","pocitac":"PC","tiskarny":[{"nazev":"Zebra","ovladac":"ZDesigner","port":null,"vychozi":true,"stav":{"kod":"papir","text":"Out"}}]}""",
            Write(MessageCodec.Expedice, new AgentMessage.Hello(1, "2.0.0", "linux", "PC", [Printer])));
        Assert.Equal("""{"typ":"vytisteno","id":7,"ok":true,"chyba":null,"nepripravena":false}""",
            Write(MessageCodec.Expedice, new AgentMessage.Printed("7", true)));
        Assert.Equal(new AgentMessage.Print("5", "Zebra", PrintFormat.Pdf, "AA==", "Label"),
            Read(MessageCodec.Expedice, """{"typ":"tisk","id":5,"tiskarna":"Zebra","format":"pdf","nazev":"Label","data":"AA=="}"""));
        Assert.IsType<AgentMessage.Welcome>(Read(MessageCodec.Expedice, """{"typ":"vitej","agent":"0b6e0b3e-0000-0000-0000-000000000000","nejnovejsiVerze":"1.0.0"}"""));
        Assert.Equal(new AgentMessage.Goodbye("Bye"), Read(MessageCodec.Expedice, """{"typ":"konec","duvod":"Bye"}"""));
        Assert.Null(Read(MessageCodec.Expedice, """{"typ":"neco"}"""));
        Assert.Null(Read(MessageCodec.Expedice, """{"typ":"tisk","id":5}"""));
        Assert.Null(Read(MessageCodec.Expedice, "[]"));
    }

    [Theory]
    [InlineData("cs_CZ.UTF-8", false, true)]
    [InlineData("sk_SK.UTF-8", false, true)]
    [InlineData("de_DE.UTF-8", false, false)]
    [InlineData(null, false, false)]
    public void Language_on_linux_comes_from_the_environment(string? value, bool windows, bool czech) =>
        Assert.Equal(czech, Lang.Detect(name => name == "LANG" ? value : null, windows));

    [Fact]
    public void Language_can_be_chosen() => Assert.False(Lang.Detect(name => name == Lang.Variable ? "en" : "cs_CZ.UTF-8", false));
}
