using System.Drawing;
using RdpManager.Core;
using RdpManager.Linux.Features;

namespace RdpManager.Linux.ViewModels;

// Menu «Schermi» in alto nella finestra principale: estendere la finestra (e con lei le sessioni in scheda) su tutti gli
// schermi, e la scelta rapida degli schermi per la connessione selezionata. La finestra la sposta MainWindow
// (ExtendAcrossScreensChanged, ExtendedWindowBounds); qui stanno lo stato, i testi e il salvataggio, provabili senza interfaccia.
public sealed partial class MainWindowViewModel
{
    /// <summary>«Estendi su tutti gli schermi» è stata accesa (true) o spenta (false): la finestra si allarga o torna com'era.</summary>
    public event EventHandler<bool>? ExtendAcrossScreensChanged;

    /// <summary>Quanti schermi sono collegati ora.</summary>
    public int ScreenCount => ScreenProvider.All().Count;

    /// <summary>Si può estendere solo con almeno due schermi.</summary>
    public bool CanExtendAcrossScreens => ScreenCount >= 2;

    /// <summary>La finestra copre tutti gli schermi (salvato in <see cref="AppSettings.ExtendAcrossScreens"/>, solo per questo PC).</summary>
    public bool ExtendAcrossScreens => Document.Settings.ExtendAcrossScreens;

    /// <summary>Riga informativa del menu: quanti schermi ci sono.</summary>
    public string ScreensInfo => ScreenCount switch
    {
        0 => "Schermi collegati: non rilevati",
        1 => "Schermi collegati: 1",
        var n => $"Schermi collegati: {n}",
    };

    /// <summary>Suggerimento della voce «Estendi su tutti gli schermi»: spiega perché è spenta con un solo schermo.</summary>
    public string ExtendAcrossScreensTip =>
        !CanExtendAcrossScreens && !ExtendAcrossScreens
            ? "C'è un solo schermo collegato: per estendere la finestra collega almeno un secondo schermo."
            : ExtendAcrossScreens
                ? "La finestra copre tutti gli schermi. Scegli di nuovo per tornare alla misura di prima."
                : "La finestra del programma si allarga su tutti gli schermi (l'unione delle loro aree di lavoro; a schermo intero, " +
                  "gli schermi interi). Le sessioni in scheda («Un solo schermo») si allargano con lei; quelle con «Tutti gli schermi» " +
                  "FreeRDP le apre comunque a schermo intero in una finestra sua (/multimon).";

    /// <summary>Menu Schermi, «Estendi su tutti gli schermi» (attiva/disattiva).</summary>
    public RelayCommand ExtendAcrossScreensCommand =>
        Cmd(() => SetExtendAcrossScreens(!ExtendAcrossScreens), () => CanExtendAcrossScreens || ExtendAcrossScreens);

    /// <summary>
    /// Accende o spegne l'estensione su tutti gli schermi, la salva e avvisa la finestra. Con un solo schermo non si accende
    /// (falso, con il motivo nella barra di stato); spegnere si può sempre.
    /// </summary>
    public bool SetExtendAcrossScreens(bool on)
    {
        if (on && !CanExtendAcrossScreens)
        {
            StatusMessage = "C'è un solo schermo collegato: non c'è niente su cui estendere la finestra.";
            RaiseScreens();
            return false;
        }
        if (Document.Settings.ExtendAcrossScreens != on)
        {
            Document.Settings.ExtendAcrossScreens = on;
            Save();
            ExtendAcrossScreensChanged?.Invoke(this, on);
            StatusMessage = on
                ? $"Finestra estesa su tutti gli schermi ({ScreenCount})."
                : "Finestra tornata alla misura di prima.";
        }
        RaiseScreens();
        return true;
    }

    /// <summary>
    /// Il rettangolo (pixel veri) che la finestra deve coprire se è estesa: l'unione delle aree di lavoro, o degli schermi
    /// interi a schermo intero. Null se non è estesa o se c'è un solo schermo.
    /// </summary>
    public Rectangle? ExtendedWindowBounds(bool fullScreen) =>
        ExtendAcrossScreens ? MonitorLayout.ExtendedBounds(ScreenProvider.All(), fullScreen) : null;

