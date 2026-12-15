namespace RdpmSync;

/// <summary>
/// Coordina, per ogni caricamento a pezzi, i pezzi in scrittura con chi lo chiude (complete o annullamento). I pezzi diversi
/// scrivono insieme, ognuno al suo posto nel file, senza lucchetti sul file; chi chiude aspetta che finiscano quelli già in
/// scrittura e intanto non ne lascia cominciare altri. Due che chiudono lo stesso caricamento passano uno alla volta.
/// Vale dentro un solo processo, come il database del server.
/// </summary>
public sealed class UploadGuard
{
    private sealed class Entry
    {
        public int Writers;
        public int Refs;
        public bool Closed;
        public TaskCompletionSource? Drained;
        public readonly SemaphoreSlim Closer = new(1, 1);
    }

    private readonly Dictionary<string, Entry> _entries = new();

    /// <summary>Un pezzo comincia a scrivere: null se il caricamento si sta chiudendo. Il pezzo finisce con Dispose.</summary>
    public IDisposable? TryWrite(string id)
    {
        lock (_entries)
        {
            var e = AcquireLocked(id);
            if (e.Closed)
            {
                ReleaseLocked(id, e);
                return null;
            }
            e.Writers++;
            return new Lease(() =>
            {
                lock (_entries)
                {
                    if (--e.Writers == 0 && e.Drained is { } drained)
                    {
                        e.Drained = null;
                        drained.TrySetResult();
                    }
                    ReleaseLocked(id, e);
                }
            });
        }
    }

    /// <summary>
    /// Chiude il caricamento ai pezzi nuovi e aspetta quelli in scrittura. Finché non si chiama Dispose sul risultato,
    /// <see cref="TryWrite"/> dà null e un altro che chiude aspetta.
    /// </summary>
    public async Task<IDisposable> CloseAsync(string id, CancellationToken ct = default)
    {
        Entry e;
        lock (_entries)
            e = AcquireLocked(id);
        try
        {
            await e.Closer.WaitAsync(ct);
        }
        catch
        {
            lock (_entries)
                ReleaseLocked(id, e);
            throw;
        }

        Task drained;
        lock (_entries)
        {
            e.Closed = true;
            drained = e.Writers == 0
                ? Task.CompletedTask
                : (e.Drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        // Un pezzo in scrittura tiene solo la scrittura sul disco e una riga nel database: si aspetta senza limite.
        await drained;
        return new Lease(() =>
        {
            lock (_entries)
            {
                e.Closed = false;
                ReleaseLocked(id, e);
            }
            e.Closer.Release();
        });
    }

    /// <summary>Qualcuno sta scrivendo o chiudendo questo caricamento (la pulizia dei vecchi lo salta).</summary>
    public bool IsBusy(string id)
    {
        lock (_entries)
            return _entries.ContainsKey(id);
    }

    private Entry AcquireLocked(string id)
    {
        if (!_entries.TryGetValue(id, out var e))
            _entries[id] = e = new Entry();
        e.Refs++;
        return e;
    }

    private void ReleaseLocked(string id, Entry e)
    {
        if (--e.Refs == 0)
            _entries.Remove(id);
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
