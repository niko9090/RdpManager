using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// Messaggio di testo arrivato da un altro PC (appunti mandati da marshmelloVPN): finestra «Testo da &lt;PC&gt;» con il testo in
/// sola lettura, «Copia negli appunti» (copia e chiude) e «Chiudi». Il testo è già scaricato: chiuderla non lo rimanda.
/// </summary>
internal sealed class VpnTextMessageForm : TouchForm
{
    private readonly TextBox _text;

    public VpnTextMessageForm(IncomingFile file, string text)
    {
        DialogStyle.Setup(this, VpnTextMessage.WindowTitle(file), resizable: true);
        ShowInTaskbar = true;
        TopMost = true; // arriva da solo: deve vedersi anche con il programma in secondo piano
        Size = new Size(540, 400);
        MinimumSize = new Size(320, 220);

        var title = new Label
        {
            Text = VpnTextMessage.TitleFromName(file.FileName), AutoSize = true, UseMnemonic = false,
            Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 6),
        };
        _text = new TextBox
        {
            Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            Text = VpnTextMessage.ForDisplay(text), Margin = Padding.Empty,
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(_text, 0, 1);

        var copy = DialogStyle.Button("Copia negli appunti");
        var close = DialogStyle.Button("Chiudi", DialogResult.Cancel);
        copy.Enabled = _text.TextLength > 0;
        copy.Click += (_, _) => CopyAndClose();
        Controls.Add(layout);
        Controls.Add(DialogStyle.Buttons(close, copy));
        AcceptButton = copy;
        CancelButton = close;
        // Nessun testo selezionato all'apertura: con il fuoco nella casella Windows lo selezionerebbe tutto.
        Shown += (_, _) => { _text.SelectionStart = 0; _text.SelectionLength = 0; copy.Focus(); };
        ThemeManager.Apply(this);
    }

    internal string Content => _text.Text;

    /// <summary>Per le prove: dove va il testo copiato (di serie gli appunti di Windows).</summary>
    internal Action<string> CopyToClipboard { get; set; } = text => Clipboard.SetText(text);

    private void CopyAndClose()
    {
        try
        {
            CopyToClipboard(_text.Text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Appunti occupati da un altro programma: la finestra resta aperta, si può riprovare o copiare a mano.
            MessageBox.Show(this, "Gli appunti sono occupati da un altro programma: riprova fra un attimo.", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Mostra il testo e aspetta che la finestra si chiuda (un messaggio alla volta, come l'avviso dei file).</summary>
    public static void ShowText(IWin32Window? owner, IncomingFile file, string text)
    {
        using var form = new VpnTextMessageForm(file, text);
        form.ShowDialog(owner);
    }
}
