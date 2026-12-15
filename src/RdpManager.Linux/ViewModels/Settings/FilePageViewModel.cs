using RdpManager.Core;

namespace RdpManager.Linux.ViewModels.Settings;

/// <summary>
/// «File fra i PC» (nella pagina Generale, come su Windows): quanti pezzi di un file si mandano o si scaricano insieme, da 1 a
/// <see cref="VpnTransferManager.MaxParallel"/>, e la cartella dove vanno da soli i file in arrivo (vuota = quella dei
/// download).
/// </summary>
public sealed class FilePageViewModel : SettingsPageViewModel
{
    private readonly AppSettings _settings;
    private int _index;
    private string _receivedFolder;

    public FilePageViewModel(AppSettings settings, IDialogService? dialogs = null)
    {
        _settings = settings;
        _index = Math.Clamp(settings.FileTransferParts, 1, VpnTransferManager.MaxParallel) - 1;
        _receivedFolder = settings.ReceivedFilesFolder ?? "";
        BrowseCommand = new RelayCommand(async () =>
        {
            if (dialogs is null)
                return;
            var start = string.IsNullOrWhiteSpace(ReceivedFolder) ? DownloadsFolder : ReceivedFolder.Trim();
            if (await dialogs.PickFolderAsync("Dove salvare i file che arrivano dagli altri PC", start) is { } chosen)
                ReceivedFolder = chosen;
        });
    }

    public override string Title => "File fra i PC";

    /// <summary>Le scelte: «1» … «8».</summary>
    public IReadOnlyList<string> PartChoices { get; } =
        [.. Enumerable.Range(1, VpnTransferManager.MaxParallel).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    /// <summary>Indice nella tendina (pezzi meno uno).</summary>
    public int PartsIndex { get => _index; set => Set(ref _index, Math.Clamp(value, 0, VpnTransferManager.MaxParallel - 1)); }

    public int Parts => PartsIndex + 1;

    public string Note => "Quanti pezzi di un file si mandano o si scaricano insieme (da 1 a 8). Di più va più veloce sulle reti buone; 1 o 2 se la rete è lenta o condivisa.";

    /// <summary>La cartella scelta per i file in arrivo; vuota = quella dei download.</summary>
    public string ReceivedFolder { get => _receivedFolder; set => Set(ref _receivedFolder, value ?? ""); }

    /// <summary>Quella che si usa con la casella vuota (si vede in grigio nella casella).</summary>
    public string DownloadsFolder { get; } = VpnFileModel.DownloadsFolder();

    public string ReceivedNote => "I file che arrivano dagli altri PC si salvano qui da soli, senza domande; alla fine compare solo una notifica. Vuota = la cartella dei download. Se c'è già un file con lo stesso nome, quello nuovo diventa «nome (1)».";

    public RelayCommand BrowseCommand { get; }

    public override void Apply()
    {
        _settings.FileTransferParts = Parts;
        _settings.ReceivedFilesFolder = string.IsNullOrWhiteSpace(ReceivedFolder) ? null : ReceivedFolder.Trim();
    }
}
