using System.Collections.ObjectModel;
using RdpManager.Core;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Features;

/// <summary>Una riga di «Trasferimenti»: i testi vengono da <see cref="VpnTransferText"/> (gli stessi di Windows).</summary>
public sealed class VpnTransferItem : ViewModelBase
{
    private readonly VpnTransfer _t;
    private string _status = "";
    private int _percent;
    private bool _canPause, _canResume, _canceling;

    internal VpnTransferItem(VpnTransfer t, VpnTransferManager manager)
    {
        _t = t;
        PauseCommand = new RelayCommand(() => manager.Pause(_t), () => CanPause);
        ResumeCommand = new RelayCommand(() => manager.Resume(_t), () => CanResume);
        CancelCommand = new RelayCommand(() =>
        {
            _canceling = true;
            Update(DateTimeOffset.UtcNow);
            _ = manager.CancelAsync(_t);
        }, () => !_canceling);
    }

    internal VpnTransfer Transfer => _t;

    /// <summary>Il pulsante che la ferma: «Annulla» per un invio, «Rifiuta» per un file in arrivo.</summary>
    public string CancelText => VpnTransferText.CancelText(_t);

    /// <summary>«nome» a PC-AZIENDA, o «nome» da PC-AZIENDA.</summary>
    public string Title => $"«{_t.Name}» {VpnTransferText.PeerText(_t)}";

    public int Percent { get => _percent; private set => Set(ref _percent, value); }

    /// <summary>Quanto, velocità e tempo che manca, o lo stato (in pausa, riprovo fra…).</summary>
    public string StatusText { get => _status; private set => Set(ref _status, value); }

    public bool CanPause { get => _canPause; private set => Set(ref _canPause, value); }

    /// <summary>In pausa: al posto di «Pausa» c'è «Riprendi».</summary>
    public bool CanResume { get => _canResume; private set => Set(ref _canResume, value); }

    public bool ShowPause => !CanResume;

    public RelayCommand PauseCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand CancelCommand { get; }

    internal void Update(DateTimeOffset now)
    {
        Percent = VpnTransferText.Percent(_t);
        StatusText = VpnTransferText.Status(_t, now);
        CanPause = !_canceling && _t.CanPause;
        if (Set(ref _canResume, !_canceling && _t.CanResume, nameof(CanResume)))
            OnPropertyChanged(nameof(ShowPause));
        PauseCommand.RaiseCanExecuteChanged();
        ResumeCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>
/// «Trasferimenti» nella Plancia: le righe dei file che vanno e vengono (<see cref="VpnTransferManager"/>), con «Pausa»,
/// «Riprendi» e «Annulla». Gli eventi del gestore arrivano da altri thread: <paramref name="post"/> li porta su quello della
/// finestra. La finestra chiama <see cref="Tick"/> ogni secondo (velocità, tempo che manca, attese).
/// </summary>
public sealed class VpnTransfersViewModel : ViewModelBase, IDisposable
{
    private readonly VpnTransferManager _manager;
    private readonly Action<Action> _post;
    private readonly Func<DateTimeOffset> _now;
    private int _pending;
    private bool _disposed;

    public VpnTransfersViewModel(VpnTransferManager manager, Action<Action>? post = null, Func<DateTimeOffset>? now = null)
    {
        _manager = manager;
        _post = post ?? (a => a());
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _manager.Changed += OnManagerChanged;
        _manager.Removed += OnManagerChanged;
        Refresh();
    }

    public ObservableCollection<VpnTransferItem> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    public string Title => VpnTransferText.Title;

    /// <summary>Comincia a mandare <paramref name="path"/> al PC <paramref name="to"/> (<paramref name="label"/> è il nome mostrato).</summary>
    public void Send(string to, string label, string path)
    {
        _manager.Send(to, label, path);
        Refresh();
    }

    public void Tick() => Refresh();

    public void Dispose()
    {
        _disposed = true;
        _manager.Changed -= OnManagerChanged;
        _manager.Removed -= OnManagerChanged;
    }

    /// <summary>Un aggiornamento alla volta in coda: ognuno rilegge tutto l'elenco, quindi l'ordine non conta.</summary>
    private void OnManagerChanged(VpnTransfer _)
    {
        if (_disposed || Interlocked.Exchange(ref _pending, 1) == 1)
            return;
        _post(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            if (!_disposed)
                Refresh();
        });
    }

    private void Refresh()
    {
        var transfers = _manager.Transfers;
        var keys = transfers.Select(t => t.Key).ToHashSet();
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!keys.Contains(Items[i].Transfer.Key))
                Items.RemoveAt(i);
        foreach (var t in transfers.Where(t => Items.All(i => i.Transfer.Key != t.Key)))
            Items.Add(new VpnTransferItem(t, _manager));
        var now = _now();
        foreach (var item in Items)
            item.Update(now);
        OnPropertyChanged(nameof(HasItems));
    }
}
