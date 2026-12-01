using System.Globalization;
using RdpManager.Core;
using RdpManager.Linux.Features;

namespace RdpManager.Linux.ViewModels;

/// <summary>Una voce «Schermo N · LxA» del menu Schermi: lo schermo collegato e se la connessione lo usa.</summary>
public sealed record ScreenMenuEntry(int Index, string Device, string Text, bool IsChecked);

// Menu «Schermi» in alto nella finestra principale: gli schermi PER CONNESSIONE (quella selezionata o quella della scheda
// attiva). Più schermi vuol dire sempre schermo intero vero (FreeRDP /f /multimon): il PC remoto vede ogni schermo separato.
// La finestra del programma non si allarga mai. Qui stanno lo stato, i testi e il salvataggio, provabili senza interfaccia;
// le voci dei singoli schermi le crea MainMenu all'apertura del menu (ScreensTargetMonitors, ToggleTargetMonitor).
public sealed partial class MainWindowViewModel
{
    /// <summary>Quanti schermi sono collegati ora.</summary>
    public int ScreenCount => ScreenProvider.All().Count;

    /// <summary>Riga informativa del menu: quanti schermi ci sono.</summary>
    public string ScreensInfo => ScreenCount switch
    {
        0 => "Schermi collegati: non rilevati",
        1 => "Schermi collegati: 1",
        var n => $"Schermi collegati: {n}",
    };

    // --- Schermi della connessione selezionata ---

    /// <summary>La connessione a cui si applica il menu: quella selezionata nell'elenco, altrimenti quella della scheda attiva.</summary>
    public RdpConnection? ScreensTarget =>
        SelectedNode?.Connection is { } selected && !HasMultiSelection
            ? selected
            : SelectedTab is { } tab ? Document.Connections.FirstOrDefault(c => c.Id == tab.Session.ConnectionId) : null;

    /// <summary>Intestazione del menu: la connessione e la modalità attuale.</summary>
    public string ScreensTargetHeader => ScreensTarget is { } c
        ? $"Connessione «{c.DisplayName}»: {DescribeMode(c)}"
        : "Connessione: selezionane una nell'elenco";

    private static string DescribeMode(RdpConnection c) => c.MonitorMode switch
    {
        MonitorMode.All => "tutti gli schermi, a schermo intero",
        MonitorMode.Selected => c.SelectedMonitors.Length == 0
            ? "schermi scelti, a schermo intero"
            : (c.SelectedMonitors.Length == 1 ? "schermo " : "schermi ")
              + string.Join(", ", c.SelectedMonitors.Select(i => (i + 1).ToString(CultureInfo.InvariantCulture)))
              + ", a schermo intero",
        _ => "un solo schermo, nella scheda",
    };

    public bool ScreensTargetSingle => ScreensTarget?.MonitorMode == MonitorMode.Single;

    public bool ScreensTargetAll => ScreensTarget?.MonitorMode == MonitorMode.All;

    /// <summary>Suggerimento di «Un solo schermo (nella scheda)».</summary>
    public string ScreensSingleTip =>
        "La sessione sta nella scheda della finestra principale e ne segue la misura.";

    /// <summary>Suggerimento di «Tutti gli schermi, a schermo intero»: FreeRDP /multimon, schermi separati per il PC remoto.</summary>
    public string ScreensAllTip =>
        "Alla prossima connessione FreeRDP apre la sessione a schermo intero su tutti gli schermi (/f /multimon): il PC remoto " +
        "vede ogni schermo separato, come se fossero collegati a lui. Non sta nella scheda. Ctrl+Alt+Invio esce dallo schermo intero.";

    /// <summary>Suggerimento delle voci dei singoli schermi.</summary>
    public string ScreensMonitorTip =>
        "Spunta gli schermi da usare: la sessione si apre a schermo intero solo su quelli, e il PC remoto li vede separati " +
        "(/f /multimon /monitors). Senza nessuno spuntato si torna a «Un solo schermo».";

    /// <summary>
    /// Gli schermi collegati (nell'ordine di <see cref="ScreenProvider.All"/>) con la spunta se la connessione li usa:
    /// tutti con «Tutti gli schermi», nessuno con «Un solo schermo», quelli scelti con «Schermi scelti».
    /// </summary>
    public IReadOnlyList<ScreenMenuEntry> ScreensTargetMonitors
    {
        get
        {
            var detected = ScreenProvider.All();
            if (ScreensTarget is not { } c || detected.Count == 0)
                return [];
            var chosen = ConnectionEditViewModel.BuildScreenChoices(c, detected);
            return detected.Select((s, i) => new ScreenMenuEntry(
                i,
                s.DeviceName,
                $"Schermo {i + 1} · {s.Bounds.Width}×{s.Bounds.Height}{(s.Primary ? " · principale" : "")}",
                c.MonitorMode switch
                {
                    MonitorMode.All => true,
                    MonitorMode.Selected => chosen.Any(x => x.Connected && x.Index == i && x.IsChecked),
                    _ => false,
                })).ToList();
        }
    }

