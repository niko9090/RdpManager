using RdpManager.Core;

namespace RdpManager.UI;

// Schermi di ogni connessione (dalla 1.20.1): pulsante «Schermi» in alto a destra nel menu e nella barra di ogni sessione.
// Agisce sempre su UNA connessione (la sessione aperta, altrimenti quella scelta nell'elenco): uno schermo solo, tutti gli
// schermi o solo quelli spuntati. Con più schermi la sessione va a schermo intero vero (schermo intero del controllo RDP,
// come mstsc /multimon): il PC remoto vede ogni schermo come un monitor suo. La finestra del programma non si allarga mai.
public sealed partial class MainForm
{
    private readonly ToolStripMenuItem _screensButton = new("Schermi")
    {
        Alignment = ToolStripItemAlignment.Right, Name = "screensButton",
        ToolTipText = "Schermi della connessione: uno solo, tutti o quelli scelti. Con più schermi la sessione va a schermo intero vero, un monitor remoto per schermo.",
    };

    private void InitScreens()
    {
        _screensButton.Image = ScreensIcon();
        _screensButton.DropDownItems.Add("(caricamento)");
        _screensButton.DropDownOpening += (_, _) => FillScreensMenu(_screensButton.DropDownItems, CurrentView);
        _menu.Items.Add(_screensButton);
        _tabs.SelectedIndexChanged += (_, _) => UpdateScreensButton();
        _tree.AfterSelect += (_, _) => UpdateScreensButton();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreensChanged;
        FormClosed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreensChanged;
        UpdateScreensButton();
    }

    internal ToolStripMenuItem ScreensButton => _screensButton;

