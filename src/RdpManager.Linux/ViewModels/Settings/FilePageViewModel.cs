using RdpManager.Core;

namespace RdpManager.Linux.ViewModels.Settings;

/// <summary>
/// «File fra i PC» (nella pagina Generale, come su Windows): quanti pezzi di un file si mandano o si scaricano insieme, da 1 a
/// <see cref="VpnTransferManager.MaxParallel"/>.
/// </summary>
public sealed class FilePageViewModel : SettingsPageViewModel
{
    private readonly AppSettings _settings;
    private int _index;

    public FilePageViewModel(AppSettings settings)
    {
        _settings = settings;
        _index = Math.Clamp(settings.FileTransferParts, 1, VpnTransferManager.MaxParallel) - 1;
    }

    public override string Title => "File fra i PC";

    /// <summary>Le scelte: «1» … «8».</summary>
    public IReadOnlyList<string> PartChoices { get; } =
        [.. Enumerable.Range(1, VpnTransferManager.MaxParallel).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    /// <summary>Indice nella tendina (pezzi meno uno).</summary>
    public int PartsIndex { get => _index; set => Set(ref _index, Math.Clamp(value, 0, VpnTransferManager.MaxParallel - 1)); }

    public int Parts => PartsIndex + 1;

    public string Note => "Quanti pezzi di un file si mandano o si scaricano insieme (da 1 a 8). Di più va più veloce sulle reti buone; 1 o 2 se la rete è lenta o condivisa.";

    public override void Apply() => _settings.FileTransferParts = Parts;
}
