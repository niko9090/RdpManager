using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

/// <summary>
/// Le chiamate dello scambio di file con l'account attuale: chi le esegue mette token e nome del PC e, se il token è
/// scaduto, rifà l'accesso e riprova una volta (<see cref="SyncService"/>).
/// </summary>
public interface IVpnFileCaller
{
    Task<T> CallVpnFilesAsync<T>(Func<VpnFileTransferClient, string, Task<T>> call, CancellationToken ct = default);
}

/// <summary>Le operazioni sul server che servono ai trasferimenti (vedi <see cref="VpnFileServer"/>).</summary>
public interface IVpnFileServer
{
    Task<VpnUploadInfo> StartUploadAsync(string to, string name, long size, CancellationToken ct);
    Task PutPartAsync(string id, long index, ReadOnlyMemory<byte> data, string sha256, Action<long>? progress, CancellationToken ct);
    Task<VpnUploadStatus> GetUploadAsync(string id, CancellationToken ct);
    Task CompleteUploadAsync(string id, CancellationToken ct);
    Task CancelUploadAsync(string id, CancellationToken ct);
    Task SendWholeAsync(string to, string name, Stream content, Action<long>? progress, CancellationToken ct);
    Task<string?> ReadRangeAsync(string fileId, long offset, Memory<byte> buffer, Action<long>? progress, CancellationToken ct);
    Task DoneAsync(string fileId, CancellationToken ct);
    Task RejectAsync(string fileId, CancellationToken ct);
    Task<string> AcceptWholeAsync(IncomingFile file, string folder, Action<long>? progress, CancellationToken ct);
}

/// <summary>Le operazioni dei trasferimenti fatte col client di <see cref="IVpnFileCaller"/>.</summary>
public sealed class VpnFileServer(IVpnFileCaller caller) : IVpnFileServer
{
    public Task<VpnUploadInfo> StartUploadAsync(string to, string name, long size, CancellationToken ct) =>
        caller.CallVpnFilesAsync((c, t) => c.StartUploadAsync(t, to, name, size, ct), ct);

    public Task PutPartAsync(string id, long index, ReadOnlyMemory<byte> data, string sha256, Action<long>? progress, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            await c.PutPartAsync(t, id, index, data, sha256, progress, ct);
            return true;
        }, ct);

    public Task<VpnUploadStatus> GetUploadAsync(string id, CancellationToken ct) =>
        caller.CallVpnFilesAsync((c, t) => c.GetUploadAsync(t, id, ct), ct);

    public Task CompleteUploadAsync(string id, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            await c.CompleteUploadAsync(t, id, ct);
            return true;
        }, ct);

    public Task CancelUploadAsync(string id, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            await c.CancelUploadAsync(t, id, ct);
            return true;
        }, ct);

    public Task SendWholeAsync(string to, string name, Stream content, Action<long>? progress, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            content.Position = 0; // dopo un nuovo accesso si rimanda da capo
            await c.SendAsync(t, to, name, content, ct, progress);
            return true;
        }, ct);

    public Task<string?> ReadRangeAsync(string fileId, long offset, Memory<byte> buffer, Action<long>? progress, CancellationToken ct) =>
        caller.CallVpnFilesAsync((c, t) => c.ReadRangeAsync(t, fileId, offset, buffer, progress, ct), ct);

    public Task DoneAsync(string fileId, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            await c.DoneAsync(t, fileId, ct);
            return true;
        }, ct);

    public Task<string> AcceptWholeAsync(IncomingFile file, string folder, Action<long>? progress, CancellationToken ct) =>
        caller.CallVpnFilesAsync((c, t) => c.AcceptAsync(t, file, folder, ct, progress), ct);

    public Task RejectAsync(string fileId, CancellationToken ct) =>
        caller.CallVpnFilesAsync(async (c, t) =>
        {
            await c.RejectAsync(t, new IncomingFile(fileId, "", "", 0, DateTimeOffset.MinValue), ct);
            return true;
        }, ct);
}

public enum VpnTransferDirection { Send, Receive }

public enum VpnTransferState
{
    /// <summary>Appena aggiunto o ripreso: parte subito.</summary>
    Queued,
    Running,
    /// <summary>Rete o server giù: si riprova da soli, con attese crescenti fino a un minuto.</summary>
    Retrying,
    Paused,
    /// <summary>Fine del lavoro: il server calcola l'impronta (invio) o la si controlla qui (ricezione).</summary>
    Checking,
}