    /// <summary>La connessione su cui agisce il pulsante in alto: quella della sessione aperta, altrimenti quella scelta nell'elenco.</summary>
    private RdpConnection? ScreensTarget => CurrentView?.Connection ?? SelectedConnection;

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try { BeginInvoke(UpdateScreensButton); }
        catch (InvalidOperationException) { }
    }

    /// <summary>Il testo del pulsante dice cosa usa la connessione: «Schermi: 1», «Schermi: tutti (2)», «Schermi: 1 e 2».</summary>
    internal void UpdateScreensButton()
    {
        if (IsDisposed)
            return;
        var target = ScreensTarget;
        _screensButton.Text = target is null ? "Schermi" : "Schermi: " + ShortDescription(target, Screens.All());
        _screensButton.Checked = target is not null && MonitorSelection.Resolve(Screens.All(), target).UseMultimon;
    }

    /// <summary>«1», «tutti (2)», «1 e 3»: numeri degli schermi da sinistra, come nel disegno della finestra della connessione.</summary>
    internal static string ShortDescription(RdpConnection c, IReadOnlyList<ScreenInfo> all)
    {
        if (all.Count == 0)
            return "1";
        var r = MonitorSelection.Resolve(all, c);
        if (c.MonitorMode == MonitorMode.All && all.Count > 1)
            return $"tutti ({all.Count})";
        var numbers = Numbers(r.Screens, all);
        return numbers.Count switch
        {
            1 => numbers[0].ToString(System.Globalization.CultureInfo.CurrentCulture),
            _ => string.Join(", ", numbers.Take(numbers.Count - 1)) + " e " + numbers[^1],
        };
    }

    private static List<int> Numbers(IEnumerable<ScreenInfo> screens, IReadOnlyList<ScreenInfo> all)
    {
        var ordered = MonitorLayout.Ordered(all);
        return screens.Select(s => ordered.FindIndex(o => o.DeviceName == s.DeviceName) + 1).Order().ToList();
    }

    /// <summary>
    /// Il menu «Schermi» (in alto e nella barra della sessione), sempre per una connessione: uno schermo solo, tutti, gli
    /// schermi spuntati uno per uno, poi «schermo intero ora» per la sessione aperta e le impostazioni della connessione.
    /// </summary>
    internal void FillScreensMenu(ToolStripItemCollection items, RdpSessionView? view)
    {
        items.Clear();
        var all = Screens.All();
        int count = all.Count;
        var target = view?.Connection ?? SelectedConnection;
        if (target is null)
        {
            items.Add(new ToolStripMenuItem("Scegli una connessione nell'elenco o apri una sessione") { Enabled = false, Name = "noTarget" });
            return;
        }
        view ??= ViewOf(target);
        var resolution = MonitorSelection.Resolve(all, target);
        var used = resolution.Indexes.ToHashSet();

        items.Add(new ToolStripMenuItem($"Connessione «{target.DisplayName}»") { Enabled = false, Name = "targetHeader" });
        var single = new ToolStripMenuItem("Un solo schermo (nella scheda)")
        {
            Checked = !resolution.UseMultimon && target.MonitorMode != MonitorMode.All, Name = "modeSingle",
            ToolTipText = "La sessione sta nella sua scheda e segue la misura della finestra. F11: schermo intero su uno schermo.",
        };
        single.Click += (_, _) => SetMonitorMode(target, view, MonitorMode.Single);
        items.Add(single);
        var allItem = new ToolStripMenuItem(count > 1 ? $"Tutti gli schermi, a schermo intero ({count})" : "Tutti gli schermi, a schermo intero (serve un secondo schermo)")
        {
            Checked = target.MonitorMode == MonitorMode.All, Enabled = count > 1 || target.MonitorMode == MonitorMode.All, Name = "modeAll",
            ToolTipText = "Alla connessione la sessione si apre a schermo intero su tutti gli schermi: il PC remoto vede un monitor per ogni schermo, come con mstsc.",
        };
        allItem.Click += (_, _) => SetMonitorMode(target, view, MonitorMode.All);
        items.Add(allItem);

        if (count > 1)
        {
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem("Solo gli schermi spuntati:") { Enabled = false, Name = "screensHeader" });
            bool chosen = target.MonitorMode == MonitorMode.Selected;
            foreach (var s in MonitorLayout.Ordered(all))
            {
                int index = IndexOf(all, s);
                var item = new ToolStripMenuItem("Schermo " + Screens.Describe(s, all))
                {
                    Checked = chosen && used.Contains(index), Name = "screen" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ToolTipText = "Spunta gli schermi da usare: con due o più la sessione va a schermo intero su quelli, con uno solo resta su quello.",
                };
                item.Click += (_, _) => ToggleScreen(target, view, index);
                items.Add(item);
            }
        }

        if (view is not null && resolution.UseMultimon)
        {
            items.Add(new ToolStripSeparator());
            var now = new ToolStripMenuItem($"Vai a schermo intero su {Numbers(resolution.Screens, all).Count} schermi")
            {
                Name = "nativeMultiScreen", ShortcutKeyDisplayString = "F11",
                ToolTipText = "Schermo intero vero: il PC remoto vede ogni schermo come un monitor suo. Si esce dalla barra in alto della sessione.",
            };
            now.Click += (_, _) => NativeMultiScreen(view);
            items.Add(now);
        }

        items.Add(new ToolStripSeparator());
        var settings = new ToolStripMenuItem("Impostazioni schermi della connessione…") { Name = "chooseScreens" };
        settings.Click += (_, _) => EditConnection(target);
        items.Add(settings);
    }

    private static int IndexOf(IReadOnlyList<ScreenInfo> all, ScreenInfo s)
    {
        for (int i = 0; i < all.Count; i++)
            if (all[i].DeviceName == s.DeviceName)
                return i;
        return -1;
    }

    /// <summary>La sessione aperta della connessione (anche in una finestra staccata), se c'è.</summary>
    private RdpSessionView? ViewOf(RdpConnection c) => AllViews.FirstOrDefault(v => v.Connection.Id == c.Id);

    /// <summary>Uno solo o tutti gli schermi, dal menu: si salva e la sessione aperta si riconnette con la scelta nuova.</summary>
    internal void SetMonitorMode(RdpConnection target, RdpSessionView? view, MonitorMode mode)
    {
        if (target.MonitorMode == mode)
            return;
        target.MonitorMode = mode;
        ApplyMonitorChange(target, view);
    }

    /// <summary>
    /// Spunta o toglie uno schermo: la connessione passa a «schermi scelti» partendo da quelli che usava. Nessuno spuntato =
    /// un solo schermo, tutti spuntati = tutti gli schermi.
    /// </summary>
    internal void ToggleScreen(RdpConnection target, RdpSessionView? view, int index)
    {
        if (ApplyScreenToggle(target, Screens.All(), index))
            ApplyMonitorChange(target, view);
    }

    /// <summary>La parte di <see cref="ToggleScreen"/> che cambia la connessione (senza salvare). Falso se l'indice non c'è.</summary>
    internal static bool ApplyScreenToggle(RdpConnection target, IReadOnlyList<ScreenInfo> all, int index)
    {
        if (index < 0 || index >= all.Count)
            return false;
        var set = target.MonitorMode == MonitorMode.Selected
            ? MonitorSelection.Resolve(all, target).Indexes.ToHashSet()
            : [];
        if (!set.Remove(index))
            set.Add(index);
        if (set.Count == 0)
            target.MonitorMode = MonitorMode.Single;
        else if (set.Count == all.Count && all.Count > 1)
            target.MonitorMode = MonitorMode.All;
        else
        {
            var chosen = set.Order().ToArray();
            target.MonitorMode = MonitorMode.Selected;
            target.SelectedMonitors = chosen;
            target.SelectedMonitorDevices = chosen.Select(i => all[i].DeviceName).ToArray();
        }
        return true;
    }

    /// <summary>
    /// Dopo un cambio di schermi: salva, aggiorna il pulsante e, se la sessione è aperta, la riconnette (il PC remoto riceve
    /// i monitor solo all'inizio della connessione); con più schermi rientra subito a schermo intero.
    /// </summary>
    private void ApplyMonitorChange(RdpConnection target, RdpSessionView? view)
    {
        SaveConnections();
        UpdateScreensButton();
        UpdateFullScreenBarSessions();
        var all = Screens.All();
        bool multi = MonitorSelection.Resolve(all, target).UseMultimon;
        string what = multi ? $"schermo intero su {ShortDescription(target, all)}" : "un solo schermo";
        if (view is { State: SessionState.Connected or SessionState.Connecting })
        {
            if (_fullScreen && !multi)
            {
                UpdateFullScreenBounds();
                SettleAfterModeChange();
            }
            view.ControlFullScreenAfterLogin = multi;
            ShowNotice($"«{target.DisplayName}»: {what}. Riconnessione…");
            view.Connect();
        }
        else
            ShowNotice($"«{target.DisplayName}»: {what}" + (multi ? ". Alla connessione si apre a schermo intero." : "."));
    }

    /// <summary>
    /// Schermo intero vero della sessione sugli schermi della sua connessione (schermo intero del controllo RDP, come mstsc):
    /// il PC remoto riceve la disposizione dei monitor. Se la sessione è partita a uno schermo, la connessione passa a «tutti
    /// gli schermi» (se usava uno schermo solo) e si riconnette, poi entra a schermo intero appena l'accesso è riuscito.
    /// </summary>
    internal void NativeMultiScreen(RdpSessionView? view)
    {
        if (view is null)
            return;
        if (Screens.All().Count < 2)
        {
            ShowNotice("C'è un solo schermo collegato.");
            return;
        }
        if (_fullScreen)
            LeaveFullScreen();
        if (view.MultimonActive && view.State == SessionState.Connected)
        {
            view.EnterControlFullScreen();
            return;
        }
        if (!MonitorSelection.Resolve(Screens.All(), view.Connection).UseMultimon)
        {
            view.Connection.MonitorMode = MonitorMode.All;
            SaveConnections();
            UpdateScreensButton();
        }
        view.ControlFullScreenAfterLogin = true;
        ShowNotice($"«{view.Connection.DisplayName}»: riconnessione a schermo intero su {ShortDescription(view.Connection, Screens.All())}…");
        view.Connect();
    }

    /// <summary>Icona del pulsante: due monitor affiancati, disegnati nel colore del testo del tema.</summary>
    private Bitmap ScreensIcon()
    {
        int size = TouchUi.Px(this, 16);
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float u = size / 16f;
        using var pen = new Pen(UiColors.ComputerScreen, Math.Max(1f, 1.4f * u));
        g.DrawRectangle(pen, 0.8f * u, 3f * u, 6.4f * u, 5f * u);
        g.DrawRectangle(pen, 8.8f * u, 3f * u, 6.4f * u, 5f * u);
        g.DrawLine(pen, 4f * u, 8f * u, 4f * u, 11f * u);
        g.DrawLine(pen, 12f * u, 8f * u, 12f * u, 11f * u);
        g.DrawLine(pen, 2f * u, 11.5f * u, 14f * u, 11.5f * u);
        return bmp;
    }
}
