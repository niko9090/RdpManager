namespace RdpManager.Core;

/// <summary>
/// Impostazioni comuni di una cartella (gruppo) di connessioni, ereditate dalle connessioni contenute e dalle
/// sottocartelle (vale quella della cartella più vicina). Dalla 1.6.2; assenti nei file precedenti.
/// </summary>
public sealed class FolderSettings
{
    /// <summary>Percorso della cartella, con '/' fra i livelli (vedi <see cref="RdpConnection.NormalizeGroup"/>).</summary>
    public string Path { get; set; } = "";

    /// <summary>Profilo di credenziali per le connessioni della cartella che non hanno credenziali proprie.</summary>
    public Guid? CredentialProfileId { get; set; }

    /// <summary>Risoluzione per le connessioni che la ereditano (<see cref="RdpConnection.InheritFolderResolution"/>); null = nessuna.</summary>
    public ResolutionMode? Resolution { get; set; }

    public int DesktopWidth { get; set; } = 1920;
    public int DesktopHeight { get; set; } = 1080;

    public bool IsEmpty => CredentialProfileId is null && Resolution is null;

    public FolderSettings Clone() => (FolderSettings)MemberwiseClone();

    internal void Repair()
    {
        Path = RdpConnection.NormalizeGroup(Path ?? "");
        if (Resolution is { } r && !Enum.IsDefined(r))
            Resolution = null;
        DesktopWidth = Math.Clamp(DesktopWidth, 640, 8192);
        DesktopHeight = Math.Clamp(DesktopHeight, 480, 8192);
    }
}

/// <summary>Impostazioni effettive di una cartella: quelle proprie o, campo per campo, della cartella superiore più vicina.</summary>
public sealed record EffectiveFolderSettings(Guid? CredentialProfileId, ResolutionMode? Resolution, int DesktopWidth, int DesktopHeight);

public sealed partial class ConnectionsDocument
{
    /// <summary>Impostazioni delle cartelle (dalla 1.6.2).</summary>
    public List<FolderSettings> FolderSettings { get; set; } = [];