/// <summary>
/// Quello che si salva di un trasferimento, per riprenderlo dopo una pausa o un riavvio (un file JSON per trasferimento
/// nella cartella dei dati dell'app, <c>trasferimenti</c>).
/// </summary>
public sealed class VpnTransferRecord
{
    public string Key { get; set; } = "";
    public VpnTransferDirection Direction { get; set; }
    /// <summary>Il PC nella VPN: destinatario (invio) o mittente (ricezione), come lo vuole il server.</summary>
    public string Peer { get; set; } = "";
    /// <summary>Il nome del PC da mostrare.</summary>
    public string PeerLabel { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public bool Paused { get; set; }
    /// <summary>I byte già arrivati quando si è fermato (per l'elenco, prima di chiedere al server).</summary>
    public long Done { get; set; }
    /// <summary>Rotta vecchia (server senza pezzi): una sola richiesta, senza pausa.</summary>
    public bool Legacy { get; set; }

    // Invio
    public string? Path { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string? UploadId { get; set; }
    /// <summary>Già ricominciato da capo una volta perché il server aveva perso il caricamento.</summary>
    public bool Restarted { get; set; }
    /// <summary>
    /// <c>complete</c> già chiesto (anche se la risposta si è persa): da qui un 404 <c>upload_not_found</c> vuol dire che il
    /// file è stato completato e probabilmente il destinatario l'ha già ritirato, quindi non si ricomincia da capo.
    /// </summary>
    public bool Completing { get; set; }

    // Ricezione
    public string? FileId { get; set; }
    public string? Folder { get; set; }
    public string? PartPath { get; set; }
    public long PartSize { get; set; }
    /// <summary>I pezzi già scaricati: un bit per pezzo, in Base64.</summary>
    public string? Received { get; set; }
    public string? Sha256 { get; set; }
    /// <summary>Già riscaricato tutto una volta perché l'impronta non tornava.</summary>
    public bool Redownloaded { get; set; }
    /// <summary>Salvato col nome vero: manca solo <c>done</c> al server.</summary>
    public string? SavedPath { get; set; }
}

/// <summary>Un trasferimento nell'elenco «Trasferimenti»: stato e avanzamento (si leggono da qualunque thread).</summary>
public sealed class VpnTransfer
{
    private const int SpeedWindowSeconds = 5;
    private long _confirmed, _inFlight;
    private readonly Queue<(DateTimeOffset At, long Bytes)> _samples = new();

    internal VpnTransfer(VpnTransferRecord record, VpnTransferState state)
    {
        Record = record;
        State = state;
    }

    internal VpnTransferRecord Record { get; }
    internal CancellationTokenSource? Cts { get; set; }
    internal Task? Run { get; set; }
    internal bool Canceling { get; set; }
    internal DateTimeOffset LastNotify { get; set; }

    /// <summary>Il lucchetto della ricezione preso da <see cref="VpnTransferManager.Receive"/>, passato al lavoro che parte.</summary>
    internal VpnReceiveLock? HeldLock;

    /// <summary>Il lucchetto l'aveva l'altra app: se poi il file non è più sul server, l'ha ricevuto lei e l'avviso l'ha dato lei.</summary>
    internal bool OtherAppHadIt { get; set; }

    /// <summary>Il lucchetto della ricezione lo tiene l'altra app (marshmelloVPN): si aspetta che finisca.</summary>
    public bool OtherAppReceiving { get; internal set; }

    public string Key => Record.Key;
    public VpnTransferDirection Direction => Record.Direction;
    public string Name => Record.Name;
    public string Peer => Record.PeerLabel;
    public long Size => Record.Size;
    public bool Legacy => Record.Legacy;
    public VpnTransferState State { get; internal set; }
    /// <summary>Con <see cref="VpnTransferState.Retrying"/>: perché e quando si riprova.</summary>
    public string? Problem { get; internal set; }
    public DateTimeOffset? RetryAt { get; internal set; }

    /// <summary>I byte arrivati (confermati più quelli dei pezzi in viaggio).</summary>
    public long Transferred => Math.Min(Size, Interlocked.Read(ref _confirmed) + Interlocked.Read(ref _inFlight));

    private DateTimeOffset _lastSample;

    /// <summary>Byte al secondo negli ultimi secondi.</summary>
    public double BytesPerSecond { get; private set; }

    /// <summary>La velocità a <paramref name="now"/>: 0 se da qualche secondo non arriva niente.</summary>
    public double SpeedAt(DateTimeOffset now) =>
        now - _lastSample > TimeSpan.FromSeconds(SpeedWindowSeconds) ? 0 : BytesPerSecond;

    /// <summary>Quanto manca alla velocità di adesso (null se non si sa).</summary>
    public TimeSpan? RemainingAt(DateTimeOffset now) => SpeedAt(now) is > 0 and var speed && State == VpnTransferState.Running
        ? TimeSpan.FromSeconds((Size - Transferred) / speed)
        : null;

    public bool CanPause => !Legacy && State is VpnTransferState.Queued or VpnTransferState.Running or VpnTransferState.Retrying;
    public bool CanResume => State == VpnTransferState.Paused;

    internal long Confirmed => Interlocked.Read(ref _confirmed);

    internal void SetConfirmed(long bytes)
    {
        Interlocked.Exchange(ref _confirmed, bytes);
        Interlocked.Exchange(ref _inFlight, 0);
    }

    internal void AddConfirmed(long bytes) => Interlocked.Add(ref _confirmed, bytes);

    internal void AddInFlight(long bytes) => Interlocked.Add(ref _inFlight, bytes);

    internal void Sample(DateTimeOffset now)
    {
        lock (_samples)
        {
            var bytes = Transferred;
            _samples.Enqueue((now, bytes));
            while (_samples.Count > 1 && now - _samples.Peek().At > TimeSpan.FromSeconds(SpeedWindowSeconds))
                _samples.Dequeue();
            _lastSample = now;
            var (at, first) = _samples.Peek();
            var seconds = (now - at).TotalSeconds;
            BytesPerSecond = seconds >= 0.5 ? Math.Max(0, (bytes - first) / seconds) : BytesPerSecond;
        }
    }

    internal void ResetSpeed()
    {
        lock (_samples)
            _samples.Clear();
        BytesPerSecond = 0;
    }
}

/// <summary>
/// I trasferimenti di file fra i PC (contratto «File fra i PC senza limite», rdpm-sync 1.4.0), senza interfaccia: la usano
/// Windows e Linux. Ogni file va a pezzi, più pezzi alla volta (<see cref="DefaultParallel"/>, da 1 a 8), con pausa,
/// ripresa e ripresa dopo un riavvio (lo stato si salva in <c>trasferimenti</c>). Con un server vecchio si usa la rotta di
/// prima, un'unica richiesta senza pausa.
/// <list type="bullet">
/// <item>Rete o 5xx: si riprova il pezzo da soli, con attese crescenti fino a un minuto, finché non si mette in pausa o si
/// annulla.</item>
/// <item>Invio: il server ha perso il caricamento (404): si ricomincia da capo una volta, dicendolo. File cambiato sul disco
/// (grandezza o data): si annulla e lo si dice.</item>
/// <item>Ricezione: <c>Range</c> su <c>/content</c> in un file <c>nome.part</c> nella cartella di arrivo; alla fine lo
/// SHA-256 si confronta con <c>X-File-Sha256</c>: se è diverso si riscarica tutto una volta, poi «File arrivato rovinato».</item>
/// <item>Ricezione e marshmelloVPN sullo stesso PC: riceve chi prende il lucchetto comune (<see cref="VpnReceiveLock"/>),
/// tenuto fino a <c>done</c> / <c>accept</c> compresi e lasciato in pausa. Se l'altra app ha già ritirato il file (404 prima
/// del primo byte, o dopo averla aspettata) la riga sparisce senza avvisi: l'avviso l'ha dato lei.</item>
/// </list>
/// Gli eventi arrivano da thread qualunque.
/// </summary>
public sealed class VpnTransferManager : IDisposable
{
    public const int DefaultParallel = 4;
    public const int MaxParallel = 8;
    public const long DefaultReceivePartSize = 8 * 1024 * 1024;

    /// <summary>Quanto spesso si avvisa dell'avanzamento (le righe dell'elenco).</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private readonly IVpnFileServer _server;
    private readonly string _folder;
    private readonly Func<int> _parallel;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<string> _log;
    private readonly long _receivePartSize;
    private readonly string _locks;
    private readonly List<VpnTransfer> _transfers = [];
    private bool _disposed;
    private int _hashesComputed;

    /// <summary>Quante impronte di file ricevuti sono state calcolate (per le prove).</summary>
    internal int HashesComputed => Volatile.Read(ref _hashesComputed);

    /// <param name="server">Le chiamate al server (di solito <see cref="VpnFileServer"/> su <see cref="SyncService"/>).</param>
    /// <param name="folder">Dove si salva lo stato dei trasferimenti; predefinita <c>trasferimenti</c> nei dati dell'app.</param>
    /// <param name="parallel">Quanti pezzi alla volta, letto a ogni partenza (da 1 a 8; predefinito 4).</param>
    /// <param name="now">L'orologio (velocità e attese).</param>
    /// <param name="delay">Le attese fra un tentativo e l'altro (prove: senza aspettare davvero).</param>
    /// <param name="log">Righe per il registro.</param>
    /// <param name="receivePartSize">La grandezza dei pezzi scaricati (prove: piccola).</param>
    /// <param name="receiveLocks">La cartella dei lucchetti delle ricezioni, comune con marshmelloVPN; predefinita
    /// <see cref="VpnReceiveLock.DefaultFolder"/> (prove: una cartella provvisoria).</param>
    public VpnTransferManager(IVpnFileServer server, string? folder = null, Func<int>? parallel = null,
        Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null,
        long receivePartSize = DefaultReceivePartSize, string? receiveLocks = null)
    {
        _locks = receiveLocks ?? VpnReceiveLock.DefaultFolder;
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _folder = folder ?? Path.Combine(AppPaths.DataFolder, "trasferimenti");
        _parallel = parallel ?? (() => DefaultParallel);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
        _log = log ?? (line => AppLog.Default?.Info(line));
        _receivePartSize = receivePartSize > 0 ? receivePartSize : DefaultReceivePartSize;
    }

    /// <summary>Stato o avanzamento cambiati (l'avanzamento al massimo ogni <see cref="ProgressInterval"/>).</summary>
    public event Action<VpnTransfer>? Changed;

    /// <summary>Una riga per l'utente: inviato, ricominciato da capo, errori.</summary>
    public event Action<VpnTransfer, string>? Notice;

    /// <summary>
    /// Un file in arrivo è salvato (il percorso è il secondo argomento): al posto di <see cref="Notice"/>, perché l'avviso è
    /// un fumetto o una notifica del desktop che apre la cartella.
    /// </summary>
    public event Action<VpnTransfer, string>? Received;

    /// <summary>Il trasferimento è finito (bene o male) o annullato: esce dall'elenco.</summary>
    public event Action<VpnTransfer>? Removed;

    public IReadOnlyList<VpnTransfer> Transfers
    {
        get { lock (_transfers) return [.. _transfers]; }
    }

    /// <summary>
    /// Vero se qualche file sta andando o venendo (anche in attesa di riprovare o al controllo finale): l'aggiornamento
    /// automatico aspetta. Quelli in pausa no: dopo il riavvio restano in pausa come prima.
    /// </summary>
    public bool AnyActive
    {
        get
        {
            lock (_transfers)
                return _transfers.Any(t => t.State != VpnTransferState.Paused);
        }
    }

    /// <summary>Vero se il file in arrivo <paramref name="fileId"/> è già nell'elenco (anche ripreso dopo un riavvio).</summary>
    public bool Knows(string fileId)
    {
        lock (_transfers)
            return _transfers.Any(t => t.Direction == VpnTransferDirection.Receive && t.Record.FileId == fileId);
    }

    /// <summary>Rilegge i trasferimenti salvati (all'avvio) e riprende quelli che non erano in pausa.</summary>
    public void Load()
    {
        if (!Directory.Exists(_folder))
            return;
        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            VpnTransferRecord? r;
            try
            {
                r = JsonSerializer.Deserialize<VpnTransferRecord>(File.ReadAllText(path), Json);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _log("Trasferimento salvato non leggibile (" + Path.GetFileName(path) + "): " + ex.Message);
                continue;
            }
            if (r is null || r.Key.Length == 0 || Path.GetFileNameWithoutExtension(path) != r.Key)
                continue;
            lock (_transfers)
            {
                if (_transfers.Any(t => t.Key == r.Key))
                    continue;
            }
            var t = new VpnTransfer(r, r.Paused ? VpnTransferState.Paused : VpnTransferState.Queued);
            t.SetConfirmed(Math.Clamp(r.Done, 0, r.Size));
            Add(t, start: !r.Paused);
        }
    }

    /// <summary>Comincia a mandare il file <paramref name="path"/> al PC <paramref name="to"/>.</summary>
    /// <exception cref="IOException">Il file non si legge.</exception>
    public VpnTransfer Send(string to, string toLabel, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Il file scelto non esiste più.", path);
        var r = new VpnTransferRecord
        {
            Key = Guid.NewGuid().ToString("N"), Direction = VpnTransferDirection.Send, Peer = to,
            PeerLabel = string.IsNullOrWhiteSpace(toLabel) ? to : toLabel, Name = info.Name, Size = info.Length,
            Path = info.FullName, LastWriteUtc = info.LastWriteTimeUtc,
        };
        var t = new VpnTransfer(r, VpnTransferState.Queued);
        Save(r);
        Add(t, start: true);
        return t;
    }

    /// <summary>Comincia a scaricare il file in arrivo <paramref name="file"/> in <paramref name="folder"/>.</summary>
    /// <returns>
    /// Il trasferimento (quello che c'era già, se lo si sta scaricando); null se il lucchetto della ricezione
    /// (<see cref="VpnReceiveLock"/>) lo tiene l'altra app, che sta già ricevendo quel file: niente da fare, si riprova al
    /// giro dopo.
    /// </returns>
    public VpnTransfer? Receive(IncomingFile file, string folder)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (_transfers)
        {
            if (_transfers.FirstOrDefault(t => t.Direction == VpnTransferDirection.Receive && t.Record.FileId == file.Id) is { } known)
                return known;
        }
        if (VpnReceiveLock.TryTake(_locks, file.Id) is not { } held)
        {
            _log("File: «" + file.FileName + "» lo sta ricevendo l'altra app: lo salto.");
            return null;
        }
        var r = new VpnTransferRecord
        {
            Key = Guid.NewGuid().ToString("N"), Direction = VpnTransferDirection.Receive, Peer = file.From, PeerLabel = file.From,
            Name = file.FileName, Size = file.Size, FileId = file.Id, Folder = folder, PartSize = _receivePartSize,
        };
        var t = new VpnTransfer(r, VpnTransferState.Queued) { HeldLock = held }; // lo tiene il lavoro che parte adesso, fino a done
        Save(r);
        Add(t, start: true);
        return t;
    }