    /// <summary>Menu Schermi, «Un solo schermo (nella scheda)» per la connessione scelta.</summary>
    public RelayCommand ScreensSingleCommand => Cmd(() => SetTargetMonitorMode(MonitorMode.Single), () => ScreensTarget is not null);

    /// <summary>Menu Schermi, «Tutti gli schermi, a schermo intero» per la connessione scelta.</summary>
    public RelayCommand ScreensAllCommand => Cmd(() => SetTargetMonitorMode(MonitorMode.All), () => ScreensTarget is not null);

    /// <summary>Menu Schermi, «Impostazioni schermi…»: apre la modifica della connessione (la sezione «Schermi» è in alto).</summary>
    public RelayCommand ScreensSettingsCommand => AsyncCmd(async () =>
    {
        if (ScreensTarget is { } c)
            await EditConnectionAsync(c);
        RaiseScreens();
    }, () => ScreensTarget is not null);

    /// <summary>Cambia la modalità degli schermi della connessione scelta e la salva. Falso se non c'è una connessione.</summary>
    public bool SetTargetMonitorMode(MonitorMode mode)
    {
        if (IsLocked || ScreensTarget is not { } c)
        {
            RaiseScreens();
            return false;
        }
        bool changed = c.MonitorMode != mode;
        if (changed)
        {
            c.MonitorMode = mode;
            Save();
        }
        AfterScreensChanged(c, changed);
        return true;
    }

    /// <summary>
    /// Voce «Schermo N» del menu: lo schermo (indice in <see cref="ScreenProvider.All"/>) entra o esce dalla scelta e la
    /// connessione passa a «Schermi scelti» (indici e nomi dei dispositivi, come la finestra di modifica). Partendo da
    /// «Tutti gli schermi» si parte da tutti spuntati, da «Un solo schermo» da nessuno; se non ne resta nessuno si torna a
    /// «Un solo schermo». Falso se non c'è una connessione o lo schermo non esiste.
    /// </summary>
    public bool ToggleTargetMonitor(int index)
    {
        var detected = ScreenProvider.All();
        if (IsLocked || ScreensTarget is not { } c || index < 0 || index >= detected.Count)
        {
            RaiseScreens();
            return false;
        }
        var choices = ConnectionEditViewModel.BuildScreenChoices(c, detected);
        foreach (var choice in choices)
        {
            // Quello che il menu mostra spuntato; gli schermi scelti e non collegati restano solo se erano già «scelti».
            choice.IsChecked = c.MonitorMode switch
            {
                MonitorMode.All => choice.Connected,
                MonitorMode.Selected => choice.IsChecked,
                _ => false,
            };
        }
        var clicked = choices.First(x => x.Connected && x.Index == index);
        clicked.IsChecked = !clicked.IsChecked;
        if (choices.Any(x => x.IsChecked))
        {
            c.MonitorMode = MonitorMode.Selected;
            ConnectionEditViewModel.SaveChosenScreens(c, choices);
        }
        else
            c.MonitorMode = MonitorMode.Single;
        Save();
        AfterScreensChanged(c, changed: true);
        return true;
    }

    /// <summary>Messaggio nella barra di stato e, se la connessione ha una sessione aperta, la proposta di riconnetterla.</summary>
    private void AfterScreensChanged(RdpConnection c, bool changed)
    {
        var open = Tabs.Where(t => t.Session.ConnectionId == c.Id).ToList();
        StatusMessage = c.MonitorMode switch
        {
            MonitorMode.Single => $"«{c.DisplayName}»: un solo schermo, la sessione si apre nella scheda.",
            _ => $"«{c.DisplayName}»: {DescribeMode(c)}. Il PC remoto vede ogni schermo separato (FreeRDP /multimon).",
        } + (open.Count > 0 ? " Vale dalla prossima connessione." : "");
        RaiseScreens();
        if (changed && open.Count > 0)
            Run(() => OfferReconnectAsync(c, open));
    }

    /// <summary>La sessione aperta usa ancora la scelta di prima: se si vuole, si chiude e si riapre con quella nuova.</summary>
    private async Task OfferReconnectAsync(RdpConnection c, IReadOnlyList<SessionTabViewModel> open)
    {
        if (!await _dialogs.ConfirmAsync("Schermi",
                $"«{c.DisplayName}» è aperta: la nuova scelta degli schermi vale dalla prossima connessione.\n\nRiconnettere ora?"))
            return;
        if (IsLocked)
            return;
        foreach (var tab in open)
            CloseTab(tab);
        Connect(c);
    }

    /// <summary>Aggiorna le voci del menu Schermi (selezione cambiata, schermo collegato o scollegato, menu aperto).</summary>
    public void RaiseScreens()
    {
        foreach (var name in new[]
                 {
                     nameof(ScreenCount), nameof(ScreensInfo), nameof(ScreensTarget), nameof(ScreensTargetHeader),
                     nameof(ScreensTargetSingle), nameof(ScreensTargetAll), nameof(ScreensTargetMonitors),
                 })
            OnPropertyChanged(name);
        ScreensSingleCommand.RaiseCanExecuteChanged();
        ScreensAllCommand.RaiseCanExecuteChanged();
        ScreensSettingsCommand.RaiseCanExecuteChanged();
    }
}
