using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using RdpManager.Core;

namespace RdpManager;

/// <summary>
/// Pipe dei comandi fra due RdpManager dello stesso utente nella stessa sessione di Windows (nome:
/// <c>RdpManager.Comandi.&lt;SID&gt;.&lt;sessione&gt;</c>, vedi <see cref="CommandPipeMessage"/>). Lato client: chi parte con
/// «--apri-pc» consegna il comando all'istanza già aperta ed esce. Il lato server è <see cref="CommandPipeServer"/>.
/// </summary>
internal static class CommandPipe
{
    private const int ErrorFileNotFound = 2;

    /// <summary>Nome della pipe per l'utente e la sessione di questo processo.</summary>
    public static string DefaultName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        return CommandPipeMessage.PipeName(identity.User!.Value, self.SessionId);
    }

    /// <summary>
    /// Consegna la richiesta a un RdpManager già aperto. Vero solo se l'istanza ha risposto «ok» entro
    /// <paramref name="timeout"/>; falso se non c'è (subito, senza attese), se non risponde o se la pipe non è
    /// dell'utente corrente. Mai eccezioni: in ogni caso di dubbio si avvia un RdpManager nuovo.
    /// </summary>
    public static bool TrySend(string pipeName, OpenPcRequest request, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        try
        {
            return Task.Run(() => TrySendAsync(pipeName, request, limit)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException
                                       or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task<bool> TrySendAsync(string pipeName, OpenPcRequest request, TimeSpan limit)
    {
        // Nessuna istanza in ascolto: WaitNamedPipe lo dice subito. NamedPipeClientStream.Connect invece riproverebbe
        // fino allo scadere del tempo, ritardando ogni avvio normale.
        if (!WaitNamedPipe(@"\\.\pipe\" + pipeName, 1) && Marshal.GetLastWin32Error() == ErrorFileNotFound)
            return false;
        using var cts = new CancellationTokenSource(limit);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cts.Token);
        // Solo una pipe creata dall'utente corrente: un altro utente potrebbe averne creata una con lo stesso nome.
        if (!OwnedByCurrentUser(pipe))
            return false;
        // L'istanza aperta deve poter venire in primo piano: noi siamo appena stati avviati dalla finestra in uso.
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid))
            AllowSetForegroundWindow(serverPid);
        await CommandPipeServer.WriteLineAsync(pipe, CommandPipeMessage.Serialize(request), cts.Token);
        var reply = await CommandPipeServer.ReadLineAsync(pipe, cts.Token);
        return reply == CommandPipeMessage.ReplyOk;
    }

    private static bool OwnedByCurrentUser(NamedPipeClientStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        return owner is not null && owner.Equals(identity.User);
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WaitNamedPipe(string name, int timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}

/// <summary>
/// Lato server della pipe dei comandi: ascolta in sottofondo e passa ogni richiesta valida a <c>onRequest</c> (chiamato sul
/// thread della pipe: è lui a passare al thread dell'interfaccia). La pipe è accessibile solo all'utente corrente (niente
/// accessi dalla rete) e una sola istanza di RdpManager la tiene: se è già occupata, <see cref="TryStart"/> dà null.
/// </summary>
internal sealed class CommandPipeServer : IDisposable
{
    private const int MaxInstances = 2; // una in ascolto mentre l'altra risponde: il nome non resta mai libero
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Action<OpenPcRequest> _onRequest;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    private CommandPipeServer(string name, Action<OpenPcRequest> onRequest, Action<string>? log)
    {
        _name = name;
        _onRequest = onRequest;
        _log = log;
    }

    /// <summary>Prende il nome della pipe e comincia ad ascoltare; null se un altro processo la tiene già (o non si può creare).</summary>
    public static CommandPipeServer? TryStart(string pipeName, Action<OpenPcRequest> onRequest, Action<string>? log = null)
    {
        NamedPipeServerStream first;
        try
        {
            first = Create(pipeName, firstInstance: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("Pipe dei comandi già in uso da un'altra istanza: questa non ascolta (" + ex.Message + ")");
            return null;
        }
        var server = new CommandPipeServer(pipeName, onRequest, log);
        server._loop = Task.Run(() => server.ListenAsync(first));
        return server;
    }

    private static NamedPipeServerStream Create(string name, bool firstInstance)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte, options,
            CommandPipeMessage.MaxLineBytes, CommandPipeMessage.MaxLineBytes, security);
    }

    private async Task ListenAsync(NamedPipeServerStream first)
    {
        var ct = _cts.Token;
        NamedPipeServerStream? listening = first;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Nessuna istanza rimasta (non si era potuta creare la successiva): si riprende il nome solo se è libero.
                listening ??= Create(_name, firstInstance: true);
                await listening.WaitForConnectionAsync(ct);
                var connected = listening;
                // Subito un'altra istanza in ascolto, prima di rispondere: il nome resta nostro anche durante la risposta.
                listening = null;
                try
                {
                    listening = Create(_name, firstInstance: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Invoke("Pipe dei comandi: istanza successiva non creata (" + ex.Message + ")");
                }
                await using (connected)
                    await HandleAsync(connected, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _log?.Invoke("Pipe dei comandi chiusa: " + ex.Message);
        }
        finally
        {
            if (listening is not null)
                await listening.DisposeAsync();
        }
    }

    /// <summary>Una richiesta: una riga entro 5 secondi, controllata; risposta «ok» o «errore». Gli errori di un client non fermano l'ascolto.</summary>
    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ClientTimeout);
        try
        {
            var line = await ReadLineAsync(pipe, cts.Token);
            bool ok = CommandPipeMessage.TryParse(line, out var request);
            if (!ok)
                _log?.Invoke("Pipe dei comandi: richiesta non valida ignorata");
            else
            {
                try
                {
                    _onRequest(request);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    ok = false; // interfaccia già chiusa: chi ha mandato il comando apre un RdpManager suo
                    _log?.Invoke("Pipe dei comandi: richiesta non consegnata all'interfaccia (" + ex.Message + ")");
                }
            }
            await WriteLineAsync(pipe, ok ? CommandPipeMessage.ReplyOk : CommandPipeMessage.ReplyError, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke("Pipe dei comandi: client senza risposta entro 5 s");
        }
        catch (IOException)
        {
            // Il client ha chiuso prima della risposta: niente da fare.
        }
    }

    /// <summary>Scrive una riga UTF-8 con «\n».</summary>
    internal static async Task WriteLineAsync(Stream pipe, string line, CancellationToken ct)
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct);
        await pipe.FlushAsync(ct);
    }

    /// <summary>
    /// Legge una riga UTF-8 fino a «\n» (escluso). Null se il flusso finisce prima del «\n» o se la riga supera
    /// <see cref="CommandPipeMessage.MaxLineBytes"/>: niente letture senza limite.
    /// </summary>
    internal static async Task<string?> ReadLineAsync(Stream pipe, CancellationToken ct)
    {
        var buffer = new byte[CommandPipeMessage.MaxLineBytes + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            int n = await pipe.ReadAsync(buffer.AsMemory(length, 1), ct);
            if (n == 0)
                return null;
            if (buffer[length] == (byte)'\n')
                return Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\r');
            length += n;
        }
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _cts.Dispose();
    }
}
