using RdpManager.Core;

namespace RdpManager.Linux.ViewModels;

// Blocco A: selezione multipla e azioni di gruppo (#6), trascinamento nell'elenco (#8).
public sealed partial class MainWindowViewModel
{
    private List<TreeNodeViewModel> _selectedNodes = [];

    /// <summary>Le righe selezionate nell'albero (più di una con Ctrl o Maiusc).</summary>
    public IReadOnlyList<TreeNodeViewModel> SelectedNodes => _selectedNodes;

    /// <summary>Le connessioni selezionate: quelle delle righe scelte, oppure la sola connessione della riga attuale.</summary>
    public IReadOnlyList<RdpConnection> SelectedConnections
    {
        get
        {
            var list = _selectedNodes.Where(n => n.Connection is not null).Select(n => n.Connection!).ToList();
            if (list.Count > 1)
                return list;
            return SelectedNode?.Connection is { } c ? [c] : [];
        }
    }

    /// <summary>Vero se sono selezionate due o più connessioni: Connetti, Elimina, Sposta valgono per tutte.</summary>
    public bool HasMultiSelection => _selectedNodes.Count(n => n.Connection is not null) > 1;

    /// <summary>L'albero comunica la selezione attuale (anche multipla).</summary>
    public void SetSelection(IEnumerable<TreeNodeViewModel> nodes)
    {
        _selectedNodes = nodes.ToList();
        RaiseSelectionCommands();
        if (HasMultiSelection)
            StatusMessage = $"{_selectedNodes.Count(n => n.Connection is not null)} connessioni selezionate: clic destro per le azioni di gruppo, Canc per eliminarle, Invio per connetterle.";
    }

    /// <summary>La riga dell'albero con quella chiave (per il trascinamento), null se non c'è più.</summary>
    public TreeNodeViewModel? FindNode(string key) => Flatten(Roots).FirstOrDefault(n => n.Key == key);

    /// <summary>Dopo la ricostruzione dell'albero le righe sono nuove: si ritrovano per chiave quelle ancora presenti.</summary>
    private void KeepSelectionAfterRebuild()
    {
        if (_selectedNodes.Count == 0)
            return;
        var keys = _selectedNodes.Select(n => n.Key).ToHashSet();
        _selectedNodes = Flatten(Roots).Where(n => keys.Contains(n.Key)).ToList();
    }

    public async Task ConnectGroupAsync()
    {
        if (!IsLocked)
            await ConnectManyAsync(SelectedConnections, "Connetti");
    }

    /// <summary>Connette le connessioni selezionate (chiede conferma se sono più di sei).</summary>
    public void ConnectGroup() => Run(ConnectGroupAsync);

    /// <summary>Elimina le connessioni selezionate dopo la conferma (le sessioni aperte restano finché non si chiudono).</summary>
    public async Task DeleteGroupAsync()
    {
        if (IsLocked)
            return;
        var list = SelectedConnections;
        if (list.Count == 0)
            return;
        var question = $"Eliminare {GroupActions.DescribeForConfirmation(list)}?\n\nLe sessioni già aperte restano finché non le chiudi.";
        if (!await _dialogs.ConfirmDestructiveAsync("Elimina", question))
            return;
        int n = GroupActions.Delete(Document, list.Select(c => c.Id));
        _selectedNodes = [];
        SelectedNode = null;
        Save();
        RebuildTree();
        StatusMessage = $"{n} connessioni eliminate.";
    }

    /// <summary>Sposta le connessioni selezionate in una cartella scelta (anche nuova, per esempio Clienti/Rossi; vuoto = radice).</summary>
    public async Task MoveSelectedToFolderAsync()
    {
        if (IsLocked)
            return;
        if (!HasMultiSelection && SelectedNode is { IsFolder: true } selectedFolder)
        {
            await MoveFolderAsync(selectedFolder.FolderPath);
            return;
        }
        var list = SelectedConnections;
        if (list.Count == 0)
            return;
        var label = list.Count == 1
            ? $"Cartella per «{list[0].DisplayName}» (anche nuova, es. Clienti/Rossi; vuoto = radice):"
            : $"Cartella per le {list.Count} connessioni (anche nuova, es. Clienti/Rossi; vuoto = radice):";
        var folder = await _dialogs.ChooseAsync("Sposta in una cartella", label, Document.AllGroups(), SelectedNode?.FolderPath ?? "", editable: true);
        if (folder is null)
            return;
        int n = GroupActions.MoveToFolder(Document, list.Select(c => c.Id), folder);
        var normalized = RdpConnection.NormalizeGroup(folder);
        Save();
        RebuildTree();
        StatusMessage = $"{n} connessioni spostate in «{(normalized.Length > 0 ? normalized : "radice")}».";
    }