    /// <summary>Pausa: niente pezzi nuovi, quelli in viaggio si interrompono. Resta in pausa anche dopo un riavvio.</summary>
    public void Pause(VpnTransfer t)
    {
        if (!t.CanPause)
            return;
        t.Record.Paused = true;
        Save(t.Record);
        t.Cts?.Cancel();
        if (t.Run is null || t.Run.IsCompleted)
            SetState(t, VpnTransferState.Paused);
    }

    /// <summary>Riprendi: chiede al server che cosa ha e manda (o scarica) solo i pezzi che mancano.</summary>
    public void Resume(VpnTransfer t)
    {
        if (t.State != VpnTransferState.Paused || t.Canceling)
            return;
        t.Record.Paused = false;
        Save(t.Record);
        SetState(t, VpnTransferState.Queued);
        if (t.Run is { IsCompleted: false } stopping)
        {
            // La pausa sta ancora finendo (salva il punto a cui era): si riparte appena ha finito.
            stopping.ContinueWith(_ =>
            {
                if (!t.Record.Paused && !t.Canceling)
                    Start(t);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return;
        }
        Start(t);
    }

    /// <summary>
    /// Annulla: si ferma, e chi invia cancella il caricamento sul server (<c>DELETE</c>). Chi riceve rifiuta il file
    /// («Rifiuta»): cancella il file parziale e lo rifiuta sul server, che non lo propone più.
    /// </summary>
    public async Task CancelAsync(VpnTransfer t)
    {
        if (t.Canceling)
            return;
        t.Canceling = true;
        t.Cts?.Cancel();
        if (t.Run is { } run)
        {
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // si aspetta solo che si fermi, comunque finisca
            }
        }
        if (t.Direction == VpnTransferDirection.Send)
            await CancelOnServerAsync(t).ConfigureAwait(false);
        else
        {
            DeletePart(t.Record);
            await RejectOnServerAsync(t).ConfigureAwait(false);
        }
        Remove(t);
    }

    /// <summary>Aspetta che il trasferimento si fermi (finito, in pausa o annullato). Per le prove.</summary>
    public async Task WaitAsync(VpnTransfer t)
    {
        while (t.Run is { } run)
        {
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            if (ReferenceEquals(run, t.Run))
                return;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var t in Transfers)
            t.Cts?.Cancel(); // lo stato è già salvato: al prossimo avvio si riprende
    }

    // --- Il lavoro ---

    private void Add(VpnTransfer t, bool start)
    {
        lock (_transfers)
            _transfers.Add(t);
        Changed?.Invoke(t);
        if (start)
            Start(t);
    }

    private void Start(VpnTransfer t)
    {
        if (_disposed)
        {
            Interlocked.Exchange(ref t.HeldLock, null)?.Dispose(); // chiusura: il file lo può ricevere l'altra app
            return;
        }
        if (t.Run is { IsCompleted: false })
            return;
        var cts = new CancellationTokenSource();
        t.Cts = cts;
        t.Run = Task.Run(() => RunAsync(t, cts.Token));
    }

    private async Task RunAsync(VpnTransfer t, CancellationToken ct)
    {
        var held = Interlocked.Exchange(ref t.HeldLock, null);
        try
        {
            // Ripresa, ripartenza o riavvio: il lucchetto si riprende qui (in pausa o fermo non lo si tiene).
            if (t.Direction == VpnTransferDirection.Receive)
                held ??= await TakeLockAsync(t, ct).ConfigureAwait(false);
            SetState(t, VpnTransferState.Running);
            t.ResetSpeed();
            if (t.Direction == VpnTransferDirection.Send)
                await RunSendAsync(t, ct).ConfigureAwait(false);
            else
                await RunReceiveAsync(t, ct).ConfigureAwait(false); // fino a done compreso: solo dopo l'altra app può riprenderlo
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!t.Canceling)
            {
                t.Record.Done = t.Legacy ? 0 : t.Confirmed;
                t.SetConfirmed(t.Record.Done);
                Save(t.Record);
                SetState(t, t.Record.Paused ? VpnTransferState.Paused : VpnTransferState.Queued);
            }
        }
        catch (FileChangedException)
        {
            await CancelOnServerAsync(t).ConfigureAwait(false);
            Fail(t, VpnTransferText.FileChanged(t.Name));
        }
        catch (InvalidOperationException ex) when (!t.Legacy)
        {
            // Senza accesso all'account (uscito, o la password salvata non vale più): si tiene il punto a cui era arrivato,
            // in pausa, e lo si riprende dopo l'accesso.
            t.Record.Paused = true;
            t.Record.Done = t.Confirmed;
            Save(t.Record);
            SetState(t, VpnTransferState.Paused);
            _log("File: «" + t.Name + "» in pausa: " + ex.Message);
            Notice?.Invoke(t, VpnTransferText.PausedSignedOut(t.Name, ex.Message));
        }
        catch (Exception ex) when (Expected(ex))
        {
            await GiveUpAsync(t).ConfigureAwait(false);
            Fail(t, t.Direction == VpnTransferDirection.Send ? VpnFileModel.SendError(ex) : VpnFileModel.ReceiveError(ex));
        }
        catch (Exception ex) when (_disposed || t.Canceling)
        {
            // Chiusura dell'app o annullamento: lo stato salvato resta com'è (si riprende al prossimo avvio).
            _log("File: «" + t.Name + "» fermato: " + ex.Message);
        }
        catch (Exception ex)
        {
            // Un errore che non ci si aspetta non deve lasciare una riga ferma per sempre: si dice e si toglie dall'elenco.
            _log("File: errore inatteso con «" + t.Name + "»: " + ex);
            await GiveUpAsync(t).ConfigureAwait(false);
            Fail(t, (t.Direction == VpnTransferDirection.Send ? "Invio non riuscito: " : "Download non riuscito: ") + ex.Message);
        }
        finally
        {
            held?.Dispose();
        }
    }

