# Server WireGuard su Synology per RdpManager

Questa cartella contiene tutto il necessario per far girare il server VPN
WireGuard sul Synology (DSM, IP in LAN 192.0.2.10) con Container Manager.

Dati della rete (devono coincidere con il client RdpManager):

| Voce | Valore |
|---|---|
| Rete VPN | 10.66.0.0/24 |
| Server | 10.66.0.1 |
| PC | 10.66.0.2 e successivi |
| Endpoint pubblico | vpn.example.com:51820 (UDP) |
| Keepalive | 25 secondi |

## 1. Prerequisiti

1. Su **DSM 7.1** il pacchetto si chiama **Docker** (Container Manager esiste da DSM 7.2).
   Da SSH: `sudo /usr/syno/bin/synopkg install_from_server Docker`, poi `sudo /usr/syno/bin/synopkg start Docker`.
   Se l'installazione fallisce in "preinst" (impossibile creare la cartella condivisa `docker`),
   scarica l'.spk e installalo con `synopkg install`; in caso di errore crea prima la cartella con
   `sudo /usr/syno/sbin/synoshare --add docker "" /volume1/docker "" "" "" 0 0`.
2. Attiva SSH: **Pannello di controllo -> Terminale e SNMP -> Abilita servizio SSH**.
3. Collegati dal PC con un utente amministratore.

## 2. Copiare la cartella

Copia tutto il contenuto di `wireguard-synology` (`Dockerfile`, `docker-compose.yml`, `config/`, `scripts/`)
in `/volume1/docker/wireguard`. I file `.sh` devono avere fine riga LF.

## 3. Avvio

Il kernel 4.4 di DSM 7.1 non ha il modulo WireGuard e `nf_tables` non funziona: il `Dockerfile`
parte da `linuxserver/wireguard` e aggiunge **wireguard-go** (userspace) e **iptables-legacy**
(l'immagine ufficiale non li ha e si blocca all'avvio). Il pacchetto Docker di DSM 7.1 ha
`docker-compose` 1.28 (non `docker compose`):

```
cd /volume1/docker/wireguard
sudo env PATH=/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin COMPOSE_HTTP_TIMEOUT=600 /usr/local/bin/docker-compose up -d --build
sudo /usr/local/bin/docker exec wireguard sh /scripts/prima-generazione.sh
sudo /usr/local/bin/docker restart wireguard
sudo /usr/local/bin/docker exec wireguard wg show wg0
```

Il primo avvio senza `wg0.conf` e' normale; `prima-generazione.sh` crea `config/wg0.conf` dal
modello e stampa la chiave pubblica del server. Il container ha `restart: unless-stopped` e
il pacchetto Docker parte da solo all'avvio del NAS. `config/` contiene le chiavi del server
e i profili: e' escluso dal repository (`.gitignore`).

## 4. Router, firewall e DNS

1. **Router**: inoltra la porta **51820/UDP** (esterna e interna) verso **192.0.2.10**.
2. **Firewall DSM**: **Pannello di controllo -> Sicurezza -> Firewall**, aggiungi una regola
   che consenta la porta personalizzata **UDP 51820** da qualsiasi origine (o dai tuoi
   paesi) e che stia sopra la regola "Nega tutto".
3. **DNS**: `vpn.example.com` deve puntare all'IP pubblico di casa. Se l'IP cambia, usa il
   DDNS (**Pannello di controllo -> Accesso esterno -> DDNS**) e un CNAME da
   `vpn.example.com`/sottodominio verso il nome DDNS, oppure aggiorna il record A con il tuo gestore.

## 5. Aggiungere un PC