    /// <summary>Assegna un profilo di credenziali (o nessuno) alle connessioni selezionate.</summary>
    public async Task AssignProfileToSelectedAsync()
    {
        if (IsLocked)
            return;
        var list = SelectedConnections;
        if (list.Count == 0)
            return;
        var profiles = Document.CredentialProfiles.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        const string none = "Credenziali proprie (nessun profilo)";
        var choices = new[] { none }.Concat(profiles.Select(p => p.DisplayName)).ToList();
        var label = list.Count == 1 ? $"Credenziali per «{list[0].DisplayName}»:" : $"Credenziali per le {list.Count} connessioni:";
        var chosen = await _dialogs.ChooseAsync("Assegna un profilo", label, choices, none, editable: false);
        if (chosen is null)
            return;
        int index = choices.IndexOf(chosen);
        if (index < 0)
            return;
        Guid? profile = index > 0 ? profiles[index - 1].Id : null;
        int n = GroupActions.AssignProfile(Document, list.Select(c => c.Id), profile);
        Save();
        RebuildTree();
        StatusMessage = $"Profilo assegnato a {n} connessioni.";
    }

    // --- Spostamento delle cartelle ---

    /// <summary>Voce di «Sposta in una cartella…» per portare una cartella in cima all'elenco, fuori da ogni cartella.</summary>
    public const string TopLevelChoice = "(nessuna cartella, in cima)";

    /// <summary>Destinazioni possibili per la cartella: in cima, poi le cartelle che non sono lei né sue sottocartelle.</summary>
    public IReadOnlyList<string> FolderMoveChoices(string path) =>
        new[] { TopLevelChoice }.Concat(Document.AllGroups().Where(g => Document.WhyCannotMoveFolder(path, g) is null)).ToList();

    /// <summary>«Sposta in una cartella…» su una cartella: sceglie dove portarla (anche in cima) da un elenco.</summary>
    public async Task MoveFolderAsync(string path)
    {
        var choices = FolderMoveChoices(path);
        var current = ConnectionsDocument.ParentFolder(path);
        var chosen = await _dialogs.ChooseAsync("Sposta cartella", $"Dove spostare la cartella «{ConnectionsDocument.FolderLeafName(path)}»?",
            choices, current.Length > 0 ? current : TopLevelChoice, editable: false);
        if (chosen is null || !choices.Contains(chosen))
            return;
        var parent = chosen == TopLevelChoice ? "" : chosen;
        // La scelta è già esplicita: si chiede ancora solo se due cartelle si uniscono.
        await MoveFolderToAsync(path, parent, ask: Document.FolderMoveMerges(path, parent));
    }

    /// <summary>Cartella in cui finisce una cartella lasciata su <paramref name="target"/> ("" = in cima); null sulle sezioni.</summary>
    public static string? FolderDropParent(TreeNodeViewModel? target) => target switch
    {
        null => "",
        { IsSection: true } => null,
        { Connection: { } c } => c.Group,
        _ => target.FolderPath,
    };

    /// <summary>Vero se lasciare <paramref name="source"/> su <paramref name="target"/> sposta davvero qualcosa (cursore ed evidenziazione).</summary>
    public bool CanDrop(TreeNodeViewModel source, TreeNodeViewModel? target)
    {
        if (IsLocked || source.IsSection || target is { IsSection: true } || target == source)
            return false;
        if (source.Connection is not null)
            return true;
        return FolderDropParent(target) is { } parent
               && Document.WhyCannotMoveFolder(source.FolderPath, parent) is null
               && !Document.MovedFolderPath(source.FolderPath, parent).Equals(source.FolderPath, StringComparison.CurrentCultureIgnoreCase);
    }

