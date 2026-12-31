namespace PrintCourier.WindowsApp;

/// <summary>Address of the server and the pairing code it shows.</summary>
internal sealed class PairingForm : Form
{
    private readonly AgentApp agent;
    private readonly TextBox server = new() { Width = 340 };
    private readonly TextBox code = new() { Width = 170, MaxLength = 40 };
    private readonly Button pair = new() { Text = Lang.T("Pair", "Spárovat"), AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
    private readonly Label error = new() { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(420, 0) };

    public PairingForm(AgentApp agent)
    {
        this.agent = agent;
        FormLayout.Prepare(this, Lang.T("PrintCourier – pairing", "PrintCourier – spárování"));
        server.Text = agent.Pairing?.Server.ToString() ?? "https://";
        Controls.Add(FormLayout.Column(
            FormLayout.Text(Lang.T("The server will print on the printers of this computer without a dialog. Type its address and the pairing code it shows.",
                "Server bude tisknout na tiskárnách tohoto počítače bez dialogu. Opište jeho adresu a párovací kód, který ukazuje.")),
            FormLayout.Text(Lang.T("Server address", "Adresa serveru")), server,
            FormLayout.Text(Lang.T("Pairing code", "Párovací kód")), code, error, pair));
        AcceptButton = pair;
        pair.Click += async (_, _) => await PairAsync();
        Shown += (_, _) => (agent.Pairing is null ? server : code).Focus();
        server.Enter += (_, _) => server.SelectionStart = server.Text.Length;
    }

    private async Task PairAsync()
    {
        error.Text = "";
        pair.Enabled = false;
        try
        {
            await agent.PairAsync(server.Text, code.Text, CancellationToken.None);
            DialogResult = DialogResult.OK;
        }
        catch (InvalidOperationException ex)
        {
            error.Text = ex.Message;
        }
        finally
        {
            pair.Enabled = true;
        }
    }
}

/// <summary>
/// Asks whether a web site may print. Only the mouse can answer, and only after a moment: the window appears over the others
/// without taking the keyboard, so neither typing nor a barcode scanner confirms it by accident. Closed = no answer.
/// </summary>
internal sealed class SiteForm : Form
{
    private const int WsExTopmost = 0x8;

    private readonly Button allow = Choice(Lang.T("Allow", "Povolit"));
    private readonly Button deny = Choice(Lang.T("Deny", "Zakázat"));
    private readonly System.Windows.Forms.Timer delay = new() { Interval = 1500 };

    public SiteForm(string site)
    {
        FormLayout.Prepare(this, Lang.T("PrintCourier – printing from the web", "PrintCourier – tisk z webu"));
        var name = FormLayout.Text(site);
        name.Font = new Font(Font.FontFamily, Font.Size + 2, FontStyle.Bold);
        var memory = FormLayout.Text(Lang.T("The agent remembers the answer; to change it, use Forget allowed web sites in the menu of its icon.",
            "Agent si odpověď zapamatuje; změnit ji jde v nabídce u ikony (Zapomenout povolené weby)."));
        memory.ForeColor = SystemColors.GrayText;
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([allow, deny]);
        Controls.Add(FormLayout.Column([name,
            FormLayout.Text(Lang.T("This web site wants to print on the printers of this computer without a print dialog. Allow it only if you know the site.",
                "Tento web chce tisknout na tiskárnách tohoto počítače bez dialogu tisku. Povolte to jen webu, který znáte.")),
            .. ApprovedSites.Warning(site) is { } warning ? [FormLayout.Text(warning)] : Array.Empty<Control>(),
            memory, buttons]));
        allow.Click += (_, _) => Finish(true);
        deny.Click += (_, _) => Finish(false);
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            allow.Enabled = deny.Enabled = true;
        };
        Shown += (_, _) => delay.Start();
    }

    /// <summary>true = allow, false = deny, null = closed without an answer.</summary>
    public bool? Answer { get; private set; }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExTopmost; // the TopMost property would activate the window
            return parameters;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) => true;

    private static Button Choice(string text) => new() { Text = text, AutoSize = true, Enabled = false, TabStop = false, UseMnemonic = false };

    private void Finish(bool answer)
    {
        Answer = answer;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            delay.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal static class FormLayout
{
    public static void Prepare(Form form, string title)
    {
        form.Text = title;
        form.Icon = TrayApp.Icon;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.MaximizeBox = form.MinimizeBox = false;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.AutoSize = true;
        form.AutoSizeMode = AutoSizeMode.GrowAndShrink;
    }

    // The padding is on the panel: padding of an automatically sized form is ignored.
    public static FlowLayoutPanel Column(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(16) };
        panel.Controls.AddRange(controls);
        return panel;
    }

    public static Label Text(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(440, 0), UseMnemonic = false, Margin = new Padding(0, 6, 0, 4) };
}