**Dalla 1.1 non serve fare niente sul Synology**: l'utente si registra (o accede) in RdpManager, il PC crea le sue
chiavi, il server `rdpm-sync` gli assegna il primo indirizzo libero, lo scrive in `wg0.conf` (in un blocco proprio)
e lo applica al tunnel con `wg set`, e l'app accende la VPN da sola. Come mettere in opera `rdpm-sync` (e perche'
questo `docker-compose.yml` monta la cartella `./run`): `../rdpm-sync/LEGGIMI.md`. Gli script qui sotto restano
per i casi a mano (un PC non gestito dall'app, o il server `rdpm-sync` non installato).

1. Sul PC apri RdpManager: **Strumenti -> VPN (WireGuard)...**.
2. Il client crea le sue chiavi e mostra un frammento `[Peer]` con la sua chiave
   pubblica e un indirizzo `10.66.0.N/32`. Copia la **chiave pubblica**.
3. Sul Synology:

```
sudo /usr/local/bin/docker exec wireguard sh /scripts/aggiungi-pc.sh NomePC "CHIAVE_PUBBLICA_DEL_PC"
```

   Facoltativo, terzo parametro, l'indirizzo voluto (es. `10.66.0.7`). Senza, lo script
   assegna il primo `.N` libero dal `.2`. Il comando ricarica con `wg syncconf` senza
   interrompere gli altri PC e stampa la chiave pubblica del server e l'endpoint.
4. Inserisci quei due dati nel pannello VPN di RdpManager e attiva la VPN.

Per fare tutto sul server, senza passare dal client (genera anche le chiavi del PC):

```
sudo /usr/local/bin/docker exec wireguard sh /scripts/crea-profilo-client.sh NomePC
sudo cat /volume1/docker/wireguard/config/profili/NomePC.conf
```

Il profilo (con la chiave privata del PC) resta in `config/profili/` (solo root) e va copiato
fuori dal repository.

Altri comandi:

```
sudo /usr/local/bin/docker exec wireguard sh /scripts/elenca-pc.sh
sudo /usr/local/bin/docker exec wireguard sh /scripts/rimuovi-pc.sh NomePC
```

## 6. Controlli

- Sul Synology: `sudo /usr/local/bin/docker exec wireguard wg show` -> deve comparire il PC con un
  "latest handshake" di pochi secondi dopo l'attivazione.
- Dal PC con la VPN attiva: `ping 10.66.0.1`.
- Se non risponde: controlla porta UDP sul router, regola del firewall DSM, DNS di
  `vpn.example.com`, e che le chiavi pubbliche coincidano.
- Per raggiungere anche PC della LAN senza client (la tua rete locale, es. 192.0.2.0/24) servono le righe
  `PostUp`/`PostDown` di `wg0.conf` (gia' presenti, con NAT verso la LAN) e che il
  client abbia `la rete locale` tra gli indirizzi permessi.

## 6b. Server di sincronizzazione

Il `docker-compose.yml` pubblica `127.0.0.1:8787:8787`: la porta serve al contenitore `rdpm-sync`
(`server/rdpm-sync`), che usa la rete di questo contenitore e risponde ai client VPN su
`http://10.66.0.1:8787`. Se ricrei questo contenitore, ricrea anche `rdpm-sync` (vedi il suo LEGGIMI).

## 6c. Uscita da casa (marshmelloVPN 2.2)

Con la spunta «Uscita da casa» un PC manda tutto il traffico verso Internet nel tunnel: il server lo fa uscire dalla
propria rete con un NAT verso tutto (non solo verso la LAN). Lo mette `scripts/uscita-da-casa.sh`, che il deploy
(`deploy-synology.ps1`) esegue ogni volta: aggiunge a `PostUp`/`PostDown` di `config/wg0.conf` la regola
`iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE` (copia di prima in
`wg0.conf.prima-uscita`) e la applica subito nel contenitore, senza fermare il tunnel. Si può lanciare anche a mano:

    sudo sh /volume1/docker/wireguard/scripts/uscita-da-casa.sh /volume1/docker/wireguard/config/wg0.conf

Se la regola manca, marshmelloVPN se ne accorge (Internet non risponde passando dal server) e spegne l'uscita da sola.

## 6d. Separazione fra account (rdpm-sync 1.6)

I PC di account diversi non si vedono fra loro, e la rete di casa (la LAN del NAS) la raggiungono solo gli account col
permesso «rete di casa» (lo cambia un amministratore dalla plancia web `/vpn`; gli account che c'erano prima della 1.6
lo hanno acceso, quelli nuovi spento). Internet e l'uscita da casa restano come prima; il traffico per `10.66.0.1`
(il server, cioè rdpm-sync) non passa da queste regole.

Come funziona: rdpm-sync non ha capability e non tocca iptables. A ogni cambio dei PC scrive in `run/rdpm-isola.regole`
la catena `RDPM-ISOLA` per `iptables-legacy-restore --noflush`. Nell'immagine c'è il servizio s6 `svc-rdpm-isola`
(`scripts/isola-account.sh`): ogni 5 secondi, se il file è cambiato, applica le regole, mette una volta sola in cima a
`FORWARD` il salto `-i wg0 -j RDPM-ISOLA` e scrive in `run/rdpm-isola.applicato` esito, impronta e ora. La catena:

1. risposte di connessioni già aperte: passano;
2. fra PC dello stesso account: passano;
3. peer messi a mano in `wg0.conf` (non sono di nessun account): da loro e verso di loro passa tutto, come prima;
4. se il DNS dei profili (`RDPM_VPN_DNS`) sta nella rete di casa, la porta 53 verso di lui passa per tutti;
5. verso la rete di casa: solo i PC degli account col permesso;
6. fra PC della VPN negli altri casi, e verso la rete di casa senza permesso: fermi.

La rete di casa è quella del NAT verso la LAN nelle righe `PostUp` di `config/wg0.conf` (`-d 192.0.2.0/24`, quella di
`__RETE_LAN__`), oppure `RDPM_VPN_HOME_NET` di rdpm-sync. Il NAS si raggiunge anche dalla rete Docker del contenitore
(il suo gateway, quando c'è l'uscita da casa): per chiudere anche quella scrivi in `RDPM_VPN_HOME_NET` la LAN e la
sottorete Docker di `wireguard` (`docker network inspect`), separate da virgola. Se il kernel non ha il modulo `conntrack` lo script ripiega su
`-m state`. Le connessioni già aperte quando si toglie un permesso restano finché non si chiudono: per tagliarle subito
`docker restart wireguard`.

**Messa in opera** (una volta, con la 1.6 di rdpm-sync): ricostruisci l'immagine con lo stesso comando del punto 3
(`docker-compose up -d --build`; il tunnel si ferma qualche secondo), poi ricrea `rdpm-sync` (vedi 6b). L'ordine non
conta: senza la 1.6 di rdpm-sync il servizio non trova il file e non fa niente; senza l'immagine nuova rdpm-sync scrive
il file ma nessuno lo applica, e tutto resta com'era. Controlli:

    sudo /usr/local/bin/docker exec wireguard iptables-legacy -S FORWARD      # la prima regola dopo -P: -i wg0 -j RDPM-ISOLA
    sudo /usr/local/bin/docker exec wireguard iptables-legacy -S RDPM-ISOLA
    sudo cat /volume1/docker/wireguard/run/rdpm-isola.applicato           # esito=ok
    sudo /usr/local/bin/docker logs wireguard 2>&1 | grep isola-account
    curl -fsS http://127.0.0.1:8787/health                                 # "isolation":{"applied":true,"current":true,…}

Per tornare indietro senza ricostruire: `RDPM_VPN_ISOLATION=0` nel `.env` di rdpm-sync e ricrea il contenitore (la
catena resta vuota e tutti i PC si vedono come prima). Per togliere anche il salto: l'immagine di prima e
`docker restart wireguard`.

## 7. La DLL wireguard.dll nel client

Il client RdpManager **non** usa `tunnel.dll` (WireGuard non la pubblica gia' compilata e firmata):
parla direttamente con il driver **wireguard-nt**, tramite il suo `wireguard.dll` ufficiale, da un
servizio Windows fornito da `RdpManager.exe` stesso. Serve quindi un solo file, gia' incluso nel
repository in `src/RdpManager/Vpn/dll/amd64/wireguard.dll` (wireguard-nt 1.1, firmato WireGuard LLC)
e copiato accanto a `RdpManager.exe` e nell'installer.

Per aggiornarlo:

1. Scarica <https://download.wireguard.com/wireguard-nt/wireguard-nt-1.1.zip> (o la versione
   nuova dalla stessa cartella) in una cartella a parte ed estrailo.
2. Prendi `bin/amd64/wireguard.dll` e copialo in `src/RdpManager/Vpn/dll/amd64/`.
3. **Verifica la firma**: tasto destro sul file -> Proprieta' -> Firme digitali, deve
   comparire "WireGuard LLC" e la firma valida. Oppure in PowerShell:

```
Get-AuthenticodeSignature .\wireguard.dll | Format-List Status, SignerCertificate
```

   `Status` deve essere `Valid`. Se non lo e', non usare il file.

La prima volta che accendi la VPN Windows chiede una conferma UAC (installa il servizio
`RdpManagerVpn`); poi accendere e spegnere non chiedono piu' nulla, finche' non cambi la
configurazione (chiavi, indirizzo, server).