    public FolderSettings? FindFolderSettings(string path)
    {
        path = RdpConnection.NormalizeGroup(path);
        return FolderSettings.FirstOrDefault(f => f.Path.Equals(path, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>Imposta (o, se vuote, toglie) le impostazioni di una cartella; la radice non ne ha.</summary>
    public void SetFolderSettings(string path, Guid? profileId, ResolutionMode? resolution, int width = 1920, int height = 1080)
    {
        path = RdpConnection.NormalizeGroup(path);
        if (path.Length == 0)
            return;
        FolderSettings.RemoveAll(f => f.Path.Equals(path, StringComparison.CurrentCultureIgnoreCase));
        var s = new FolderSettings { Path = path, CredentialProfileId = profileId, Resolution = resolution, DesktopWidth = width, DesktopHeight = height };
        s.Repair();
        if (!s.IsEmpty)
        {
            FolderSettings.Add(s);
            AddFolder("", path);
        }
    }

    /// <summary>Impostazioni valide per la cartella: ogni campo viene dalla cartella più vicina (lei compresa) che lo imposta.</summary>
    public EffectiveFolderSettings FolderSettingsFor(string path)
    {
        path = RdpConnection.NormalizeGroup(path);
        Guid? profile = null;
        FolderSettings? res = null;
        for (var p = path; p.Length > 0; p = ParentFolder(p))
        {
            var f = FindFolderSettings(p);
            if (f is null)
                continue;
            if (profile is null && FindProfile(f.CredentialProfileId) is not null)
                profile = f.CredentialProfileId;
            if (res is null && f.Resolution is not null)
                res = f;
        }
        return new EffectiveFolderSettings(profile, res?.Resolution, res?.DesktopWidth ?? 1920, res?.DesktopHeight ?? 1080);
    }

    /// <summary>
    /// Profilo che la connessione eredita dalla sua cartella: solo se non ha un profilo suo né utente o password propri.
    /// </summary>
    public CredentialProfile? InheritedProfile(RdpConnection c)
    {
        if (c.CredentialProfileId is not null && FindProfile(c.CredentialProfileId) is not null)
            return null;
        if (c.Username.Length > 0 || c.HasPassword || c.Group.Length == 0)
            return null;
        return FindProfile(FolderSettingsFor(c.Group).CredentialProfileId);
    }

    /// <summary>
    /// Porta le impostazioni della cartella <paramref name="oldPath"/> (e delle sottocartelle) sotto <paramref name="newPath"/>.
    /// Se lì c'è già una cartella con le sue impostazioni (unione di due cartelle), restano quelle che c'erano.
    /// </summary>
    private void MoveFolderSettings(string oldPath, string newPath)
    {
        var moving = FolderSettings.Where(f => IsInFolder(f.Path, oldPath)).ToList();
        foreach (var f in moving)
        {
            var target = RebaseFolder(f.Path, oldPath, newPath);
            if (FolderSettings.Any(o => !moving.Contains(o) && o.Path.Equals(target, StringComparison.CurrentCultureIgnoreCase)))
                FolderSettings.Remove(f);
            else
                f.Path = target;
        }
    }

    private void DropFolderSettings(string path) =>
        FolderSettings.RemoveAll(f => IsInFolder(f.Path, path));

    /// <summary>Nome della cartella (l'ultimo livello del percorso).</summary>
    public static string FolderLeafName(string path)
    {
        path = RdpConnection.NormalizeGroup(path);
        return path[(path.LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// Percorso di <paramref name="group"/> (che sta in <paramref name="oldPrefix"/>) dopo aver spostato quella cartella in
    /// <paramref name="newPrefix"/>. Lavora per livelli e non per numero di caratteri: un confronto «senza maiuscole» può
    /// considerare uguali testi di lunghezza diversa, e tagliare per caratteri poteva lanciare eccezioni o storpiare i nomi.
    /// </summary>
    internal static string RebaseFolder(string group, string oldPrefix, string newPrefix)
    {
        int depth = RdpConnection.NormalizeGroup(oldPrefix).Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
        var rest = RdpConnection.NormalizeGroup(group).Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(depth);
        return RdpConnection.NormalizeGroup(string.Join('/', new[] { newPrefix }.Concat(rest)));
    }

    /// <summary>
    /// Perché la cartella <paramref name="path"/> non si può spostare in <paramref name="newParent"/> ("" = in cima, fuori da
    /// ogni cartella), con una frase da mostrare; null se lo spostamento è possibile.
    /// </summary>
    public string? WhyCannotMoveFolder(string path, string? newParent)
    {
        path = RdpConnection.NormalizeGroup(path);
        newParent = RdpConnection.NormalizeGroup(newParent);
        if (path.Length == 0)
            return "Scegli prima la cartella da spostare.";
        if (newParent.Equals(path, StringComparison.CurrentCultureIgnoreCase))
            return "Una cartella non si può spostare dentro se stessa.";
        if (IsInFolder(newParent, path))
            return "Una cartella non si può spostare dentro una sua sottocartella.";
        // La cartella della VPN la tiene in ordine l'app, sempre in cima: dentro un'altra cartella i PC nuovi della VPN
        // finirebbero in una seconda «marshmelloVPN». Una finita dentro un'altra cartella può però tornare in cima.
        if (FolderLeafName(path).Equals(VpnFolder.FolderName, StringComparison.OrdinalIgnoreCase) && newParent.Length > 0)
            return $"La cartella «{VpnFolder.FolderName}» è gestita in automatico dalla VPN e resta in cima all'elenco.";
        return null;
    }

    /// <summary>Percorso che avrà la cartella spostata in <paramref name="newParent"/> (con le maiuscole di una cartella che c'è già).</summary>
    public string MovedFolderPath(string path, string? newParent)
    {
        path = RdpConnection.NormalizeGroup(path);
        newParent = RdpConnection.NormalizeGroup(newParent);
        var name = FolderLeafName(path);
        var newPath = newParent.Length > 0 ? $"{newParent}/{name}" : name;
        return AllGroups().FirstOrDefault(g => g.Equals(newPath, StringComparison.CurrentCultureIgnoreCase)) ?? newPath;
    }

    /// <summary>Vero se nella destinazione c'è già una cartella con lo stesso nome: spostando, le due cartelle si uniscono.</summary>
    public bool FolderMoveMerges(string path, string? newParent)
    {
        var newPath = MovedFolderPath(path, newParent);
        return !newPath.Equals(RdpConnection.NormalizeGroup(path), StringComparison.CurrentCultureIgnoreCase)
               && AllGroups().Any(g => g.Equals(newPath, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>
    /// Sposta una cartella (con sottocartelle, connessioni e impostazioni) dentro un'altra; "" = in cima, fuori da ogni cartella.
    /// Se lì c'è già una cartella con lo stesso nome le due si uniscono: le connessioni verso lo stesso PC (stessa destinazione
    /// e stesso utente) non si duplicano, e restano le impostazioni della cartella che c'era. Restituisce il nuovo percorso,
    /// o null se non è possibile (vedi <see cref="WhyCannotMoveFolder"/>).
    /// </summary>
    public string? MoveFolder(string path, string? newParent)
    {
        if (WhyCannotMoveFolder(path, newParent) is not null)
            return null;
        path = RdpConnection.NormalizeGroup(path);
        newParent = RdpConnection.NormalizeGroup(newParent);
        var newPath = MovedFolderPath(path, newParent);
        if (newPath.Equals(path, StringComparison.CurrentCultureIgnoreCase))
            return newPath; // è già lì (con le maiuscole che ha davvero)

        // Le cartelle spostate che hanno lo stesso percorso di una che resta dov'è ne prendono le maiuscole (unione).
        var all = AllGroups();
        var staying = all.Where(g => !IsInFolder(g, path)).ToList();
        string Move(string g)
        {
            var moved = RebaseFolder(g, path, newPath);
            return staying.FirstOrDefault(s => s.Equals(moved, StringComparison.CurrentCultureIgnoreCase)) ?? moved;
        }

        var incoming = Connections.Where(c => IsInFolder(c.Group, path)).ToList();
        foreach (var c in incoming)
            c.Group = Move(c.Group);
        foreach (var c in incoming)
        {
            var twin = Connections.FirstOrDefault(o => !incoming.Contains(o) && o.AutoVpnDevice is null && c.AutoVpnDevice is null
                && o.Group.Equals(c.Group, StringComparison.CurrentCultureIgnoreCase) && o.IsSameTarget(c, strictGateway: true));
            if (twin is not null)
                AbsorbDuplicate(twin, c);
        }
        MoveFolderSettings(path, newPath);
        Groups = all.Select(g => IsInFolder(g, path) ? Move(g) : g)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        return newPath;
    }

    /// <summary>
    /// Unione di due cartelle: <paramref name="duplicate"/> è la stessa connessione di <paramref name="keep"/>. Resta
    /// <paramref name="keep"/>, che prende ciò che le manca (password, profilo, preferito, colore, etichetta, MAC); gli spazi
    /// di lavoro che usavano il doppione passano a lei.
    /// </summary>
    private void AbsorbDuplicate(RdpConnection keep, RdpConnection duplicate)
    {
        if (!keep.HasPassword && duplicate.HasPassword)
        {
            keep.Password = duplicate.Password;
            keep.ProtectedPassword = duplicate.ProtectedPassword;
        }
        keep.CredentialProfileId ??= duplicate.CredentialProfileId;
        keep.IsFavorite |= duplicate.IsFavorite;
        keep.Color ??= duplicate.Color;
        if (keep.Label.Length == 0)
            keep.Label = duplicate.Label;
        if (keep.MacAddress.Length == 0)
            keep.MacAddress = duplicate.MacAddress;
        if (duplicate.LastConnectedUtc > (keep.LastConnectedUtc ?? DateTime.MinValue))
            keep.LastConnectedUtc = duplicate.LastConnectedUtc;
        foreach (var w in Workspaces)
        {
            w.Connections = w.Connections.Select(id => id == duplicate.Id ? keep.Id : id).Distinct().ToList();
            if (w.Selected == duplicate.Id)
                w.Selected = keep.Id;
            if (w.SplitLeft == duplicate.Id)
                w.SplitLeft = keep.Id;
            if (w.SplitRight == duplicate.Id)
                w.SplitRight = keep.Id;
        }
        Connections.Remove(duplicate);
    }
}