    /// <summary>Ogni quanto si riprova il lucchetto che tiene l'altra app.</summary>
    internal static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Il lucchetto di una ricezione che riparte (ripresa, riavvio): se lo tiene l'altra app, che l'ha preso mentre questa
    /// era in pausa o chiusa, si aspetta che lo lasci, dicendolo nell'elenco. Poi si riparte dai pezzi che c'erano.
    /// </summary>
    private async Task<VpnReceiveLock> TakeLockAsync(VpnTransfer t, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (VpnReceiveLock.TryTake(_locks, t.Record.FileId!) is { } held)
                    return held;
                if (!t.OtherAppReceiving)
                {
                    _log("File: «" + t.Name + "» lo sta ricevendo l'altra app: aspetto che finisca.");
                    t.OtherAppHadIt = true;
                    t.OtherAppReceiving = true;
                    SetState(t, VpnTransferState.Queued);
                }
                await _delay(LockRetry, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            t.OtherAppReceiving = false;
        }
    }

    /// <summary>
    /// Un trasferimento che non riesce non lascia avanzi: l'invio a metà si cancella sul server (non occupa spazio né un posto
    /// fra i file in attesa fino alla scadenza), il file parziale in arrivo si cancella dal disco.
    /// </summary>
    private async Task GiveUpAsync(VpnTransfer t)
    {
        if (t.Direction == VpnTransferDirection.Send)
            await CancelOnServerAsync(t).ConfigureAwait(false);
        else
            DeletePart(t.Record);
    }

    // --- Invio ---

