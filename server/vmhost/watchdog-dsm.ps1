# Sorveglianza della VM del DSM (sync, VPN e proxy di RdpManager su 192.168.1.199).
# Gira ogni 5 minuti come SYSTEM (attivita' "Sorveglianza VM DSM"), come la VM avviata al boot.
# Se la VM e' spenta la avvia; se e' accesa ma il DSM non risponde per $sogliaMin minuti la riavvia:
# prima "reset soft" (spegnimento pulito, serve VMware Tools nel DSM), poi "reset hard" se serve.
# Non riavvia nei primi $graziaAvvioMin minuti dopo l'accensione del PC ne' piu' di una volta
# ogni $pausaResetMin minuti, cosi' il DSM ha il tempo di ripartire.
# Lanciato con -Forza riavvia subito (riavvio manuale, stesso log).
# 29/11/2026: creato dopo il blocco del DSM del 27/11 (VM accesa ma DSM muto per due giorni).
param([switch]$Forza)

$vmrun = 'C:\Program Files (x86)\VMware\VMware Player\vmrun.exe'
$vm    = 'E:\NIKO\VMDSM7\DSM7.vmx'
$ip    = '192.168.1.199'
$porte = @(5000, 5001)
$log   = 'C:\Scripts\watchdog-dsm.log'
$stato = 'C:\Scripts\watchdog-dsm.stato.json'
$sogliaMin      = 15
$graziaAvvioMin = 20
$pausaResetMin  = 30

function Log($m) { "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m | Out-File $log -Append -Encoding utf8 }

function DsmRisponde {
    foreach ($p in $porte) {
        $c = New-Object Net.Sockets.TcpClient
        try { if ($c.ConnectAsync($ip, $p).Wait(3000) -and $c.Connected) { return $true } } catch {} finally { $c.Dispose() }
    }
    return $false
}

function VmAccesa {
    $elenco = & $vmrun -T player list 2>&1
    return [bool]($elenco | Where-Object { "$_".Trim() -ieq $vm })
}

# vmrun puo' restare appeso (es. reset soft senza VMware Tools): lo si ferma dopo $sec secondi.
function Vmrun([string[]]$argomenti, [int]$sec) {
    $p = Start-Process -FilePath $vmrun -ArgumentList $argomenti -NoNewWindow -PassThru
    $null = $p.Handle   # senza leggere l'handle subito, ExitCode resta vuoto a processo finito
    if (-not $p.WaitForExit($sec * 1000)) { try { $p.Kill() } catch {}; return 'scaduto' }
    return "codice $($p.ExitCode)"
}

function Riavvia($motivo) {
    Log "RIAVVIO ($motivo): reset soft"
    $esito = Vmrun @('-T', 'player', 'reset', "`"$vm`"", 'soft') 180
    Log "reset soft -> $esito"
    if ($esito -ne 'codice 0') {
        Log 'reset soft non riuscito: reset hard'
        Log ("reset hard -> " + (Vmrun @('-T', 'player', 'reset', "`"$vm`"", 'hard') 120))
    }
    if (-not (VmAccesa)) {
        Log 'VM spenta dopo il reset: la avvio'
        Log ("start -> " + (Vmrun @('-T', 'player', 'start', "`"$vm`"", 'nogui') 120))
    }
}

$s = if (Test-Path $stato) { Get-Content $stato -Raw | ConvertFrom-Json } else { $null }
$primoGuasto  = if ($s -and $s.PrimoGuasto)  { [datetime]$s.PrimoGuasto }  else { $null }
$ultimoReset  = if ($s -and $s.UltimoReset)  { [datetime]$s.UltimoReset }  else { [datetime]::MinValue }
$ora = Get-Date
$salva = { @{ PrimoGuasto = $primoGuasto; UltimoReset = $ultimoReset } | ConvertTo-Json | Set-Content $stato -Encoding utf8 }

try {
    if ($Forza) { Riavvia 'manuale'; $ultimoReset = $ora; $primoGuasto = $null; & $salva; return }

    $avvio = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
    if (($ora - $avvio).TotalMinutes -lt $graziaAvvioMin) { return }   # ci pensa "Avvio VM VMware al boot"

    if (-not (Test-Path $vm)) { Log "ERRORE: $vm non trovato (disco E: scollegato?)"; return }

    if (-not (VmAccesa)) {
        Log 'VM spenta: la avvio'
        Log ("start -> " + (Vmrun @('-T', 'player', 'start', "`"$vm`"", 'nogui') 120))
        $primoGuasto = $null; $ultimoReset = $ora; & $salva; return
    }

    if (DsmRisponde) {
        if ($primoGuasto) { Log ("DSM di nuovo raggiungibile (muto da {0:HH:mm})" -f $primoGuasto) }
        $primoGuasto = $null; & $salva; return
    }

    if (-not $primoGuasto) { $primoGuasto = $ora; Log "DSM non risponde su $ip ($($porte -join '/')): attendo $sogliaMin min" }
    $muto = ($ora - $primoGuasto).TotalMinutes
    if ($muto -ge $sogliaMin -and ($ora - $ultimoReset).TotalMinutes -ge $pausaResetMin) {
        Riavvia ("DSM muto da {0:N0} min" -f $muto)
        $ultimoReset = $ora; $primoGuasto = $ora
    }
    & $salva
} catch {
    Log ("ERRORE: " + $_.Exception.Message)
}