    // --- Schermi della connessione selezionata ---

    /// <summary>La connessione a cui si applica la scelta rapida: quella selezionata nell'elenco, altrimenti quella della scheda attiva.</summary>
    public RdpConnection? ScreensTarget =>
        SelectedNode?.Connection is { } selected && !HasMultiSelection
            ? selected
            : SelectedTab is { } tab ? Document.Connections.FirstOrDefault(c => c.Id == tab.Session.ConnectionId) : null;

    /// <summary>Intestazione della parte del menu sulla connessione, con la modalità attuale.</summary>
    public string ScreensTargetHeader => ScreensTarget is { } c
        ? $"Connessione «{c.DisplayName}»: {DescribeMode(c)}"
        : "Connessione: selezionane una nell'elenco";

    private static string DescribeMode(RdpConnection c) => c.MonitorMode switch
    {
        MonitorMode.All => "tutti gli schermi",
        MonitorMode.Selected => c.SelectedMonitors.Length == 0
            ? "schermi scelti"
            : "schermi " + string.Join(", ", c.SelectedMonitors.Select(i => (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))),
        _ => "un solo schermo",
    };

    public bool ScreensTargetSingle => ScreensTarget?.MonitorMode == MonitorMode.Single;

    public bool ScreensTargetAll => ScreensTarget?.MonitorMode == MonitorMode.All;

    /// <summary>Suggerimento di «Un solo schermo» nel menu.</summary>
    public string ScreensSingleTip =>
        "La sessione sta nella scheda della finestra principale e ne segue la misura: con «Estendi su tutti gli schermi» " +
        "si allarga con la finestra su tutti gli schermi.";

    /// <summary>Suggerimento di «Tutti gli schermi» nel menu: con più schermi FreeRDP non può stare nella scheda.</summary>
    public string ScreensAllTip =>
        "FreeRDP non può tenere in una scheda una sessione su più schermi: alla prossima connessione la apre a schermo intero " +
        "in una finestra sua che copre tutti gli schermi come un unico desktop (/multimon). Ctrl+Alt+Invio esce dallo schermo intero.";

    /// <summary>Menu Schermi, «Un solo schermo» per la connessione selezionata.</summary>
    public RelayCommand ScreensSingleCommand => Cmd(() => SetTargetMonitorMode(MonitorMode.Single), () => ScreensTarget is not null);

    /// <summary>Menu Schermi, «Tutti gli schermi» per la connessione selezionata.</summary>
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
        if (c.MonitorMode != mode)
        {
            c.MonitorMode = mode;
            Save();
        }
        bool open = Tabs.Any(t => t.Session.ConnectionId == c.Id);
        StatusMessage = (mode == MonitorMode.Single
                            ? $"«{c.DisplayName}»: un solo schermo, la sessione si apre nella scheda."
                            : $"«{c.DisplayName}»: tutti gli schermi, la sessione si apre a schermo intero in una finestra di FreeRDP (/multimon).")
                        + (open ? " Vale dalla prossima connessione: chiudi e riapri la sessione aperta." : "");
        RaiseScreens();
        return true;
    }

    /// <summary>Aggiorna le voci del menu Schermi (selezione cambiata, schermo collegato o scollegato, menu aperto).</summary>
    public void RaiseScreens()
    {
        foreach (var name in new[]
                 {
                     nameof(ScreenCount), nameof(CanExtendAcrossScreens), nameof(ExtendAcrossScreens), nameof(ScreensInfo),
                     nameof(ExtendAcrossScreensTip), nameof(ScreensTarget), nameof(ScreensTargetHeader), nameof(ScreensTargetSingle),
                     nameof(ScreensTargetAll),
                 })
            OnPropertyChanged(name);
        ExtendAcrossScreensCommand.RaiseCanExecuteChanged();
        ScreensSingleCommand.RaiseCanExecuteChanged();
        ScreensAllCommand.RaiseCanExecuteChanged();
        ScreensSettingsCommand.RaiseCanExecuteChanged();
    }
}