    private async Task RunSendAsync(VpnTransfer t, CancellationToken ct)
    {
        var r = t.Record;
        // Con complete già chiesto il file sul disco non conta più (il server ha tutti i pezzi): si conferma e basta.
        if (!r.Completing && !Unchanged(r))
        {
            await CancelOnServerAsync(t).ConfigureAwait(false);
            Fail(t, VpnTransferText.FileChanged(r.Name));
            return;
        }
        if (r.Legacy)
        {
            await SendWholeAsync(t, ct).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            try
            {
                long partSize, parts;
                IReadOnlyCollection<long> received;
                if (r.UploadId is null)
                {
                    VpnUploadInfo info;
                    try
                    {
                        info = await RetryAsync(t, c => _server.StartUploadAsync(r.Peer, r.Name, r.Size, c), ct).ConfigureAwait(false);
                    }
                    catch (SyncServerException ex) when (VpnFileTransferClient.IsUnknownRoute(ex))
                    {
                        r.Legacy = true; // server di prima: un'unica richiesta, come prima
                        Save(r);
                        Changed?.Invoke(t);
                        await SendWholeAsync(t, ct).ConfigureAwait(false);
                        return;
                    }
                    r.UploadId = info.Id;
                    Save(r);
                    (partSize, parts, received) = (info.PartSize, info.Parts, []);
                }
                else
                {
                    var status = await RetryAsync(t, c => _server.GetUploadAsync(r.UploadId, c), ct).ConfigureAwait(false);
                    (partSize, parts, received) = (status.PartSize, status.Parts >= 0 ? status.Parts : Count(r.Size, status.PartSize),
                        status.Received);
                }
                var id = r.UploadId;
                // Complete già chiesto (l'app si era fermata prima della risposta): niente pezzi, si richiede complete, che
                // risponde di nuovo 201; se invece mancano pezzi lo dice lui (parts_missing).
                if (!r.Completing)
                    await SendPartsAsync(t, id, partSize, parts, received, ct).ConfigureAwait(false);
                else
                {
                    t.SetConfirmed(r.Size); // complete si chiede solo dopo aver mandato tutti i pezzi
                    Progress(t, force: true);
                }
                for (var round = 0; ; round++)
                {
                    if (!r.Completing && !Unchanged(r))
                    {
                        await CancelOnServerAsync(t).ConfigureAwait(false);
                        Fail(t, VpnTransferText.FileChanged(r.Name));
                        return;
                    }
                    SetState(t, VpnTransferState.Checking);
                    if (!r.Completing)
                    {
                        r.Completing = true; // prima della richiesta: la risposta si può perdere, il complete no
                        Save(r);
                    }
                    try
                    {
                        await RetryAsync(t, async c =>
                        {
                            await _server.CompleteUploadAsync(id, c).ConfigureAwait(false);
                            return true;
                        }, ct, VpnTransferState.Checking).ConfigureAwait(false);
                        break;
                    }
                    catch (SyncServerException ex) when (ex.Code == "parts_missing" && round < 3)
                    {
                        // Solo questa risposta fa rimandare dei pezzi: il caricamento è ancora aperto.
                        r.Completing = false;
                        Save(r);
                        if (!Unchanged(r))
                        {
                            await CancelOnServerAsync(t).ConfigureAwait(false);
                            Fail(t, VpnTransferText.FileChanged(r.Name));
                            return;
                        }
                        SetState(t, VpnTransferState.Running);
                        var status = await RetryAsync(t, c => _server.GetUploadAsync(id, c), ct).ConfigureAwait(false);
                        await SendPartsAsync(t, id, status.PartSize, parts, status.Received, ct).ConfigureAwait(false);
                    }
                }
                Finish(t, VpnFileModel.SentText(r.PeerLabel, r.Name));
                return;
            }
            catch (SyncServerException ex) when (ex.Code == "upload_not_found" && r.Completing)
            {
                // Dopo complete il server toglie il file quando il destinatario l'ha ritirato (o rifiutato, o è scaduto):
                // non si ricomincia, si dice che probabilmente è arrivato.
                Finish(t, VpnTransferText.ProbablyReceived(r.PeerLabel, r.Name));
                return;
            }
            catch (SyncServerException ex) when (ex.Code == "upload_not_found" && !r.Restarted)
            {
                // Il server l'ha scaduto (o non c'è più): si ricomincia da capo, una volta sola, dicendolo.
                r.Restarted = true;
                r.UploadId = null;
                Save(r);
                t.SetConfirmed(0);
                Notice?.Invoke(t, VpnTransferText.StartedOver(r.Name));
                _log("File: il server non aveva più il caricamento di «" + r.Name + "», ricomincio da capo.");
            }
        }
    }

    private async Task SendPartsAsync(VpnTransfer t, string id, long partSize, long parts, IReadOnlyCollection<long> received,
        CancellationToken ct)
    {
        var r = t.Record;
        var have = received.Where(i => i >= 0 && i < parts).ToHashSet();
        t.SetConfirmed(have.Sum(i => PartLength(r.Size, partSize, i)));
        Progress(t, force: true);
        var queue = new ConcurrentQueue<long>(Enumerable.Range(0, checked((int)parts)).Select(i => (long)i).Where(i => !have.Contains(i)));
        if (queue.IsEmpty)
            return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var handle = File.OpenHandle(r.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.Asynchronous);
        var closed = false;
        async Task Worker()
        {
            var buffer = new byte[partSize];
            while (!closed && queue.TryDequeue(out var index))
            {
                var length = (int)PartLength(r.Size, partSize, index);
                var data = buffer.AsMemory(0, length);
                var got = 0;
                while (got < length)
                {
                    var n = await RandomAccess.ReadAsync(handle, data[got..], index * partSize + got, stop.Token).ConfigureAwait(false);
                    if (n == 0)
                        throw new FileChangedException();
                    got += n;
                }
                var sha = Convert.ToHexString(SHA256.HashData(data.Span)).ToLowerInvariant();
                long sent = 0;
                try
                {
                    await RetryAsync(t, async c =>
                    {
                        t.AddInFlight(-Interlocked.Exchange(ref sent, 0));
                        await _server.PutPartAsync(id, index, data, sha, n =>
                        {
                            Interlocked.Add(ref sent, n);
                            t.AddInFlight(n);
                            Progress(t);
                        }, c).ConfigureAwait(false);
                        return true;
                    }, stop.Token).ConfigureAwait(false);
                }
                catch (SyncServerException ex) when (ex.Code == "upload_closed")
                {
                    // Già completo (un complete andato a buon fine, la risposta persa): niente altri pezzi, resta solo
                    // complete, che risponde di nuovo 201. Non si rimanda niente.
                    closed = true;
                }
                finally
                {
                    t.AddInFlight(-Interlocked.Exchange(ref sent, 0));
                }
                if (!closed)
                    t.AddConfirmed(length);
                Progress(t);
            }
        }
        await RunWorkersAsync(Workers(queue.Count), Worker, stop).ConfigureAwait(false);
    }

    private async Task SendWholeAsync(VpnTransfer t, CancellationToken ct)
    {
        var r = t.Record;
        t.SetConfirmed(0);
        Changed?.Invoke(t);
        await using var file = new FileStream(r.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            81920, FileOptions.Asynchronous);
        await _server.SendWholeAsync(r.Peer, r.Name, file, n =>
        {
            t.AddInFlight(n);
            Progress(t);
        }, ct).ConfigureAwait(false);
        Finish(t, VpnFileModel.SentText(r.PeerLabel, r.Name));
    }