    /// <summary>Testo della conferma per spostare la cartella <paramref name="path"/> in <paramref name="parent"/> ("" = in cima).</summary>
    public string FolderMoveQuestion(string path, string parent)
    {
        var name = ConnectionsDocument.FolderLeafName(path);
        var where = parent.Length > 0 ? $"dentro la cartella «{parent}»" : "in cima all'elenco (fuori da ogni cartella)";
        var text = $"Spostare la cartella «{name}» {where}?";
        if (Document.FolderMoveMerges(path, parent))
            text += $"\n\nLì c'è già una cartella «{name}»: le due cartelle verranno unite (le connessioni uguali non si duplicano).";
        return text;
    }

    /// <summary>
    /// Sposta la cartella <paramref name="path"/> in <paramref name="parent"/> ("" = in cima), dopo la conferma se
    /// <paramref name="ask"/>; spiega perché non si può quando non si può. Vero se l'ha spostata.
    /// </summary>
    public async Task<bool> MoveFolderToAsync(string path, string parent, bool ask)
    {
        if (IsLocked)
            return false;
        if (Document.WhyCannotMoveFolder(path, parent) is { } reason)
        {
            await _dialogs.ShowMessageAsync("Sposta cartella", reason);
            return false;
        }
        if (Document.MovedFolderPath(path, parent).Equals(RdpConnection.NormalizeGroup(path), StringComparison.CurrentCultureIgnoreCase))
            return false; // è già lì
        if (ask && !await _dialogs.ConfirmAsync("Sposta cartella", FolderMoveQuestion(path, parent)))
            return false;
        if (Document.MoveFolder(path, parent) is not { } newPath)
            return false;
        _expanded.Add(newPath);
        Save();
        RebuildTree();
        SelectedNode = Flatten(Roots).FirstOrDefault(n => n.Key == "f:" + newPath);
        StatusMessage = parent.Length > 0 ? $"Cartella spostata in «{parent}»." : "Cartella spostata in cima all'elenco.";
        return true;
    }

    /// <summary>
    /// Riga lasciata dopo un trascinamento: le connessioni si spostano subito, le cartelle dopo la conferma (un piccolo
    /// trascinamento involontario infilava una cartella dentro un'altra senza che l'utente se ne accorgesse).
    /// </summary>
    public async Task<bool> DropNodeAsync(TreeNodeViewModel source, TreeNodeViewModel? target)
    {
        if (IsLocked || source.IsSection || target is { IsSection: true } || target == source)
            return false;
        if (source.Connection is not null)
            return MoveNode(source, target);
        return FolderDropParent(target) is { } parent && await MoveFolderToAsync(source.FolderPath, parent, ask: true);
    }

    // --- Trascinamento nell'elenco (#8) ---

    /// <summary>
    /// Sposta una riga trascinata sopra <paramref name="target"/>: una connessione sopra un'altra va prima di lei (nella sua cartella),
    /// sopra una cartella ci entra, sull'area vuota (<c>null</c>) va nella radice; una cartella sopra un'altra ci entra.
    /// L'elenco passa all'ordine manuale. Falso se non c'è nulla da spostare.
    /// </summary>
    public bool MoveNode(TreeNodeViewModel source, TreeNodeViewModel? target)
    {
        if (IsLocked || source.IsSection || target is { IsSection: true })
            return false;
        bool moved;
        string? selectKey = source.Key;
        if (source.Connection is { } c)
        {
            moved = target switch
            {
                null => Document.MoveConnection(c.Id, null, ""),
                { Connection: { } before } => Document.MoveConnection(c.Id, before.Id, before.Group),
                _ => Document.MoveConnection(c.Id, null, target.FolderPath),
            };
        }
        else
        {
            var newPath = Document.MoveFolder(source.FolderPath, target?.IsFolder == true ? target.FolderPath : target?.Connection?.Group ?? "");
            moved = newPath is not null && !newPath.Equals(source.FolderPath, StringComparison.CurrentCultureIgnoreCase);
            if (newPath is not null)
                _expanded.Add(newPath);
            selectKey = newPath is null ? null : "f:" + newPath;
        }
        if (!moved)
            return false;
        Save();
        RebuildTree();
        SelectedNode = selectKey is null ? null : Flatten(Roots).FirstOrDefault(n => n.Key == selectKey);
        StatusMessage = "Elenco riordinato.";
        return true;
    }
}