    /// <summary>
    /// <c>DELETE</c> del caricamento. Il server aspetta i pezzi in scrittura e un <c>complete</c> in corso, quindi il limite
    /// è quello lungo del client (<see cref="VpnFileTransferClient.CloseTimeout"/>, almeno 30 minuti). Un 409 vuol dire che il
    /// file è già pronto per il destinatario: non si può più annullare, e lo si dice.
    /// </summary>
    private async Task CancelOnServerAsync(VpnTransfer t)
    {
        var r = t.Record;
        if (r.UploadId is not { } id)
            return;
        try
        {
            await _server.CancelUploadAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            var message = VpnTransferText.AlreadyReady(r.PeerLabel, r.Name);
            _log("File: " + message);
            Notice?.Invoke(t, message);
        }
        catch (SyncServerException ex) when (ex.Code == "upload_not_found")
        {
            _log("File: «" + r.Name + "» non era più sul server: niente da annullare.");
        }
        catch (Exception ex) when (Expected(ex) || ex is OperationCanceledException)
        {
            // Non raggiungibile: il server lo cancella da sé dopo i giorni di conservazione.
            _log("File: annullamento di «" + r.Name + "» non arrivato al server: " + ex.Message);
        }
    }

    /// <summary>«Rifiuta» di un file in arrivo: il server lo toglie e non lo propone più.</summary>
    private async Task RejectOnServerAsync(VpnTransfer t)
    {
        var r = t.Record;
        if (r.FileId is not { } id || r.SavedPath is not null)
            return; // già salvato: non c'è più niente da rifiutare
        try
        {
            await _server.RejectAsync(id, CancellationToken.None).ConfigureAwait(false);
            _log("File: «" + r.Name + "» da " + r.PeerLabel + " rifiutato.");
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            _log("File: «" + r.Name + "» non era più sul server: niente da rifiutare.");
        }
        catch (Exception ex) when (Expected(ex) || ex is OperationCanceledException)
        {
            var message = VpnTransferText.RejectNotSent(r.Name);
            _log("File: " + message + " (" + ex.Message + ")");
            Notice?.Invoke(t, message);
        }
    }

    private static bool Unchanged(VpnTransferRecord r)
    {
        if (r.Path is null)
            return false;
        var info = new FileInfo(r.Path);
        return info.Exists && info.Length == r.Size && info.LastWriteTimeUtc == r.LastWriteUtc;
    }

    // --- Ricezione ---

    private async Task RunReceiveAsync(VpnTransfer t, CancellationToken ct)
    {
        var r = t.Record;
        var fileId = r.FileId!;
        if (r.SavedPath is { } already)
        {
            await DoneAsync(t, fileId, ct).ConfigureAwait(false);
            FinishReceived(t, already);
            return;
        }
        if (r.Legacy)
        {
            await AcceptWholeAsync(t, ct).ConfigureAwait(false);
            return;
        }
        if (r.PartSize <= 0)
            r.PartSize = _receivePartSize;
        while (true)
        {
            var parts = Count(r.Size, r.PartSize);
            var received = Bits.Read(r.Received, parts);
            if (r.PartPath is null || !File.Exists(r.PartPath))
            {
                r.PartPath = NewPartFile(r.Folder!, r.Name, r.Size);
                received = new bool[parts];
                r.Received = Bits.Write(received);
                Save(r);
            }
            t.SetConfirmed(Enumerable.Range(0, received.Length).Where(i => received[i]).Sum(i => PartLength(r.Size, r.PartSize, i)));
            Progress(t, force: true);
            try
            {
                await ReceivePartsAsync(t, received, ct).ConfigureAwait(false);
            }
            catch (SyncServerException ex) when (VpnFileTransferClient.IsUnknownRoute(ex))
            {
                DeletePart(r); // server di prima: un'unica richiesta, come prima
                r.Legacy = true;
                Save(r);
                Changed?.Invoke(t);
                await AcceptWholeAsync(t, ct).ConfigureAwait(false);
                return;
            }
            catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound && (t.OtherAppHadIt || !AnyReceived(r, received)))
            {
                // Nessun byte arrivato, o il lucchetto l'aveva l'altra app: l'ha ritirato lei (anche fra l'elenco e il
                // lucchetto), e l'avviso l'ha dato lei.
                DeletePart(r);
                Vanish(t, ex);
                return;
            }

            // Senza X-File-Sha256 (file arrivati sul server prima della 1.4.0) non si calcola niente: non c'è con cosa confrontare.
            if (r.Sha256 is { Length: > 0 } expected)
            {
                SetState(t, VpnTransferState.Checking);
                Interlocked.Increment(ref _hashesComputed);
                string actual;
                await using (var fs = new FileStream(r.PartPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                if (actual != expected)
                {
                    if (!r.Redownloaded)
                    {
                        // Si riscarica tutto, una volta.
                        _log("File: «" + r.Name + "» arrivato con un'impronta diversa, lo riscarico tutto.");
                        r.Redownloaded = true;
                        r.Received = Bits.Write(new bool[parts]);
                        Save(r);
                        SetState(t, VpnTransferState.Running);
                        continue;
                    }
                    DeletePart(r);
                    Fail(t, VpnTransferText.Corrupt(r.Name, r.PeerLabel));
                    return;
                }
            }
            r.SavedPath = VpnFileTransferClient.MoveToUniqueName(r.PartPath!, r.Folder!, VpnFileTransferClient.SafeLocalName(r.Name));
            r.PartPath = null;
            Save(r);
            await DoneAsync(t, fileId, ct).ConfigureAwait(false);
            FinishReceived(t, r.SavedPath);
            return;
        }
    }

    private async Task ReceivePartsAsync(VpnTransfer t, bool[] received, CancellationToken ct)
    {
        var r = t.Record;
        var partSize = r.PartSize;
        var queue = new ConcurrentQueue<int>(Enumerable.Range(0, received.Length).Where(i => !received[i]));
        if (queue.IsEmpty)
            return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var handle = File.OpenHandle(r.PartPath!, FileMode.Open, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
        async Task Worker()
        {
            var buffer = new byte[partSize];
            while (queue.TryDequeue(out var index))
            {
                var length = (int)PartLength(r.Size, partSize, index);
                var data = buffer.AsMemory(0, length);
                long got = 0;
                string? sha;
                try
                {
                    sha = await RetryAsync(t, c =>
                    {
                        t.AddInFlight(-Interlocked.Exchange(ref got, 0));
                        return _server.ReadRangeAsync(r.FileId!, index * partSize, data, n =>
                        {
                            Interlocked.Add(ref got, n);
                            t.AddInFlight(n);
                            Progress(t);
                        }, c);
                    }, stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    t.AddInFlight(-Interlocked.Exchange(ref got, 0));
                }
                await RandomAccess.WriteAsync(handle, data, index * partSize, stop.Token).ConfigureAwait(false);
                lock (r)
                {
                    received[index] = true;
                    if (sha is { Length: > 0 })
                        r.Sha256 = sha;
                    r.Received = Bits.Write(received);
                }
                Save(r);
                t.AddConfirmed(length);
                Progress(t);
            }
        }
        await RunWorkersAsync(Workers(queue.Count), Worker, stop).ConfigureAwait(false);
        RandomAccess.FlushToDisk(handle);
    }

    private async Task AcceptWholeAsync(VpnTransfer t, CancellationToken ct)
    {
        var r = t.Record;
        t.SetConfirmed(0);
        var file = new IncomingFile(r.FileId!, r.Peer, r.Name, r.Size, DateTimeOffset.MinValue);
        string saved;
        try
        {
            saved = await _server.AcceptWholeAsync(file, r.Folder!, n =>
            {
                t.AddInFlight(n);
                Progress(t);
            }, ct).ConfigureAwait(false);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            Vanish(t, ex); // ritirato dall'altra app (o scaduto): accept lo toglie dal server già alla prima richiesta
            return;
        }
        FinishReceived(t, saved);
    }

    private static bool AnyReceived(VpnTransferRecord r, bool[] received)
    {
        lock (r)
            return received.Any(x => x);
    }

    /// <summary>Il file non è più sul server e l'avviso l'ha già dato l'altra app: la riga sparisce senza dire niente.</summary>
    private void Vanish(VpnTransfer t, SyncServerException ex)
    {
        _log("File: «" + t.Name + "» non è più sul server (" + ex.Code + "), probabilmente ricevuto dall'altra app: lo tolgo senza avvisi.");
        Remove(t);
    }

    /// <summary><c>done</c> al server: il file è salvato, quindi un errore non lo toglie (il server lo scade da sé).</summary>
    private async Task DoneAsync(VpnTransfer t, string fileId, CancellationToken ct)
    {
        SetState(t, VpnTransferState.Checking);
        try
        {
            await RetryAsync(t, async c =>
            {
                await _server.DoneAsync(fileId, c).ConfigureAwait(false);
                return true;
            }, ct, VpnTransferState.Checking).ConfigureAwait(false);
        }
        catch (SyncServerException ex)
        {
            _log("File: conferma di «" + t.Name + "» al server non riuscita (" + ex.Code + "): " + ex.Message);
        }
    }

    /// <summary>Un file <c>nome.part</c> nuovo nella cartella di arrivo, lungo quanto il file (i pezzi vanno al loro posto).</summary>
    private static string NewPartFile(string folder, string name, long size)
    {
        Directory.CreateDirectory(folder);
        var safe = VpnFileTransferClient.SafeLocalName(name);
        var stem = Path.GetFileNameWithoutExtension(safe);
        var ext = Path.GetExtension(safe);
        for (var n = 0; n < 1000; n++)
        {
            var candidate = Path.Combine(folder, (n == 0 ? safe : $"{stem} ({n}){ext}") + ".part");
            try
            {
                using var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.SetLength(size);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
            }
        }
        throw new IOException("Non trovo un nome libero nella cartella scelta.");
    }

    private static void DeletePart(VpnTransferRecord r)
    {
        if (r.PartPath is not { } part)
            return;
        try
        {
            File.Delete(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        r.PartPath = null;
    }

    // --- Comune ---

    /// <summary>
    /// Ripete <paramref name="call"/> finché va: rete giù, 5xx (non 507) o un pezzo rovinato in viaggio si riprovano da soli
    /// con attese crescenti (1, 2, 4… fino a 60 s), senza fine finché non si mette in pausa o si annulla.
    /// </summary>
    private async Task<T> RetryAsync<T>(VpnTransfer t, Func<CancellationToken, Task<T>> call, CancellationToken ct,
        VpnTransferState working = VpnTransferState.Running)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await call(ct).ConfigureAwait(false);
                if (t.State == VpnTransferState.Retrying)
                {
                    t.Problem = null;
                    t.RetryAt = null;
                    SetState(t, working);
                }
                return result;
            }
            catch (Exception ex) when (Transient(ex) && !ct.IsCancellationRequested)
            {
                var wait = Backoff(attempt);
                t.Problem = ex is SyncServerException { Code: "part_corrupt" } ? "Un pezzo è arrivato rovinato" : VpnTransferText.Problem(ex);
                t.RetryAt = _now() + wait;
                SetState(t, VpnTransferState.Retrying);
                await _delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>1, 2, 4, 8, 16, 32 s, poi sempre 60.</summary>
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(attempt >= 6 ? 60 : 1 << attempt);

    private static bool Transient(Exception ex) => ex switch
    {
        SyncUnreachableException or HttpRequestException => true,
        SyncServerException s => s.Code == "part_corrupt" || ((int)s.Status >= 500 && s.Status != HttpStatusCode.InsufficientStorage),
        _ => false,
    };

    private static bool Expected(Exception ex) =>
        ex is SyncServerException or SyncUnreachableException or HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException;

    private int Workers(int pending) => Math.Max(1, Math.Min(pending, Math.Clamp(_parallel(), 1, MaxParallel)));

    /// <summary>Fa girare i lavoratori; al primo errore vero si fermano tutti e l'errore arriva a chi chiama.</summary>
    private static async Task RunWorkersAsync(int count, Func<Task> worker, CancellationTokenSource stop)
    {
        var tasks = Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            try
            {
                await worker().ConfigureAwait(false);
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        })).ToList();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Il primo errore che non è l'arresto degli altri.
            var real = tasks.Where(x => x.IsFaulted).Select(x => x.Exception!.InnerException!)
                .FirstOrDefault(e => e is not OperationCanceledException);
            if (real is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(real);
            throw;
        }
    }

    private static long Count(long size, long partSize) => partSize <= 0 ? 0 : size / partSize + (size % partSize == 0 ? 0 : 1);

    private static long PartLength(long size, long partSize, long index) => Math.Min(partSize, size - index * partSize);

    private void SetState(VpnTransfer t, VpnTransferState state)
    {
        t.State = state;
        if (state != VpnTransferState.Retrying)
        {
            t.Problem = null;
            t.RetryAt = null;
        }
        Changed?.Invoke(t);
    }

    private void Progress(VpnTransfer t, bool force = false)
    {
        var now = _now();
        lock (t)
        {
            if (!force && now - t.LastNotify < ProgressInterval)
                return;
            t.LastNotify = now;
        }
        t.Sample(now); // la velocità si misura a ogni avviso, non a ogni blocco da 64 KB
        Changed?.Invoke(t);
    }

    private void Finish(VpnTransfer t, string message)
    {
        _log("File: " + message);
        Notice?.Invoke(t, message);
        Remove(t);
    }

    /// <summary>Un file in arrivo è salvato: un solo avviso, <see cref="Received"/>.</summary>
    private void FinishReceived(VpnTransfer t, string path)
    {
        _log("File: «" + t.Name + "» da " + t.Peer + " salvato in " + path);
        Received?.Invoke(t, path);
        Remove(t);
    }

    private void Fail(VpnTransfer t, string message)
    {
        _log("File: «" + t.Name + "»: " + message);
        Notice?.Invoke(t, message);
        Remove(t);
    }

    private void Remove(VpnTransfer t)
    {
        try
        {
            File.Delete(RecordPath(t.Key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        bool removed;
        lock (_transfers)
            removed = _transfers.Remove(t);
        if (removed)
            Removed?.Invoke(t);
    }

    private string RecordPath(string key) => Path.Combine(_folder, key + ".json");

    /// <summary>Salva lo stato (scrittura atomica). Un errore del disco non ferma il trasferimento: si perde solo la ripresa.</summary>
    private void Save(VpnTransferRecord r)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            var path = RecordPath(r.Key);
            lock (r) // più pezzi finiscono insieme: una scrittura alla volta
            {
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(r, Json));
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log("File: stato del trasferimento di «" + r.Name + "» non salvato: " + ex.Message);
        }
    }

    /// <summary>Il file da mandare è più corto di prima mentre lo si legge.</summary>
    private sealed class FileChangedException() : IOException("Il file è cambiato mentre lo inviavo.");

    /// <summary>I pezzi scaricati, un bit per pezzo.</summary>
    private static class Bits
    {
        public static bool[] Read(string? text, long count)
        {
            var bits = new bool[count];
            if (string.IsNullOrEmpty(text))
                return bits;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(text);
            }
            catch (FormatException)
            {
                return bits;
            }
            for (var i = 0; i < count && i / 8 < bytes.Length; i++)
                bits[i] = (bytes[i / 8] & (1 << (i % 8))) != 0;
            return bits;
        }

        public static string Write(bool[] bits)
        {
            var bytes = new byte[(bits.Length + 7) / 8];
            for (var i = 0; i < bits.Length; i++)
                if (bits[i])
                    bytes[i / 8] |= (byte)(1 << (i % 8));
            return Convert.ToBase64String(bytes);
        }
    }
}

/// <summary>Testi italiani dei trasferimenti (uguali su Windows e Linux).</summary>
public static class VpnTransferText
{
    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");

    public static string Title => "Trasferimenti";

    /// <summary>«a PC-AZIENDA» o «da PC-AZIENDA».</summary>
    public static string PeerText(VpnTransfer t) => (t.Direction == VpnTransferDirection.Send ? "a " : "da ") + t.Peer;

    /// <summary>La riga sotto la barra: quanto, velocità e tempo che manca, o lo stato.</summary>
    public static string Status(VpnTransfer t, DateTimeOffset now)
    {
        var amount = VpnFileModel.FormatSize(t.Transferred) + " di " + VpnFileModel.FormatSize(t.Size);
        if (t.OtherAppReceiving)
            return OtherAppText + " · " + amount;
        return t.State switch
        {
            VpnTransferState.Queued => "In attesa · " + amount,
            VpnTransferState.Paused => "In pausa · " + amount,
            VpnTransferState.Retrying => (t.Problem ?? "Il server non risponde") + ": riprovo"
                + (t.RetryAt is { } at && at > now ? " fra " + Math.Max(1, (int)Math.Ceiling((at - now).TotalSeconds)) + " s" : "")
                + " · " + amount,
            VpnTransferState.Checking => t.Direction == VpnTransferDirection.Send ? "Il server controlla il file…" : "Controllo del file…",
            _ => amount + (t.SpeedAt(now) is > 0 and var speed ? " · " + Speed(speed) : "")
                 + (t.RemainingAt(now) is { } left ? " · " + Left(left) : "")
                 + (t.Legacy ? " · server vecchio: senza pausa" : ""),
        };
    }

    public static string Speed(double bytesPerSecond) => VpnFileModel.FormatSize((long)bytesPerSecond) + "/s";

    /// <summary>«mancano 3 min», «manca meno di un minuto», «mancano 1 h 20 min».</summary>
    public static string Left(TimeSpan left)
    {
        if (left < TimeSpan.FromMinutes(1))
            return "manca meno di un minuto";
        if (left < TimeSpan.FromHours(1))
            return "mancano " + Math.Ceiling(left.TotalMinutes).ToString("0", It) + " min";
        var hours = (int)left.TotalHours;
        var minutes = left.Minutes;
        return "mancano " + hours.ToString(It) + " h" + (minutes > 0 ? " " + minutes.ToString(It) + " min" : "");
    }

    /// <summary>Percentuale per la barra (0–100).</summary>
    public static int Percent(VpnTransfer t) => t.Size <= 0 ? (t.State == VpnTransferState.Checking ? 100 : 0)
        : (int)Math.Clamp(t.Transferred * 100 / t.Size, 0, 100);

    public static string FileChanged(string name) => $"«{name}» è cambiato sul disco: invio annullato. Mandalo di nuovo se serve.";

    public static string PausedSignedOut(string name, string why) =>
        $"«{name}» è in pausa: {why.TrimEnd('.')}. Dopo l'accesso riprendilo dalla Plancia, in «Trasferimenti».";

    public static string StartedOver(string name) => $"Il server non aveva più l'invio di «{name}»: ricomincio da capo.";

    public static string ProbablyReceived(string to, string name) =>
        $"Il server non ha più «{name}»: era già completo, quindi probabilmente {to} l'ha già ricevuto.";

    public static string AlreadyReady(string to, string name) =>
        $"«{name}» era già pronto per {to}: non si può più annullare, ora può solo rifiutarlo chi lo riceve.";

    public static string Corrupt(string name, string from) =>
        $"File arrivato rovinato: «{name}» da {from} non corrisponde all'originale anche dopo averlo riscaricato.";

    /// <summary>Il pulsante che ferma una riga: «Annulla» per chi invia, «Rifiuta» per chi riceve.</summary>
    public static string CancelText(VpnTransfer t) => t.Direction == VpnTransferDirection.Send ? "Annulla" : "Rifiuta";

    public static string RejectNotSent(string name) =>
        $"Il server non risponde: «{name}» non è stato rifiutato e al prossimo avvio arriva di nuovo.";

    public static string SendStarted(string to, string name) => $"Invio di «{name}» a {to} cominciato.";

    /// <summary>La ricezione aspetta il lucchetto che tiene marshmelloVPN (<see cref="VpnReceiveLock"/>).</summary>
    public const string OtherAppText = "lo sta ricevendo l'altra app (marshmelloVPN): aspetto che finisca…";

    /// <summary>Perché si riprova, in breve.</summary>
    public static string Problem(Exception ex) => ex switch
    {
        SyncUnreachableException { ServerDown: true } => "Il server si sta riavviando",
        SyncServerException s => $"Errore del server ({(int)s.Status})",
        _ => "Il server non risponde",
    };
}
